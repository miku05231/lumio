namespace Lumio.Core;

/// <summary>The first steps of an outgoing connection, the same for sessions and files.</summary>
static class Handshake
{
    /// <summary>A stored device with another certificate is another device. Nothing is sent to it.</summary>
    public static async Task CheckAsync(NodeContext ctx, ControlLink link, string? expected)
    {
        if (link.PeerFingerprint == ctx.Identity.Fingerprint) { await link.CloseAsync("self").ConfigureAwait(false); throw new SessionEnd("不能连接到自己", false); }
        if (expected == null || link.PeerFingerprint == expected) return;
        ctx.Log.Warn("viewer", "certificate differs from the stored one, connection refused");
        link.Close("wrong certificate");
        throw new SessionEnd("对方的身份与已配对的设备不一致，已拒绝连接。如果对方重装过 Lumio，请先删除这个设备再重新配对", false);
    }

    public static async Task<WelcomeMsg> HelloAsync(NodeContext ctx, ControlLink link, string purpose, CancellationToken ct)
    {
        link.Post(ctx.Hello(purpose));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ctx.Timings.Hello);
        try
        {
            while (await link.ReadAsync(limit.Token).ConfigureAwait(false) is { } m)
                if (m.Message is WelcomeMsg w) return w;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new SessionEnd("对方没有回应", true); }
        throw new SessionEnd("对方关闭了连接", true);
    }
}
