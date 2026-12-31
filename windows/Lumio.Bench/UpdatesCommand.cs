using System.Collections.Concurrent;
using Lumio.Core;
using Lumio.Media;

namespace Lumio.Bench;

/// <summary>
/// Measures the update rules that used to be only designed: a still screen repeats at a low rate, a slow consumer
/// never builds a queue, and a pointer that moves over a still picture produces frames of its own.
/// </summary>
internal static class UpdatesCommand
{
    private sealed record Result(bool Ok, List<string> Failures, object Report) : IChecked;

    public static object Run(Options o)
    {
        var failures = new List<string>();
        var report = new Dictionary<string, object?>();
        var what = o.Text("what", "all");
        if (what is "all" or "static")
        {
            try { Static(o, failures, report); } catch (Exception ex) { failures.Add("static: " + ex.Message); }
        }
        if (what is "all" or "slow")
        {
            try { Slow(o, failures, report); } catch (Exception ex) { failures.Add("slow consumer: " + ex.Message); }
        }
        if (what is "all" or "pointer")
        {
            try { Pointer(o, failures, report); } catch (OperationCanceledException ex) { failures.Add("pointer: " + ex.Message); }
            catch (Exception ex) { failures.Add("pointer: " + ex.Message); }
        }
        if (what is "awake")
        {
            try { Awake(o, failures, report); } catch (Exception ex) { failures.Add("awake: " + ex.Message); }
        }
        return new Result(failures.Count == 0, failures, report);
    }

