using System.Diagnostics;
using System.Runtime.InteropServices;
using Lumio.App.Demo;
using Lumio.App.Services;
using Lumio.App.Session;
using Lumio.App.Theme;
using Lumio.Core;
using Microsoft.UI.Xaml;

namespace Lumio.App;

/// <summary>Runs the app without tray, single instance or foreground for deterministic pictures and checks.
/// Everything here works on this process's own window only: it never sends input to other windows,
/// and it never changes display modes or system settings.</summary>
internal sealed class Harness
{
    /// <summary>Every state --shot knows, in the order the gallery shows them.</summary>
    public static readonly string[] States =
    [
        "devices", "devices-empty", "pairing-host", "files", "files-empty", "settings",
        "session-pairing", "session", "session-dock", "session-quality", "session-shortcuts",
        "session-stats", "session-recording", "session-advice", "session-reconnecting", "session-ended", "tour", "badge",
    ];

    private readonly Hub _hub;
    private readonly MainWindow _main;
    private readonly Options _options;
    private bool _burstOn;
    private int _burstIndex;
    private string? _burstFolder;
    private Task? _burstTask;

    public Harness(Hub hub, MainWindow main, Options options)
    {
        (_hub, _main, _options) = (hub, main, options);
    }

    private DemoNode? Demo => _hub.Node as DemoNode;
    private SessionView? View => _main.Session;
    private SessionController? Controller => _main.Session?.Controller;

    public async Task Run()
    {
        var o = _options;
        if (o.Test != null)
        {
            var checks = new Checks(_hub, _main, o);
            int code = await checks.RunAsync(o.Test);
            Finish(code);
            return;
        }
        if (o.Shot == null && o.Burst == null) { Finish(0); return; }
        ArmWatchdog(o.Shot != null && o.Burst == null && o.State != "tour" ? (o.State == "session-advice" ? 22000 : 8700) : 60000);
        int exit = 0;
        try
        {
            string state = o.State ?? "devices";
            if (!States.Contains(state)) throw new ArgumentException($"unknown state '{state}'");
            // A normal start hosts this computer; detached runs skipped that line, so do it here too.
            await _hub.Node.StartAsync();
            var size = o.Size ?? (1080, 720);
            _main.Chrome.SizeToExact(size.W, size.H);
            if (o.Burst != null) StartBurst(o.Burst);
            await Prepare(state);
            await StopBurst();
            if (o.Shot != null) Save(o.Shot, state, size.W, size.H);
            else if (o.Burst != null) Save(Path.Combine(o.Burst, "last.png"), state, size.W, size.H);
            Log.Info($"shot done {state} in {Stopwatch.GetElapsedTime(Program.StartTicks).TotalMilliseconds:0} ms");
        }
        catch (Exception e)
        {
            Log.Error("harness", e);
            Console.Error.WriteLine(e);
            exit = 3;
        }
        Finish(exit);
    }

    /// <summary>A shot must always end the process by itself. If the graceful exit does not return
    /// (for example a presenter is wedged), the watchdog ends it just before the ten second budget.</summary>
    private static void ArmWatchdog(int milliseconds)
    {
        var left = milliseconds - (long)Stopwatch.GetElapsedTime(Program.StartTicks).TotalMilliseconds;
        _ = Task.Run(async () =>
        {
            await Task.Delay((int)Math.Max(1, left)).ConfigureAwait(false);
            Log.Warn("harness watchdog");
            Environment.Exit(4);
        });
    }

    private void Finish(int code)
    {
        Environment.ExitCode = code;
        try { _hub.Store.Flush(); } catch (Exception e) { Log.Error("flush", e); }
        Application.Current.Exit();
    }

    // ---------------------------------------------------------------- window and waiting

    private static Task Delay(int ms) => Task.Delay(ms);

    private async Task Until(Func<bool> ready, int timeoutMs, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!ready())
        {
            if (clock.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("waiting for " + what);
            await Task.Delay(16);
        }
    }

