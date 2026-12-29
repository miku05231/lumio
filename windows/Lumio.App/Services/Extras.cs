namespace Lumio.App.Services;

/// <summary>How a viewer takes part: driving the other computer, or only watching.</summary>
public enum SessionRole { Control, Watch }

/// <summary>The app's face of the optional session additions. Demo sessions implement it directly;
/// real sessions are wrapped so the rest of the app does not depend on Lumio.Core at compile time.</summary>
public interface ISessionExtras
{
    bool IsWatching { get; }
    int ViewerCount { get; }
    void SetViewOnly(bool on);
    void SetMuteHost(bool on);
    void SetLockOnEnd(bool on);
}

#if REAL_CORE
internal sealed class RealExtras(Lumio.Core.IViewerSessionExtras inner) : ISessionExtras
{
    public bool IsWatching => inner.IsWatching;
    public int ViewerCount => inner.ViewerCount;
    public void SetViewOnly(bool on) => inner.SetViewOnly(on);
    public void SetMuteHost(bool on) => inner.SetMuteHost(on);
    public void SetLockOnEnd(bool on) => inner.SetLockOnEnd(on);
}
#endif
