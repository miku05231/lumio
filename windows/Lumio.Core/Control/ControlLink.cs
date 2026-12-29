using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Channels;

namespace Lumio.Core;

/// <summary>The peer broke the protocol, or the connection cannot be used.</summary>
sealed class LinkException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>What ReadAsync returns: a control message, or binary data that is valid until the next read.</summary>
readonly record struct Incoming(Msg? Message, uint TransferId, long Offset, ReadOnlyMemory<byte> Data);

/// <summary>
/// One TLS control connection with framing, a send queue, keep-alive and round trip time.
/// Both certificates are always present; who the peer is follows from PeerFingerprint alone.
/// </summary>
sealed class ControlLink : IAsyncDisposable
{
    public const int MaxFrame = 16 << 20, MaxUntrustedFrame = 64 << 10, DataChunk = 256 << 10;
    const long MaxQueued = 64 << 20;
    static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(8);

    readonly record struct Outgoing(byte[] Buffer, int Length, TaskCompletionSource? Written);

    readonly TcpClient _tcp;
    readonly SslStream _tls;
    readonly ILog _log;
    readonly Channel<Outgoing> _out = Channel.CreateUnbounded<Outgoing>(new() { SingleReader = true });
    readonly CancellationTokenSource _closed = new();
    readonly Task _writer;
    Task _keepAlive = Task.CompletedTask;
    byte[] _buffer = ArrayPool<byte>.Shared.Rent(64 << 10);
    long _queued, _lastReceived = Clock.Now;
    long _pingId, _pingSent;
    int _isClosed;
    volatile bool _trusted;

    public string PeerFingerprint { get; }
    public byte[] PeerFingerprintBytes { get; }
    public IPEndPoint Remote { get; }
    public IPEndPoint Local { get; }
    public string? CloseReason { get; private set; }
    public CancellationToken Closed { get; }
    /// <summary>Smoothed round trip, 0 before the first answer.</summary>
    public double RttMs { get; private set; }
    public event Action<double>? RttMeasured;
    /// <summary>Large frames and the silence rule apply to trusted peers only.</summary>
    public bool Trusted { get => _trusted; set => _trusted = value; }

    ControlLink(TcpClient tcp, SslStream tls, ILog log)
    {
        _tcp = tcp;
        _tls = tls;
        _log = log;
        Closed = _closed.Token;
        PeerFingerprintBytes = SHA256.HashData(tls.RemoteCertificate!.GetRawCertData());
        PeerFingerprint = Convert.ToHexString(PeerFingerprintBytes).ToLowerInvariant();
        Remote = Unmap((IPEndPoint)tcp.Client.RemoteEndPoint!);
        Local = Unmap((IPEndPoint)tcp.Client.LocalEndPoint!);
        _writer = Task.Run(WriteLoopAsync);
    }

    static IPEndPoint Unmap(IPEndPoint e) => e.Address.IsIPv4MappedToIPv6 ? new(e.Address.MapToIPv4(), e.Port) : e;

    // ------------------------------------------------------------------------------------------- opening

    // Any certificate passes the TLS layer; its fingerprint is judged by the caller. None at all is refused.
    static bool HasCertificate(object _, X509Certificate? certificate, X509Chain? __, SslPolicyErrors ___) => certificate != null;

    static X509ChainPolicy OfflinePolicy() => new()
    {
        RevocationMode = X509RevocationMode.NoCheck,
        DisableCertificateDownloads = true,
        VerificationFlags = X509VerificationFlags.AllFlags,
    };

