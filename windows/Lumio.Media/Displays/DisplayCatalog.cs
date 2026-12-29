using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lumio.Core;

namespace Lumio.Media;

/// <summary>One active display with everything Windows knows it by.</summary>
internal sealed record DisplayEntry(DisplayInfo Info, string GdiName, string DevicePath, long AdapterLuid, uint SourceId, uint TargetId)
{
    public bool IsParsec => DevicePath.Contains("PSCCDD", StringComparison.OrdinalIgnoreCase);
    public bool IsMttVdd => DevicePath.Contains("MTT", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Reads the display topology with QueryDisplayConfig.</summary>
internal static unsafe class DisplayCatalog
{
    public static List<DisplayEntry> Read()
    {
        using var dpi = new DpiScope();
        var result = new List<DisplayEntry>();
        if (!TryQuery(OnlyActive, out var paths, out var modes)) return result;
        var number = 0;
        foreach (var path in paths)
        {
            var source = new SourceName { Header = Header(1, sizeof(SourceName), path.SourceAdapter, path.SourceId) };
            if (DisplayConfigGetDeviceInfo(&source) != 0) continue;
            var gdi = new string(source.Name).TrimEnd('\0');
            if (result.Exists(e => e.GdiName == gdi)) continue; // the second target of a cloned desktop

            var target = new TargetName { Header = Header(2, sizeof(TargetName), path.TargetAdapter, path.TargetId) };
            var known = DisplayConfigGetDeviceInfo(&target) == 0;
            var devicePath = known ? new string(target.DevicePath) : gdi;
            var friendly = known ? new string(target.Friendly).Trim() : "";
            var adapter = new AdapterName { Header = Header(4, sizeof(AdapterName), path.TargetAdapter, 0) };
            var adapterPath = DisplayConfigGetDeviceInfo(&adapter) == 0 ? new string(adapter.Path) : "";

            int left = 0, top = 0, width = 0, height = 0;
            var mode = NewDevMode();
            if (EnumDisplaySettingsExW(gdi, -1, ref mode, 0))
                (left, top, width, height) = (mode.X, mode.Y, (int)mode.Width, (int)mode.Height);
            else if (path.SourceMode < modes.Length)
            {
                var m = modes[path.SourceMode];
                (left, top, width, height) = (m.X, m.Y, m.Width, m.Height);
            }

            if (width <= 0 || height <= 0) continue;
            var hz = path.RefreshDenominator == 0 ? (int)mode.Frequency : (int)Math.Round((double)path.RefreshNumerator / path.RefreshDenominator);
            // Real monitors hang off a PCI adapter; indirect display drivers are enumerated by software.
            var isVirtual = adapterPath.StartsWith(@"\\?\ROOT#", StringComparison.OrdinalIgnoreCase)
                || adapterPath.StartsWith(@"\\?\SWD#", StringComparison.OrdinalIgnoreCase)
                || devicePath.Contains("PSCCDD", StringComparison.OrdinalIgnoreCase);
            number++;
            if (isVirtual) friendly = "虚拟显示器";
            else if (friendly.Length == 0) friendly = path.OutputTechnology is 0x80000000 or 6 or 11 or 13 ? "内置显示屏" : $"显示器 {number}";
            var info = new DisplayInfo(MakeId(devicePath), friendly, width, height, Math.Max(1, hz), left == 0 && top == 0, isVirtual) { Left = left, Top = top };
            result.Add(new DisplayEntry(info, gdi, devicePath, path.SourceAdapter, path.SourceId, path.TargetId));
        }

        result.Sort((a, b) => a.Info.Primary != b.Info.Primary ? (a.Info.Primary ? -1 : 1) : a.Info.Left != b.Info.Left ? a.Info.Left.CompareTo(b.Info.Left) : a.Info.Top.CompareTo(b.Info.Top));
        return result;
    }

    public static DisplayEntry? Find(DisplayInfo display)
    {
        var all = Read();
        return all.Find(e => e.Info.Id == display.Id);
    }

    private static string MakeId(string devicePath) =>
        "d" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(devicePath.ToLowerInvariant())), 0, 4).ToLowerInvariant();

    public static bool HdrOn(string gdiName)
    {
        var e = Read().Find(x => x.GdiName == gdiName);
        if (e == null) return false;
        var info = new ColourInfo { Header = Header(9, sizeof(ColourInfo), e.AdapterLuid, e.TargetId) };
        return DisplayConfigGetDeviceInfo(&info) == 0 && (info.Value & 2) != 0;
    }

    /// <summary>scRGB value of SDR white (1.0 = 80 nits).</summary>
    public static float SdrWhite(string gdiName)
    {
        var e = Read().Find(x => x.GdiName == gdiName);
        if (e == null) return 1;
        var info = new WhiteLevel { Header = Header(11, sizeof(WhiteLevel), e.AdapterLuid, e.TargetId) };
        return DisplayConfigGetDeviceInfo(&info) == 0 && info.Level > 0 ? info.Level / 1000f : 1;
    }

