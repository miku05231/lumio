using System.Diagnostics;
using Lumio.App.Controls;
using Lumio.App.Motion;
using Lumio.App.Services;
using Lumio.App.Session;
using Lumio.App.Views;
using Lumio.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Lumio.App;

/// <summary>The budget of docs/DESIGN.md, chapter Motion: what is clicked happens at once, nothing waits for a motion, and nothing that did not
/// change is built again. Without this the interface gets slower again, a few milliseconds at a time.</summary>
internal sealed partial class Checks
{
    private async Task QuickAsync()
    {
        const string id = "LM-DEM0-4K7Q";
        await _hub.Node.StartAsync();
        var size = _options.Size ?? (1080, 720);
        _main.Chrome.SizeToExact(size.W, size.H);
        await new Harness(_hub, _main, _options).Prepare("devices");
        await Task.Delay(1600); // the other pages and the view of a session are prepared while nobody does anything

        // ---- pages
        foreach (var (page, next, last) in new (string, FrameworkElement, FrameworkElement)[] { ("files", _main.Files, _main.Devices), ("settings", _main.Settings, _main.Files), ("devices", _main.Devices, _main.Settings) })
        {
            long ms = await FirstFrame(() => _main.Go(page));
            Ok(next.Visibility == Visibility.Visible && next.IsHitTestVisible && last.Visibility == Visibility.Collapsed, $"page {page} takes over with the click");
            Ok(ms <= 60, $"page {page} is drawn {ms} ms after the click (at most 60)");
            await Task.Delay(200);
        }

        // ---- a session: opens with the next frame, and the page is free the moment it ends
        _main.Connect(id, StreamMode.Mirror, _main.Devices.ScreenOf(id));
        await Eventually(() => _main.Session?.Controller.Phase == SessionPhase.Streaming, 6000);
        for (int round = 0; round < 3; round++)
        {
            if (_main.Session is not { } view) { Ok(false, "a session to end"); return; }
            await Task.Delay(300);
            view.RequestClose();
            Ok(_main.Session == null && !view.IsHitTestVisible, "with the click on end the page takes clicks again");
            await Task.Delay(round * 120); // at once, during the way home, after it
            long ms = await FirstFrame(() => _main.Connect(id, StreamMode.Mirror, _main.Devices.ScreenOf(id)));
            await Task.Delay(150);
            Ok(!Waits(view), "over the last picture of the device no waiting card comes at once");
            Ok(_main.Session == view, "the next session uses the same view, also while the last picture still flies home");
            Ok(ms <= 90, $"a device opens {ms} ms after the click (at most 90)");
            Ok(await Eventually(() => _main.Session?.Controller.Phase == SessionPhase.Streaming, 6000), $"connecting again at once is not refused as busy ({_main.Session?.Controller.Phase} {_main.Session?.Controller.EndReason})");
        }
        if (_main.Session is { } open)
        {
            // The connection stands before the picture: on a busy computer the card may come in between, and that is right.
            var since = Stopwatch.StartNew();
            bool pictured = await Eventually(() => open.Pictured, 4000);
            long came = since.ElapsedMilliseconds;
            await Task.Delay(300);
            Ok(pictured && !Waits(open), $"with the picture the waiting card has gone (the picture came {came} ms after the connection)");
            if (Waits(open))
            {
                var word = Tree(open).OfType<TextBlock>().First(t => t.Text.StartsWith("正在连接工作室") && InView(t));
                for (DependencyObject? o = word; o != null && o != open; o = VisualTreeHelper.GetParent(o))
                    if (o is FrameworkElement e) Line($"  {e.GetType().Name} {e.Visibility} hit={e.IsHitTestVisible} opacity={Moves.Visual(e).Opacity:0.00} children={VisualTreeHelper.GetChildrenCount(e)}");
                long more = since.ElapsedMilliseconds;
                bool left = await Eventually(() => !Waits(open), 5000);
                Line($"  gone later: {left} after {since.ElapsedMilliseconds - more} ms, window shown {_main.OnScreen}");
            }
            foreach (var key in new[] { "quality", "sound", "more", "quality" })
            {
                long ms = await FirstFrame(() => open.Dock.Open(key));
                Ok(ms <= 100, $"panel {key} is drawn {ms} ms after the click (at most 100)");
                open.Dock.ClosePanel();
                await Task.Delay(150);
            }
            open.Dock.Open("quality"); await Task.Delay(200);
            var host = Ancestor<Border>(Ancestor<ScrollViewer>(Tree(open.Dock).OfType<Segments>().First()));
            open.Dock.Open("sound");
            Ok(host is { Visibility: Visibility.Visible } && Moves.Visual(host).Opacity > 0.99f, "from one panel to the next nothing disappears in between");
            open.Dock.ClosePanel();
            Ok(host is { IsHitTestVisible: false }, "a panel that goes away takes no clicks any more");
            await Task.Delay(250);
            Ok(host is { Visibility: Visibility.Collapsed, IsHitTestVisible: true }, "and is as before when it has gone");
            open.RequestClose();
            await Task.WhenAny(_main.Closing, Task.Delay(5000));
        }
        // without a screen to grow out of, and then again with one
        _main.Connect(id, StreamMode.Mirror, null);
        await Eventually(() => _main.Session?.Controller.Phase == SessionPhase.Streaming, 6000);
        _main.Session?.RequestClose();
        await Task.Delay(20);
        _main.Connect(id, StreamMode.Mirror, _main.Devices.ScreenOf(id));
        await Eventually(() => _main.Session?.Controller.Phase == SessionPhase.Streaming, 6000);
        await Task.Delay(400);
        if (_main.Session is { } again)
        {
            Ok(Moves.Visual((UIElement)again.Content).Opacity > 0.99f && Moves.Visual((UIElement)again.Content).Clip == null, "after a session that faded away the next one can be seen as a whole");
            again.RequestClose();
            await Task.WhenAny(_main.Closing, Task.Delay(5000));
        }

        // ---- the second half of a double click on "back", and a window that is closed with the bar out
        _main.Connect(id, StreamMode.Mirror, _main.Devices.ScreenOf(id));
        await Eventually(() => _main.Session?.Controller.Phase == SessionPhase.Streaming, 6000);
        if (_main.Session is { } shut)
        {
            shut.Dock.Show();
            bool stats = _hub.Settings.ShowStats;
            if (!stats) { shut.ToggleStats(); await Task.Delay(150); }
            shut.ToggleStats();
            await Task.Delay(150);
            shut.RequestClose();
            Native.GetCursorPos(out var resting);
            _main.Devices.CardOf(id)?.Open(StreamMode.Mirror);
            Native.GetCursorPos(out var now);
            if (resting.X == now.X && resting.Y == now.Y) Ok(_main.Session == null, "the second half of the double click that ended a session opens no device");
            await Task.Delay((int)Native.GetDoubleClickTime() + 50);
            _main.Devices.CardOf(id)?.Open(StreamMode.Mirror);
            Ok(_main.Session == shut, "and a click after that does");
            await Eventually(() => _main.Session?.Controller.Phase == SessionPhase.Streaming, 6000);
            shut.Dock.Show();
            await Task.Delay(100);
            _main.AfterSession = () => _main.AppWindow.Show();
            shut.RequestClose();
            await Task.WhenAny(_main.Closing, Task.Delay(5000));
            await Task.Delay(300);
            _hub.Settings.ShowStats = true;
            _main.Connect(id, StreamMode.Mirror, _main.Devices.ScreenOf(id));
            await Eventually(() => _main.Session?.Controller.Phase == SessionPhase.Streaming, 6000);
            Ok(_main.Session == shut && !shut.Dock.Shown, "after a window that was closed with the bar out the next session begins without it");
            Ok(shut.Stats.Visibility == Visibility.Visible && Moves.Visual(shut.Stats).Opacity > 0.99f, "the line with the values comes back when it was switched on in between");
            _hub.Settings.ShowStats = stats;
            shut.RequestClose();
            await Task.WhenAny(_main.Closing, Task.Delay(5000));
        }

        // ---- what did not change is not built again
        await Task.Delay(300);
        if (_main.Devices.CardOf(id) is { } card)
        {
            var before = Tree(card).OfType<Button>().ToList();
            card.Show(card.Device with { LastSeen = card.Device.LastSeen.AddSeconds(5) });
            card.Refresh();
            Ok(before.SequenceEqual(Tree(card).OfType<Button>()), "a device that is seen again keeps its buttons");
        }
        _hub.Transfers.Clear();
        var (one, two) = (new Transfer { Name = "一.zip", Device = "书房", Incoming = true, Size = 10, State = TransferState.Running }, new Transfer { Name = "二.zip", Device = "书房", Incoming = true, Size = 10, State = TransferState.Running });
        _hub.Transfers.Add(one); _hub.Transfers.Add(two);
        _main.Go("files");
        await Task.Delay(200);
        TransferRow? Row(string name) => Tree(_main.Files).OfType<TransferRow>().FirstOrDefault(r => HasText(r, name));
        var kept = Row("二.zip");
        one.State = TransferState.Done;
        one.Raise();
        await Task.Delay(200);
        Ok(kept != null && Row("二.zip") == kept && Tree(_main.Files).OfType<TransferRow>().Count() == 2, "a file that is done leaves the rows of the others alone");
        Ok(HasText(_main.Files, "正在传输") && HasText(_main.Files, "记录"), "and stands in the other group");
        one.At = DateTimeOffset.Now.AddHours(-4);
        _main.Go("devices"); _main.Go("files");
        await Task.Delay(100);
        Ok(!HasText(Row("一.zip")!, Units.Ago(DateTimeOffset.Now)) && HasText(Row("一.zip")!, Units.Ago(one.At)), $"a row that stays tells the time anew ({Units.Ago(one.At)})");
        two.State = TransferState.Done;
        two.Raise();
        await Task.Delay(200);
        Ok(!HasText(_main.Files, "正在传输") && Tree(_main.Files).OfType<TransferRow>().Count() == 2, "a group without rows goes away");
        _hub.Transfers.Clear();
        await Task.Delay(100);
        Ok(!Tree(_main.Files).OfType<TransferRow>().Any(), "clearing empties the list");

        // ---- a way out can be turned round
        var notice = Tree(_main.View).OfType<NoticeBar>().First();
        notice.Show(new Notice("第一条")); await Task.Delay(250);
        float shown = Moves.Visual(notice).Opacity;
        notice.Show(new Notice("第二条"));
        Ok(shown > 0.99f && Moves.Visual(notice).Opacity > 0.99f && HasText(notice, "第二条"), "a second notice changes the words and does not blink");
        int done = 0;
        Moves.Exit(notice, default, () => done++);
        Moves.Exit(notice, default, () => done++);
        await Task.Delay(20);
        Moves.Enter(notice, default);
        Ok(notice.IsHitTestVisible, "called back on its way out it takes clicks again");
        await Task.Delay(250);
        Ok(notice.Visibility == Visibility.Visible && Moves.Visual(notice).Opacity > 0.99f && done == 0, $"and stays ({notice.Visibility}, {Moves.Visual(notice).Opacity:0.00}, {done})");
        Moves.Exit(notice, default, () => done++);
        Moves.Exit(notice, default, () => done++);
        await Task.Delay(250);
        Ok(notice.Visibility == Visibility.Collapsed && done == 2, $"everybody who waits for the end hears of it ({done})");
        _main.Go("devices");
    }

