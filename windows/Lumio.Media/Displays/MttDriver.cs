using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Lumio.Media;

/// <summary>Virtual Display Driver (MIT). It takes UTF-16 text commands on a named pipe and its modes from an XML file.</summary>
internal static class MttDriver
{
    private const string Pipe = "MTTVirtualDisplayPipe";
    public const string Folder = @"C:\VirtualDisplayDriver";
    public static string SettingsFile => Path.Combine(Folder, "vdd_settings.xml");
    private static string LeaseFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lumio");

    /// <summary>Every virtual display made through the MttVDD driver has a lease file of its own, named after its lease id.</summary>
    private static string LeaseFile(string id) => Path.Combine(LeaseFolder, "virtual-display-" + id + ".lease");

    public static bool Installed => WaitNamedPipeW(@"\\.\pipe\" + Pipe, 1) || Marshal.GetLastWin32Error() == 121; // 121: there, but busy

    /// <summary>The driver reads its settings again whenever the count is set, so modes must be written first.</summary>
    public static async Task SetCountAsync(int count, CancellationToken ct)
    {
        await using var pipe = new NamedPipeClientStream(".", Pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(3000, ct).ConfigureAwait(false);
        await pipe.WriteAsync(Encoding.Unicode.GetBytes("SETDISPLAYCOUNT " + count.ToString(CultureInfo.InvariantCulture)), ct).ConfigureAwait(false);
        await pipe.FlushAsync(ct).ConfigureAwait(false);
        // The driver logs into the pipe while it works and closes it at the end. Reading keeps it from blocking.
        var drain = new byte[1024];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(3000);
        try { while (await pipe.ReadAsync(drain, limit.Token).ConfigureAwait(false) > 0) { } }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (IOException) { } // closed by the driver, which is the normal end
    }

    /// <summary>Makes sure that the driver offers this mode. The file belongs to the driver, everything else in it stays.</summary>
    public static void AddMode(int width, int height, int hz)
    {
        var file = SettingsFile;
        if (!File.Exists(file))
        {
            var bundled = Path.Combine(VirtualDisplayInstaller.DriverFolder, "vdd_settings.xml");
            if (!File.Exists(bundled)) throw new FileNotFoundException("缺少虚拟显示器的设置文件", file);
            Directory.CreateDirectory(Folder);
            File.Copy(bundled, file);
        }

        XDocument doc;
        try { doc = XDocument.Load(file, LoadOptions.PreserveWhitespace); }
        catch (XmlException ex) { throw new InvalidDataException("虚拟显示器的设置文件已损坏：" + file, ex); }
        if (!WithMode(doc, width, height, hz)) return;
        var temp = file + ".lumio";
        doc.Save(temp, SaveOptions.DisableFormatting);
        File.Move(temp, file, true);
    }

    /// <summary>Adds the mode to the document. False when it was already complete.</summary>
    internal static bool WithMode(XDocument doc, int width, int height, int hz)
    {
        var root = doc.Root ?? throw new InvalidDataException("vdd_settings.xml");
        static string Text(int v) => v.ToString(CultureInfo.InvariantCulture);
        var changed = false;
        var global = root.Element("global");
        if (global == null) root.Add(global = new XElement("global"));
        if (!global.Elements("g_refresh_rate").Any(e => e.Value.Trim() == Text(hz)))
        {
            global.Add(new XElement("g_refresh_rate", Text(hz)));
            changed = true;
        }

        var list = root.Element("resolutions");
        if (list == null) root.Add(list = new XElement("resolutions"));
        if (!list.Elements("resolution").Any(e => e.Element("width")?.Value.Trim() == Text(width) && e.Element("height")?.Value.Trim() == Text(height)))
        {
            // First in the list becomes the preferred mode of the new monitor.
            list.AddFirst(new XElement("resolution", new XElement("width", Text(width)), new XElement("height", Text(height)), new XElement("refresh_rate", Text(hz))));
            changed = true;
        }

        return changed;
    }

    /// <summary>The driver keeps its displays when a program dies, so a file per display remembers that one is ours.</summary>
    public static void MarkLease(string id, bool on)
    {
        try
        {
            var file = LeaseFile(id);
            if (on)
            {
                Directory.CreateDirectory(LeaseFolder);
                File.WriteAllText(file, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            }
            else File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MediaLog.Warn("Virtual display mark", ex); }
    }

    private static bool IsStale(string file)
    {
        if (!int.TryParse(File.ReadAllText(file).Trim(), out var id) || id == Environment.ProcessId) return false;
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(id);
            return !p.ProcessName.StartsWith("Lumio", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return true; } // that process is gone
        catch (InvalidOperationException) { return true; }
    }

    /// <summary>True when an earlier run left a virtual display behind.</summary>
    public static bool HasStaleLease()
    {
        try
        {
            if (!Directory.Exists(LeaseFolder)) return false;
            foreach (var file in Directory.EnumerateFiles(LeaseFolder, "virtual-display*.lease"))
            {
                try { if (IsStale(file)) return true; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MediaLog.Warn("Virtual display mark", ex); }
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MediaLog.Warn("Virtual display mark", ex);
            return false;
        }
    }

    /// <summary>Removes the lease files an earlier run left behind once its displays have been taken away.</summary>
    public static void ForgetStaleLeases()
    {
        try
        {
            if (!Directory.Exists(LeaseFolder)) return;
            foreach (var file in Directory.EnumerateFiles(LeaseFolder, "virtual-display*.lease"))
            {
                try { if (IsStale(file)) File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MediaLog.Warn("Virtual display mark", ex); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { MediaLog.Warn("Virtual display mark", ex); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool WaitNamedPipeW(string name, uint timeout);
}