    static async Task<ControlLink> SecureAsync(TcpClient tcp, ILog log, Func<SslStream, CancellationToken, Task> handshake, CancellationToken ct)
    {
        SslStream? tls = null;
        try
        {
            tcp.NoDelay = true;
            tls = new SslStream(tcp.GetStream(), false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(HandshakeTimeout);
            try { await handshake(tls, limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new LinkException("TLS handshake timed out"); }
            catch (AuthenticationException e) { throw new LinkException("TLS handshake failed: " + (e.InnerException ?? e).Message, e); }
            if (tls.RemoteCertificate == null) throw new LinkException("peer sent no certificate");
            return new ControlLink(tcp, tls, log);
        }
        catch
        {
            tls?.Dispose();
            tcp.Dispose();
            throw;
        }
    }

    public static Task<ControlLink> AcceptAsync(TcpClient tcp, SslStreamCertificateContext certificate, ILog log, CancellationToken ct) =>
        SecureAsync(tcp, log, (tls, token) => tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificateContext = certificate,
            ClientCertificateRequired = true,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            RemoteCertificateValidationCallback = HasCertificate,
            CertificateChainPolicy = OfflinePolicy(),
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            AllowRenegotiation = false,
            AllowTlsResume = false,
        }, token), ct);

    /// <summary>Tries the addresses with a small head start for the earlier ones; the first that answers wins.</summary>
    public static async Task<ControlLink> ConnectAsync(IReadOnlyList<IPEndPoint> targets, SslStreamCertificateContext certificate,
        TimeSpan timeout, ILog log, CancellationToken ct)
    {
        var tcp = await RaceAsync(targets, timeout, log, ct).ConfigureAwait(false);
        return await SecureAsync(tcp, log, (tls, token) => tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "lumio",
            ClientCertificateContext = certificate,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            RemoteCertificateValidationCallback = HasCertificate,
            CertificateChainPolicy = OfflinePolicy(),
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            AllowRenegotiation = false,
            AllowTlsResume = false,
        }, token), ct).ConfigureAwait(false);
    }

    static async Task<TcpClient> RaceAsync(IReadOnlyList<IPEndPoint> targets, TimeSpan timeout, ILog log, CancellationToken ct)
    {
        if (targets.Count == 0) throw new LinkException("no address");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(timeout);
        var tries = targets.Select((t, i) => TryAsync(t, TimeSpan.FromMilliseconds(250 * i), stop.Token)).ToList();
        Exception? last = null;
        TcpClient? winner = null;
        while (tries.Count > 0)
        {
            var done = await Task.WhenAny(tries).ConfigureAwait(false);
            tries.Remove(done);
            try
            {
                var tcp = await done.ConfigureAwait(false);
                if (winner != null) { tcp.Dispose(); continue; }
                winner = tcp;
                stop.Cancel();
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException) { last = e is SocketException ? e : last ?? e; }
        }
        if (winner != null) return winner;
        ct.ThrowIfCancellationRequested();
        throw new LinkException("cannot connect: " + (last is SocketException s ? s.SocketErrorCode.ToString() : "timeout"), last);
    }

    static async Task<TcpClient> TryAsync(IPEndPoint target, TimeSpan delay, CancellationToken ct)
    {
        if (delay > TimeSpan.Zero) await Task.Delay(delay, ct).ConfigureAwait(false);
        // A fixed local address keeps a VPN adapter with a catch-all route from taking the connection.
        var local = NetworkMap.LocalAddressFor(target.Address);
        var tcp = local == null ? new TcpClient(target.AddressFamily) : new TcpClient(new IPEndPoint(local, 0));
        try
        {
            await tcp.ConnectAsync(target, ct).ConfigureAwait(false);
            return tcp;
        }
        catch { tcp.Dispose(); throw; }
    }

    // ------------------------------------------------------------------------------------------- receiving

    /// <summary>The next message for the caller; pings are answered here. Null when the peer closed the connection properly.</summary>
    public async ValueTask<Incoming?> ReadAsync(CancellationToken ct = default)
    {
        while (true)
        {
            if (!await FillAsync(0, 5, true, ct).ConfigureAwait(false)) return null;
            uint length = BinaryPrimitives.ReadUInt32BigEndian(_buffer);
            byte type = _buffer[4];
            if (length < 1 || length > (_trusted ? MaxFrame : MaxUntrustedFrame)) throw new LinkException($"frame of {length} bytes refused");
            int body = (int)length - 1;
            await FillAsync(0, body, false, ct).ConfigureAwait(false);
            Volatile.Write(ref _lastReceived, Clock.Now);

            if (type == 2)
            {
                if (body < 12) throw new LinkException("data frame too short");
                long offset = BinaryPrimitives.ReadInt64BigEndian(_buffer.AsSpan(4));
                if (offset < 0) throw new LinkException("data offset out of range");
                return new Incoming(null, BinaryPrimitives.ReadUInt32BigEndian(_buffer), offset, _buffer.AsMemory(12, body - 12));
            }
            if (type != 1) continue; // unknown frame types are ignored by contract

            Msg? message;
            string? bad;
            string name;
            try { message = Wire.Read(_buffer.AsSpan(0, body), out name, out bad); }
            catch (JsonException e) { throw new LinkException("message is not valid JSON", e); }
            if (bad != null) _log.Warn("control", $"'{TextRules.Clean(name, 20)}' with wrong fields ignored: {bad}");
            switch (message)
            {
                case null: continue;
                case PingMsg ping: Post(new PongMsg { Id = ping.Id, Us = ping.Us }); continue;
                case PongMsg pong: OnPong(pong); continue;
                default: return new Incoming(message, 0, 0, default);
            }
        }
    }

    /// <summary>The buffer grows with what really arrives, so a claimed length alone costs no memory.</summary>
    async ValueTask<bool> FillAsync(int at, int count, bool endAllowed, CancellationToken ct)
    {
        int have = 0;
        while (have < count)
        {
            if (at + have == _buffer.Length)
            {
                var bigger = ArrayPool<byte>.Shared.Rent(_buffer.Length * 2);
                _buffer.AsSpan(0, at + have).CopyTo(bigger);
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = bigger;
            }
            int room = Math.Min(count - have, _buffer.Length - at - have);
            int n;
            try { n = await _tls.ReadAsync(_buffer.AsMemory(at + have, room), ct).ConfigureAwait(false); }
            catch (Exception e) when (e is ObjectDisposedException or IOException or InvalidOperationException) { throw new LinkException(CloseReason ?? "connection lost", e); }
            if (n == 0) return endAllowed && have == 0 ? false : throw new LinkException("connection cut in the middle of a frame");
            have += n;
        }
        return true;
    }

    // ------------------------------------------------------------------------------------------- sending

    /// <summary>Queues a message; never blocks. Messages leave in the order of the calls.</summary>
    public void Post(Msg message) => Enqueue(Frame(message), null);

    public Task SendAsync(Msg message)
    {
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(Frame(message), written);
        return written.Task;
    }

    /// <summary>Completes when the chunk has been handed to TCP, so a large transfer cannot fill the queue.</summary>
    public Task SendDataAsync(uint transferId, long offset, ReadOnlySpan<byte> data)
    {
        int length = 17 + data.Length;
        var b = ArrayPool<byte>.Shared.Rent(length);
        BinaryPrimitives.WriteUInt32BigEndian(b, (uint)(13 + data.Length));
        b[4] = 2;
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(5), transferId);
        BinaryPrimitives.WriteInt64BigEndian(b.AsSpan(9), offset);
        data.CopyTo(b.AsSpan(17));
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new Outgoing(b, length, null), written);
        return written.Task;
    }

    static Outgoing Frame(Msg message)
    {
        var json = Wire.Write(message);
        if (json.Length + 1 > MaxFrame) throw new ArgumentException("message too large");
        var b = ArrayPool<byte>.Shared.Rent(json.Length + 5);
        BinaryPrimitives.WriteUInt32BigEndian(b, (uint)json.Length + 1);
        b[4] = 1;
        json.CopyTo(b.AsSpan(5));
        return new Outgoing(b, json.Length + 5, null);
    }

    void Enqueue(Outgoing o, TaskCompletionSource? written)
    {
        long queued = Interlocked.Add(ref _queued, o.Length);
        if (!_out.Writer.TryWrite(o with { Written = written }))
        {
            ArrayPool<byte>.Shared.Return(o.Buffer);
            written?.TrySetException(new LinkException(CloseReason ?? "connection closed"));
        }
        else if (queued > MaxQueued) Close("peer does not read");
    }

    async Task WriteLoopAsync()
    {
        try
        {
            await foreach (var o in _out.Reader.ReadAllAsync(Closed).ConfigureAwait(false))
            {
                try
                {
                    await _tls.WriteAsync(o.Buffer.AsMemory(0, o.Length), Closed).ConfigureAwait(false);
                    o.Written?.TrySetResult();
                }
                catch (Exception e) { o.Written?.TrySetException(new LinkException("connection lost", e)); throw; }
                finally
                {
                    Interlocked.Add(ref _queued, -o.Length);
                    ArrayPool<byte>.Shared.Return(o.Buffer);
                }
            }
        }
        catch (OperationCanceledException) { /* closed */ }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { Close("connection lost"); }
        finally
        {
            _out.Writer.TryComplete();
            while (_out.Reader.TryRead(out var o))
            {
                ArrayPool<byte>.Shared.Return(o.Buffer);
                o.Written?.TrySetException(new LinkException(CloseReason ?? "connection closed"));
            }
        }
    }

    // ------------------------------------------------------------------------------------------- life

    /// <summary>Pings every 2 s and closes after the given silence (PROTOCOL.md 3.3). Call once the peer is trusted.</summary>
    public void StartKeepAlive(TimeSpan silence)
    {
        Volatile.Write(ref _lastReceived, Clock.Now);
        _keepAlive = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; ; i++)
                {
                    Ping();
                    // A few quick ones first: the media path needs a round trip time early.
                    await Task.Delay(i < 4 ? 150 : 2000, Closed).ConfigureAwait(false);
                    if (Clock.ToMs(Clock.Now - Volatile.Read(ref _lastReceived)) > silence.TotalMilliseconds)
                    {
                        Close("no answer from the peer");
                        return;
                    }
                }
            }
            catch (OperationCanceledException) { /* closed */ }
        });
    }

    void Ping()
    {
        long id = ++_pingId;
        Volatile.Write(ref _pingSent, Clock.Now);
        Post(new PingMsg { Id = id, Us = Clock.ToUs(Clock.Now) });
    }

    void OnPong(PongMsg pong)
    {
        if (pong.Id != Volatile.Read(ref _pingId)) return;
        double ms = Clock.ToMs(Clock.Now - Volatile.Read(ref _pingSent));
        // Falls at once, rises slowly: the scheduler and the bulk of a transfer only ever add time.
        RttMs = RttMs == 0 || ms < RttMs ? ms : RttMs + (ms - RttMs) * 0.25;
        RttMeasured?.Invoke(RttMs);
    }

    /// <summary>Closes at once. The first reason stays.</summary>
    public void Close(string reason)
    {
        if (Interlocked.Exchange(ref _isClosed, 1) != 0) return;
        CloseReason = reason;
        _out.Writer.TryComplete();
        _closed.Cancel();
        _tcp.Dispose();
    }

    /// <summary>Sends what is queued, then closes.</summary>
    public async Task CloseAsync(string reason)
    {
        _out.Writer.TryComplete();
        if (Volatile.Read(ref _isClosed) == 0)
        {
            await Task.WhenAny(_writer, Task.Delay(1500)).ConfigureAwait(false);
            if (_writer.IsCompletedSuccessfully && Volatile.Read(ref _isClosed) == 0)
                try { await _tls.ShutdownAsync().WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); }
                catch (Exception e)
                {
                    // The session is over; the peer may already be gone. A failed goodbye must not keep the caller from closing.
                    _log.Debug("control", "no clean TLS end: " + e.Message);
                }
        }
        Close(reason);
    }

    public async ValueTask DisposeAsync()
    {
        Close("closed");
        await Task.WhenAll(_writer, _keepAlive).ConfigureAwait(false);
        await _tls.DisposeAsync().ConfigureAwait(false);
        // _buffer is left to the collector: a cancelled read may still be unwinding with it.
    }
}