    /// <summary>Somebody types: the screen changes a little every now and then. How long does a change take, with a graphics card that
    /// went to rest in between and with a stream that is told about the input? A small black window jumps to and fro.</summary>
    private static void Awake(Options o, List<string> failures, Dictionary<string, object?> report)
    {
        var display = DisplayCatalog.Read()[0].Info;
        var every = o.Int("every", 400);
        var count = o.Int("count", 16);
        var fps = o.Int("fps", 120);
        nint box = 0;
        int left = display.Left + display.Width - 260, top = display.Top + 60;
        using var host = new WindowThread("bench typing", (_, _, _, _) => null, false);
        host.Invoke(() =>
        {
            box = WindowThread.CreateWindow(0x8 | 0x80 | 0x08000000, 0x80000000 | 0x10000000, left, top, 120, 40, 0, (_, _, _, _) => null);
            Win.SetWindowPos(box, -1, left, top, 120, 40, 0x50);
        });
        try
        {
            // Other programs may change the desktop too; what counts is the rate without any input.
            var usual = 0.0;
            object Measure(bool stir)
            {
                // Decoded but not shown: a window with the stream would be a change of the screen itself.
                using var viewer = GpuDevice.ForViewer();
                using var decoder = new VideoDecoder(viewer, o.Codec);
                using var sync = new GpuSync(viewer);
                using var target = new GpuPicture(viewer, 2560, 1440, Vortice.DXGI.Format.B8G8R8A8_UNorm);
                using var source = new VideoSource(display, new VideoFormat(o.Codec, 2560, 1440, fps, 0));
                Samples encode = new(), decode = new(), whole = new();
                int all = 0;
                long wanted = 0;
                source.Encoded += (in EncodedVideo f) =>
                {
                    Interlocked.Increment(ref all);
                    var now = Clock.Now;
                    // Only the first picture after a jump counts.
                    var at = Interlocked.Read(ref wanted);
                    var first = at != 0 && f.CaptureTicks >= at && Interlocked.CompareExchange(ref wanted, 0, at) == at;
                    if (!decoder.Decode(f.Data, f.KeyFrame)) return;
                    decoder.Draw(target.Rtv);
                    sync.Wait(sync.Mark(), 500);
                    if (!first) return;
                    encode.AddTicks(now - f.CaptureTicks);
                    decode.AddTicks(Clock.Now - now);
                    whole.AddTicks(Clock.Now - at);
                };
                source.Start();
                Thread.Sleep(2500); // the graphics card comes to rest
                var from = Interlocked.CompareExchange(ref all, 0, 0);
                var begin = Clock.Now;
                for (var i = 0; i < count; i++)
                {
                    if (stir) source.Stir();
                    Thread.Sleep(15); // the time a program needs to answer a key
                    Interlocked.Exchange(ref wanted, Clock.Now);
                    host.Invoke(() => Win.SetWindowPos(box, -1, left + (i % 2 == 0 ? 60 : 0), top, 0, 0, 0x11));
                    Thread.Sleep(every - 15);
                }

                var rate = (all - from) / (Clock.Ms(Clock.Now - begin) / 1000);
                if (!stir) usual = rate;
                else
                {
                    if (rate < fps * 0.9) failures.Add($"awake: only {rate:0} pictures per second while there is input");
                    Thread.Sleep(2500);
                    from = all;
                    Thread.Sleep(2000);
                    if ((all - from) / 2.0 > usual + 12) failures.Add($"awake: still {(all - from) / 2} pictures per second long after the last input");
                }

                return new { stir, picturesPerSecond = Math.Round(rate, 1), encodeMs = encode.Report(), decodeMs = decode.Report(), changeToDecodedMs = whole.Report() };
            }

            report["resting"] = Measure(false);
            report["awake"] = Measure(true);

            // Input while something moves all the time, as in a game: no more pictures than asked for.
            foreach (var wantedFps in new[] { 60, 120 })
            {
                using var moving = new MovingWindow(left - 40, top + 80, 240, 160);
                using var source = new VideoSource(display, new VideoFormat(o.Codec, 2560, 1440, wantedFps, 0));
                int fresh = 0, repeats = 0;
                source.Timing += t => { if (t.Repeat) Interlocked.Increment(ref repeats); else Interlocked.Increment(ref fresh); };
                source.Start();
                Thread.Sleep(800);
                (fresh, repeats) = (0, 0);
                var begin = Clock.Now;
                while (Clock.Ms(Clock.Now - begin) < 2500) { source.Stir(); Thread.Sleep(4); }
                var span = Clock.Ms(Clock.Now - begin) / 1000;
                report["moving" + wantedFps] = new { fresh = Math.Round(fresh / span, 1), repeats = Math.Round(repeats / span, 1) };
                if (display.Hz >= wantedFps && (fresh + repeats) / span > wantedFps * 1.06) failures.Add($"awake: {fresh / span:0.0} new and {repeats / span:0.0} repeated pictures per second in a stream of {wantedFps}");
                if (display.Hz >= wantedFps && fresh / span < wantedFps * 0.94) failures.Add($"awake: only {fresh / span:0.0} new pictures per second in a stream of {wantedFps}");
            }
        }
        finally { host.Invoke(() => Win.DestroyWindow(box)); }
    }

    /// <summary>No window of ours, no pointer movement: the desktop delivers no new picture, yet the stream is kept alive.</summary>
    private static void Static(Options o, List<string> failures, Dictionary<string, object?> report)
    {
        var display = DisplayCatalog.Read()[0].Info;
        var seconds = o.Number("seconds", 6);
        // The desktop of this machine is shared with other work: other programs draw and animate on it. A plain
        // black window of ours, topmost and covering the display, gives the capture a screen that really stands still.
        nint cover = 0;
        using var host = new WindowThread("bench still screen", (_, _, _, _) => null, false);
        host.Invoke(() =>
        {
            cover = WindowThread.CreateWindow(0x8 | 0x80 | 0x08000000 /* topmost, tool window, no activate */, 0x80000000 | 0x10000000 /* popup, visible */,
                display.Left, display.Top, display.Width, display.Height, 0, (_, _, _, _) => null);
            Win.SetWindowPos(cover, -1 /* HWND_TOPMOST */, display.Left, display.Top, display.Width, display.Height, 0x40 /* SWP_SHOWWINDOW */);
        });
        try
        {
            StaticOver(o, display, seconds, failures, report);
        }
        finally
        {
            host.Invoke(() => Win.DestroyWindow(cover));
        }
    }

