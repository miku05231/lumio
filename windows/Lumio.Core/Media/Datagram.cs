using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Lumio.Core;

enum MediaType : byte { Video = 1, Audio = 2, Input = 3, Hello = 4, Nack = 5, Probe = 6 }
enum MediaDir : byte { HostToViewer = 0, ViewerToHost = 1 }

static class Datagram
{
    public const int Header = 8, Tag = 16, Overhead = Header + Tag;
    public const int MinSize = 512, MaxSize = 1472, DefaultSize = 1400;

    public static void Nonce(ReadOnlySpan<byte> salt, byte type, byte dir, uint seq, Span<byte> nonce)
    {
        salt[..4].CopyTo(nonce);
        nonce[4] = type;
        nonce[5] = dir;
        nonce[6] = nonce[7] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(nonce[8..], seq);
    }
}

/// <summary>Key material of one session. A new session always gets new keys, so counters can start at 0.</summary>
sealed class MediaKeys(byte[] key, byte[] salt, ushort streamId)
{
    public byte[] Key { get; } = key is { Length: 16 } ? key : throw new ArgumentException("key must have 16 bytes");
    public byte[] Salt { get; } = salt is { Length: 4 } ? salt : throw new ArgumentException("salt must have 4 bytes");
    public ushort StreamId { get; } = streamId;
}

/// <summary>Numbers and encrypts the datagrams of one type and direction. Safe for several threads.</summary>
sealed class DatagramSealer(MediaKeys keys, MediaType type, MediaDir dir) : IDisposable
{
    readonly AesGcm _aes = new(keys.Key, Datagram.Tag);
    readonly byte[] _salt = keys.Salt;
    uint _next;
    bool _disposed;

    public uint Next => _next;

    /// <summary>The payload already stands at datagram[8..^16]. A number is never used twice.</summary>
    public uint Seal(Span<byte> datagram)
    {
        Span<byte> nonce = stackalloc byte[12];
        lock (_aes)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_next == uint.MaxValue) throw new InvalidOperationException("datagram counter used up, the session must end");
            uint seq = _next++;
            datagram[0] = (byte)type;
            datagram[1] = (byte)dir;
            BinaryPrimitives.WriteUInt16BigEndian(datagram[2..], keys.StreamId);
            BinaryPrimitives.WriteUInt32BigEndian(datagram[4..], seq);
            Datagram.Nonce(_salt, (byte)type, (byte)dir, seq, nonce);
            var body = datagram[Datagram.Header..^Datagram.Tag];
            _aes.Encrypt(nonce, body, body, datagram[^Datagram.Tag..], datagram[..Datagram.Header]);
            return seq;
        }
    }

    public void Dispose() { lock (_aes) { _disposed = true; _aes.Dispose(); } }

    internal void SetNextForTest(uint next) => _next = next;
}

/// <summary>Sliding window that lets every number through once.</summary>
sealed class ReplayWindow
{
    public const int Size = 4096;
    readonly ulong[] _bits = new ulong[Size / 64];
    uint _highest;
    bool _any;

    public uint Highest => _highest;

    public bool IsFresh(uint seq)
    {
        if (!_any || seq > _highest) return true;
        return _highest - seq < Size && (_bits[seq / 64 % (Size / 64)] >> (int)(seq % 64) & 1) == 0;
    }

    /// <summary>Returns true when this is the newest number so far.</summary>
    public bool Accept(uint seq)
    {
        bool newest = !_any || seq > _highest;
        if (newest)
        {
            if (!_any || seq - _highest >= Size) Array.Clear(_bits);
            else
                for (uint s = _highest + 1; ; s++)
                {
                    _bits[s / 64 % (Size / 64)] &= ~(1UL << (int)(s % 64));
                    if (s == seq) break;
                }
            _highest = seq;
            _any = true;
        }
        _bits[seq / 64 % (Size / 64)] |= 1UL << (int)(seq % 64);
        return newest;
    }
}

/// <summary>Checks, decrypts and de-duplicates everything that arrives in one direction. For one thread.</summary>
sealed class DatagramOpener(MediaKeys keys, MediaDir dir) : IDisposable
{
    readonly AesGcm _aes = new(keys.Key, Datagram.Tag);
    readonly ReplayWindow[] _windows = [.. Enumerable.Range(0, 7).Select(_ => new ReplayWindow())];

    /// <summary>Decrypts in place. newest is false for late datagrams, including retransmissions.</summary>
    public bool TryOpen(Span<byte> datagram, out MediaType type, out uint seq, out Span<byte> payload, out bool newest)
    {
        type = 0; seq = 0; payload = default; newest = false;
        if (datagram.Length < Datagram.Overhead) return false;
        byte t = datagram[0];
        if (t is 0 or > 6 || datagram[1] != (byte)dir) return false;
        if (BinaryPrimitives.ReadUInt16BigEndian(datagram[2..]) != keys.StreamId) return false;
        seq = BinaryPrimitives.ReadUInt32BigEndian(datagram[4..]);
        var window = _windows[t];
        if (!window.IsFresh(seq)) return false;
        Span<byte> nonce = stackalloc byte[12];
        Datagram.Nonce(keys.Salt, t, (byte)dir, seq, nonce);
        var body = datagram[Datagram.Header..^Datagram.Tag];
        try { _aes.Decrypt(nonce, body, datagram[^Datagram.Tag..], body, datagram[..Datagram.Header]); }
        catch (AuthenticationTagMismatchException) { return false; }
        newest = window.Accept(seq);
        type = (MediaType)t;
        payload = body;
        return true;
    }

    public void Dispose() => _aes.Dispose();
}
