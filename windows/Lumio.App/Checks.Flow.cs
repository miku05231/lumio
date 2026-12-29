using System.Diagnostics;
using Lumio.App.Controls;
using Lumio.App.Demo;
using Lumio.App.Services;
using Lumio.App.Session;
using Lumio.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace Lumio.App;

internal sealed partial class Checks
{
    private void Ok(bool ok, string what) => Line($"{what}: {(ok ? "PASS" : "FAIL")}", !ok);

    private static List<DependencyObject> Tree(DependencyObject root)
    {
        var list = new List<DependencyObject>();
        Walk(root, list);
        return list;
    }

    private static async Task<bool> Eventually(Func<bool> ready, int timeoutMs)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            if (ready()) return true;
            await Task.Delay(20);
        }
        return ready();
    }

    // ------------------------------------------------------------------ behaviour flow

    /// <summary>Drives the real controls of this window through devices, settings, a session and transfers.</summary>
    private async Task FlowAsync()
    {
        var clock = Stopwatch.StartNew();
        _hub.Settings.Theme = Theme;
        _hub.SaveSettings();
        await _hub.Node.StartAsync();
        var size = _options.Size ?? (1080, 720);
        _main.Chrome.SizeToExact(size.W, size.H);
        var harness = new Harness(_hub, _main, _options);
        await harness.Prepare("devices");

        // ---- devices page
        var cards = _main.Devices.Visible().ToList();
        Line($"flow devices cards listed={cards.Count}");
        Ok(cards.Count == 6, $"devices list shows {cards.Count} cards (want 6)");
        Ok(_main.Devices.Me.Screen.Picture != null, "this-computer preview shows a live picture");
        Ok(_hub.Node.Host.Phase == HostPhase.Listening, $"host listening by default (phase {_hub.Node.Host.Phase})");
        var demoNode = _hub.Parts.Node as DemoNode;
        Ok(demoNode != null, "demo node behind the hub");

        // ---- session: connect, sample, panels, states, close
        _main.Connect("LM-DEM0-4K7Q", StreamMode.Mirror, _main.Devices.ScreenOf("LM-DEM0-4K7Q"));
        var view = _main.Session;
        Ok(view != null, "Connect creates a session view inside the main window");
        if (view != null)
        {
            view.KeepSize = true;
            var controller = view.Controller;
            bool streaming = await Eventually(() => controller.Phase == SessionPhase.Streaming, 6000);
            Ok(streaming, $"session reaches Streaming (phase {controller.Phase})");
            bool frame = await Eventually(() => view.Surface.Visibility == Visibility.Visible, 4000);
            Ok(frame, "first frame makes the video surface visible");
            await Task.Delay(300);
            var demo = controller.Session as DemoSession;
            Ok(demo != null, "demo viewer session created");
            Ok(controller.Session?.Format is { Width: > 0, Height: > 0 }, $"negotiated format {controller.Session?.Format}");
            Ok(await Eventually(() => view.Stats.HasSample, 2200), "stats sample arrived from the session");
            if (demo != null && controller.Session?.Format is { } fmt)
            {
                Line($"flow session format={fmt.Codec} {fmt.Width}x{fmt.Height}@{fmt.Fps} {fmt.BitrateKbps} kbps");
            }

            view.Dock.ClosePanel();
            foreach (string key in new[] { "display", "quality", "input", "sound", "keys", "files", "more", "power", "monitors" })
            {
                view.Dock.Open(key);
                await Task.Delay(140);
                Ok(view.Dock.OpenPanel == key, $"dock opens the {key} panel (shows {view.Dock.OpenPanel ?? "nothing"})");
                if (key == "power") Ok(view.Dock.ConfirmForShot != null, "power panel offers the restart confirmation");
                view.Dock.ClosePanel();
                await Task.Delay(70);
            }
            Ok(view.Dock.OpenPanel == null, "dock panel closes again");

            view.ToggleStats();
            await Task.Delay(260);
            Ok(_hub.Settings.ShowStats, $"ToggleStats flips ShowStats to {_hub.Settings.ShowStats}");
            Ok(view.Stats.Visibility == Visibility.Visible, "stats overlay becomes visible");
            view.ToggleStats();
            await Task.Delay(320);
            Ok(!_hub.Settings.ShowStats && view.Stats.Visibility == Visibility.Collapsed, "stats overlay hides again");

            controller.SetVolume(0.35);
            Ok(Math.Abs(controller.Volume - 0.35) < 1e-6, $"SetVolume stores {controller.Volume:0.00}");
            controller.SetMuted(true);
            Ok(controller.Muted, "SetMuted(true) mutes the session");
            controller.SetMuted(false);
            Ok(!controller.Muted, "SetMuted(false) restores sound");

            demo?.Drop();
            await Task.Delay(140);
            Ok(controller.Phase == SessionPhase.Reconnecting, $"Drop shows the reconnect state (phase {controller.Phase})");
            await Task.Delay(220);
            Ok(Tree(view).OfType<TextBlock>().Any(t => t.Text == "正在重新连接"), "reconnect copy shown over the paused picture");
            demo?.Resume();
            await Task.Delay(140);
            Ok(controller.Phase == SessionPhase.Streaming, $"Resume returns to Streaming (phase {controller.Phase})");
            demo?.End("对方结束了这次连接。");
            await Task.Delay(520);
            Ok(controller.Phase == SessionPhase.Ended, $"End shows the ended state (phase {controller.Phase})");
            Ok(Tree(view).OfType<TextBlock>().Any(t => t.Text == "连接已断开"), "ended card replaces the picture overlay");

            view.RequestClose();
            bool closed = await Eventually(() => _main.Session == null, 5000);
            Ok(closed, "RequestClose removes the session and returns home");
            await Eventually(() => !_hub.Sessions.Contains(controller), 3000);
            Ok(!_hub.Sessions.Contains(controller), "closed session removed from the hub list");
        }

        // ---- transfers: send, finish, cancel, receive
        var tablet = _hub.Device("LM-DEM3-Q2M9");
        Ok(tablet != null, "tablet device available for transfers");
        if (tablet != null)
        {
            _hub.Send(tablet, new[] { "流程测试.bin" });
            var sent = _hub.Transfers.FirstOrDefault(t => t.Name == "流程测试.bin");
            Ok(sent != null && sent.Incoming == false, "sending creates an outgoing transfer");
            if (sent != null)
            {
                Ok(await Eventually(() => sent.State == TransferState.Running, 1500), "outgoing transfer starts running");
                Ok(await Eventually(() => sent.State == TransferState.Done, 8000), $"outgoing transfer completes (state {sent.State}, {sent.Done}/{sent.Size})");
                Ok(sent.Done == sent.Size && sent.Size > 0, $"completed transfer carries full size {sent.Done}");
            }

            _hub.Send(tablet, new[] { "取消测试.bin" });
            var cancel = _hub.Transfers.FirstOrDefault(t => t.Name == "取消测试.bin");
            if (cancel != null)
            {
                await Eventually(() => cancel.State == TransferState.Running, 1500);
                await Task.Delay(400);
                _hub.CancelTransfer(cancel);
                Ok(await Eventually(() => cancel.State == TransferState.Canceled, 2500), $"cancelling a running transfer ends Canceled (state {cancel.State})");
            }
            else Ok(false, "second outgoing transfer created for the cancel test");

            demoNode?.SimulateTransfer("flow-in", "收到的样张.png", 1, 2_400_000, true, null, Path.Combine(_hub.DownloadFolder, "收到的样张.png"));
            await Task.Delay(120);
            var incoming = _hub.Transfers.FirstOrDefault(t => t.Name == "收到的样张.png");
            Ok(incoming != null && incoming.Incoming && incoming.State == TransferState.Done, $"incoming file lands as Done (state {incoming?.State})");

            _main.Go("files");
            await Task.Delay(520);
            var texts = Tree(_main.View).OfType<TextBlock>().Select(t => t.Text).ToHashSet();
            Ok(texts.Contains("流程测试.bin"), "files page lists the sent file");
            Ok(texts.Contains("收到的样张.png"), "files page lists the received file");
            _main.Go("devices");
            await Task.Delay(420);
        }

        // ---- settings: every property through its real control
        _main.Go("settings");
        await Task.Delay(560);
        _main.View.UpdateLayout();
        await Task.Delay(120);

        var switches = Tree(_main.View).OfType<ToggleButton>().Where(t => t is not RadioButton && t.Visibility == Visibility.Visible).ToList();
        Line($"flow settings switches={switches.Count} names=[{string.Join("; ", switches.Select(AutomationProperties.GetName))}]");
        var cases = new (string Name, Func<bool> Get, Action<bool> Cook)[]
        {
            ("打开时允许连接", () => _hub.Settings.HostAtStart, v => _hub.Settings.HostAtStart = v),
            ("开机时启动", () => _hub.Settings.StartWithWindows, v => _hub.Settings.StartWithWindows = v),
            ("关闭窗口后留在托盘", () => _hub.Settings.CloseToTray, v => _hub.Settings.CloseToTray = v),
            ("允许控制", () => _hub.Settings.AllowControl, v => _hub.Settings.AllowControl = v),
            ("共享剪贴板", () => _hub.Settings.AllowClipboard, v => _hub.Settings.AllowClipboard = v),
            ("接收文件", () => _hub.Settings.AllowFiles, v => _hub.Settings.AllowFiles = v),
            ("允许锁定、重启和关机", () => _hub.Settings.AllowPower, v => _hub.Settings.AllowPower = v),
            ("传送声音", () => _hub.Settings.ShareAudio, v => _hub.Settings.ShareAudio = v),
            ("全屏时接管系统快捷键", () => _hub.Settings.CaptureSystemKeys, v => _hub.Settings.CaptureSystemKeys = v),
            ("显示性能信息", () => _hub.Settings.ShowStats, v => _hub.Settings.ShowStats = v),
        };
        int toggled = 0;
        foreach (var c in cases)
        {
            var sw = switches.FirstOrDefault(t => AutomationProperties.GetName(t) == c.Name);
            if (sw == null) { Line($"flow switch \"{c.Name}\" missing", true); continue; }
            bool before = c.Get();
            var peer = new ToggleButtonAutomationPeer(sw);
            var pattern = peer.GetPattern(PatternInterface.Toggle) as IToggleProvider;
            if (pattern == null) { Line($"flow switch \"{c.Name}\" has no toggle pattern", true); continue; }
            try { pattern.Toggle(); } catch (Exception e) { Log.Warn("flow toggle: " + e.Message); }
            await Task.Delay(90);
            bool after = c.Get();
            Ok(after == !before, $"switch \"{c.Name}\" {before} -> {after}");
            if (after == !before) toggled++;
            if (after != before)
            {
                pattern.Toggle();
                await Task.Delay(90);
                Ok(c.Get() == before, $"switch \"{c.Name}\" restores {c.Get()}");
            }
        }
        Ok(toggled == cases.Length, $"toggled {toggled}/{cases.Length} settings switches");

        async Task PickAsync(string group, string label, Func<string> get, string expected, string restoreLabel, string restoreValue)
        {
            var radios = Tree(_main.View).OfType<RadioButton>().ToList();
            var rb = radios.FirstOrDefault(r => AutomationProperties.GetName(r) == $"{group} {label}");
            if (rb == null) { Line($"flow choice \"{group} {label}\" missing", true); return; }
            rb.IsChecked = true;
            await Task.Delay(140);
            Ok(get() == expected, $"choice \"{group} {label}\" -> {get()} (want {expected})");
            var back = Tree(_main.View).OfType<RadioButton>().FirstOrDefault(r => AutomationProperties.GetName(r) == $"{group} {restoreLabel}");
            if (back != null)
            {
                back.IsChecked = true;
                await Task.Delay(140);
                Ok(get() == restoreValue, $"choice \"{group} {restoreLabel}\" restores {get()}");
            }
            else Line($"flow choice \"{group} {restoreLabel}\" missing for restore", true);
        }

        await PickAsync("动效", "减弱", () => _hub.Settings.Motion, "reduced", "完整", "full");
        foreach (var (motion, reduced) in new[] { ("reduced", true), ("full", false) })
        {
            _hub.Settings.Motion = motion;
            _main.ApplyTheme();
            Ok(Motion.Moves.Reduced == reduced, $"motion \"{motion}\" -> reduced {Motion.Moves.Reduced}");
        }

        await PickAsync("帧率", "120", () => _hub.Settings.Fps.ToString(), "120", "60", "60");
        await PickAsync("编码", "H.264", () => _hub.Settings.Codec, "h264", "自动", "auto");
        await PickAsync("分辨率", "1080p", () => _hub.Settings.Resolution, "1920x1080", "原始", "native");
        await PickAsync("画面大小", "填满", () => _hub.Settings.Scale, "fill", "适应窗口", "fit");
        await PickAsync("主题", "深色", () => _hub.Settings.Theme, "dark", "浅色", "light");
        await Task.Delay(120);
        Ok(_main.View.ActualTheme == ElementTheme.Light, $"theme control restores the light theme (actual {_main.View.ActualTheme})");

        var fixedRadio = Tree(_main.View).OfType<RadioButton>().FirstOrDefault(r => AutomationProperties.GetName(r) == "码率 固定");
        if (fixedRadio != null)
        {
            fixedRadio.IsChecked = true;
            await Task.Delay(180);
            Ok(_hub.Settings.BitrateKbps == 40000, $"bitrate fixed -> {_hub.Settings.BitrateKbps} kbps (slider default 40)");
            var slider = Tree(_main.View).OfType<Slider>().FirstOrDefault(s => AutomationProperties.GetName(s) == "码率，Mbps");
            if (slider != null)
            {
                slider.Value = 60;
                await Task.Delay(500);
                Ok(_hub.Settings.BitrateKbps == 60000, $"bitrate slider 60 -> {_hub.Settings.BitrateKbps} kbps");
            }
            else Line("flow bitrate slider missing", true);
            var autoRadio = Tree(_main.View).OfType<RadioButton>().FirstOrDefault(r => AutomationProperties.GetName(r) == "码率 自动");
            if (autoRadio != null)
            {
                autoRadio.IsChecked = true;
                await Task.Delay(180);
                Ok(_hub.Settings.BitrateKbps == 0, $"bitrate auto restores {_hub.Settings.BitrateKbps} kbps");
            }
            else Line("flow bitrate auto radio missing", true);
        }
        else Line("flow bitrate mode control missing", true);

        var nameBox = Tree(_main.View).OfType<TextBox>().FirstOrDefault(b => AutomationProperties.GetName(b) == "这台电脑的名称");
        var folderButton = Tree(_main.View).OfType<Button>().FirstOrDefault(b => AutomationProperties.GetName(b) == "更改接收文件的位置");
        Ok(nameBox != null, "name box present on the settings page");
        Ok(folderButton != null, "download-folder button present on the settings page");
        if (nameBox != null)
        {
            string original = _hub.Settings.DeviceName;
            var aside = folderButton ?? Tree(_main.View).OfType<Button>().FirstOrDefault(b => b.IsEnabled && b.IsTabStop);
            nameBox.Focus(FocusState.Programmatic);
            await Task.Delay(80);
            bool focused = nameBox.FocusState != FocusState.Unfocused;
            Line($"flow name box focused={focused} ({nameBox.FocusState})");
            nameBox.Text = "客厅的电脑";
            aside?.Focus(FocusState.Programmatic);
            await Task.Delay(180);
            Ok(_hub.Settings.DeviceName == "客厅的电脑", $"renaming through the name box -> {_hub.Settings.DeviceName}");
            nameBox.Focus(FocusState.Programmatic);
            await Task.Delay(80);
            nameBox.Text = original;
            aside?.Focus(FocusState.Programmatic);
            await Task.Delay(180);
            Ok(_hub.Settings.DeviceName == original, $"rename restored -> {_hub.Settings.DeviceName}");
        }
        Ok(!string.IsNullOrWhiteSpace(_hub.DownloadFolder), $"download folder is set ({_hub.DownloadFolder})");
        Line($"flow settings checked 11 switches, 5 choices, bitrate, name box, folder button");
        await RoundTwoAsync();
        Line($"flow elapsed {clock.ElapsedMilliseconds} ms");
    }

    private static bool HasText(DependencyObject root, string text) =>
        Tree(root).OfType<TextBlock>().Any(t => t.Visibility == Visibility.Visible && (t.Text ?? "").Contains(text, StringComparison.Ordinal));

    private static T? Ancestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null)
        {
            if (d is T hit) return hit;
            d = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(d);
        }
        return null;
    }

    private async Task RoundTwoAsync()
    {
        // ---- configurable shortcuts through their real text boxes
        var boxes = Tree(_main.View).OfType<TextBox>().Where(b => (AutomationProperties.GetName(b) ?? "").EndsWith("快捷键", StringComparison.Ordinal)).ToList();
        var muteBox = Tree(_main.View).OfType<TextBox>().FirstOrDefault(b => AutomationProperties.GetName(b) == "静音快捷键");
        var aside = Tree(_main.View).OfType<TextBox>().FirstOrDefault(b => AutomationProperties.GetName(b) == "全屏快捷键");
        Ok(boxes.Count == 6 && muteBox != null && aside != null, $"settings page has six shortcut boxes (found {boxes.Count})");
        string defMute = Shortcuts.Current(_hub.Store.Value.Shortcuts)["mute"];
        if (muteBox != null && aside != null)
        {
            muteBox.Focus(FocusState.Programmatic); await Task.Delay(80);
            muteBox.Text = "M";
            aside.Focus(FocusState.Programmatic); await Task.Delay(180);
            Ok(Shortcuts.Current(_hub.Store.Value.Shortcuts)["mute"] == defMute, $"shortcut without a modifier is rejected and the box resets to {muteBox.Text}");
            string defFull = Shortcuts.Current(_hub.Store.Value.Shortcuts)["fullscreen"];
            muteBox.Focus(FocusState.Programmatic); await Task.Delay(80);
            muteBox.Text = defFull;
            aside.Focus(FocusState.Programmatic); await Task.Delay(180);
            Ok(Shortcuts.Current(_hub.Store.Value.Shortcuts)["mute"] == defMute && Shortcuts.Current(_hub.Store.Value.Shortcuts)["fullscreen"] == defFull, $"conflicting shortcut {defFull} is rejected and not saved");
            muteBox.Focus(FocusState.Programmatic); await Task.Delay(80);
            muteBox.Text = "Ctrl+Alt+Shift+M";
            aside.Focus(FocusState.Programmatic); await Task.Delay(220);
            Ok(Shortcuts.Current(_hub.Store.Value.Shortcuts)["mute"] == "Ctrl+Alt+Shift+M", "custom shortcut Ctrl+Alt+Shift+M is normalized and saved");
            Ok(_hub.Store.Value.Shortcuts.GetValueOrDefault("mute") == "Ctrl+Alt+Shift+M", "custom shortcut is persisted in ui state");
        }

        // ---- a shortcut held by another program is named in its row, once, and is not a popup
        using (var hold = new HotkeyHold(Shortcuts.ModCtrl | Shortcuts.ModAlt, (uint)'B'))
        {
            Ok(hold.Held, "a separate program can hold Ctrl+Alt+B");
            _hub.SaveSettings();
            await Task.Delay(150);
            Ok(HasText(_main.View, "现在是 Ctrl+Alt+B，被其他程序占用"), "settings row names the shortcut another program holds");
            Ok(!HasText(_main.View, "已被其他程序占用"), "held shortcut is not raised as an error popup");
        }
        _hub.SaveSettings();
        await Task.Delay(150);
        Ok(!HasText(_main.View, "现在是 Ctrl+Alt+B，被其他程序占用"), "occupied note for the freed shortcut disappears");

        // ---- follow this computer's resolution
        var localChoice = Tree(_main.View).OfType<RadioButton>().FirstOrDefault(r => AutomationProperties.GetName(r) == "分辨率 跟随本机");
        Ok(localChoice != null, "resolution choice 跟随本机 is offered in settings");
        if (localChoice != null) { localChoice.IsChecked = true; await Task.Delay(120); Ok(_hub.Settings.Resolution == "local", $"选择 跟随本机 stores resolution={_hub.Settings.Resolution}"); }

        // ---- update feed: empty copy, version, SHA-256, download, silent switch
        string updateDir = Path.Combine(_hub.Store.Folder, "update-flow");
        Directory.CreateDirectory(updateDir);
        Environment.SetEnvironmentVariable("LUMIO_UPDATE_DIR", updateDir);
        string fake = Path.Combine(updateDir, "fake-setup.cmd");
        File.WriteAllText(fake, "@echo off\r\necho %* > \"%~dp0install-args.txt\"\r\n");
        string sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(fake))).ToLowerInvariant();
        string feedPath = Path.Combine(updateDir, "feed.json");
        File.WriteAllText(feedPath, $"{{\"version\":\"99.0.0\",\"url\":\"fake-setup.cmd\",\"sha256\":\"{sha}\"}}");
        var feedBox = Tree(_main.View).OfType<TextBox>().FirstOrDefault(b => AutomationProperties.GetName(b) == "更新地址");
        Ok(feedBox != null, "update feed box present on settings page");
        Ok(HasText(_main.View, "还没有设置更新地址"), "empty update feed says no update source is set");
        if (feedBox != null)
        {
            feedBox.Focus(FocusState.Programmatic); await Task.Delay(80);
            feedBox.Text = feedPath;
            aside?.Focus(FocusState.Programmatic); await Task.Delay(220);
            Ok(_hub.Store.Value.UpdateFeed == feedPath, "update feed address saved from the box");
            Ok(await Eventually(() => HasText(_main.View, "还没有检查过这个更新源"), 1500), "feed set but not checked yet shows its own status");
            var updateButton = Tree(_main.View).OfType<Button>().FirstOrDefault(b => AutomationProperties.GetName(b) == "检查更新");
            Ok(updateButton != null, "check-update button present");
            if (updateButton != null)
            {
                new ButtonAutomationPeer(updateButton).Invoke();
                bool found = await Eventually(() => HasText(_main.View, "可以更新到 99.0.0") && HasText(_main.View, sha), 6000);
                Ok(found, "update check shows version 99.0.0 and its full SHA-256");
                if (found)
                {
                    new ButtonAutomationPeer(updateButton).Invoke();
                    string marker = Path.Combine(updateDir, "install-args.txt");
                    bool ran = await Eventually(() => File.Exists(marker), 8000);
                    if (ran) await Task.Delay(150);
                    string args = ran ? (File.ReadAllText(marker).Trim()) : "";
                    Ok(ran && args.Contains("/S"), $"verified installer was downloaded and started with /S (arguments '{args}')");
                    Ok(Directory.GetFiles(updateDir, "Lumio-setup-*").Length == 1, "verified download keeps one installer named after its version");
                }
            }
            var bad = await Updater.DownloadAsync(new UpdateInfo("99.0.0", new string('0', 64), new Uri(fake).AbsoluteUri), updateDir);
            Ok(bad.Path == null && bad.Error != null, $"installer with a wrong SHA-256 is refused: {bad.Error}");
            feedBox.Focus(FocusState.Programmatic); await Task.Delay(80);
            feedBox.Text = "";
            aside?.Focus(FocusState.Programmatic); await Task.Delay(250);
            Ok(_hub.Store.Value.UpdateFeed == "" && HasText(_main.View, "还没有设置更新地址"), "clearing the update feed returns to the no-source row");
        }

        // ---- a second session: hotkeys, small window, new controls, extras
        _main.Go("devices");
        _main.Connect("LM-DEM0-4K7Q", StreamMode.Mirror, _main.Devices.ScreenOf("LM-DEM0-4K7Q"));
        var view = _main.Session;
        Ok(view != null, "second Connect reuses the embedded session view");
        if (view == null) return;
        Ok(view.WillFit, "the window will take the shape of the picture in the second session too");
        view.KeepSize = true;
        var controller = view.Controller;
        await Eventually(() => controller.Phase == SessionPhase.Streaming && view.Surface.Visibility == Visibility.Visible, 8000);
        await Task.Delay(300);
        Ok(controller.Phase == SessionPhase.Streaming, $"second session streams (phase {controller.Phase})");
        var screen = view.MonitorSize();
        var localRequest = controller.BuildRequest(screen);
        Ok(localRequest.Width == screen.Width && localRequest.Height == screen.Height && localRequest.Width > 0, $"跟随本机 builds request {localRequest.Width}×{localRequest.Height} from this monitor {screen.Width}×{screen.Height}");
        _hub.Settings.Resolution = "native";
        _hub.SaveSettings();

        if (view.Chrome.Hwnd != 0)
        {
            Native.PostMessage(view.Chrome.Hwnd, 0x0312, (nint)0x4101, 0);
            bool hotMute = await Eventually(() => controller.Muted, 1600);
            Ok(hotMute, $"WM_HOTKEY 0x4101 uses the custom mute shortcut (muted={controller.Muted})");
            if (hotMute) { view.FireShortcut("mute"); await Task.Delay(700); } // longer than the rest of a held key
            Ok(!controller.Muted, "mute shortcut toggles sound back on");
        }
        bool wasFull = view.Chrome.FullScreen;
        // The same through the keyboard hook, which sees the keys before Windows does.
        bool Combo(string action)
        {
            var p = Shortcuts.Parse(Shortcuts.Current(_hub.Store.Value.Shortcuts)[action])!;
            var mods = new[] { (Shortcuts.ModCtrl, (ushort)0xA2), (Shortcuts.ModAlt, (ushort)0xA4), (Shortcuts.ModShift, (ushort)0xA0), (Shortcuts.ModWin, (ushort)0x5B) }.Where(m => (p.Mods & m.Item1) != 0).Select(m => m.Item2).ToList();
            foreach (var m in mods) view.HandleKey(m, 0, true);
            bool mine = view.HandleKey((ushort)p.Vk, 0, true);
            view.HandleKey((ushort)p.Vk, 0, false);
            foreach (var m in mods) view.HandleKey(m, 0, false);
            return mine;
        }
        Ok(Combo("mute") && await Eventually(() => controller.Muted, 1500), $"mute shortcut works through the hook (muted={controller.Muted})");
        Ok(view.Message == "已静音", $"the mute shortcut says what it did ({view.Message})");
        Ok(Combo("mute") && await Eventually(() => !controller.Muted, 1500), "and back again");
        Ok(view.Message == "已恢复声音", $"and says that the sound is back ({view.Message})");
        bool full = view.Chrome.FullScreen;
        Ok(Combo("fullscreen") && await Eventually(() => view.Chrome.FullScreen != full, 2500), "full-screen shortcut works through the hook");
        await Task.Delay(400);
        Ok(Combo("fullscreen") && await Eventually(() => view.Chrome.FullScreen == full, 2500), "and leaves full screen again");
        await Task.Delay(400);
        Ok(view.HandleKey(0x41, 0, true) && view.HandleKey(0x41, 0, false), "a plain key goes to the other side");
        view.Controller.SetViewOnly(true);
        Ok(!view.HandleKey(0x41, 0, true) && !view.HandleKey(0x41, 0, false), "view only: a plain key stays with Windows");
        view.Controller.SetViewOnly(false);
        view.FireShortcut("fullscreen");
        bool enteredFull = await Eventually(() => view.Chrome.FullScreen != wasFull, 2500);
        Ok(enteredFull, $"fullscreen shortcut changes Chrome.FullScreen to {view.Chrome.FullScreen}");
        if (enteredFull) { view.FireShortcut("fullscreen"); await Eventually(() => view.Chrome.FullScreen == wasFull, 2500); }
        Ok(view.Chrome.FullScreen == wasFull, "fullscreen shortcut returns to the window");

        view.FireShortcut("small");
        await Task.Delay(200);
        Ok(view.Small && view.Chrome.OnTop, $"small-window shortcut turns on Small={view.Small} and always-on-top={view.Chrome.OnTop}");
        int expectW = (int)Math.Round(420 * view.Chrome.Scale), expectH = (int)Math.Round(304 * view.Chrome.Scale);
        Native.GetClientRect(view.Chrome.Hwnd, out Native.RECT smallClient);
        int gotW = smallClient.Right - smallClient.Left, gotH = smallClient.Bottom - smallClient.Top;
        Ok(Math.Abs(gotW - expectW) <= 2 && Math.Abs(gotH - expectH) <= 2, $"small window client starts at 420×304 DIPs (got {gotW}×{gotH} px, expected {expectW}×{expectH}, scale {view.Chrome.Scale:0.00})");
        Ok(view.Chrome.Aspect == 0, "small window drops the picture aspect lock so its edges can be resized freely");
        view.SetSmallOpacity(0.55);
        Ok(Math.Abs(view.SmallOpacity - 0.55) < 1e-6 && Math.Abs(_hub.Store.Value.SmallOpacity - 0.55) < 1e-6, "small-window opacity can be set to 55%");
        view.FireShortcut("small");
        await Task.Delay(200);
        Ok(!view.Small && !view.Chrome.OnTop, "small-window shortcut toggles back to the normal window");
        var remembered = _hub.Store.Value.SmallPlacement;
        Ok(remembered != null, $"small window remembers its place {remembered?.Width}×{remembered?.Height} at {remembered?.X},{remembered?.Y}");
        view.SetSmall(true);
        await Task.Delay(200);
        var againSize = view.Chrome.App.Size;
        var againPos = view.Chrome.App.Position;
        Ok(remembered != null && againSize.Width == remembered.Width && againSize.Height == remembered.Height && againPos.X == remembered.X && againPos.Y == remembered.Y, $"turning small mode on again restores the remembered place ({againPos.X},{againPos.Y} {againSize.Width}×{againSize.Height})");
        view.SetSmall(false);
        view.SetSmallOpacity(1);
        await Task.Delay(180);

        view.Dock.Open("input"); await Task.Delay(300);
        Ok(Tree(view).OfType<ToggleButton>().Any(t => AutomationProperties.GetName(t) == "只看不操作"), "input panel offers 只看不操作");
        view.Dock.Open("sound"); await Task.Delay(300);
        Ok(Tree(view).OfType<ToggleButton>().Any(t => AutomationProperties.GetName(t) == "被控端静音"), "sound panel offers 被控端静音");
        view.Dock.Open("more"); await Task.Delay(300);
        Ok(Tree(view).OfType<ToggleButton>().Any(t => AutomationProperties.GetName(t) == "小窗模式"), "more panel offers the 小窗模式 switch");
        Ok(Tree(view).OfType<ToggleButton>().Any(t => AutomationProperties.GetName(t) == "断开后锁定"), "more panel offers the 断开后锁定 switch");
        Ok(Tree(view).OfType<Slider>().Any(s => AutomationProperties.GetName(s) == "小窗不透明度"), "more panel offers the 小窗不透明度 slider");
        view.Dock.Open("monitors"); await Task.Delay(300);
        var settingsButton = Tree(view).OfType<Button>().FirstOrDefault(b => Tree(b).OfType<TextBlock>().Any(t => t.Text == "打开 Windows 显示设置"));
        Ok(settingsButton != null, "monitor panel offers the button that opens Windows display settings");
        view.Dock.ClosePanel(); await Task.Delay(120);

        var demo = controller.Session as DemoSession;
        Ok(demo != null, "demo viewer session is available for extras");
        if (demo != null)
        {
            var log = new List<string>();
            Action<string> sink = s => { lock (log) log.Add(s); };
            DemoSession.Input += sink;
            try
            {
                controller.SetViewOnly(true); await Task.Delay(80);
                Ok(controller.ViewOnly && demo.ViewOnly, "只看不操作 reaches the session as viewOnly=true");
                lock (log) log.Clear();
                demo.Key(0x41, 0x1E, true); await Task.Delay(60);
                Ok(log.Count == 0, "viewOnly session ignores keyboard input");
                controller.SetViewOnly(false); await Task.Delay(80);
                demo.Key(0x41, 0x1E, true); await Task.Delay(60);
                Ok(log.Any(s => s.StartsWith("key 41 001E True", StringComparison.Ordinal)), "after 只看不操作 is turned off the same key is delivered");
                string Log() { lock (log) { var all = string.Join("; ", log); log.Clear(); return all; } }
                Log();
                // Windows reported the shortcut first; the repeats then come through the hook.
                view.OnHotkey("small"); bool first = view.Small;
                for (int i = 0; i < 3; i++) { view.HandleKey(0x53, 0x1F, true); await Task.Delay(40); }
                Ok(first && view.Small && !Log().Contains("key"), "repeats after a reported shortcut do nothing");
                view.HandleKey(0x53, 0x1F, false);
                view.OnHotkey("small"); await Task.Delay(700);
                Ok(!view.Small, "a second report still counts");
                // A shortcut that is held for long: once here, never over there.
                view.HandleKey(0xA2, 0x1D, true); view.HandleKey(0xA4, 0x38, true); Log();
                bool small = view.Small;
                for (int i = 0; i < 5; i++) view.HandleKey(0x53, 0x1F, true);
                await Eventually(() => view.Small != small, 1500); await Task.Delay(150);
                string held = Log();
                Ok(view.Small != small && !held.Contains("key"), $"a held shortcut runs once and types nothing on the other side ({held})");
                view.HandleKey(0x53, 0x1F, false);
                view.HandleKey(0x53, 0x1F, true); view.HandleKey(0x53, 0x1F, false);
                await Eventually(() => view.Small == small, 1500); held = Log();
                Ok(view.Small == small && !held.Contains("key"), $"the second tap with Ctrl+Alt still held works too ({held})");
                view.HandleKey(0x58, 0x2D, true); view.HandleKey(0x58, 0x2D, false); held = Log();
                Ok(held == "key A2 001D True; key A4 0038 True; key 58 002D True; key 58 002D False", $"another key then arrives with its modifiers ({held})");
                Ok(!view.HandleKey(0xA4, 0x38, false) && !view.HandleKey(0xA2, 0x1D, false), "in a window Ctrl and Alt go to Windows as well");
                held = Log();
                Ok(held == "key A4 0038 False; key A2 001D False", $"and are let go on the other side ({held})");
                view.HandleKey(0xA4, 0x38, true);
                Ok(!view.HandleKey(0x09, 0x0F, true) && !view.HandleKey(0x09, 0x0F, false), "Alt+Tab stays on this computer");
                view.HandleKey(0xA4, 0x38, false); held = Log();
                Ok(!held.Contains("key 09"), $"no Tab on the other side ({held})");
                view.FireShortcut("fullscreen"); await Eventually(() => view.Chrome.FullScreen, 2500);
                view.FireShortcut("small"); await Eventually(() => view.Small, 1500); await Task.Delay(200);
                Ok(view.Small && !view.Chrome.FullScreen && view.Chrome.OnTop, "small window from full screen leaves full screen first");
                view.FireShortcut("small"); await Eventually(() => !view.Small, 1500); await Task.Delay(200);
                controller.SetViewOnly(true); await Task.Delay(60);
                Ok(view.Surface.Muted, "the picture sends nothing when only looking");
                controller.SetViewOnly(false); await Task.Delay(60);
                Ok(!view.Surface.Muted, "and sends again afterwards");
                Log();
                controller.SetMuteHost(true); await Task.Delay(80);
                Ok(demo.MuteHost && log.Contains("mutehost True"), "被控端静音 reaches the session");
                controller.SetMuteHost(false); await Task.Delay(60);
                controller.SetLockOnEnd(true); await Task.Delay(80);
                Ok(demo.LockOnEnd && log.Contains("lockonend True"), "断开后锁定 reaches the session");

                // A second viewer asking to control gets the busy answer that offers watching.
                var busyController = new SessionController(_hub, "LM-DEM0-4K7Q", StreamMode.Mirror);
                _hub.Sessions.Add(busyController);
                busyController.Start(new FrameworkSize(1280, 720));
                bool busyEnded = await Eventually(() => busyController.Phase == SessionPhase.Ended, 3500);
                Ok(busyEnded && (busyController.EndReason ?? "").Contains("观看", StringComparison.Ordinal), $"second control request ends with the busy message that offers watching: {busyController.EndReason}");
                busyController.SetRole(SessionRole.Watch);
                busyController.RestartAsync(new FrameworkSize(1280, 720)).Watch("watch retry");
                bool watching = await Eventually(() => busyController.Phase == SessionPhase.Streaming, 6000);
                Ok(watching && busyController.IsWatching && (busyController.Session as DemoSession)?.IsWatching == true, "retrying as 观看 joins while the first viewer keeps control");
                Ok(controller.ViewerCount == 2, $"viewer count becomes 2 with a watcher (read {controller.ViewerCount})");
                lock (log) log.Clear();
                (busyController.Session as DemoSession)?.Key(0x42, 0x30, true); await Task.Delay(80);
                Ok(log.Count == 0, "a watcher's input is ignored");

                var busy2 = new SessionController(_hub, "LM-DEM0-4K7Q", StreamMode.Mirror) { };
                busy2.SetRole(SessionRole.Watch);
                _hub.Sessions.Add(busy2);
                busy2.Start(new FrameworkSize(1280, 720));
                bool three = await Eventually(() => busy2.Phase == SessionPhase.Streaming && controller.ViewerCount == 3, 6000);
                Ok(three, $"a second watcher joins, viewer count {controller.ViewerCount}");
                Ok(await Eventually(() => HasText(view, "3 人观看"), 1600), "session strip shows the number of viewers");
                await busy2.CloseAsync();
                await busyController.CloseAsync();
                await Task.Delay(200);
                Ok(controller.ViewerCount == 1, $"closing watchers leaves viewer count {controller.ViewerCount}");
            }
            finally { DemoSession.Input -= sink; }
        }

        // privacy: host-side Ctrl+Alt+P lifts the covers
        controller.SetPrivacy(true); await Task.Delay(100);
        Ok(HostPrivacy.On, "viewer privacy screen turns the host privacy gate on");
        _main.FirePrivacyHotkey(); await Task.Delay(100);
        Ok(!HostPrivacy.On, "Ctrl+Alt+P on the host ends the privacy screen");

        // boss key hides and restores this session window
        view.FireShortcut("boss"); await Task.Delay(150);
        Ok(!view.Chrome.App.IsVisible, "boss key hides the session window");
        view.FireShortcut("boss");
        bool backAgain = await Eventually(() => view.Chrome.App.IsVisible, 2000);
        Ok(backAgain, "boss key brings the same window back");

        view.FireShortcut("end");
        bool closed = await Eventually(() => _main.Session == null, 5000);
        Ok(closed, "断开连接 shortcut ends the session and returns to the devices page");
        if (closed) await Task.WhenAny(_main.Closing, Task.Delay(5000));

        // host notice with a single disconnect click
        var demoNode = _hub.Parts.Node as DemoNode;
        if (demoNode != null)
        {
            _hub.Store.Value.Shortcuts.Clear();
            _hub.SaveSettings();
            demoNode.SimulateViewer("小米手机");
            Ok(await Eventually(() => _hub.Node.Host.Phase == HostPhase.Active, 1200), "demo host becomes Active for a viewer");
            bool notice = await Eventually(() => HasText(_main.View, "正在控制这台电脑"), 1500);
            Ok(notice, "host control notice appears while somebody controls this computer");
            var disconnect = Tree(_main.View).OfType<Button>().FirstOrDefault(b => Ancestor<NoticeBar>(b) != null && (b.Content as string) == "断开");
            Ok(disconnect != null, "host notice has a one-click 断开 button");
            if (disconnect != null)
            {
                new ButtonAutomationPeer(disconnect).Invoke();
                Ok(await Eventually(() => _hub.Node.Host.Phase == HostPhase.Listening, 2000), "one click on the host notice disconnects the viewer");
            }
        }
    }

    // ------------------------------------------------------------------ measurements

    private async Task PerfAsync()
    {
        string raw = _options.Test ?? "";
        var modes = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool all = modes.Length == 0 || modes.Contains("perf") || modes.Contains("all");
        if (all || modes.Contains("perf-start")) await PerfStartAsync();
        if (all || modes.Contains("perf-cpu")) await PerfCpuAsync();
        if (all || modes.Contains("perf-memory")) await PerfMemoryAsync();
    }

    private async Task PerfShowAsync()
    {
        _hub.Settings.Theme = Theme;
        _hub.SaveSettings();
        var size = _options.Size ?? (1080, 720);
        _main.Chrome.SizeToExact(size.W, size.H);
        var harness = new Harness(_hub, _main, _options);
        await harness.Prepare("devices");
    }

    /// <summary>Time from process entry to the first live picture and to the first remote frame.</summary>
    private async Task PerfStartAsync()
    {
        await _hub.Node.StartAsync();
        var harness = new Harness(_hub, _main, _options);
        double? firstOwn = null;
        Task prep = harness.Prepare("devices");
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 9000)
        {
            if (_main.Devices.Me.Screen.Picture != null)
            {
                firstOwn = Stopwatch.GetElapsedTime(Program.StartTicks).TotalMilliseconds;
                break;
            }
            await Task.Delay(10);
        }
        await prep;
        Ok(firstOwn.HasValue, $"perf start to first live picture {firstOwn:0} ms from process entry");
        double connectedAt = Stopwatch.GetElapsedTime(Program.StartTicks).TotalMilliseconds;
        _main.Connect("LM-DEM0-4K7Q", StreamMode.Mirror, _main.Devices.ScreenOf("LM-DEM0-4K7Q"));
        var view = _main.Session;
        if (view == null) { Line("perf start: no session view", true); return; }
        view.KeepSize = true;
        double? firstFrame = null;
        watch.Restart();
        while (watch.ElapsedMilliseconds < 8000)
        {
            if (view.Controller.Phase == SessionPhase.Streaming && view.Surface.Visibility == Visibility.Visible)
            {
                firstFrame = Stopwatch.GetElapsedTime(Program.StartTicks).TotalMilliseconds;
                break;
            }
            await Task.Delay(8);
        }
        Ok(firstFrame.HasValue, $"perf start to first remote frame {firstFrame:0} ms from process entry; connect at {connectedAt:0} ms, connect to frame {firstFrame - connectedAt:0} ms");
        view.RequestClose();
        await Eventually(() => _main.Session == null, 4000);
    }

    private async Task PerfCpuAsync()
    {
        await _hub.Node.StartAsync();
        await PerfShowAsync();
        await Task.Delay(1200);
        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        TimeSpan cpu0 = proc.TotalProcessorTime;
        var wall = Stopwatch.StartNew();
        await Task.Delay(30000);
        wall.Stop();
        proc.Refresh();
        TimeSpan cpu = proc.TotalProcessorTime - cpu0;
        double pct = cpu.TotalMilliseconds / wall.Elapsed.TotalMilliseconds * 100;
        Line($"perf idle CPU cpu-time={cpu.TotalMilliseconds:0} ms wall={wall.Elapsed.TotalSeconds:0.00} s = {pct:0.00}% of one core; working set={proc.WorkingSet64 / 1048576.0:0.0} MB threads={proc.Threads.Count}");
        Ok(pct < 1.0, $"idle CPU while the window is open is below 1% of one core ({pct:0.00}%)");
    }

    private async Task PerfMemoryAsync()
    {
        await _hub.Node.StartAsync();
        await PerfShowAsync();
        await Task.Delay(600);
        using var proc = Process.GetCurrentProcess();
        static void FullCollect()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        FullCollect();
        await Task.Delay(500);
        proc.Refresh();
        long ws0 = proc.WorkingSet64, priv0 = proc.PrivateMemorySize64;
        long managed0 = GC.GetTotalMemory(true);
        Metric("demo memory baseline", proc);
        int cycles = int.TryParse(Environment.GetEnvironmentVariable("LUMIO_DEMO_CYCLES"), out int wanted) ? wanted : 30;
        int done = 0;
        for (int i = 1; i <= cycles; i++)
        {
            _main.Connect("LM-DEM0-4K7Q", StreamMode.Mirror, _main.Devices.ScreenOf("LM-DEM0-4K7Q"));
            var view = _main.Session;
            if (view == null) { Line($"perf memory cycle {i}: no session view", true); break; }
            view.KeepSize = true;
            bool streaming = await Eventually(() => view.Controller.Phase == SessionPhase.Streaming, 6000);
            bool frame = streaming && await Eventually(() => view.Surface.Visibility == Visibility.Visible, 3500);
            if (!streaming || !frame) Line($"perf memory cycle {i}: streaming={streaming} firstFrame={frame}", true);
            await Task.Delay(450);
            view.RequestClose();
            bool closed = await Eventually(() => _main.Session == null, 5000);
            if (!closed) { Line($"perf memory cycle {i}: close timed out", true); break; }
            done++;
            await Task.WhenAny(_main.Closing, Task.Delay(5000));
            await Task.Delay(500);
            FullCollect();
            await Task.Delay(250);
            proc.Refresh();
            Line($"perf memory cycle {i}: streaming={streaming} frame={frame} closeDone={_main.Closing.IsCompleted} workingSet={proc.WorkingSet64 / 1048576.0:0.0} MB private={proc.PrivateMemorySize64 / 1048576.0:0.0} MB");
            Metric($"demo memory cycle {i:00} closeDone={_main.Closing.IsCompleted}", proc);
        }
        await Eventually(() => _hub.Sessions.Count == 0, 3000);
        FullCollect();
        await Task.Delay(800);
        proc.Refresh();
        long ws1 = proc.WorkingSet64, priv1 = proc.PrivateMemorySize64;
        long managed1 = GC.GetTotalMemory(true);
        Ok(done == cycles, $"opened and closed {done}/{cycles} demo sessions");
        Line($"perf memory working set before={ws0 / 1048576.0:0.0} MB after={ws1 / 1048576.0:0.0} MB delta={(ws1 - ws0) / 1048576.0:+0.0;-0.0} MB peak={proc.PeakWorkingSet64 / 1048576.0:0.0} MB");
        Line($"perf memory private bytes before={priv0 / 1048576.0:0.0} MB after={priv1 / 1048576.0:0.0} MB delta={(priv1 - priv0) / 1048576.0:+0.0;-0.0} MB");
        Line($"perf memory managed heap before={managed0 / 1048576.0:0.0} MB after={managed1 / 1048576.0:0.0} MB delta={(managed1 - managed0) / 1048576.0:+0.0;-0.0} MB");
        Metric("demo memory end", proc);
    }

    /// <summary>Holds a hotkey on its own thread, like another program would.</summary>
    private sealed class HotkeyHold : IDisposable
    {
        private readonly ManualResetEventSlim _stop = new(false);
        private readonly ManualResetEventSlim _ready = new(false);
        private readonly Thread _thread;
        private bool _held;
        public bool Held { get { _ready.Wait(1500); return _held; } }

        public HotkeyHold(uint mods, uint vk)
        {
            _thread = new Thread(() =>
            {
                _held = Native.RegisterHotKey(0, 0x7F01, mods | Shortcuts.NoRepeat, vk);
                _ready.Set();
                _stop.Wait(5000);
                if (_held) Native.UnregisterHotKey(0, 0x7F01);
            }) { IsBackground = true };
            _thread.Start();
        }

        public void Dispose()
        {
            _stop.Set();
            _thread.Join(1500);
            _stop.Dispose();
            _ready.Dispose();
        }
    }
}