    private static void StaticOver(Options o, DisplayInfo display, double seconds, List<string> failures, Dictionary<string, object?> report)
    {
        using var source = new VideoSource(display, new VideoFormat(o.Codec, 1920, 1080, 60, 0));
        // The pointer has its own measurement below. Here only the desktop picture counts: a pointer update must not
        // be mistaken for motion when this runs on a machine where other programs keep changing the cursor.
        source.SetCursorInPicture(false);
        var seen = new List<(long Tick, bool Repeat)>();
        long encoded = 0;
        source.Timing += t => { lock (seen) seen.Add((t.Taken, t.Repeat)); };
        source.Encoded += (in EncodedVideo f) => Interlocked.Increment(ref encoded);
        source.Start();
        // The first second after a change repeats faster (100 ms) before the stream settles down to its idle pace.
        Thread.Sleep(1500);
        long encodedBefore;
        int capturedBefore;
        lock (seen) { seen.Clear(); encodedBefore = Interlocked.Read(ref encoded); capturedBefore = source.CapturedPictures; }
        var begin = Clock.Now;
        Thread.Sleep((int)(seconds * 1000));
        var span = Clock.Ms(Clock.Now - begin) / 1000;
        List<(long Tick, bool Repeat)> list;
        lock (seen) list = [.. seen];
        var repeats = list.Count(t => t.Repeat);
        var fresh = list.Count(t => !t.Repeat);
        var total = list.Count;
        var encodedNow = Interlocked.Read(ref encoded) - encodedBefore;
        var captured = source.CapturedPictures - capturedBefore;
        var rate = repeats / span;
        var gaps = new List<double>();
        for (var i = 1; i < list.Count; i++)
            if (list[i].Repeat && list[i - 1].Repeat) gaps.Add(Clock.Ms(list[i].Tick - list[i - 1].Tick));
        gaps.Sort();
        double Gap(double p) => gaps.Count == 0 ? 0 : gaps[Math.Min(gaps.Count - 1, (int)(gaps.Count * p))];
        if (fresh > 0) failures.Add($"static: {fresh} new pictures came from a screen that was not touched");
        if (rate < 1.5 || rate > 3.0) failures.Add($"static: the screen was repeated {rate:0.00} times per second, expected about 2");
        if (encodedNow != total) failures.Add($"static: {encodedNow} packets for {total} frames");
        if (gaps.Count > 0 && (Gap(0) < 400 || Gap(1) > 700)) failures.Add($"static: repeat gaps {Gap(0):0}..{Gap(1):0} ms, expected about 500 ms");
        report["static"] = new
        {
            seconds = Math.Round(span, 3), frames = total, repeats, fresh, repeatsPerSecond = Math.Round(rate, 3), encoded = encodedNow,
            capturedVersions = captured, gapMs = new { min = Math.Round(gaps.Count == 0 ? 0 : gaps[0], 1), p50 = Math.Round(Gap(0.5), 1), p95 = Math.Round(Gap(0.95), 1), max = Math.Round(gaps.Count == 0 ? 0 : gaps[^1], 1) }
        };
    }

