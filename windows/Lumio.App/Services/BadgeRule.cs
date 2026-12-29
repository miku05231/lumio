namespace Lumio.App.Services;

/// <summary>When the corner notice "somebody uses this computer" is shown. It always appears for a new viewer; after that it may be put
/// away by hand, or by itself when the person here does not want to see it all the time.</summary>
public sealed class BadgeRule
{
    public static readonly TimeSpan Short = TimeSpan.FromSeconds(6);

    private string? _viewer;
    private bool _away, _keep = true;
    private int _count;
    private TimeSpan? _since;

    /// <param name="viewer">Who uses this computer, or null.</param>
    /// <param name="covered">The main window is in view and says the same.</param>
    /// <param name="keep">Show it as long as the viewer stays.</param>
    /// <param name="viewers">How many devices see the screen.</param>
    public bool Wanted(string? viewer, bool covered, bool keep, TimeSpan now, int viewers = 1)
    {
        if (viewer != _viewer) (_viewer, _away, _since) = (viewer, false, null);
        // Asking for the notice again brings it back for the viewer who is here.
        if (keep && !_keep) (_away, _since) = (false, null);
        _keep = keep;
        // Somebody else joined to watch.
        if (viewers > _count) (_away, _since) = (false, null);
        _count = viewer == null ? 0 : viewers;
        if (viewer == null || covered) return false;
        _since ??= now;
        if (!keep && now - _since >= Short) _away = true;
        return !_away;
    }

    /// <summary>Put away until somebody else connects.</summary>
    public void Dismiss() => _away = true;
}
