using System.Text.Json;
using Lumio.Core;

namespace Lumio.App.Services;

public sealed record Placement(int X, int Y, int Width, int Height, bool Maximized);

public sealed record TransferRecord(string Name, string Device, string? DeviceId, long Size, bool Incoming, string? Error, string? Path, string? Source, DateTimeOffset At, bool Canceled = false);

/// <summary>What the window remembers by itself. Settings that change behaviour live in LumioSettings.</summary>
public sealed class UiState
{
    public Placement? Main { get; set; }
    /// <summary>Last place of a session window, by device id.</summary>
    public Dictionary<string, Placement> Sessions { get; set; } = [];
    /// <summary>Monitor (device name) last used for full screen, by device id.</summary>
    public Dictionary<string, string> FullScreenOn { get; set; } = [];
    public List<string> RecentAddresses { get; set; } = [];
    public List<TransferRecord> Transfers { get; set; } = [];
    public bool TrayHintShown { get; set; }
    public bool SessionsInOwnWindow { get; set; }
    public double Volume { get; set; } = 1;
    /// <summary>Picture values that were chosen during a session, by device id; other devices follow the general settings.</summary>
    public Dictionary<string, DevicePicture> Pictures { get; set; } = [];
    /// <summary>The notice in the corner stays as long as somebody uses this computer; otherwise it goes away after a few seconds.</summary>
    public bool KeepBadge { get; set; } = true;
    /// <summary>Combo text by action: release, fullscreen, mute, small, end, boss.</summary>
    public Dictionary<string, string> Shortcuts { get; set; } = [];
    /// <summary>Small window opacity from 0.3 to 1.</summary>
    public double SmallOpacity { get; set; } = 1;
    public Placement? SmallPlacement { get; set; }
    /// <summary>Phones, by device id, for which full control was switched on; it is started again with each session.</summary>
    public HashSet<string> FullControl { get; set; } = [];
    /// <summary>Address of the update feed; empty until the person sets one.</summary>
    public string UpdateFeed { get; set; } = "";
}

public sealed class UiStateStore
{
    private readonly string _file;
    private readonly Timer _save;
    private readonly object _gate = new();
    private string? _pending;
    public string Folder { get; }
    public UiState Value { get; }

    public UiStateStore(string folder)
    {
        Folder = folder;
        Directory.CreateDirectory(folder);
        _file = Path.Combine(folder, "ui.json");
        Value = Load();
        _save = new Timer(_ => Flush());
    }

    private UiState Load()
    {
        try
        {
            if (File.Exists(_file)) return JsonSerializer.Deserialize<UiState>(File.ReadAllText(_file)) ?? new();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { Log.Error("ui state unreadable, starting fresh", e); }
        return new();
    }

    /// <summary>Call on the UI thread after a change; the file is written a moment later.</summary>
    public void Touch()
    {
        string json = JsonSerializer.Serialize(Value, new JsonSerializerOptions { WriteIndented = true });
        lock (_gate) _pending = json;
        _save.Change(600, Timeout.Infinite);
    }

    public void Flush()
    {
        lock (_gate)
        {
            if (_pending == null) return;
            try
            {
                File.WriteAllText(_file + ".tmp", _pending);
                File.Move(_file + ".tmp", _file, true);
                _pending = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Error("ui state not saved", e); }
        }
    }
}

/// <summary>Last picture of each device, shown on its card. Kept on this computer only.</summary>
public sealed class ScreenStore(string folder)
{
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(folder, "screens")).FullName;
    public event Action<string>? Changed;

    private string FileOf(string id) => Path.Combine(_folder, string.Concat(id.Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_')) + ".png");

    public string? Find(string id) => File.Exists(FileOf(id)) ? FileOf(id) : null;

    public void Put(string id, byte[] png)
    {
        try { File.WriteAllBytes(FileOf(id), png); Changed?.Invoke(id); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Error("device picture not saved", e); }
    }

    public void Remove(string id)
    {
        try { File.Delete(FileOf(id)); Changed?.Invoke(id); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Error("device picture not removed", e); }
    }

    /// <summary>Width and height from the PNG header without decoding.</summary>
    public static (int W, int H)? SizeOf(string file)
    {
        Span<byte> b = stackalloc byte[24];
        using var f = File.OpenRead(file);
        if (f.ReadAtLeast(b, 24, false) < 24) return null;
        int w = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(b[16..]), h = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(b[20..]);
        return w > 0 && h > 0 ? (w, h) : null;
    }
}
