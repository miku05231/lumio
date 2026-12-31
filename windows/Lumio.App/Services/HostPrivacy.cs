namespace Lumio.App.Services;

/// <summary>The privacy screen currently shown on this host, so the local Ctrl+Alt+P always ends it.</summary>
public static class HostPrivacy
{
    public static bool On { get; private set; }
    /// <summary>Set by the real composition to switch off the actual screen.</summary>
    public static Action? RealOff { get; set; }

    /// <summary>Somebody here has taken the covers away. May come from any thread.</summary>
    public static event Action? Lifted;

    public static void Set(bool on) => On = on;

    public static void ForceOff()
    {
        On = false;
        try { RealOff?.Invoke(); }
        catch (Exception e) { Log.Error("privacy hotkey", e); }
        Lifted?.Invoke();
    }
}
