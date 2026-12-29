using Lumio.Core;
using Lumio.Media;

namespace Lumio.Bench;

/// <summary>
/// Checks the bookkeeping of <see cref="DisplayService"/> without creating a real display: a fake driver and a fake
/// topology writer stand in for the machine. Up to three virtual displays exist side by side, every lease removes
/// only its own display, and the layout saved before the first change is put back after a crash.
/// </summary>
internal static class DisplayBookkeepingCommand
{
    private sealed record Result(bool Ok, List<string> Failures, object Report) : IChecked;

    public static object Run(Options o)
    {
        var failures = new List<string>();
        var report = new Dictionary<string, object?>();
        try { Leases(failures, report, parsec: false); } catch (Exception ex) { failures.Add("MttVDD bookkeeping: " + ex); }
        try { Leases(failures, report, parsec: true); } catch (Exception ex) { failures.Add("Parsec bookkeeping: " + ex); }
        try { Crash(failures, report); } catch (Exception ex) { failures.Add("crash recovery: " + ex); }
        try { LayoutFile(failures, report); } catch (Exception ex) { failures.Add("layout file: " + ex); }
        return new Result(failures.Count == 0, failures, report);
    }

    private static void Check(List<string> failures, bool condition, string message)
    {
        if (!condition) failures.Add(message);
    }

    /// <summary>
    /// Round trip of the layout file for the layout the displays really have right now: written, read back, compared
    /// field by field and deleted again. Only reading and this one file under the user's own data are involved;
    /// nothing is changed on the displays.
    /// </summary>
    private static void LayoutFile(List<string> failures, Dictionary<string, object?> report)
    {
        const string where = "layout file";
        if (DisplayCatalog.LayoutFileExists)
        {
            failures.Add($"{where}: {DisplayCatalog.LayoutFilePath} already exists, the self-test would overwrite it");
            return;
        }

        var before = DisplayCatalog.Read();
        var layout = DisplayCatalog.SaveLayout();
        if (layout == null)
        {
            failures.Add($"{where}: the present layout could not be read");
            return;
        }

        long bytes = 0;
        try
        {
            DisplayCatalog.SaveLayoutFile(layout);
            Check(failures, DisplayCatalog.LayoutFileExists, $"{where}: the file was not created");
            bytes = new FileInfo(DisplayCatalog.LayoutFilePath).Length;
            var stored = DisplayCatalog.ReadLayoutFile();
            Check(failures, stored != null, $"{where}: the file could not be read back");
            var back = stored?.Layout;
            Check(failures, stored?.Owner == Environment.ProcessId, $"{where}: the owner recorded is not this process");
            // Compared field by field: the native mode records are fixed-size blocks with unused tail bytes that mean nothing.
            var samePaths = back != null && back.Paths.Length == layout.Paths.Length;
            for (var i = 0; samePaths && i < layout.Paths.Length; i++)
            {
                var a = layout.Paths[i];
                var b = back!.Paths[i];
                samePaths = a.SourceAdapter == b.SourceAdapter && a.SourceId == b.SourceId && a.SourceMode == b.SourceMode && a.SourceStatus == b.SourceStatus &&
                    a.TargetAdapter == b.TargetAdapter && a.TargetId == b.TargetId && a.TargetMode == b.TargetMode && a.OutputTechnology == b.OutputTechnology &&
                    a.Rotation == b.Rotation && a.Scaling == b.Scaling && a.RefreshNumerator == b.RefreshNumerator && a.RefreshDenominator == b.RefreshDenominator &&
                    a.ScanLine == b.ScanLine && a.Available == b.Available && a.TargetStatus == b.TargetStatus && a.Flags == b.Flags;
            }
            Check(failures, samePaths, $"{where}: the {layout.Paths.Length} display paths did not come back the same");
            var sameModes = back != null && back.Modes.Length == layout.Modes.Length;
            for (var i = 0; sameModes && i < layout.Modes.Length; i++)
            {
                var a = layout.Modes[i];
                var b = back!.Modes[i];
                sameModes = a.Type == b.Type && a.Id == b.Id && a.Adapter == b.Adapter && a.Width == b.Width && a.Height == b.Height &&
                    a.PixelFormat == b.PixelFormat && a.X == b.X && a.Y == b.Y;
            }
            Check(failures, sameModes, $"{where}: the {layout.Modes.Length} display modes did not come back the same");
            Check(failures, back != null && back.Summary.Count == layout.Summary.Count && back.Summary.SequenceEqual(layout.Summary),
                $"{where}: the summary of {layout.Summary.Count} displays did not come back the same");
            Check(failures, DisplayCatalog.LoadSavedLayout() == null, $"{where}: the file of a running owner was offered for recovery");

            var after = DisplayCatalog.Read();
            var unchanged = after.Count == before.Count;
            for (var i = 0; unchanged && i < after.Count; i++)
                unchanged = after[i].Info.Id == before[i].Info.Id && after[i].Info.Left == before[i].Info.Left && after[i].Info.Top == before[i].Info.Top &&
                    after[i].Info.Width == before[i].Info.Width && after[i].Info.Height == before[i].Info.Height && after[i].Info.Primary == before[i].Info.Primary;
            Check(failures, unchanged, $"{where}: the displays are not as they were before the self-test");

            report["layoutFile"] = new
            {
                file = DisplayCatalog.LayoutFilePath, bytes, paths = layout.Paths.Length, modes = layout.Modes.Length, displays = layout.Summary.Count,
                summary = layout.Summary.Select(s => new { device = s.Path, x = s.X, y = s.Y, width = s.Width, height = s.Height }).ToArray(),
                ownerIsThisProcess = stored?.Owner == Environment.ProcessId, displaysUnchanged = unchanged
            };
        }
        finally
        {
            DisplayCatalog.DeleteSavedLayout();
        }

        Check(failures, !DisplayCatalog.LayoutFileExists, $"{where}: the file was still there after deleting it");
        report["layoutFileDeleted"] = !DisplayCatalog.LayoutFileExists;
    }

