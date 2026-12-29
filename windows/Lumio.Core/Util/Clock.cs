using System.Diagnostics;

namespace Lumio.Core;

/// <summary>Monotonic time in Stopwatch ticks.</summary>
static class Clock
{
    public static readonly long Frequency = Stopwatch.Frequency;
    static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

    public static long Now => Stopwatch.GetTimestamp();
    public static double ToMs(long ticks) => ticks * MsPerTick;
    public static long FromMs(double ms) => (long)(ms * Stopwatch.Frequency / 1000.0);
    public static long MsSince(long ticks) => (long)ToMs(Now - ticks);
    /// <summary>Microseconds; the split avoids overflow on a machine that has been up for long.</summary>
    public static long ToUs(long ticks) => ticks / Frequency * 1_000_000 + ticks % Frequency * 1_000_000 / Frequency;
}
