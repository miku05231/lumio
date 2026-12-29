using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Lumio.Core;

/// <summary>
/// An auto-reset signal combined with a high resolution waitable timer, for one waiting thread.
/// Thread.Sleep and ordinary waits are only as good as the system tick (up to 15.6 ms).
/// </summary>
sealed unsafe class PreciseWaiter : IDisposable
{
    readonly AutoResetEvent _signal = new(false);
    readonly IntPtr _timer;
    int _disposed;

    public PreciseWaiter()
    {
        const uint highResolution = 2, allAccess = 0x1F0003;
        _timer = CreateWaitableTimerExW(null, null, highResolution, allAccess);
        if (_timer == IntPtr.Zero) _timer = CreateWaitableTimerExW(null, null, 0, allAccess);
        if (_timer == IntPtr.Zero) throw new Win32Exception();
    }

    public void Set()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _signal.Set(); }
        catch (ObjectDisposedException) { /* the owner stopped between the check and the call: nothing waits any more */ }
    }

    /// <summary>Waits for the signal, at most until the given Stopwatch time. long.MaxValue waits for the signal only.</summary>
    public bool Wait(long untilTicks)
    {
        if (untilTicks == long.MaxValue) return _signal.WaitOne();
        long left = untilTicks - Clock.Now;
        if (left <= 0) return _signal.WaitOne(0);
        long due = -Math.Max(1, (long)(left * (10_000_000.0 / Clock.Frequency)));
        if (!SetWaitableTimer(_timer, &due, 0, IntPtr.Zero, IntPtr.Zero, 0)) throw new Win32Exception();
        var handles = stackalloc IntPtr[2] { _signal.SafeWaitHandle.DangerousGetHandle(), _timer };
        uint r = WaitForMultipleObjects(2, handles, 0, 0xFFFFFFFF);
        if (r == 0xFFFFFFFF) throw new Win32Exception();
        return r == 0;
    }

    /// <summary>Call after the waiting thread has ended.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _signal.Dispose();
        CloseHandle(_timer);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWaitableTimerExW(void* security, string? name, uint flags, uint access);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetWaitableTimer(IntPtr timer, long* due, int period, IntPtr routine, IntPtr arg, int resume);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForMultipleObjects(uint count, IntPtr* handles, int all, uint ms);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr handle);
}
