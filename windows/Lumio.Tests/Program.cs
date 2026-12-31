using System.Diagnostics;
using System.Text;

namespace Lumio.Tests;

public sealed record TestCase(string Group, string Name, Func<TestContext, Task> Run, int TimeoutMs = 20000);

public sealed class TestContext
{
    public required string Name;
    public required CancellationToken Ct;
    public required Stopwatch Clock;

    public void Say(string line)
    {
        lock (Output.Gate) Console.Out.WriteLine($"      {line}");
    }

    public TimeSpan Elapsed => Clock.Elapsed;
}

public static class Output
{
    public static readonly object Gate = new();
    public static void WriteLine(string line) { lock (Gate) Console.Out.WriteLine(line); }
}

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        string? only = null, group = null;
        bool list = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--only" when i + 1 < args.Length: only = args[++i]; break;
                case "--group" when i + 1 < args.Length: group = args[++i]; break;
                case "--list": list = true; break;
                default:
                    Console.Error.WriteLine($"unknown argument: {args[i]}");
                    return 2;
            }
        }

        List<TestCase> cases = AllCases();
        if (only != null) cases = cases.Where(c => c.Name.Contains(only, StringComparison.OrdinalIgnoreCase) || c.Group.Contains(only, StringComparison.OrdinalIgnoreCase)).ToList();
        if (group != null) cases = cases.Where(c => c.Group.Equals(group, StringComparison.OrdinalIgnoreCase)).ToList();
        if (list)
        {
            foreach (var c in cases) Console.WriteLine($"{c.Group}\t{c.Name}");
            return 0;
        }
        if (cases.Count == 0)
        {
            Console.Error.WriteLine("no tests match");
            return 2;
        }

        Directory.CreateDirectory(TestPaths.Root);
        var total = Stopwatch.StartNew();
        int passed = 0, failed = 0;

        var groups = cases.GroupBy(c => c.Group).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
        Output.WriteLine($"running {cases.Count} tests in {groups.Count} groups, work dir {TestPaths.Root}");

        async Task RunGroup(IGrouping<string, TestCase> g)
        {
            foreach (var c in g)
            {
                using var cts = new CancellationTokenSource(c.TimeoutMs);
                var ctx = new TestContext { Name = c.Name, Ct = cts.Token, Clock = Stopwatch.StartNew() };
                Exception? error = null;
                var body = Task.Run(async () =>
                {
                    try { await c.Run(ctx); }
                    catch (Exception e) { error = e; }
                });
                var finished = await Task.WhenAny(body, Task.Delay(c.TimeoutMs));
                if (finished != body)
                {
                    cts.Cancel();
                    error = new TimeoutException($"timed out after {c.TimeoutMs} ms");
                    _ = body.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                }
                string ms = $"{ctx.Clock.ElapsedMilliseconds} ms";
                if (error == null)
                {
                    Interlocked.Increment(ref passed);
                    Output.WriteLine($"[PASS] {c.Name} ({ms})");
                }
                else
                {
                    Interlocked.Increment(ref failed);
                    string text = error is TimeoutException ? error.Message : error.ToString();
                    if (text.Length > 2500) text = text[..2500] + " ...";
                    Output.WriteLine($"[FAIL] {c.Name} ({ms})\n{text}");
                }
            }
        }

        // The handle measurement has to see this process alone: its group runs after every other group has stopped.
        var groupTasks = groups.Where(g => g.Key != "findings").Select(RunGroup).ToList();
        await Task.WhenAll(groupTasks);
        foreach (var g in groups.Where(g => g.Key == "findings")) await RunGroup(g);
        Output.WriteLine($"TOTAL passed={passed} failed={failed} elapsed={total.Elapsed.TotalSeconds:F1}s");
        Console.Out.Flush();
        if (failed == 0)
        {
            try { Directory.Delete(TestPaths.Root, true); } catch { /* best effort cleanup of our own temp dir */ }
        }
        return failed == 0 ? 0 : 1;
    }

    static List<TestCase> AllCases()
    {
        var all = new List<TestCase>();
        all.AddRange(VectorsTests.Cases);
        all.AddRange(FecTests.Cases);
        all.AddRange(DatagramTests.Cases);
        all.AddRange(FuzzTests.Cases);
        all.AddRange(PairingTests.Cases);
        all.AddRange(SessionTests.Cases);
        all.AddRange(SettingsTests.Cases);
        all.AddRange(ClipboardTests.Cases);
        all.AddRange(FilesTests.Cases);
        all.AddRange(ResourceTests.Cases);
        all.AddRange(ThroughputTests.Cases);
        all.AddRange(ReviewTests.Cases);
        all.AddRange(ViewersTests.Cases);
        all.AddRange(DecodeLoadTests.Cases);
        all.AddRange(FindingsTests.Cases);
        all.AddRange(RateTests.Cases);
        // More groups are added here as they are written.
        return all;
    }
}
