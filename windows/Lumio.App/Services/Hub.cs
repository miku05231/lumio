using System.Collections.ObjectModel;
using System.Diagnostics;
using Lumio.Core;
using Microsoft.UI.Dispatching;

namespace Lumio.App.Services;

public enum TransferState { Waiting, Running, Done, Failed, Canceled }

/// <summary>One line of the files page. Changed is raised on the UI thread.</summary>
public sealed class Transfer
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _markBytes;
    private double _markTime;

    public string? NodeId;
    public required string Name { get; init; }
    public required string Device { get; init; }
    public string? DeviceId { get; init; }
    public string? Source { get; init; }
    public required bool Incoming { get; init; }
    public long Size, Done;
    public double BytesPerSecond;
    public TransferState State;
    public string? Error, Path;
    public DateTimeOffset At = DateTimeOffset.Now;
    public CancellationTokenSource? Cancel;
    public event Action? Changed;

    public double Part => Size <= 0 ? 0 : Math.Clamp(Done / (double)Size, 0, 1);
    public bool Live => State is TransferState.Waiting or TransferState.Running;

    public void Progress(long done, long size)
    {
        double now = _clock.Elapsed.TotalSeconds;
        if (now - _markTime > 0.5)
        {
            double v = (done - _markBytes) / (now - _markTime);
            BytesPerSecond = BytesPerSecond <= 0 ? v : BytesPerSecond * 0.6 + v * 0.4;
            (_markBytes, _markTime) = (done, now);
        }
        (Done, Size, State) = (done, size, TransferState.Running);
        Raise();
    }

    public void Raise() => Changed?.Invoke();
}

public enum NoticeKind { Info, Warning }
public sealed record Notice(string Text, NoticeKind Kind = NoticeKind.Info, string? Action = null, Action? Run = null, bool Keep = false);

/// <summary>State shared by all windows. Lives on the UI thread; node events are brought there.</summary>
public sealed class Hub : IAsyncDisposable
{
    private readonly DispatcherQueue _ui;
    public AppParts Parts { get; }
    public ILumioNode Node => Parts.Node;
    public LumioSettings Settings => Node.Settings;
    public UiStateStore Store { get; }
    public ScreenStore Screens { get; }
    public ObservableCollection<Transfer> Transfers { get; } = [];
    public List<SessionController> Sessions { get; } = [];

    public event Action? DevicesChanged, HostChanged, SettingsChanged, SessionsChanged;
    public event Action<PairingRequest>? PairingRequested;
    public event Action<Notice>? Noticed;

    public Hub(AppParts parts, string folder, DispatcherQueue ui)
    {
        (Parts, _ui) = (parts, ui);
        Store = new UiStateStore(folder);
        Screens = new ScreenStore(folder);
        foreach (var r in Store.Value.Transfers.Take(50))
            Transfers.Add(new Transfer
            {
                Name = r.Name, Device = r.Device, DeviceId = r.DeviceId, Source = r.Source, Incoming = r.Incoming, Size = r.Size, Done = r.Error == null && !r.Canceled ? r.Size : 0,
                // Older records know a cancelled transfer only by its text.
                State = r.Canceled || r.Error == "已取消" ? TransferState.Canceled : r.Error == null ? TransferState.Done : TransferState.Failed, Error = r.Canceled ? null : r.Error, Path = r.Path, At = r.At,
            });
        Node.DevicesChanged += () => Ui(() => DevicesChanged?.Invoke());
        Node.HostChanged += () => Ui(() => HostChanged?.Invoke());
        Node.PairingRequested += p => Ui(() => PairingRequested?.Invoke(p));
        Node.Notice += t => Ui(() => Say(t));
        Node.FileProgressed += p => Ui(() => OnFile(p));
    }

    public void Ui(Action a)
    {
        if (_ui.HasThreadAccess) a();
        else _ui.TryEnqueue(() => a());
    }

    /// <param name="keep">Still true later: shown again when no window could be seen now.</param>
    public void Say(string text, NoticeKind kind = NoticeKind.Info, string? action = null, Action? run = null, bool keep = false) => Noticed?.Invoke(new(text, kind, action, run, keep));

