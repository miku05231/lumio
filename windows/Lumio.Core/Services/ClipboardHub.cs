using System.Security.Cryptography;
using System.Text;

namespace Lumio.Core;

/// <summary>
/// Access to the clipboard of this computer, given by the app. The events should not fire for content that was
/// put there by SetText or SetPng; the core also filters such echoes itself.
/// </summary>
public interface IClipboardBridge
{
    event Action<string>? TextCopied;
    /// <summary>A picture as PNG.</summary>
    event Action<byte[]>? ImageCopied;
    void SetText(string text);
    void SetPng(byte[] png);
}

/// <summary>Sends clipboard content over one control connection and collects the pictures that arrive on it.</summary>
sealed class ClipboardLink(ControlLink link, ClipboardHub hub, Func<bool> allowed)
{
    public const int MaxText = 2 << 20, MaxImage = 48 << 20;

    uint _nextTransfer;
    CancellationTokenSource? _sending;
    readonly object _sendGate = new();
    uint _incomingId;
    byte[]? _incoming;
    long _incomingSize;
    int _incomingDone;

    public bool Allowed => allowed();

    public void SendText(string text) => link.Post(new ClipMsg { Text = text });

    /// <summary>A newer picture replaces one that is still being sent.</summary>
    public void SendImage(byte[] png)
    {
        // The header goes out in the same order as the ids, before the transfer runs on its own.
        // Otherwise a newer picture could reach the peer first and then be replaced by the older header.
        CancellationTokenSource cancel;
        uint id;
        Task header;
        lock (_sendGate)
        {
            cancel = new CancellationTokenSource();
            var previous = Interlocked.Exchange(ref _sending, cancel);
            try { previous?.Cancel(); } catch (ObjectDisposedException) { /* finished a moment ago */ }
            id = Interlocked.Increment(ref _nextTransfer);
            header = link.SendAsync(new ClipImageMsg { TransferId = id, Size = png.Length });
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await header.ConfigureAwait(false);
                for (int at = 0; at < png.Length && !cancel.IsCancellationRequested;)
                {
                    // Small pieces, so that input text, pings and key frame requests get through in between.
                    int n = Math.Min(64 << 10, png.Length - at);
                    await link.SendDataAsync(id, at, png.AsSpan(at, n)).ConfigureAwait(false);
                    at += n;
                }
            }
            catch (LinkException e) { hub.Log.Info("clipboard", "picture not sent: " + e.Message); }
            finally { cancel.Dispose(); }
        });
    }

    /// <summary>Handles clipboard messages. False when the message is not about the clipboard.</summary>
    public bool TryHandle(Incoming m)
    {
        switch (m.Message)
        {
            case ClipMsg c:
                if (Allowed && c is { Kind: "text", Text.Length: > 0 and <= MaxText }) hub.FromRemote(c.Text);
                return true;
            case ClipImageMsg i:
                _incoming = null;
                if (Allowed && i.Mime == "image/png" && i.Size is > 8 and <= MaxImage)
                {
                    _incomingId = i.TransferId;
                    _incomingSize = i.Size;
                    _incomingDone = 0;
                    _incoming = new byte[Math.Min(i.Size, 256 << 10)];
                }
                return true;
            case null:
                if (_incoming == null || m.TransferId != _incomingId) return true; // cancelled or refused earlier
                if (m.Offset != _incomingDone || _incomingDone + m.Data.Length > _incomingSize) { _incoming = null; return true; }
                if (_incoming.Length < _incomingDone + m.Data.Length)
                    Array.Resize(ref _incoming, (int)Math.Min(_incomingSize, Math.Max(_incoming.Length * 2L, _incomingDone + m.Data.Length)));
                m.Data.Span.CopyTo(_incoming.AsSpan(_incomingDone));
                _incomingDone += m.Data.Length;
                if (_incomingDone == _incomingSize)
                {
                    var png = _incoming.Length == _incomingSize ? _incoming : _incoming[.._incomingDone];
                    _incoming = null;
                    if (png.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) hub.FromRemote(png);
                }
                return true;
            default: return false;
        }
    }
}

/// <summary>Connects the one local clipboard with all running sessions and stops echoes from going round.</summary>
sealed class ClipboardHub : IDisposable
{
    readonly IClipboardBridge? _bridge;
    readonly object _gate = new();
    readonly List<ClipboardLink> _links = [];
    byte[] _lastHash = [];
    long _imageSetAt = long.MinValue / 2;

    public ILog Log { get; }
    public bool Available => _bridge != null;

    public ClipboardHub(IClipboardBridge? bridge, ILog log)
    {
        _bridge = bridge;
        Log = log;
        if (bridge == null) return;
        bridge.TextCopied += OnText;
        bridge.ImageCopied += OnImage;
    }

    public void Add(ClipboardLink link) { lock (_gate) _links.Add(link); }
    public void Remove(ClipboardLink link) { lock (_gate) _links.Remove(link); }

    // Programs change line ends when they pass text on, so these do not count as a difference.
    static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n")));

    void OnText(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > ClipboardLink.MaxText) return;
        foreach (var l in Fresh(Hash(text))) l.SendText(text);
    }

    void OnImage(byte[] png)
    {
        if (png.Length is < 8 or > ClipboardLink.MaxImage) return;
        // Windows encodes a picture anew, so an echo has other bytes. It comes right after the picture was set.
        lock (_gate) if (Clock.Now - _imageSetAt < Clock.FromMs(1500)) { _imageSetAt = long.MinValue / 2; return; }
        foreach (var l in Fresh(SHA256.HashData(png))) l.SendImage(png);
    }

    ClipboardLink[] Fresh(byte[] hash)
    {
        lock (_gate)
        {
            if (hash.AsSpan().SequenceEqual(_lastHash)) return [];
            _lastHash = hash;
            return [.. _links.Where(l => l.Allowed)];
        }
    }

    public void FromRemote(string text)
    {
        lock (_gate) _lastHash = Hash(text);
        Log.Guard("clipboard", "setting text", () => _bridge?.SetText(text));
    }

    public void FromRemote(byte[] png)
    {
        lock (_gate) { _lastHash = SHA256.HashData(png); _imageSetAt = Clock.Now; }
        Log.Guard("clipboard", "setting a picture", () => _bridge?.SetPng(png));
    }

    public void Dispose()
    {
        if (_bridge == null) return;
        _bridge.TextCopied -= OnText;
        _bridge.ImageCopied -= OnImage;
    }
}
