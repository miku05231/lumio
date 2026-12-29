using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace Lumio.Tests;

public static class TestPaths
{
    public static readonly string Root = Path.Combine(Path.GetTempPath(), "lumio-net-tests-" + Environment.ProcessId + "-" + Random.Shared.Next(100000, 999999));

    /// <summary>The project folder: found by walking up from the test binary to the folder that holds docs/fec-vectors.json.</summary>
    public static readonly string RepoRoot = FindRoot();

    static string FindRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var d = new DirectoryInfo(start); d != null; d = d.Parent)
            {
                if (File.Exists(Path.Combine(d.FullName, "docs", "fec-vectors.json"))) return d.FullName;
            }
        }
        throw new InvalidOperationException("cannot locate the Lumio project folder from " + AppContext.BaseDirectory);
    }

    static int _next;

    public static string Dir(string name)
    {
        string p = Path.Combine(Root, $"{name}-{Interlocked.Increment(ref _next)}");
        Directory.CreateDirectory(p);
        return p;
    }
}

public static class Check
{
    public static void True(bool condition, string message = "condition")
    {
        if (!condition) throw new Exception("check failed: " + message);
    }

    public static void False(bool condition, string message = "condition") => True(!condition, message);

    public static void Equal<T>(T expected, T actual, string message = "values equal")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"check failed: {message}: expected {Describe(expected)} got {Describe(actual)}");
    }

    public static void Near(double expected, double actual, double tolerance, string message)
    {
        if (!(Math.Abs(expected - actual) <= tolerance))
            throw new Exception($"check failed: {message}: expected {expected} ± {tolerance} got {actual}");
    }

    public static string Describe(object? value) => value switch
    {
        null => "null",
        string s => "\"" + (s.Length > 200 ? s[..200] + "..." : s) + "\"",
        _ => value.ToString() ?? "?",
    };

    public static TException Throws<TException>(Action action, string message) where TException : Exception
    {
        try { action(); }
        catch (TException e) { return e; }
        catch (Exception e) { throw new Exception($"check failed: {message}: expected {typeof(TException).Name} got {e.GetType().Name}: {e.Message}"); }
        throw new Exception($"check failed: {message}: expected {typeof(TException).Name}, nothing was thrown");
    }

    public static async Task<TException> ThrowsAsync<TException>(Func<Task> action, string message) where TException : Exception
    {
        try { await action(); }
        catch (TException e) { return e; }
        catch (Exception e) { throw new Exception($"check failed: {message}: expected {typeof(TException).Name} got {e.GetType().Name}: {e.Message}"); }
        throw new Exception($"check failed: {message}: expected {typeof(TException).Name}, nothing was thrown");
    }

    public static async Task Until(Func<bool> condition, int timeoutMs, string what, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds >= timeoutMs) throw new TimeoutException($"timed out after {timeoutMs} ms waiting for {what}");
            ct.ThrowIfCancellationRequested();
            await Task.Delay(5, ct);
        }
    }

    public static async Task UntilAsync(Func<Task<bool>> condition, int timeoutMs, string what, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        while (!await condition())
        {
            if (sw.ElapsedMilliseconds >= timeoutMs) throw new TimeoutException($"timed out after {timeoutMs} ms waiting for {what}");
            ct.ThrowIfCancellationRequested();
            await Task.Delay(5, ct);
        }
    }

    public static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
}

public static class Hex
{
    public static byte[] Bytes(string hex)
    {
        if (hex.Length % 2 != 0) throw new ArgumentException("odd hex length");
        return Convert.FromHexString(hex);
    }

    public static string Of(ReadOnlySpan<byte> bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}

public static class Percentiles
{
    /// <summary>Nearest-rank percentile over an already sorted list.</summary>
    public static double Of(List<double> sorted, double fraction)
    {
        if (sorted.Count == 0) return 0;
        int rank = (int)Math.Ceiling(fraction * sorted.Count);
        int index = Math.Clamp(rank - 1, 0, sorted.Count - 1);
        return sorted[index];
    }
}

/// <summary>Deterministic xorshift random for reproducer-friendly tests.</summary>
public sealed class Rng(ulong seed)
{
    ulong _state = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;
    public ulong Next()
    {
        ulong x = _state;
        x ^= x << 13; x ^= x >> 7; x ^= x << 17;
        _state = x;
        return x;
    }
    public uint NextU32() => (uint)Next();
    public int NextInt(int maxExclusive) => (int)(Next() % (ulong)maxExclusive);
    public double NextDouble() => (Next() >> 11) * (1.0 / (1UL << 53));
    public void NextBytes(Span<byte> bytes)
    {
        int i = 0;
        while (i < bytes.Length)
        {
            ulong v = Next();
            for (int k = 0; k < 8 && i < bytes.Length; k++, i++) bytes[i] = (byte)(v >> (8 * k));
        }
    }
}

public static class SelfCheck
{
    public static void Always(bool condition, string message)
    {
        if (!condition) throw new Exception("test bookkeeping failed: " + message);
    }
}
