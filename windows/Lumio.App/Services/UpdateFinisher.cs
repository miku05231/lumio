using System.Diagnostics;

namespace Lumio.App.Services;

/// <summary>Second half of an update without an installer. The new version, unpacked into a folder inside the old one, waits for the old one to
/// end, takes its place and opens itself there. If a file cannot be replaced, everything goes back to how it was.</summary>
public static class UpdateFinisher
{
    private const string StagingName = ".lumio-update", BackupName = ".lumio-before", NextName = ".lumio-next";

    public static string Staging(string target) => Path.Combine(target, StagingName);

    /// <summary>Runs in the new version, before any window exists.</summary>
    public static int Run(string pid, string target, string[] arguments)
    {
        try
        {
            if (int.TryParse(pid, out int id))
                try { using var old = Process.GetProcessById(id); if (!old.WaitForExit(30_000)) return Open(target, 1, arguments); }
                catch (ArgumentException) { /* it has ended already */ }
            string error = Replace(AppContext.BaseDirectory.TrimEnd('\\'), target);
            if (error != "") File.WriteAllText(Path.Combine(Path.GetTempPath(), "lumio-update.log"), error);
            return Open(target, error == "" ? 0 : 1, arguments);
        }
        catch (Exception e) { Trace.WriteLine(e); return Open(target, 1, arguments); }
    }

    private static int Open(string target, int code, string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(target, "Lumio.exe")) { UseShellExecute = false, WorkingDirectory = target };
        start.ArgumentList.Add(code == 0 ? "--updated" : "--update-failed");
        foreach (var a in arguments) start.ArgumentList.Add(a);
        Process.Start(start);
        return code;
    }

    /// <summary>Puts all files of one folder in the place of those of another. Returns what went wrong, or an empty text. Files that only the
    /// target has stay. Everything is copied next to its place first; the exchange itself is only renaming and takes a moment.</summary>
    public static string Replace(string from, string target)
    {
        // A folder of its own each time: a program of the last backup may still be running, such as the adb server.
        string backup = Path.Combine(target, BackupName + "-" + DateTime.UtcNow.Ticks), next = Path.Combine(target, NextName);
        var moved = new List<(string Old, string Kept)>();
        var added = new List<string>();
        try
        {
            if (Directory.Exists(next)) Directory.Delete(next, true);
            var names = Directory.GetFiles(from, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(from, f)).ToList();
            foreach (var name in names)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(next, name))!);
                File.Copy(Path.Combine(from, name), Path.Combine(next, name));
            }
            foreach (var name in names)
            {
                string place = Path.Combine(target, name), kept = Path.Combine(backup, name);
                Directory.CreateDirectory(Path.GetDirectoryName(place)!);
                if (File.Exists(place))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
                    Patiently(() => File.Move(place, kept));
                    moved.Add((place, kept));
                }
                else added.Add(place);
                Patiently(() => File.Move(Path.Combine(next, name), place));
            }
            Remains(target).ForEach(TryDelete);
            return "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            bool whole = true;
            foreach (var file in added) try { File.Delete(file); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
            foreach (var (old, kept) in moved)
                try { Patiently(() => File.Move(kept, old, true)); }
                catch (Exception x) when (x is IOException or UnauthorizedAccessException) { whole = false; }
            TryDelete(next);
            // What could not be brought back is kept: it is the only copy.
            if (whole) TryDelete(backup);
            return e.Message;
        }
    }

    private static List<string> Remains(string target) => [Path.Combine(target, NextName), .. Directory.GetDirectories(target, BackupName + "*")];

    // A virus scanner or the end of the old process may hold a file for a moment.
    private static void Patiently(Action act)
    {
        for (int i = 0; ; i++)
            try { act(); return; }
            catch (Exception e) when (i < 10 && e is IOException or UnauthorizedAccessException) { Thread.Sleep(200); }
    }

    private static void TryDelete(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Trace.WriteLine(e.Message); }
    }

    /// <summary>Removes what an update has left. Called some time after the start, when the helper has ended.</summary>
    public static void Clean(bool updated)
    {
        string here = AppContext.BaseDirectory;
        TryDelete(Path.Combine(here, StagingName));
        // After an update that failed, a backup may hold the only copy of a file.
        if (updated) Remains(here).ForEach(TryDelete);
    }
}
