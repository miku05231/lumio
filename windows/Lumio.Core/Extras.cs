namespace Lumio.Core;

/// <summary>The part a viewer takes in a shared host stream. The first viewer controls; the others watch.</summary>
public enum ViewerRole
{
    /// <summary>Steers the shared picture and the host's input (the default for <see cref="ILumioNode.Connect(string, StreamRequest)"/>).</summary>
    Control,
    /// <summary>Only receives the shared picture; never steers capture, input or clipboard.</summary>
    Watch,
}

/// <summary>
/// PROTOCOL.md section 6 controls of a viewer session. Kept beside <see cref="IViewerSession"/> so that the fixed
/// contract stays unchanged; a session created by this node implements it.
/// </summary>
public interface IViewerSessionExtras
{
    /// <summary>While true the host ignores this viewer's input and clipboard messages and releases what it held.</summary>
    void SetViewOnly(bool on);
    /// <summary>While true the host's speakers are silent; the stream keeps its sound. Undone when the session ends.</summary>
    void SetMuteHost(bool on);
    /// <summary>The host locks itself when this session ends, if power actions are allowed there.</summary>
    void SetLockOnEnd(bool on);
    /// <summary>True when this viewer joined as a watcher and therefore never controls the host.</summary>
    bool IsWatching { get; }
    /// <summary>How many viewers the host's stream has, as last announced by the host.</summary>
    int ViewerCount { get; }
}

/// <summary>Connect overloads added after the fixed contract, for callers that choose the part a viewer takes.</summary>
public interface ILumioNodeExtras
{
    /// <summary>Connects as controlling viewer (<see cref="ViewerRole.Control"/>) or as a watcher.</summary>
    IViewerSession Connect(string target, StreamRequest request, ViewerRole role);
}

/// <summary>Silences the host's playback device without touching the captured sound. Implemented by the media engine.</summary>
public interface ISpeakerMute
{
    bool On { get; set; }
}
