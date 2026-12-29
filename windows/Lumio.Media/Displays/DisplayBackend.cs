using Lumio.Core;

namespace Lumio.Media;

/// <summary>One virtual display created through <see cref="IDisplayBackend"/>.</summary>
internal interface IVirtualDisplay : IDisposable
{
    /// <summary>Which driver made it: <c>MttVDD</c> or <c>Parsec</c>.</summary>
    string Kind { get; }

    /// <summary>The lease this display belongs to; the driver keeps a record of it of its own.</summary>
    string LeaseId { get; }
}

/// <summary>
/// The machine behind <see cref="DisplayService"/>: the display topology, the layout saved on disk and the virtual
/// display drivers. The real one is <see cref="SystemDisplayBackend"/>; the bench substitutes a fake to check the
/// bookkeeping without creating a display.
/// </summary>
internal interface IDisplayBackend
{
    bool MttInstalled { get; }
    bool ParsecInstalled { get; }

    /// <summary>True when an earlier run left a display or its lease record behind.</summary>
    bool HasStaleLease { get; }

    DisplayCatalog.Layout? SaveLayout();
    void SaveLayoutFile(DisplayCatalog.Layout layout);
    DisplayCatalog.Layout? LoadSavedLayout();
    void DeleteSavedLayout();
    List<DisplayEntry> Read();
    bool RestoreLayout(DisplayCatalog.Layout layout);
    void Extend();
    (int Width, int Height, int Hz) SetClosestMode(string gdiName, int width, int height, int hz, int left, int top);

    /// <summary>Adds one virtual display. The returned handle removes exactly this display when it is disposed.</summary>
    Task<IVirtualDisplay> AddVirtualAsync(string leaseId, int width, int height, int hz, CancellationToken ct);

    /// <summary>Removes the displays and lease records that an earlier process left behind.</summary>
    Task RemoveStaleAsync(CancellationToken ct);
}

/// <summary>The real backend: DisplayCatalog for the topology and the drivers for the virtual displays.</summary>
internal sealed class SystemDisplayBackend : IDisplayBackend
{
    private readonly object _gate = new();
    private int _mttCount;

    public bool MttInstalled => MttDriver.Installed;
    public bool ParsecInstalled => ParsecDriver.Installed;
    public bool HasStaleLease => MttDriver.HasStaleLease();
    public DisplayCatalog.Layout? SaveLayout() => DisplayCatalog.SaveLayout();
    public void SaveLayoutFile(DisplayCatalog.Layout layout) => DisplayCatalog.SaveLayoutFile(layout);
    public DisplayCatalog.Layout? LoadSavedLayout() => DisplayCatalog.LoadSavedLayout();
    public void DeleteSavedLayout() => DisplayCatalog.DeleteSavedLayout();
    public List<DisplayEntry> Read() => DisplayCatalog.Read();
    public bool RestoreLayout(DisplayCatalog.Layout layout) => DisplayCatalog.RestoreLayout(layout);
    public void Extend() => DisplayCatalog.Extend();

    public (int Width, int Height, int Hz) SetClosestMode(string gdiName, int width, int height, int hz, int left, int top) =>
        DisplayCatalog.SetClosestMode(gdiName, width, height, hz, left, top);

    public async Task<IVirtualDisplay> AddVirtualAsync(string leaseId, int width, int height, int hz, CancellationToken ct)
    {
        if (MttDriver.Installed)
        {
            int count;
            lock (_gate) count = ++_mttCount;
            try
            {
                // The driver reads its settings whenever the count is set, so the mode goes in first.
                MttDriver.AddMode(width, height, hz);
                MttDriver.MarkLease(leaseId, true);
                await MttDriver.SetCountAsync(count, ct).ConfigureAwait(false);
                return new MttDisplay(this, leaseId);
            }
            catch
            {
                lock (_gate) _mttCount = Math.Max(0, _mttCount - 1);
                MttDriver.MarkLease(leaseId, false);
                throw;
            }
        }

        if (ParsecDriver.Installed) return new ParsecDisplay(ParsecDriver.Add(), leaseId);
        throw new InvalidOperationException("没有安装虚拟显示器驱动");
    }

    public async Task RemoveStaleAsync(CancellationToken ct)
    {
        if (!MttDriver.HasStaleLease()) return;
        if (MttDriver.Installed)
        {
            MediaLog.Info("Removing a virtual display that an earlier run left behind");
            await MttDriver.SetCountAsync(0, ct).ConfigureAwait(false);
        }
        MttDriver.ForgetStaleLeases();
    }

    private void RemoveMtt(string leaseId)
    {
        int count;
        lock (_gate) count = Math.Max(0, --_mttCount);
        MttDriver.MarkLease(leaseId, false);
        try { MttDriver.SetCountAsync(count, CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException) { MediaLog.Warn("Removing the virtual display", ex); }
    }

    private sealed class MttDisplay : IVirtualDisplay
    {
        private readonly SystemDisplayBackend _backend;
        private readonly string _leaseId;
        private int _gone;

        public MttDisplay(SystemDisplayBackend backend, string leaseId) => (_backend, _leaseId) = (backend, leaseId);
        public string Kind => "MttVDD";
        public string LeaseId => _leaseId;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _gone, 1) == 0) _backend.RemoveMtt(_leaseId);
        }
    }

    private sealed class ParsecDisplay : IVirtualDisplay
    {
        private readonly ParsecDriver _driver;

        public ParsecDisplay(ParsecDriver driver, string leaseId) => (_driver, LeaseId) = (driver, leaseId);
        public string Kind => "Parsec";
        public string LeaseId { get; }
        public void Dispose() => _driver.Dispose();
    }
}
