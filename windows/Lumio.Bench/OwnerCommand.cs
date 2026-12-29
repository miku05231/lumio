using Lumio.Core;
using Lumio.Media;

namespace Lumio.Bench;

/// <summary>Whose pointer it is: the rule by itself, then a real capture that only watches. It never moves the mouse.</summary>
internal static class OwnerCommand
{
    private sealed record Result(bool Ok, List<string> Failures, object Report) : IChecked;

    public static object Run(Options o)
    {
        var failures = new List<string>();
        void Rule(bool ok, string what) { if (!ok) failures.Add(what); }
        PointerOwner.Reset();
        var t = Clock.Now;
        Rule(PointerOwner.MovedByHand(t), "without any viewer the mouse is moved by hand");
        PointerOwner.Injected(t);
        Rule(!PointerOwner.MovedByHand(t + Clock.FromMs(1)), "the echo of a viewer's move is not by hand");
        Rule(!PointerOwner.MovedByHand(t + Clock.FromMs(200)), "nor is a late one");
        Rule(PointerOwner.MovedByHand(t + Clock.FromMs(400)), "a move after the viewer has stopped is by hand");
        PointerOwner.Reset();

        var displays = DisplayCatalog.Read();
        var name = o.Text("display", displays[0].Info.Id);
        var display = displays.FirstOrDefault(d => d.Info.Id == name || d.Info.Name.Contains(name))?.Info ?? displays[0].Info;
        using var source = new VideoSource(display, new VideoFormat(VideoCodec.H264, display.Width / 2 & ~1, display.Height / 2 & ~1, 30, 4000));
        source.SetCursorInPicture(false);
        int frames = 0, shown = 0, hidden = 0, moves = 0, version = 0;
        source.Encoded += (in EncodedVideo _) => frames++;
        source.Start();
        var until = Clock.Now + Clock.FromMs(o.Number("seconds", 20) * 1000);
        while (Clock.Now < until)
        {
            Thread.Sleep(20);
            var p = source.CurrentPointer;
            if (p.Version == version || !p.Visible || p.Image == null) continue;
            version = p.Version;
            moves++;
            Thread.Sleep(60);
            if (source.PointerShown) shown++; else hidden++;
        }
        if (moves > 0 && shown == 0) failures.Add("the mouse was moved here, but its pointer was never in the picture");
        return new Result(failures.Count == 0, failures, new { display = display.Name, frames, moves, shown, hidden });
    }
}
