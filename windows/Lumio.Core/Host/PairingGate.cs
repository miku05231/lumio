using System.Net;
using System.Security.Cryptography;

namespace Lumio.Core;

/// <summary>The arithmetic of PROTOCOL.md 3.2.</summary>
static class PairingCode
{
    public static byte[] Commit(ReadOnlySpan<byte> viewerNonce) => SHA256.HashData([.. "lumio-commit"u8, .. viewerNonce]);

    public static byte[] Sas(ReadOnlySpan<byte> viewerFingerprint, ReadOnlySpan<byte> hostFingerprint, ReadOnlySpan<byte> viewerNonce, ReadOnlySpan<byte> hostNonce)
        => SHA256.HashData([.. "lumio-sas"u8, .. viewerFingerprint, .. hostFingerprint, .. viewerNonce, .. hostNonce]);

    public static string Code(ReadOnlySpan<byte> viewerFingerprint, ReadOnlySpan<byte> hostFingerprint, ReadOnlySpan<byte> viewerNonce, ReadOnlySpan<byte> hostNonce)
    {
        var h = Sas(viewerFingerprint, hostFingerprint, viewerNonce, hostNonce);
        uint v = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(h);
        return (v % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }
}

/// <summary>One pairing at a time, and rest for the person at the host after repeated refusals.</summary>
sealed class PairingGate(TimeSpan block)
{
    const int Limit = 9, Refusal = 3, Abandoned = 1;
    readonly object _gate = new();
    readonly Dictionary<IPAddress, (int Score, long Last)> _score = [];
    bool _busy;

    public bool IsBlocked(IPAddress address)
    {
        lock (_gate)
        {
            if (!_score.TryGetValue(address, out var s)) return false;
            if (Clock.ToMs(Clock.Now - s.Last) < block.TotalMilliseconds) return s.Score >= Limit;
            _score.Remove(address);
            return false;
        }
    }

    public bool TryEnter() { lock (_gate) return !_busy && (_busy = true); }
    public void Leave() { lock (_gate) _busy = false; }

    /// <summary>Three refusals, or nine attempts that ended without an answer, block the address.</summary>
    public void Failed(IPAddress address, bool refused)
    {
        lock (_gate)
        {
            if (_score.Count > 256) _score.Remove(_score.MinBy(p => p.Value.Last).Key);
            _score.TryGetValue(address, out var s);
            _score[address] = (s.Score + (refused ? Refusal : Abandoned), Clock.Now);
        }
    }

    public void Succeeded(IPAddress address) { lock (_gate) _score.Remove(address); }
}