    // ---- layout ------------------------------------------------------------------------------

    internal sealed record Layout(PathInfo[] Paths, ModeInfo[] Modes, List<(string Path, int X, int Y, int Width, int Height)> Summary);

    public static Layout? SaveLayout() =>
        TryQuery(OnlyActive, out var paths, out var modes) ? new Layout(paths, modes, Summarise()) : null;

    // ---- layout on disk ------------------------------------------------------------------------

    private sealed class StoredDisplay
    {
        public string Path { get; set; } = "";
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    private sealed class StoredLayout
    {
        public int Owner { get; set; }
        public PathInfo[]? Paths { get; set; }
        public ModeInfo[]? Modes { get; set; }
        public List<StoredDisplay>? Summary { get; set; }
    }

    private static string LayoutFile => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lumio", "display-layout.json");
    internal static string LayoutFilePath => LayoutFile;
    internal static bool LayoutFileExists => File.Exists(LayoutFile);
    // The topology structs keep their values in public fields, not properties.
    private static readonly JsonSerializerOptions LayoutJson = new() { IncludeFields = true };

    /// <summary>Writes the layout to disk before the topology is touched, so that a later run can put it back after a crash.</summary>
    public static void SaveLayoutFile(Layout layout)
    {
        var file = LayoutFile;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        var saved = new StoredLayout
        {
            Owner = Environment.ProcessId,
            Paths = layout.Paths,
            Modes = layout.Modes,
            Summary = layout.Summary.ConvertAll(e => new StoredDisplay { Path = e.Path, X = e.X, Y = e.Y, Width = e.Width, Height = e.Height })
        };
        var temp = file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(saved, LayoutJson));
        File.Move(temp, file, true);
    }

