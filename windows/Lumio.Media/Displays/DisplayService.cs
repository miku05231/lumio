using Lumio.Core;

namespace Lumio.Media;

/// <summary>Lists the displays of this computer, reports changes and creates virtual ones.</summary>
public sealed class DisplayService : IDisplayService, IDisposable
{
    /// <summary>Driver work is serialised, but a lease is not held for the lifetime of a display: up to three live side by side.</summary>
    private static readonly SemaphoreSlim Operation = new(1, 1);

    /// <summary>How many virtual displays may exist at the same time.</summary>
    public const int MaxVirtualDisplays = 3;

    private readonly IDisplayBackend _backend;
    private readonly WindowThread _window;
    private readonly Timer _settle;
    private readonly object _gate = new();
    private readonly object _leaseGate = new();
    private readonly List<Lease> _active = [];
    private DisplayCatalog.Layout? _layout;
    private Task? _recovery;
    private IReadOnlyList<DisplayInfo> _last;
    private long _stateChecked;
    private VirtualDisplayState _state;

    public event Action? Changed;

    public DisplayService() : this(new SystemDisplayBackend()) { }

    /// <summary>For tests: the backend stands in for the machine.</summary>
    internal DisplayService(IDisplayBackend backend)
    {
        _backend = backend;
        _last = GetDisplays();
        // Mode changes come in bursts; one event after things have calmed down is enough.
        _settle = new Timer(_ => Compare(), null, Timeout.Infinite, Timeout.Infinite);
        _window = new WindowThread("Lumio display watch", (_, message, _, _) =>
        {
            if (message is 0x7E /* display change */ or 0x219 /* device change */) _settle.Change(250, Timeout.Infinite);
            return null;
        }, messageOnly: false);
        // A run that crashed leaves either the driver's display or its saved layout behind.
        if (backend.HasStaleLease || backend.LoadSavedLayout() != null) _recovery = RemoveStaleAsync();
    }

    /// <summary>The cleanup of what an earlier run left behind; for a test that wants to wait for it.</summary>
    internal Task? Recovery => _recovery;