    /// <summary>Shows our own window without taking the foreground, lets layout and entrance motion settle.</summary>
    private async Task ShowSettled(int settleMs)
    {
        if (!_main.AppWindow.IsVisible)
        {
            try { _main.AppWindow.Show(); }
            catch (Exception e) { Log.Warn("appwindow show: " + e.Message); }
        }
        if (!_main.AppWindow.IsVisible) _main.Activate();
        await Until(() => _main.View.ActualWidth > 0 && _main.View.ActualHeight > 0 && _main.View.IsLoaded, 3000, "window layout");
        await Delay(160);
        _main.View.UpdateLayout();
        await Delay(settleMs);
    }

    private void Go(string page)
    {
        if (_main.Page != page) _main.Go(page);
    }

    // ---------------------------------------------------------------- states

    internal async Task Prepare(string state)
    {
        switch (state)
        {
            case "devices":
            case "devices-empty":
                Go("devices");
                await ShowSettled(700);
                if (state == "devices")
                    await Until(() => _main.Devices.Me.Screen.Picture != null, 6000, "own live picture");
                await Delay(state == "devices" ? 450 : 250);
                break;

            case "pairing-host":
                Go("devices");
                await ShowSettled(700);
                await Until(() => _main.Devices.Me.Screen.Picture != null, 6000, "own live picture");
                _ = Demo!.SimulatePairing();
                await Delay(650);
                break;

            case "badge":
                // The corner notice has a window of its own; for a picture it is laid over the page.
                Go("devices");
                await ShowSettled(700);
                if (_main.View is Microsoft.UI.Xaml.Controls.Panel page)
                {
                    var corner = new Microsoft.UI.Xaml.Controls.Grid { Style = Theme.Look.Style("CornerRoot"), Width = 332, Height = 64, Margin = new Thickness(16), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
                    corner.Children.Add(new Controls.LiveBadge(() => { }, () => { }) { Viewer = "客厅笔记本" });
                    page.Children.Add(corner);
                }
                await Delay(400);
                break;

            case "files":
            case "files-empty":
                Go("files");
                if (state == "files") SeedFiles();
                await ShowSettled(700);
                break;

            case "settings":
                Go("settings");
                await ShowSettled(750);
                break;

            case "tour":
                // The main transitions one after the other, for a recording from outside.
                _main.Chrome.OnTop = true;
                Go("devices");
                await ShowSettled(700);
                await Until(() => _main.Devices.Me.Screen.Picture != null, 6000, "own live picture");
                await Delay(2600);
                Mark("grow");
                _main.Connect("LM-DEM0-4K7Q", StreamMode.Mirror, _main.Devices.ScreenOf("LM-DEM0-4K7Q"));
                View!.KeepSize = true;
                await Until(() => Controller?.Phase == SessionPhase.Streaming, 6000, "streaming phase");
                await Delay(1500);
                Mark("panel");
                View!.Dock.Open("quality");
                await Delay(1300);
                View.Dock.ClosePanel();
                await Delay(700);
                Mark("shrink");
                View.RequestClose();
                await Delay(1500);
                Mark("page");
                SeedFiles();
                Go("files");
                await Delay(1000);
                Go("settings");
                await Delay(1000);
                Go("devices");
                await Delay(900);
                Mark("pairing");
                _ = Demo!.SimulatePairing();
                await Delay(1500);
                Mark("end");
                break;

            case "session-pairing":
                await ShowSettled(500);
                Connect("LM-DEM2-7Q2M");
                await Until(() => Controller?.Phase == SessionPhase.Pairing, 4000, "pairing phase");
                await Delay(460);
                break;

            case "session":
            case "session-dock":
            case "session-quality":
            case "session-shortcuts":
            case "session-stats":
            case "session-recording":
            case "session-advice":
            case "session-reconnecting":
            case "session-ended":
                await PrepareSession(state);
                break;
        }
    }

    /// <summary>Writes the moment of a transition for the recorder.</summary>
    private static void Mark(string name) => Log.Info($"tour {name} {DateTimeOffset.Now.ToUnixTimeMilliseconds()}");

    private void Connect(string id)
    {
        _main.Connect(id, StreamMode.Mirror, null);
        var view = _main.Session ?? throw new InvalidOperationException("session view was not created");
        // Pictures are taken at exact sizes; the sliding window shape is for people, not for the gallery.
        view.KeepSize = true;
    }

    private async Task Streaming()
    {
        await Until(() => Controller?.Phase == SessionPhase.Streaming, 6000, "streaming phase");
        await Delay(520); // the first frame fades in over 200 ms, the picture follows its real aspect once
        await Until(() => View?.Surface.Visibility == Visibility.Visible, 3000, "picture surface");
    }

    private async Task PrepareSession(string state)
    {
        if (state == "session-stats")
        {
            _hub.Settings.ShowStats = true;
            _hub.SaveSettings();
        }
        await ShowSettled(500);
        Connect("LM-DEM0-4K7Q");
        var view = View!;
        await Streaming();
        var demo = Controller?.Session as DemoSession ?? throw new InvalidOperationException("demo session missing");

        switch (state)
        {
            case "session":
                await Delay(3200); // the dock peeks at the first frame and hides itself after 2.5 s
                break;
            case "session-dock":
                view.Dock.Show();
                await Delay(420);
                break;
            case "session-quality":
                view.Dock.Open("quality");
                await Delay(520);
                break;
            case "session-shortcuts":
                view.Dock.Open("keys");
                await Delay(520);
                break;
            case "session-stats":
                await Delay(2600);
                await Until(() => view.Stats.HasSample, 4000, "first statistics sample");
                view.Stats.Toggle();
                await Delay(420);
                break;
            case "session-recording":
                view.ToggleRecording();
                await Delay(3300);
                break;
            case "session-advice":
                demo.Trouble = s => s with { LossPercent = 12.4, Fps = 41, RttMs = 38 };
                await Until(() => view.Advice.Shown != null, 16000, "an advice");
                view.Dock.HideAtOnce();
                await Delay(420);
                break;
            case "session-reconnecting":
                demo.Drop();
                view.Dock.HideAtOnce();
                await Delay(560);
                break;
            case "session-ended":
                demo.End("对方结束了这次连接。");
                await Delay(560);
                break;
        }
    }

    /// <summary>One believable files page: something coming in, something queued, and a short history.</summary>
    private void SeedFiles()
    {
        if (_hub.Transfers.Count > 0) return;
        var now = DateTimeOffset.Now;
        var pc = _hub.Device("LM-DEM0-4K7Q")!;
        var laptop = _hub.Device("LM-DEM1-K7Q2")!;
        var tablet = _hub.Device("LM-DEM3-Q2M9")!;
        _hub.Transfers.Add(new Transfer
        {
            Name = "团队相册.zip", Device = tablet.Name, DeviceId = tablet.Id, Incoming = true, Size = 182_452_000, Done = 107_680_000,
            State = TransferState.Running, BytesPerSecond = 11_600_000, At = now,
        });
        _hub.Transfers.Add(new Transfer
        {
            Name = "现场记录.mp4", Device = pc.Name, DeviceId = pc.Id, Incoming = false, Size = 48_300_000,
            State = TransferState.Waiting, At = now,
        });
        _hub.Transfers.Add(new Transfer
        {
            Name = "产品手册.pdf", Device = laptop.Name, DeviceId = laptop.Id, Incoming = true, Size = 8_400_000, Done = 8_400_000,
            State = TransferState.Done, At = now.AddMinutes(-6), Path = System.IO.Path.Combine(_hub.DownloadFolder, "产品手册.pdf"),
        });
        _hub.Transfers.Add(new Transfer
        {
            Name = "会议纪要.docx", Device = pc.Name, DeviceId = pc.Id, Incoming = false, Size = 1_240_000, Done = 1_240_000,
            State = TransferState.Done, At = now.AddHours(-1), Path = @"D:\示例\会议纪要.docx",
        });
        _hub.Transfers.Add(new Transfer
        {
            Name = "安装包.exe", Device = laptop.Name, DeviceId = laptop.Id, Incoming = false, Size = 64_000_000,
            State = TransferState.Failed, Error = "对方的磁盘空间不足", At = now.AddHours(-3),
        });
        _hub.Transfers.Add(new Transfer
        {
            Name = "旧的备份.zip", Device = tablet.Name, DeviceId = tablet.Id, Incoming = false, Size = 240_000_000,
            State = TransferState.Canceled, At = now.AddDays(-1),
        });
    }

    // ---------------------------------------------------------------- pictures

    /// <summary>The window's own pixels through PrintWindow with PW_RENDERFULLCONTENT.</summary>
    internal static byte[]? Grab(nint hwnd, out int width, out int height)
    {
        width = height = 0;
        if (!Native.GetWindowRect(hwnd, out var r)) return null;
        width = r.Right - r.Left;
        height = r.Bottom - r.Top;
        if (width <= 0 || height <= 0 || width > 8192 || height > 8192) return null;
        nint screen = Native.GetDC(0);
        nint dc = Native.CreateCompatibleDC(screen);
        nint bmp = 0, old = 0;
        try
        {
            bmp = Native.CreateDIBSection(dc, Native.Dib(width, height), 0, out nint bits, 0, 0);
            if (bmp == 0) return null;
            old = Native.SelectObject(dc, bmp);
            if (!Native.PrintWindow(hwnd, dc, 2)) return null;
            Native.GdiFlush();
            var pixels = new byte[width * height * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            return pixels;
        }
        finally
        {
            if (old != 0) Native.SelectObject(dc, old);
            if (bmp != 0) Native.DeleteObject(bmp);
            Native.DeleteDC(dc);
            Native.ReleaseDC(0, screen);
        }
    }

    private void Save(string path, string state, int targetWidth = 0, int targetHeight = 0)
    {
        path = System.IO.Path.GetFullPath(path);
        var px = Grab(_main.Chrome.Hwnd, out int w, out int h) ?? throw new InvalidOperationException("PrintWindow returned nothing");
        int dw = targetWidth > 0 ? targetWidth : w, dh = targetHeight > 0 ? targetHeight : h;
        // Our window is drawn at the monitor's scale (125 % here) and rounded to exactly the asked size.
        if (w != dw || h != dh) px = Resample.To(px, w, h, dw, dh);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var png = Png.Encode(px, dw, dh, dw * 4);
        string temp = path + ".tmp";
        File.WriteAllBytes(temp, png);
        File.Move(temp, path, true);
        Log.Info($"shot {state} raw {w}x{h} -> {dw}x{dh} {png.Length} bytes {path}");
    }

    // ---------------------------------------------------------------- burst

    private void StartBurst(string folder)
    {
        _burstFolder = System.IO.Path.GetFullPath(folder);
        Directory.CreateDirectory(_burstFolder);
        _burstOn = true;
        _burstTask = BurstLoop();
    }

    private async Task BurstLoop()
    {
        while (_burstOn)
        {
            var px = Grab(_main.Chrome.Hwnd, out int w, out int h);
            if (px != null)
            {
                var png = Png.Encode(px, w, h, w * 4);
                var name = System.IO.Path.Combine(_burstFolder!, $"{_burstIndex:0000}.png");
                File.WriteAllBytes(name, png);
                _burstIndex++;
            }
            await Task.Delay(45);
        }
    }

    private async Task StopBurst()
    {
        if (!_burstOn) return;
        _burstOn = false;
        if (_burstTask != null) await _burstTask;
        Log.Info($"burst {_burstIndex} frames in {_burstFolder}");
    }
}