    /// <summary>The same against a real host (Lumio.Link host --allow 127.0.0.1): with a graphics device, a decoder and a connection to open.</summary>
    private async Task RealQuickAsync()
    {
        string target = _options.Connect ?? "127.0.0.1";
        await RealShowAsync("quick");
        await Task.Delay(1600);
        for (int round = 0; round < 5; round++)
        {
            long held = 0, last = Environment.TickCount64;
            var beat = _main.DispatcherQueue.CreateTimer();
            beat.Interval = TimeSpan.FromMilliseconds(4);
            beat.Tick += (_, _) => { long now = Environment.TickCount64; held = Math.Max(held, now - last); last = now; };
            var clock = Stopwatch.StartNew();
            long ms = await FirstFrame(() => _main.Connect(target, StreamMode.Mirror, null));
            last = Environment.TickCount64;
            beat.Start();
            bool streams = await Eventually(() => _main.Session?.Controller.Phase == SessionPhase.Streaming, 9000);
            long ready = clock.ElapsedMilliseconds;
            beat.Stop();
            Ok(ms <= 120, $"real round {round}: the session is drawn {ms} ms after the click (at most 120)");
            Ok(streams, $"real round {round}: streaming after {ready} ms, the UI thread was busy for {held} ms at a stretch meanwhile ({_main.Session?.Controller.Phase} {_main.Session?.Controller.EndReason})");
            await Task.Delay(700);
            if (_main.Session is not { } view) return;
            view.RequestClose();
            Ok(_main.Session == null, $"real round {round}: the page is free with the click on end");
            await Task.Delay(round * 60);
        }
        await Task.WhenAny(_main.Closing, Task.Delay(7000));
    }

    private static bool Waits(DependencyObject view) => Tree(view).OfType<TextBlock>().Any(t => t.Text.StartsWith("正在连接工作室") && InView(t));

    /// <summary>Time from a click until its first picture has been handed over.</summary>
    private static async Task<long> FirstFrame(Action click)
    {
        var clock = Stopwatch.StartNew();
        var drawn = new TaskCompletionSource<long>();
        int frames = 0;
        void OnFrame(object? s, object e) { if (++frames == 2) { CompositionTarget.Rendering -= OnFrame; drawn.TrySetResult(clock.ElapsedMilliseconds); } }
        CompositionTarget.Rendering += OnFrame;
        click();
        await Task.WhenAny(drawn.Task, Task.Delay(2000));
        CompositionTarget.Rendering -= OnFrame;
        return drawn.Task.IsCompleted ? drawn.Task.Result : 9999;
    }
}
