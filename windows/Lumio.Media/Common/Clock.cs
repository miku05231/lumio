using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Lumio.Media;

/// <summary>Stopwatch ticks are the performance counter, the same clock DXGI and WASAPI report.</summary>
internal static class Clock
{
    public static readonly long Frequency = Stopwatch.Frequency;
    public static long Now => Stopwatch.GetTimestamp();
    public static double Ms(long ticks) => ticks * 1000.0 / Frequency;
    public static long FromMs(double ms) => (long)(ms * Frequency / 1000.0);
}

/// <summary>Waits for kernel objects or a point in time with sub-millisecond precision, without raising the system timer rate.</summary>
internal sealed unsafe class PreciseWaiter : IDisposable
{
    private IntPtr _timer;

    public PreciseWaiter()
    {
        _timer = CreateWaitableTimerExW(0, null, HighResolution, TimerAllAccess);
        if (_timer == 0) _timer = CreateWaitableTimerExW(0, null, 0, TimerAllAccess);
        if (_timer == 0) throw new System.ComponentModel.Win32Exception();
    }

    /// <summary>Index of the signalled handle, or -1 when <paramref name="until"/> (clock ticks) has come.</summary>
    public int Wait(ReadOnlySpan<IntPtr> handles, long until)
    {
        var left = until - Clock.Now;
        var all = stackalloc IntPtr[handles.Length + 1];
        for (var i = 0; i < handles.Length; i++) all[i] = handles[i];
        var count = handles.Length;
        uint timeout = 0;
        if (left > 0)
        {
            var due = -(left * 10_000_000 / Clock.Frequency);
            if (due < 0 && SetWaitableTimer(_timer, &due, 0, 0, 0, 0))
            {
                all[count++] = _timer;
                timeout = Infinite;
            }
        }

        if (count == 0) return -1; // nothing to wait for and the time has already come
        var r = WaitForMultipleObjects((uint)count, all, 0, timeout);
        if (r == WaitFailed) throw new System.ComponentModel.Win32Exception();
        return r < handles.Length ? (int)r : -1;
    }

    public void Sleep(long until) => Wait(default, until);

    public void Dispose()
    {
        var t = Interlocked.Exchange(ref _timer, 0);
        if (t != 0) CloseHandle(t);
    }

    private const uint HighResolution = 2, TimerAllAccess = 0x1F0003, Infinite = uint.MaxValue, WaitFailed = uint.MaxValue;
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, string? name, uint flags, uint access);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(IntPtr timer, long* due, int period, IntPtr routine, IntPtr arg, int resume);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForMultipleObjects(uint count, IntPtr* handles, int all, uint ms);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>Registers the calling thread with the multimedia scheduler while it is in scope.</summary>
internal readonly struct MmcssScope : IDisposable
{
    private readonly IntPtr _handle;

    public MmcssScope(string task, int priority)
    {
        uint index = 0;
        _handle = AvSetMmThreadCharacteristicsW(task, ref index);
        if (_handle == 0) MediaLog.Debug($"MMCSS '{task}' is not available: {Marshal.GetLastWin32Error()}");
        else AvSetMmThreadPriority(_handle, priority);
    }

    public void Dispose() { if (_handle != 0) AvRevertMmThreadCharacteristics(_handle); }

    [DllImport("avrt.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr AvSetMmThreadCharacteristicsW(string task, ref uint index);
    [DllImport("avrt.dll")] private static extern bool AvSetMmThreadPriority(IntPtr handle, int priority);
    [DllImport("avrt.dll")] private static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);
}