    private static void Leases(List<string> failures, Dictionary<string, object?> report, bool parsec)
    {
        var mode = parsec ? "Parsec" : "MttVDD";
        var world = new FakeWorld { Parsec = parsec };
        world.Displays.Add(Entry(0, 0, 0, 2560, 1440, false));
        using var service = new DisplayService(new FakeBackend(world));
        var original = world.Summary();

        var lease1 = service.CreateVirtualAsync(1920, 1080, 60, CancellationToken.None).GetAwaiter().GetResult();
        Check(failures, world.Displays.Count == 2, $"{mode}: one lease should make two displays, got {world.Displays.Count}");
        Check(failures, world.LeaseIds.Count == 1, $"{mode}: the first display should have one lease record, got {world.LeaseIds.Count}");
        Check(failures, lease1.Display.Virtual && lease1.Display.Width == 1920 && lease1.Display.Height == 1080, $"{mode}: first lease has the wrong display {lease1.Display}");
        Check(failures, world.SavedOnDisk != null && world.SavedOnDisk.Summary.SequenceEqual(original), $"{mode}: the layout before the first change was not saved");
        var saveFile = world.Log.IndexOf("save-file");
        var firstAdd = world.Log.FindIndex(x => x.StartsWith("add ", StringComparison.Ordinal));
        Check(failures, saveFile >= 0 && firstAdd > saveFile, $"{mode}: the layout was not written to disk before the first change");

        var lease2 = service.CreateVirtualAsync(1600, 900, 60, CancellationToken.None).GetAwaiter().GetResult();
        var lease3 = service.CreateVirtualAsync(1280, 720, 60, CancellationToken.None).GetAwaiter().GetResult();
        Check(failures, world.Displays.Count == 4 && world.LeaseIds.Count == 3, $"{mode}: three leases should give four displays and three lease records, got {world.Displays.Count}/{world.LeaseIds.Count}");
        Check(failures, world.LeaseIds.Distinct().Count() == 3, $"{mode}: the lease records are not distinct: {string.Join(',', world.LeaseIds)}");
        Check(failures, world.Displays.Count(d => d.Info.Virtual) == 3, $"{mode}: expected three virtual displays");
        Check(failures, world.SavedOnDisk != null && world.SavedOnDisk.Summary.Count == original.Count && world.Log.Count(x => x == "save-file") == 1, $"{mode}: a later lease overwrote the saved original layout");
        Check(failures, world.Restored.Count == 0, $"{mode}: the layout was restored while virtual displays were still alive");

        var refused = false;
        try { service.CreateVirtualAsync(1280, 720, 60, CancellationToken.None).GetAwaiter().GetResult(); }
        catch (InvalidOperationException) { refused = true; }
        Check(failures, refused, $"{mode}: a fourth virtual display was granted");
        Check(failures, world.Displays.Count == 4 && world.LeaseIds.Count == 3, $"{mode}: a refused fourth lease changed the world");

        var secondVirtual = world.Displays.Find(d => d.Info.Id == lease2.Display.Id);
        Check(failures, secondVirtual != null, $"{mode}: the second lease does not know its display");
        lease2.Dispose();
        Check(failures, world.Displays.Count == 3 && world.LeaseIds.Count == 2, $"{mode}: disposing one lease should remove exactly one display, got {world.Displays.Count}/{world.LeaseIds.Count}");
        Check(failures, world.Displays.Find(d => d.Info.Id == lease2.Display.Id) == null, $"{mode}: the second display is still there after its lease was disposed");
        Check(failures, world.Displays.Exists(d => d.Info.Id == lease1.Display.Id) && world.Displays.Exists(d => d.Info.Id == lease3.Display.Id), $"{mode}: disposing the second lease removed another display");
        Check(failures, world.SavedOnDisk != null && world.Restored.Count == 0, $"{mode}: the layout was restored while two virtual displays were still alive");
        lease2.Dispose();
        Check(failures, world.Displays.Count == 3 && world.LeaseIds.Count == 2 && world.Restored.Count == 0, $"{mode}: the second Dispose changed something");

        var lease4 = service.CreateVirtualAsync(1920, 1080, 60, CancellationToken.None).GetAwaiter().GetResult();
        Check(failures, world.Displays.Count == 4 && world.LeaseIds.Count == 3, $"{mode}: a lease after one was disposed should again give three virtual displays");
        Check(failures, world.Log.Count(x => x == "save-file") == 1 && world.SavedOnDisk != null && world.SavedOnDisk.Summary.SequenceEqual(original), $"{mode}: the saved original layout changed when a display was replaced");

        lease1.Dispose();
        lease3.Dispose();
        Check(failures, world.Displays.Count == 2 && world.Restored.Count == 0, $"{mode}: the layout was restored before the last lease was disposed");
        lease4.Dispose();
        Check(failures, world.Displays.Count == 1 && world.LeaseIds.Count == 0, $"{mode}: all leases disposed should leave only the original display, got {world.Displays.Count}");
        Check(failures, world.Restored.Count == 1 && world.Restored[0].Summary.SequenceEqual(original), $"{mode}: the original layout was not restored once after the last lease ({world.Restored.Count} restores)");
        Check(failures, world.SavedOnDisk == null, $"{mode}: the saved layout was left on disk after it was restored");
        Check(failures, world.Displays.SequenceEqual(world.Displays.OrderBy(d => d.Info.Left)), $"{mode}: displays are out of order");

        report[$"{mode}Leases"] = new
        {
            max = DisplayService.MaxVirtualDisplays, created = 4, atOnce = 3, refusedFourth = refused, restores = world.Restored.Count, log = world.Log
        };
    }

