using System.Diagnostics;
using Lumio.Core;

namespace Lumio.Tests;

/// <summary>The viewer's reaction when its presenter implements IDecodeLoad.</summary>
public static class DecodeLoadTests
{
    // The quiet period and its cap are shortened so the whole backoff fits into a test.
    static Timings Fast => new() { DecodeRetry = TimeSpan.FromMilliseconds(300), DecodeRetryMax = TimeSpan.FromMilliseconds(900) };

    public static IEnumerable<TestCase> Cases => new[]
    {
        Test("decode: an overloaded presenter lowers the host once, the user's rate returns after a quiet period, failed tries double the wait up to the cap", OverloadAndBackoff, 30000),
        Test("decode: an overload report never raises the rate above the user's choice, and a new choice replaces the pending retry", ChoiceWins, 30000),
    };

    static TestCase Test(string name, Func<TestContext, Task> run, int timeoutMs) => new("decode", name, run, timeoutMs);

    static FakePresenter Presenter(TestPeer viewer) => viewer.Media.LastPresenter as FakePresenter ?? throw new Exception("no fake presenter");
    static int HostFps(TestPeer host) => host.Node.Host.Format?.Fps ?? 0;

    public static async Task OverloadAndBackoff(TestContext ctx)
    {
        await using var host = new TestPeer("decode-host", timings: Fast);
        await using var viewer = new TestPeer("decode-viewer", timings: Fast);
        await host.StartAsync();
        await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host, Flows.Request(fps: 120));
        var presenter = Presenter(viewer);
        var source = host.Media.LastSource ?? throw new Exception("no source");
        await Check.Until(() => presenter.Submitted >= 3, 5000, "first frames");
        Check.Equal(120, HostFps(host), "host starts at the user's rate");

        // One overload asks the host once for the rate the decoder can sustain; a repeated report does not ask again.
        presenter.RaiseOverloaded(60);
        await Check.Until(() => HostFps(host) == 60, 3000, "host lowered to the rate the decoder sustains");
        Check.Equal(1, source.FpsValues.Count(v => v == 60), "one request for the sustainable rate");
        presenter.RaiseOverloaded(60);
        await Task.Delay(120);
        Check.Equal(1, source.FpsValues.Count(v => v == 60), "the same report does not ask again");

        // After the quiet period (300 ms) the user's rate is tried again.
        await Check.Until(() => HostFps(host) == 120, 3000, "user's rate restored after the first quiet period");
        Check.Equal(1, source.FpsValues.Count(v => v == 120), "the user's rate was restored once");

        // The try fails at once: the next quiet period is doubled to 600 ms.
        var sw = Stopwatch.StartNew();
        presenter.RaiseOverloaded(60);
        await Check.Until(() => HostFps(host) == 60, 3000, "host lowered again after the failed try");
        await Task.Delay(430);
        Check.Equal(60, HostFps(host), "still lowered 430 ms after the report: the quiet period is now 600 ms, not 300 ms");
        await Check.Until(() => HostFps(host) == 120, 3000, "user's rate tried again after the doubled quiet period");
        sw.Stop();
        Check.True(sw.ElapsedMilliseconds >= 540, $"the second quiet period was doubled to 600 ms (waited {sw.ElapsedMilliseconds} ms)");
        Check.True(sw.ElapsedMilliseconds < 1000, $"the second quiet period was not longer than doubled (waited {sw.ElapsedMilliseconds} ms)");

        // Another failure would double it to 1200 ms; the cap of 900 ms cuts it short.
        sw.Restart();
        presenter.RaiseOverloaded(60);
        await Check.Until(() => HostFps(host) == 60, 3000, "host lowered again after the second failed try");
        await Task.Delay(650);
        Check.Equal(60, HostFps(host), "still lowered 650 ms after the report: the wait grew beyond 600 ms and is capped at 900 ms");
        await Check.Until(() => HostFps(host) == 120, 3000, "user's rate tried again after the capped quiet period");
        sw.Stop();
        Check.True(sw.ElapsedMilliseconds >= 830, $"the capped quiet period is 900 ms (waited {sw.ElapsedMilliseconds} ms)");
        Check.True(sw.ElapsedMilliseconds < 1150, $"the cap shortened the wait to 900 ms instead of 1200 ms (waited {sw.ElapsedMilliseconds} ms)");

        // The cap holds: the wait stays 900 ms, it does not grow to 1800 ms.
        sw.Restart();
        presenter.RaiseOverloaded(60);
        await Check.Until(() => HostFps(host) == 60, 3000, "host lowered again after the third failed try");
        await Task.Delay(650);
        Check.Equal(60, HostFps(host), "still lowered 650 ms after the report: the wait is still the 900 ms cap");
        await Check.Until(() => HostFps(host) == 120, 3000, "user's rate tried again at the capped wait");
        sw.Stop();
        Check.True(sw.ElapsedMilliseconds is >= 830 and < 1150, $"the wait stays at the 900 ms cap (waited {sw.ElapsedMilliseconds} ms)");

        // This try holds for a whole quiet period: the backoff returns to the base wait of 300 ms.
        await Task.Delay(1000);
        sw.Restart();
        presenter.RaiseOverloaded(60);
        await Check.Until(() => HostFps(host) == 60, 3000, "host lowered again after the backoff was forgiven");
        await Check.Until(() => HostFps(host) == 120, 3000, "user's rate tried again after the base quiet period");
        sw.Stop();
        Check.True(sw.ElapsedMilliseconds < 750, $"the quiet period is back to the base 300 ms (waited {sw.ElapsedMilliseconds} ms)");
    }

    public static async Task ChoiceWins(TestContext ctx)
    {
        await using var host = new TestPeer("choice-host", timings: Fast);
        await using var viewer = new TestPeer("choice-viewer", timings: Fast);
        await host.StartAsync();
        await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host, Flows.Request(fps: 45));
        var presenter = Presenter(viewer);
        var source = host.Media.LastSource ?? throw new Exception("no source");
        await Check.Until(() => presenter.Submitted >= 3, 5000, "first frames");
        Check.Equal(45, HostFps(host), "host starts at the user's rate");

        // A report above the chosen rate must not make the host run faster than the user asked.
        presenter.RaiseOverloaded(90);
        await Task.Delay(250);
        Check.Equal(45, HostFps(host), "a report above the user's choice leaves the rate at 45");
        Check.True(source.FpsValues.All(v => v <= 45), "no rate above the user's choice was requested: " + string.Join(",", source.FpsValues));

        presenter.RaiseOverloaded(30);
        await Check.Until(() => HostFps(host) == 30, 3000, "host lowered to the sustainable rate 30");

        // The user chooses 40 while the lowered rate is in effect: that is the new choice, nothing old is restored.
        watch.Session.SetFps(40);
        await Check.Until(() => HostFps(host) == 40, 3000, "the user's new choice of 40 is applied");
        await Task.Delay(600);
        Check.Equal(40, HostFps(host), "the old choice of 45 is not restored after the user chose again");

        // A later overload restores the new choice, not the old one.
        var sw = Stopwatch.StartNew();
        presenter.RaiseOverloaded(30);
        await Check.Until(() => HostFps(host) == 30, 3000, "host lowered again after the user's new choice");
        await Check.Until(() => HostFps(host) == 40, 3000, "the user's new choice is tried again after the base quiet period");
        sw.Stop();
        Check.True(sw.ElapsedMilliseconds < 750, $"the new choice is restored after the base 300 ms wait (waited {sw.ElapsedMilliseconds} ms)");
    }
}