    private async Task RemoveStaleAsync()
    {
        await Operation.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_backend.HasStaleLease) await _backend.RemoveStaleAsync(CancellationToken.None).ConfigureAwait(false);
            var layout = _backend.LoadSavedLayout();
            if (layout == null) return;
            // Windows needs a moment to drop the monitor and to move the others by itself.
            for (var i = 0; i < 25 && _backend.Read().Count > layout.Summary.Count; i++) await Task.Delay(100).ConfigureAwait(false);
            if (_backend.RestoreLayout(layout)) _backend.DeleteSavedLayout();
        }
        catch (Exception ex) when (ex is IOException or TimeoutException) { MediaLog.Warn("Stale virtual display", ex); }
        finally { Operation.Release(); }
    }

    public IReadOnlyList<DisplayInfo> GetDisplays() => _backend.Read().ConvertAll(e => e.Info);

    private void Compare()
    {
        var now = GetDisplays();
        lock (_gate)
        {
            if (now.SequenceEqual(_last)) return;
            _last = now;
        }

        try { Changed?.Invoke(); }
        catch (Exception ex) { MediaLog.Error("Display change handler", ex); }
    }

    public VirtualDisplayState VirtualDisplay
    {
        get
        {
            lock (_gate)
            {
                // Asking opens a device or pipe, so the answer is kept for two seconds.
                if (_stateChecked != 0 && Clock.Ms(Clock.Now - _stateChecked) < 2000) return _state;
                _state = _backend.MttInstalled || _backend.ParsecInstalled ? VirtualDisplayState.Ready : VirtualDisplayState.DriverMissing;
                _stateChecked = Clock.Now;
                return _state;
            }
        }
    }

    public async Task<IDisplayLease> CreateVirtualAsync(int width, int height, int hz, CancellationToken ct)
    {
        width = Math.Clamp(width & ~1, 640, 7680);
        height = Math.Clamp(height & ~1, 480, 4320);
        hz = Math.Clamp(hz, 24, 240);
        await Operation.WaitAsync(ct).ConfigureAwait(false);
        IVirtualDisplay? display = null;
        DisplayCatalog.Layout? firstLayout = null;
        try
        {
            lock (_leaseGate)
            {
                if (_active.Count >= MaxVirtualDisplays) throw new InvalidOperationException($"最多可以同时创建 {MaxVirtualDisplays} 个虚拟显示器");
                if (_active.Count == 0) firstLayout = _backend.SaveLayout() ?? throw new InvalidOperationException("无法读取显示布局");
            }

            if (firstLayout != null)
            {
                // Written before the first change so that the next start can put the desktop back after a crash.
                _backend.SaveLayoutFile(firstLayout);
                _layout = firstLayout;
            }

            var before = _backend.Read().Select(e => e.DevicePath).ToHashSet();
            var leaseId = Guid.NewGuid().ToString("N")[..8];
            display = await _backend.AddVirtualAsync(leaseId, width, height, hz, ct).ConfigureAwait(false);
            var entry = await WaitForNewAsync(before, ct).ConfigureAwait(false);
            // To the right of everything else, so that no existing window moves.
            var right = _backend.Read().Where(e => e.DevicePath != entry.DevicePath).Select(e => e.Info.Left + e.Info.Width).DefaultIfEmpty(0).Max();
            var mode = _backend.SetClosestMode(entry.GdiName, width, height, hz, right, 0);
            for (var i = 0; i < 20; i++)
            {
                var now = _backend.Read().Find(e => e.DevicePath == entry.DevicePath);
                if (now != null) entry = now;
                if (now != null && now.Info.Width == mode.Width && now.Info.Height == mode.Height) break;
                await Task.Delay(100, ct).ConfigureAwait(false);
            }

            var lease = new Lease(this, entry.Info, display, leaseId);
            display = null;
            lock (_leaseGate) _active.Add(lease);
            MediaLog.Info($"Virtual display {entry.GdiName} {entry.Info.Width}x{entry.Info.Height}@{entry.Info.Hz} ({lease.Kind})");
            return lease;
        }
        catch
        {
            // Take back what this call created before it failed.
            try { display?.Dispose(); } catch (Exception ex) when (ex is IOException or TimeoutException) { MediaLog.Warn("Removing the virtual display", ex); }
            if (firstLayout != null)
            {
                _layout = null;
                await Task.Run(() => RestoreLayout(firstLayout)).ConfigureAwait(false);
            }
            throw;
        }
        finally { Operation.Release(); }
    }

    private async Task<DisplayEntry> WaitForNewAsync(HashSet<string> before, CancellationToken ct)
    {
        for (var i = 0; i < 75; i++)
        {
            var found = _backend.Read().Find(e => e.Info.Virtual && !before.Contains(e.DevicePath));
            if (found != null) return found;
            // Connected but not part of the desktop: Windows remembered "duplicate" or "disconnected".
            if (i is 25 or 50) _backend.Extend();
            await Task.Delay(120, ct).ConfigureAwait(false);
        }

        throw new TimeoutException("虚拟显示器没有出现");
    }

    /// <summary>Puts the desktop back the way it was and forgets the saved layout.</summary>
    private void RestoreLayout(DisplayCatalog.Layout layout)
    {
        // Windows needs a moment to drop the monitor and to move the others by itself.
        for (var i = 0; i < 25 && _backend.Read().Count > layout.Summary.Count; i++) Thread.Sleep(100);
        if (_backend.RestoreLayout(layout)) _backend.DeleteSavedLayout();
    }

    /// <summary>Removes the display of this lease. The saved layout goes back when the last virtual display is gone.</summary>
    private void RemoveLease(Lease lease)
    {
        Operation.Wait();
        try
        {
            var display = lease.Detach();
            if (display == null) return;
            lock (_leaseGate) _active.Remove(lease);
            try { display.Dispose(); } catch (Exception ex) when (ex is IOException or TimeoutException) { MediaLog.Warn("Removing the virtual display", ex); }
            bool last;
            DisplayCatalog.Layout? layout;
            lock (_leaseGate)
            {
                last = _active.Count == 0;
                layout = _layout;
                if (last) _layout = null;
            }

            if (!last || layout == null) return;
            RestoreLayout(layout);
        }
        finally { Operation.Release(); }
    }

    private sealed class Lease : IDisplayLease
    {
        private readonly DisplayService _service;
        private IVirtualDisplay? _display;
        private int _gone;

        /// <summary>Which driver made the display: MttVDD or Parsec.</summary>
        public string Kind { get; }

        public DisplayInfo Display { get; }

        public Lease(DisplayService service, DisplayInfo display, IVirtualDisplay actual, string leaseId)
        {
            (_service, Display, _display) = (service, display, actual);
            Kind = actual.Kind;
            AppDomain.CurrentDomain.ProcessExit += OnExit;
        }

        private void OnExit(object? sender, EventArgs e) => Dispose();

        internal IVirtualDisplay? Detach()
        {
            var display = _display;
            _display = null;
            return display;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _gone, 1) != 0) return;
            AppDomain.CurrentDomain.ProcessExit -= OnExit;
            // The driver work is synchronous and may wait for Windows to drop the monitor.
            Task.Run(() => _service.RemoveLease(this)).GetAwaiter().GetResult();
        }
    }

    public void Dispose()
    {
        _window.Dispose();
        _settle.Dispose();
    }
}
