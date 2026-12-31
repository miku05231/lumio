using Vortice.Direct3D11;

namespace Lumio.Media;

/// <summary>Tells when the GPU has finished everything submitted before a mark. Uses a fence, or event queries on old drivers.</summary>
internal sealed class GpuSync : IDisposable
{
    private const int Slots = 8;
    private readonly GpuDevice _gpu;
    private readonly ID3D11DeviceContext4? _context;
    private readonly ID3D11Fence? _fence;
    private readonly AutoResetEvent _event = new(false);
    private readonly ID3D11Query?[] _queries = new ID3D11Query?[Slots];
    private ulong _last;

    public GpuSync(GpuDevice gpu)
    {
        _gpu = gpu;
        try
        {
            using var device = gpu.Device.QueryInterfaceOrNull<ID3D11Device5>();
            _context = gpu.Context.QueryInterfaceOrNull<ID3D11DeviceContext4>();
            if (device != null && _context != null) _fence = device.CreateFence(0, FenceFlags.None);
        }
        catch (SharpGen.Runtime.SharpGenException ex) { MediaLog.Debug("No D3D11 fence, using queries: " + ex.Message); }

        if (_fence == null)
            for (var i = 0; i < Slots; i++) _queries[i] = gpu.Device.CreateQuery(QueryType.Event);
    }

    /// <summary>Marks the current end of the command stream and submits it.</summary>
    public ulong Mark()
    {
        var value = ++_last;
        if (_fence != null) _context!.Signal(_fence, value);
        else _gpu.Context.End(_queries[value % Slots]!);
        _gpu.Context.Flush();
        return value;
    }

    /// <summary>Whether everything before the mark is finished, without waiting.</summary>
    public bool Reached(ulong value) => _fence != null ? _fence.CompletedValue >= value : _gpu.Context.IsDataAvailable(_queries[value % Slots]!);

    /// <summary>Waits until the mark is reached, but not longer than until this clock time or until <paramref name="stop"/> is set.</summary>
    public bool Wait(ulong value, long until, PreciseWaiter waiter, nint stop)
    {
        while (!Reached(value))
        {
            if (Clock.Now >= until) return false;
            if (_fence == null)
            {
                if (waiter.Wait([stop], Math.Min(until, Clock.Now + Clock.FromMs(0.5))) == 0) return false;
                continue;
            }

            _fence.SetEventOnCompletion(value, _event);
            if (waiter.Wait([stop, _event.SafeWaitHandle.DangerousGetHandle()], until) == 0) return false;
        }

        return true;
    }

    /// <summary>Waits until the mark is reached. False after the timeout.</summary>
    public bool Wait(ulong value, int timeoutMs)
    {
        if (_fence != null)
        {
            if (_fence.CompletedValue >= value) return true;
            _fence.SetEventOnCompletion(value, _event);
            // The event may still be set from an earlier wait that timed out, so the value decides.
            var until = Clock.Now + Clock.FromMs(timeoutMs);
            do _event.WaitOne(timeoutMs);
            while (_fence.CompletedValue < value && Clock.Now < until);
            return _fence.CompletedValue >= value;
        }

        var end = Clock.Now + Clock.FromMs(timeoutMs);
        while (!_gpu.Context.IsDataAvailable(_queries[value % Slots]!))
        {
            if (Clock.Now > end) return false;
            Thread.Sleep(0);
        }

        return true;
    }

    public void Dispose()
    {
        _fence?.Dispose();
        _context?.Dispose();
        foreach (var q in _queries) q?.Dispose();
        _event.Dispose();
    }
}