    /// <summary>Saves the settings and tells every view.</summary>
    public void SaveSettings()
    {
        Node.SaveSettings();
        SettingsChanged?.Invoke();
    }

    /// <summary>Runs something the user asked for; a failure becomes a notice and a log line.</summary>
    public async void Do(string failure, Func<Task> work)
    {
        try { await work(); }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log.Error(failure, e); Say($"{failure}：{e.Message}", NoticeKind.Warning); }
    }

    private readonly Dictionary<string, Task> _parting = [];
    /// <summary>A session with this device is ending.</summary>
    public void Parting(string device, Task ending) => _parting[device] = ending;
    /// <summary>Completes when no session with this device is ending any more. Never fails and never takes long.</summary>
    public async Task Parted(string device)
    {
        if (!_parting.TryGetValue(device, out var ending)) return;
        await Task.WhenAny(ending, Task.Delay(3000));
        if (ending.IsCompleted && _parting.GetValueOrDefault(device) == ending) _parting.Remove(device);
    }

    public RemoteDevice? Device(string id) => Node.Devices.FirstOrDefault(d => d.Id == id);
    public SessionController? SessionOf(string deviceId) => Sessions.FirstOrDefault(s => s.Device?.Id == deviceId);
    public void RaiseSessions() => SessionsChanged?.Invoke();

    public string DownloadFolder => Settings.DownloadFolder != "" ? Settings.DownloadFolder
        : Parts.Demo ? @"D:\示例\下载\Lumio"
        : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Lumio");

    // ---------------------------------------------------------------- files

    public void Send(RemoteDevice device, IReadOnlyList<string> paths)
    {
        var files = paths.Where(File.Exists).ToList();
        // Demo runs accept made-up names; real folders are not sent by the protocol.
        if (Parts.Demo) files = paths.ToList();
        else if (files.Count < paths.Count) Say("文件夹不能直接发送，已跳过", NoticeKind.Warning);
        if (files.Count == 0) return;
        var items = files.Select(p => new Transfer { Name = System.IO.Path.GetFileName(p), Device = device.Name, DeviceId = device.Id, Source = p, Incoming = false, Size = File.Exists(p) ? new FileInfo(p).Length : 0, Cancel = new() }).ToList();
        foreach (var t in Enumerable.Reverse(items)) Transfers.Insert(0, t);
        RunQueue(device.Id, items).Watch("send files");
    }

    private async Task RunQueue(string deviceId, List<Transfer> items)
    {
        foreach (var t in items)
        {
            if (t.State == TransferState.Canceled) continue;
            t.State = TransferState.Running;
            t.Raise();
            try
            {
                await Node.SendFilesAsync(deviceId, [t.Source!], t.Cancel!.Token);
                if (t.State == TransferState.Running) { t.Done = t.Size; t.State = TransferState.Done; t.Path ??= t.Source; }
            }
            catch (OperationCanceledException) { t.State = TransferState.Canceled; }
            catch (Exception e)
            {
                Log.Error("file not sent", e);
                t.State = TransferState.Failed;
                t.Error ??= e.Message;
                Say($"“{t.Name}”没有发送成功", NoticeKind.Warning);
            }
            t.Raise();
            Remember();
        }
        int ok = items.Count(t => t.State == TransferState.Done);
        if (ok > 0) Say(ok == 1 ? $"“{items.First(t => t.State == TransferState.Done).Name}”已送达{items[0].Device}" : $"{ok} 个文件已送达{items[0].Device}");
    }

    public void CancelTransfer(Transfer t)
    {
        if (t.State == TransferState.Waiting) { t.State = TransferState.Canceled; t.Raise(); Remember(); }
        t.Cancel?.Cancel();
    }

    public void Retry(Transfer t)
    {
        if (t.DeviceId == null || t.Source == null || Device(t.DeviceId) is not { } d) { Say("找不到原来的设备", NoticeKind.Warning); return; }
        Transfers.Remove(t);
        Send(d, [t.Source]);
    }

    public void ClearFinished()
    {
        foreach (var t in Transfers.Where(t => !t.Live).ToList()) Transfers.Remove(t);
        Remember();
    }

    private void OnFile(FileProgress p)
    {
        var t = Transfers.FirstOrDefault(x => x.NodeId == p.TransferId)
            ?? (p.Incoming ? null : Transfers.LastOrDefault(x => !x.Incoming && x.NodeId == null && x.State == TransferState.Running && x.Name == p.Name));
        if (t == null)
        {
            if (!p.Incoming) return;
            t = new Transfer { Name = p.Name, Device = "其他设备", Incoming = true, NodeId = p.TransferId, Size = p.Size };
            Transfers.Insert(0, t);
        }
        t.NodeId = p.TransferId;
        t.Path = p.Path ?? t.Path;
        if (p.Error != null) t.Error = p.Error;
        if (!p.Finished) { t.Progress(p.Done, p.Size); return; }
        t.Done = p.Done;
        if (p.Incoming)
        {
            t.State = p.Error == null ? TransferState.Done : TransferState.Failed;
            Remember();
            if (p.Error == null) Say($"收到“{p.Name}”", NoticeKind.Info, "打开文件夹", () => Reveal(t.Path));
            else Say($"“{p.Name}”没有收完：{p.Error}", NoticeKind.Warning);
        }
        t.Raise();
    }

    private void Remember()
    {
        Store.Value.Transfers = Transfers.Where(t => !t.Live).Take(50)
            .Select(t => new TransferRecord(t.Name, t.Device, t.DeviceId, t.Size, t.Incoming, t.State == TransferState.Failed ? t.Error ?? "没有完成" : null, t.Path, t.Source, t.At, t.State == TransferState.Canceled)).ToList();
        Store.Touch();
    }

    public void Reveal(string? path)
    {
        string target = path != null && File.Exists(path) ? $"/select,\"{path}\"" : $"\"{DownloadFolder}\"";
        try
        {
            if (!target.StartsWith('/')) Directory.CreateDirectory(DownloadFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", target) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException) { Log.Error("open folder", e); Say("打不开文件夹：" + e.Message, NoticeKind.Warning); }
    }

    private readonly List<Task> _saving = [];

    /// <summary>A recording is being completed; the program stays until that is done.</summary>
    public void Saving(Task task) { _saving.RemoveAll(t => t.IsCompleted); _saving.Add(task); }

    /// <summary>True while something is recorded or a recording is still being completed.</summary>
    public bool Recording => Sessions.Any(s => s.Recorder != null) || _saving.Any(t => !t.IsCompleted);

    public Task Saved => Task.WhenAll(_saving.ToArray());

    public async ValueTask DisposeAsync()
    {
        foreach (var s in Sessions.ToList()) await s.CloseAsync();
        // A session that was ended a moment ago, for example by closing the window, still keeps its last picture and says goodbye.
        await Task.WhenAny(Task.WhenAll(_parting.Values.ToList()), Task.Delay(2000));
        Store.Flush();
        await Node.DisposeAsync();
        Parts.Thumbnail.Dispose();
        Parts.Extra?.Dispose();
    }
}

public static class Units
{
    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.00} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes} B",
    };

    public static string Left(double seconds) => seconds switch
    {
        > 5400 => $"约 {seconds / 3600:0.0} 小时",
        > 90 => $"约 {Math.Round(seconds / 60)} 分钟",
        _ => $"约 {Math.Max(1, Math.Round(seconds))} 秒",
    };

    public static string Ago(DateTimeOffset t)
    {
        var d = DateTimeOffset.Now - t;
        if (d.TotalMinutes < 2) return "刚刚";
        if (d.TotalHours < 1) return $"{d.TotalMinutes:0} 分钟前";
        if (d.TotalDays < 1) return $"{d.TotalHours:0} 小时前";
        return d.TotalDays < 30 ? $"{d.TotalDays:0} 天前" : t.ToString("yyyy年M月d日");
    }

    public static string Codec(VideoCodec c) => c switch { VideoCodec.Av1 => "AV1", VideoCodec.Hevc => "HEVC", _ => "H.264" };
}
