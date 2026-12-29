namespace Lumio.Media;

/// <summary>Who moved the mouse of this computer last: a viewer through <see cref="InputSink"/>, or somebody sitting here. A viewer sees
/// its own pointer without any delay, but it cannot know where the mouse of this computer is, so that one has to be in the picture. On an
/// extended screen it would otherwise vanish at the edge.</summary>
internal static class PointerOwner
{
    /// <summary>A move that shows up this long after a viewer's last one was not made by the viewer.</summary>
    private const double GraceMs = 250;
    private static long _injected = long.MinValue;

    public static void Injected() => Injected(Clock.Now);
    internal static void Injected(long at) => Volatile.Write(ref _injected, at);

    public static bool MovedByHand(long at)
    {
        var last = Volatile.Read(ref _injected);
        return last == long.MinValue || at - last > Clock.FromMs(GraceMs);
    }

    /// <summary>For tests: as if no viewer had ever moved anything.</summary>
    internal static void Reset() => Volatile.Write(ref _injected, long.MinValue);
}