    private static void Crash(List<string> failures, Dictionary<string, object?> report)
    {
        var world = new FakeWorld();
        world.Displays.Add(Entry(0, 0, 0, 2560, 1440, false));
        world.Displays.Add(Entry(1, 2560, 0, 1920, 1080, false));
        var original = world.Summary();
        var first = new DisplayService(new FakeBackend(world));
        var lease = first.CreateVirtualAsync(1280, 720, 60, CancellationToken.None).GetAwaiter().GetResult();
        Check(failures, world.Displays.Count == 3 && world.LeaseIds.Count == 1, "crash: one virtual display should be there before the crash");
        Check(failures, world.SavedOnDisk != null && world.SavedOnDisk.Summary.SequenceEqual(original) && world.SavedOnDisk.Summary.Count == 2, "crash: the two-display layout was not saved before the first change");
        var saveFile = world.Log.IndexOf("save-file");
        var firstAdd = world.Log.FindIndex(x => x.StartsWith("add ", StringComparison.Ordinal));
        Check(failures, saveFile >= 0 && firstAdd > saveFile, "crash: the layout was not on disk before the display was added");

        // The process disappears without disposing the lease: its display and its saved layout stay behind.
        world.StaleLeaseIds.AddRange(world.LeaseIds);
        world.LeaseIds.Clear();
        Check(failures, world.Displays.Count == 3 && world.SavedOnDisk != null, "crash: the fake world lost what the crashed run left behind");

        var restarts = 0;
        using var second = new DisplayService(new FakeBackend(world));
        restarts = world.Restored.Count;
        second.Recovery?.GetAwaiter().GetResult();
        Check(failures, world.Displays.Count == 2 && world.Displays.All(d => !d.Info.Virtual), $"crash: the next start left a virtual display behind ({world.Displays.Count} displays)");
        Check(failures, world.StaleLeaseIds.Count == 0 && world.LeaseIds.Count == 0, "crash: the stale lease records were not cleaned up");
        Check(failures, world.Restored.Count == 1 && world.Restored[0].Summary.SequenceEqual(original), $"crash: the original layout was not written back ({world.Restored.Count} restores)");
        Check(failures, world.SavedOnDisk == null, "crash: the saved layout was left on disk after the restore");
        Check(failures, world.Summary().SequenceEqual(original), "crash: the world's layout does not match the original after the restore");
        var remove = world.Log.FindIndex(x => x == "remove-stale");
        var restore = world.Log.FindIndex(x => x == "restore");
        Check(failures, remove >= 0 && restore > remove, "crash: the layout was restored before the stale display was removed");

        report["crashRecovery"] = new { originalDisplays = original.Count, afterCrash = 3, restarted = restarts, restored = world.Restored.Count, savedFileLeft = world.SavedOnDisk != null, log = world.Log };
    }