    /// <summary>Reads the layout file back exactly as it was written, whoever its owner is (null when there is no usable file).</summary>
    internal static (int Owner, Layout Layout)? ReadLayoutFile()
    {
        var file = LayoutFile;
        try
        {
            if (!File.Exists(file)) return null;
            var saved = JsonSerializer.Deserialize<StoredLayout>(File.ReadAllText(file), LayoutJson);
            if (saved?.Paths == null || saved.Modes == null || saved.Summary == null || saved.Summary.Count == 0)
            {
                MediaLog.Warn($"Saved display layout is incomplete: {file}");
                return null;
            }

            return (saved.Owner, new Layout(saved.Paths, saved.Modes, saved.Summary.ConvertAll(e => (e.Path, e.X, e.Y, e.Width, e.Height))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            MediaLog.Warn("Saved display layout", ex);
            return null;
        }
    }

    /// <summary>The layout saved by a run that is no longer alive, or null when there is nothing to restore or its owner still runs.</summary>
    public static Layout? LoadSavedLayout()
    {
        if (ReadLayoutFile() is not { } saved) return null;
        return OwnerAlive(saved.Owner) ? null : saved.Layout;
    }

    public static void DeleteSavedLayout()
    {
        try { File.Delete(LayoutFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MediaLog.Warn("Saved display layout", ex); }
    }

    private static bool OwnerAlive(int id)
    {
        if (id <= 0) return false;
        if (id == Environment.ProcessId) return true;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(id);
            return process.ProcessName.StartsWith("Lumio", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; } // that process is gone
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>Puts displays back where they were, if they are not there already.</summary>
    public static bool RestoreLayout(Layout layout)
    {
        if (Summarise().SequenceEqual(layout.Summary)) return true;
        fixed (PathInfo* p = layout.Paths)
        fixed (ModeInfo* m = layout.Modes)
        {
            const uint supplied = 0x20, apply = 0x80, allowChanges = 0x400;
            var r = SetDisplayConfig((uint)layout.Paths.Length, p, (uint)layout.Modes.Length, m, supplied | apply | allowChanges);
            if (r != 0) MediaLog.Warn($"Display layout not restored: error {r}");
            return r == 0;
        }
    }

    private static List<(string, int, int, int, int)> Summarise() =>
        Read().ConvertAll(e => (e.DevicePath, e.Info.Left, e.Info.Top, e.Info.Width, e.Info.Height));

    /// <summary>Turns a display that is connected but not in use into an extension of the desktop.</summary>
    public static void Extend()
    {
        var r = SetDisplayConfig(0, null, 0, null, 0x4 /* extend */ | 0x80 /* apply */);
        if (r != 0) MediaLog.Warn($"Extending the desktop failed: error {r}");
    }

    public static (int Width, int Height, int Hz) SetClosestMode(string gdiName, int width, int height, int hz, int left, int top)
    {
        var best = NewDevMode();
        var bestCost = double.MaxValue;
        var mode = NewDevMode();
        for (var i = 0; EnumDisplaySettingsExW(gdiName, i, ref mode, 0); i++)
        {
            if (mode.Width == 0 || mode.Height == 0) continue;
            // Shape matters most, then size, then refresh rate.
            var cost = Math.Abs(Math.Log((double)mode.Width / mode.Height * height / width)) * 8
                + Math.Abs(Math.Log((double)mode.Width * mode.Height / ((double)width * height))) * 2
                + Math.Abs(Math.Log(Math.Max(1.0, mode.Frequency) / hz)) * 0.5 + (mode.BitsPerPixel == 32 ? 0 : 100);
            if (cost >= bestCost) continue;
            (best, bestCost) = (mode, cost);
        }

        if (bestCost == double.MaxValue) throw new InvalidOperationException("虚拟显示器没有可用的分辨率");
        best.X = left;
        best.Y = top;
        best.Fields = 0x20 | 0x40000 | 0x80000 | 0x100000 | 0x400000; // position, bits, width, height, frequency
        var r = ChangeDisplaySettingsExW(gdiName, ref best, 0, 0, 0);
        if (r != 0) MediaLog.Warn($"Mode {best.Width}x{best.Height}@{best.Frequency} was not accepted: {r}");
        return ((int)best.Width, (int)best.Height, (int)best.Frequency);
    }

    // ---- interop -----------------------------------------------------------------------------

    private const uint OnlyActive = 2;

    private static bool TryQuery(uint flags, out PathInfo[] paths, out ModeInfo[] modes)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            uint pathCount, modeCount;
            if (GetDisplayConfigBufferSizes(flags, &pathCount, &modeCount) != 0) break;
            paths = new PathInfo[Math.Max(1, pathCount)];
            modes = new ModeInfo[Math.Max(1, modeCount)];
            int r;
            fixed (PathInfo* p = paths)
            fixed (ModeInfo* m = modes)
                r = QueryDisplayConfig(flags, &pathCount, p, &modeCount, m, null);
            if (r == 122) continue; // changed between the two calls
            if (r != 0)
            {
                MediaLog.Debug($"QueryDisplayConfig failed: {r}");
                break;
            }

            Array.Resize(ref paths, (int)pathCount);
            Array.Resize(ref modes, (int)modeCount);
            return true;
        }

        paths = [];
        modes = [];
        return false;
    }

    private static InfoHeader Header(uint type, int size, long adapter, uint id) => new() { Type = type, Size = (uint)size, Adapter = adapter, Id = id };

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct PathInfo
    {
        public long SourceAdapter; public uint SourceId, SourceMode, SourceStatus;
        public long TargetAdapter; public uint TargetId, TargetMode, OutputTechnology, Rotation, Scaling;
        public uint RefreshNumerator, RefreshDenominator, ScanLine; public int Available; public uint TargetStatus;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    internal struct ModeInfo
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(4)] public uint Id;
        [FieldOffset(8)] public long Adapter;
        [FieldOffset(16)] public int Width;
        [FieldOffset(20)] public int Height;
        [FieldOffset(24)] public uint PixelFormat;
        [FieldOffset(28)] public int X;
        [FieldOffset(32)] public int Y;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct InfoHeader { public uint Type, Size; public long Adapter; public uint Id; }
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct SourceName { public InfoHeader Header; public fixed char Name[32]; }
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TargetName
    {
        public InfoHeader Header; public uint Flags, Technology; public ushort Maker, Product; public uint Connector;
        public fixed char Friendly[64]; public fixed char DevicePath[128];
    }
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct AdapterName { public InfoHeader Header; public fixed char Path[128]; }
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ColourInfo { public InfoHeader Header; public uint Value, Encoding, Bits; }
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct WhiteLevel { public InfoHeader Header; public uint Level; }

    [StructLayout(LayoutKind.Explicit, Size = 220)]
    internal struct DevMode
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(72)] public uint Fields;
        [FieldOffset(76)] public int X;
        [FieldOffset(80)] public int Y;
        [FieldOffset(168)] public uint BitsPerPixel;
        [FieldOffset(172)] public uint Width;
        [FieldOffset(176)] public uint Height;
        [FieldOffset(184)] public uint Frequency;
    }

    private static DevMode NewDevMode() => new() { Size = 220 };

    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, uint* paths, uint* modes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, uint* pathCount, PathInfo* paths, uint* modeCount, ModeInfo* modes, uint* topology);
    [DllImport("user32.dll")] private static extern int SetDisplayConfig(uint pathCount, PathInfo* paths, uint modeCount, ModeInfo* modes, uint flags);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(void* packet);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettingsExW(string device, int index, ref DevMode mode, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int ChangeDisplaySettingsExW(string device, ref DevMode mode, nint window, uint flags, nint param);
}