    /// <summary>
    /// A viewer whose decoder needs longer than a frame: waiting is limited by time, the viewer reports the rate
    /// it can sustain, and the bench reacts as a host would by lowering the source rate.
    /// </summary>
    private static void Slow(Options o, List<string> failures, Dictionary<string, object?> report)
    {
        var display = DisplayCatalog.Read()[0].Info;
        var seconds = o.Number("seconds", 8);
        var delay = o.Int("decode-delay", 30);
        using var moving = new MovingWindow(display.Left + display.Width - 500, display.Top + 60);
        using var presenter = new VideoPresenter(true, delay);
        using var window = new CompositionWindow(presenter.SwapChain, display.Left + display.Width - 500, display.Top + 380, 480, 270);
        presenter.Resize(1920, 1080, 1, 1);
        using var source = new VideoSource(display, new VideoFormat(o.Codec, 1920, 1080, 120, 0));
        long encoded = 0, presented = 0;
        var asks = 0;
        var submits = new Samples();
        var beforeEvent = new Samples();
        var afterReaction = new Samples();
        var state = new object();
        long eventTicks = 0, reactedTicks = 0;
        var events = new List<double>();
        var requestsAtReaction = 0;
        long overflowsAtReaction = 0;
        var reactedRate = 0;
        var recording = true;
        source.Encoded += (in EncodedVideo f) =>
        {
            Interlocked.Increment(ref encoded);
            var started = Clock.Now;
            presenter.Submit(f.Data, f.KeyFrame, Clock.Now);
            submits.AddTicks(Clock.Now - started);
        };
        presenter.NeedKeyFrame += () => { Interlocked.Increment(ref asks); source.RequestKeyFrame(); };
        presenter.Overloaded += rate =>
        {
            lock (state)
            {
                events.Add(rate);
                if (eventTicks == 0)
                {
                    eventTicks = Clock.Now;
                    // The bench reacts the way a host would: the viewer says what it can sustain, the source slows down.
                    reactedRate = (int)rate;
                    source.SetFps(reactedRate);
                    requestsAtReaction = Volatile.Read(ref asks);
                    overflowsAtReaction = presenter.QueueOverflows;
                }
            }
        };
        presenter.Timing += t =>
        {
            if (Volatile.Read(ref recording) == false) return;
            Interlocked.Increment(ref presented);
            var ms = Clock.Ms(t.Presented - t.Received);
            lock (state)
            {
                if (eventTicks == 0) beforeEvent.Add(ms);
                else if (reactedTicks != 0 && t.Presented >= reactedTicks) afterReaction.Add(ms);
            }
        };
        presenter.Configure(source.Format);
        // No warm-up here: the viewer falls behind as soon as the 120 fps stream runs, and the measurement
        // starts with the first picture so that the time before the event is part of it.
        var begin = Clock.Now;
        source.Start();
        var maxQueue = 0;
        var maxQueueMs = 0.0;
        while (Clock.Ms(Clock.Now - begin) < seconds * 1000)
        {
            var queued = presenter.QueuedFrames;
            if (queued > maxQueue) maxQueue = queued;
            var age = presenter.QueueMs;
            if (age > maxQueueMs) maxQueueMs = age;
            lock (state)
            {
                // The reaction is complete when the source really runs at the lower rate.
                if (eventTicks != 0 && reactedTicks == 0 && reactedRate > 0 && source.Format.Fps == reactedRate)
                    reactedTicks = Clock.Now;
            }
            Thread.Sleep(2);
        }
        Volatile.Write(ref recording, false);
        var span = Clock.Ms(Clock.Now - begin) / 1000;
        var stats = presenter.Stats;
        var shown = Interlocked.Read(ref presented) / span;
        var fed = Interlocked.Read(ref encoded) / span;
        var dropped = stats.Dropped;
        var asked = Volatile.Read(ref asks);
        var overflows = presenter.QueueOverflows;
        int eventCount;
        double firstRate;
        int overflowsAfterReaction;
        long reactionTicks;
        lock (state)
        {
            eventCount = events.Count;
            firstRate = events.Count > 0 ? events[0] : 0;
            overflowsAfterReaction = (int)(overflows - overflowsAtReaction);
            reactionTicks = reactedTicks;
        }
        var before = beforeEvent.Report();
        var after = afterReaction.Report();
        var beforeP95 = beforeEvent.Percentile(0.95);
        var afterP95 = afterReaction.Percentile(0.95);
        if (eventCount == 0) failures.Add("slow consumer: the viewer never reported that its decoder is too slow");
        if (beforeEvent.Count < 3) failures.Add($"slow consumer: only {beforeEvent.Count} pictures were shown at the 120 fps input before the event");
        if (beforeP95 >= 120) failures.Add($"slow consumer: end to end was {beforeP95:0.0} ms at p95 before the event, limit 120");
        if (reactedTicks == 0) failures.Add("slow consumer: the source was never seen running at the lower rate");
        if (afterReaction.Count < 30) failures.Add($"slow consumer: only {afterReaction.Count} pictures were shown after the reaction");
        if (afterReaction.Count >= 30 && afterP95 >= 80) failures.Add($"slow consumer: end to end was {afterP95:0.0} ms at p95 after the reaction, limit 80");
        if (overflowsAfterReaction > 0) failures.Add($"slow consumer: {overflowsAfterReaction} more queues were emptied after the reaction, expected none");
        if (eventCount > 0 && (firstRate < 30 || firstRate > 120)) failures.Add($"slow consumer: the viewer reported {firstRate} fps as sustainable");
        if (delay == 30 && eventCount > 0 && firstRate != 30) failures.Add($"slow consumer: a 30 ms decoder reported {firstRate} fps, expected 30");
        if (submits.Percentile(0.99) > 5) failures.Add($"slow consumer: handing a packet over blocked for {submits.Percentile(0.99):0.00} ms");
        report["slowConsumer"] = new
        {
            decodeDelayMs = delay, seconds = Math.Round(span, 3), encodedPerSecond = Math.Round(fed, 1), presentedPerSecond = Math.Round(shown, 1), reportedFps = stats.Fps,
            maxQueue, maxQueueMs = Math.Round(maxQueueMs, 1), dropped, keyFrameRequests = asked, requestsAfterReaction = asked - requestsAtReaction,
            queueOverflows = overflows, overloadEvents = eventCount, reportedRate = firstRate,
            reactionMs = reactionTicks == 0 ? 0 : Math.Round(Clock.Ms(reactionTicks - eventTicks), 1),
            beforeEvent = new { pictures = beforeEvent.Count, ms = before },
            afterReaction = new { pictures = afterReaction.Count, ms = after, overflows = overflowsAfterReaction },
            submitMs = submits.Report(), decoder = stats.DecoderName
        };
    }