    private static DisplayEntry Entry(int id, int x, int y, int w, int h, bool virt)
    {
        var info = new DisplayInfo("d" + id.ToString("x"), virt ? "虚拟显示器 " + id : "显示器 " + id, w, h, 60, id == 0, virt) { Left = x, Top = y };
        return new DisplayEntry(info, $@"\\.\DISPLAY{id + 1}", (virt ? @"\\?\ROOT#FAKE#" : @"\\?\DISPLAY#") + id, 0, (uint)id + 1, (uint)id + 1);
    }

    /// <summary>The machine as the fake sees it: the displays, the driver's lease records and the layout on disk.</summary>
    private sealed class FakeWorld
    {
        public readonly List<DisplayEntry> Displays = [];
        public readonly List<string> Log = [];
        public readonly List<DisplayCatalog.Layout> Restored = [];
        public readonly List<string> LeaseIds = [];
        public readonly List<string> StaleLeaseIds = [];
        public readonly Dictionary<string, string> LeaseDisplay = [];
        public bool Parsec;
        public DisplayCatalog.Layout? SavedOnDisk;
        private int _next = 10;

        public int NextId() => _next++;

        public List<(string Path, int X, int Y, int Width, int Height)> Summary() =>
            Displays.ConvertAll(d => (d.DevicePath, d.Info.Left, d.Info.Top, d.Info.Width, d.Info.Height));
    }

    private sealed class FakeBackend : IDisplayBackend
    {
        private readonly FakeWorld _w;

        public FakeBackend(FakeWorld world) => _w = world;

        public bool MttInstalled => !_w.Parsec;
        public bool ParsecInstalled => _w.Parsec;
        public bool HasStaleLease => _w.StaleLeaseIds.Count > 0;

        public DisplayCatalog.Layout? SaveLayout()
        {
            _w.Log.Add("save-layout");
            return new DisplayCatalog.Layout([], [], _w.Summary());
        }

        public void SaveLayoutFile(DisplayCatalog.Layout layout)
        {
            _w.Log.Add("save-file");
            _w.SavedOnDisk = layout;
        }

        public DisplayCatalog.Layout? LoadSavedLayout() => _w.SavedOnDisk;

        public void DeleteSavedLayout()
        {
            _w.Log.Add("delete-file");
            _w.SavedOnDisk = null;
        }

        public List<DisplayEntry> Read() => [.. _w.Displays];

        public bool RestoreLayout(DisplayCatalog.Layout layout)
        {
            _w.Log.Add("restore");
            _w.Restored.Add(layout);
            return true;
        }

        public void Extend() => _w.Log.Add("extend");

        public (int Width, int Height, int Hz) SetClosestMode(string gdiName, int width, int height, int hz, int left, int top)
        {
            var index = _w.Displays.FindIndex(d => d.GdiName == gdiName);
            if (index >= 0)
            {
                var d = _w.Displays[index];
                _w.Displays[index] = d with { Info = d.Info with { Width = width, Height = height, Hz = hz, Left = left, Top = top } };
            }
            _w.Log.Add($"mode {gdiName} {width}x{height}@{hz} at {left},{top}");
            return (width, height, hz);
        }

        public Task<IVirtualDisplay> AddVirtualAsync(string leaseId, int width, int height, int hz, CancellationToken ct)
        {
            var right = _w.Displays.Count == 0 ? 0 : _w.Displays.Max(d => d.Info.Left + d.Info.Width);
            var id = _w.NextId();
            var entry = Entry(id, right, 0, width, height, virt: true);
            _w.Displays.Add(entry);
            _w.LeaseIds.Add(leaseId);
            _w.LeaseDisplay[leaseId] = entry.Info.Id;
            _w.Log.Add($"add {leaseId} {entry.Info.Id}");
            return Task.FromResult<IVirtualDisplay>(new FakeDisplay(this, leaseId, _w.Parsec ? "Parsec" : "MttVDD"));
        }

        public Task RemoveStaleAsync(CancellationToken ct)
        {
            _w.Log.Add("remove-stale");
            // The driver drops every display of the crashed run at once: they all belong to it.
            _w.Displays.RemoveAll(d => d.Info.Virtual);
            _w.StaleLeaseIds.Clear();
            _w.LeaseDisplay.Clear();
            return Task.CompletedTask;
        }

        public void Remove(string leaseId)
        {
            _w.Log.Add($"remove {leaseId}");
            _w.LeaseIds.Remove(leaseId);
            if (_w.LeaseDisplay.Remove(leaseId, out var id)) _w.Displays.RemoveAll(d => d.Info.Id == id);
        }

        private sealed class FakeDisplay : IVirtualDisplay
        {
            private readonly FakeBackend _backend;
            private int _gone;

            public FakeDisplay(FakeBackend backend, string leaseId, string kind) => (_backend, LeaseId, Kind) = (backend, leaseId, kind);
            public string Kind { get; }
            public string LeaseId { get; }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _gone, 1) == 0) _backend.Remove(LeaseId);
            }
        }
    }
}