    /// <summary>A window of ours with a plain black client area stays still; only the pointer moves over it.</summary>
    private static void Pointer(Options o, List<string> failures, Dictionary<string, object?> report)
    {
        using var dpi = new DpiScope();
        var display = DisplayCatalog.Read()[0].Info;
        const int width = 640, height = 400;
        var left = display.Left + (display.Width - width) / 2;
        var top = display.Top + (display.Height - height) / 2 - 60;
        var moves = o.Int("moves", 30);
        Win.GetCursorPos(out var home);
        nint window = 0;
        nint cover = 0;
        using var host = new WindowThread("bench pointer", (_, _, _, _) => null, false);
        host.Invoke(() =>
        {
            // The desktop is shared with other work: other programs animate windows on it. A plain topmost window
            // of ours covers them, so the only thing that changes on the captured picture is the pointer over our
            // own window.
            cover = WindowThread.CreateWindow(0x8 | 0x80 | 0x08000000 /* topmost, tool window, no activate */, 0x80000000 | 0x10000000 /* popup, visible */,
                display.Left, display.Top, display.Width, display.Height, 0, (_, _, _, _) => null);
            Win.SetWindowPos(cover, -1 /* HWND_TOPMOST */, display.Left, display.Top, display.Width, display.Height, 0x40 /* SWP_SHOWWINDOW */);
            window = WindowThread.CreateWindow(0x8 | 0x80, 0x90C80000 /* visible, caption */, left, top, width, height, 0, (_, _, _, _) => null);
            Win.ImmAssociateContextEx(window, 0, 0);
            Win.SetWindowPos(window, -1 /* HWND_TOPMOST */, left, top, width, height, 0x40 /* SWP_SHOWWINDOW */);
            Win.Focus(window);
        });
        Thread.Sleep(300);
        try
        {
            if (Win.GetForegroundWindow() != window)
            {
                failures.Add("pointer: the test window did not get the focus, nothing was sent");
                return;
            }

            using var sink = new InputSink();
            sink.SetTarget(display);
            using var source = new VideoSource(display, new VideoFormat(o.Codec, 1920, 1080, 60, 0));
            var seen = new List<(long Tick, bool Repeat)>();
            long encoded = 0;
            source.Timing += t => { lock (seen) seen.Add((t.Taken, t.Repeat)); };
            source.Encoded += (in EncodedVideo f) => Interlocked.Increment(ref encoded);
            source.Start();
            Thread.Sleep(1600);

            long Fresh(int from) { lock (seen) return seen.Skip(from).Count(t => !t.Repeat); }
            int Count() { lock (seen) return seen.Count; }
            int EncodedNow() => (int)Interlocked.Read(ref encoded);
            int capturedIdleStart = source.CapturedPictures;
            // Other programs on this machine may keep moving the system pointer; such an update is reported here so
            // that it is not mistaken for a picture of the screen. Every other new picture while we send nothing is.
            int pointerIdleStart = source.CurrentPointer.Version;
            var seenIdleStart = Count();
            var encodedIdleStart = EncodedNow();
            var idleBegin = Clock.Now;
            Thread.Sleep(2000);
            var idleSpan = Clock.Ms(Clock.Now - idleBegin) / 1000;
            var freshIdle = Fresh(seenIdleStart);
            var repeatsIdle = Count() - seenIdleStart - freshIdle;
            var encodedIdle = EncodedNow() - encodedIdleStart;
            var capturedIdle = source.CapturedPictures - capturedIdleStart;
            var pointerIdle = source.CurrentPointer.Version - pointerIdleStart;

            // Let a frame that was already on its way finish before taking the snapshot both counters start from.
            Thread.Sleep(60);
            var seenMoveStart = Count();
            var encodedMoveStart = EncodedNow();
            var moveBegin = Clock.Now;
            var sent = 0;
            for (var i = 0; i < moves; i++)
            {
                if (Win.GetForegroundWindow() != window) throw new OperationCanceledException("the focus went away, stopped");
                // Inside the client area of our own window, a little lower every time so the shape is seen at new places.
                var x = left + 40 + (i * 19) % (width - 100);
                var y = top + 60 + (i * 7) % (height - 120);
                sink.PointerAbsolute((x - display.Left + 0.5) / display.Width, (y - display.Top + 0.5) / display.Height);
                Win.GetCursorPos(out var at);
                if (at.X == x && at.Y == y) sent++;
                Thread.Sleep(30);
            }
            Thread.Sleep(250);
            var moveSpan = Clock.Ms(Clock.Now - moveBegin) / 1000;
            var freshMove = Fresh(seenMoveStart);
            var repeatsMove = Count() - seenMoveStart - freshMove;
            var encodedMove = EncodedNow() - encodedMoveStart;
            var capturedMove = source.CapturedPictures - capturedIdleStart - capturedIdle;

            if (capturedIdle > 0) failures.Add($"pointer: {capturedIdle} new pictures of the screen arrived while the screen was still");
            if (freshIdle > pointerIdle) failures.Add($"pointer: {freshIdle} new pictures arrived while the screen was still and the pointer was not moved ({pointerIdle} pointer updates came from elsewhere)");
            if (sent < moves) failures.Add($"pointer: only {sent} of {moves} pointer positions were reached");
            if (freshMove < sent) failures.Add($"pointer: {freshMove} frames from {sent} pointer positions");
            if (encodedMove != freshMove + repeatsMove) failures.Add($"pointer: {encodedMove} packets for {freshMove + repeatsMove} frames");
            report["pointerOnly"] = new
            {
                window = $"{width}x{height} at {left},{top}", moves = sent, idleSeconds = Math.Round(idleSpan, 2), idleFrames = freshIdle, idleRepeats = repeatsIdle, idleEncoded = encodedIdle,
                idleCapturedVersions = capturedIdle, idlePointerUpdates = pointerIdle, moveSeconds = Math.Round(moveSpan, 2), pointerFrames = freshMove, pointerRepeats = repeatsMove, pointerEncoded = encodedMove, pointerCapturedVersions = capturedMove
            };
        }
        finally
        {
            host.Invoke(() => Win.DestroyWindow(window));
            host.Invoke(() => Win.DestroyWindow(cover));
            Win.SetCursorPos(home.X, home.Y);
        }
    }
}
