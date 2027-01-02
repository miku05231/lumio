using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Lumio.App.Motion;

/// <summary>The named motions of docs/DESIGN.md; the phone uses the same numbers. Everything runs on the compositor, never on the UI thread.
/// What is clicked happens at once. A motion only accompanies it: it has no delay, nothing waits for its end, and it can turn round half way.</summary>
public static class Moves
{
    // Measured from recordings: the compositor uses 1 / Period as angular frequency, so a spring is
    // within 2 percent of its goal after about 4.5 periods, not after one.
    public const float Damping = 0.9f;
    /// <summary>A button under the finger. There after about 90 ms.</summary>
    public static readonly TimeSpan PressPeriod = TimeSpan.FromMilliseconds(20);
    /// <summary>Pages, panels, marks, notices. There after about 120 ms.</summary>
    public static readonly TimeSpan SettlePeriod = TimeSpan.FromMilliseconds(25);
    /// <summary>A device screen that becomes the session, and back. There after about 190 ms.</summary>
    public static readonly TimeSpan MorphPeriod = TimeSpan.FromMilliseconds(40);
    public static readonly TimeSpan FadeIn = TimeSpan.FromMilliseconds(80);
    public static readonly TimeSpan FadeOut = TimeSpan.FromMilliseconds(60);
    /// <summary>The light that the own screen throws: the one thing that may take its time, nobody waits for it.</summary>
    public static readonly TimeSpan Glow = TimeSpan.FromMilliseconds(150);

    private static readonly Windows.UI.ViewManagement.UISettings SystemUi = new();

    /// <summary>Reduced motion chosen in the app.</summary>
    public static bool AppReduced { get; set; }
    /// <summary>True: the animation setting of Windows counts too.</summary>
    public static bool FollowSystem { get; set; }
    public static bool Reduced => AppReduced || FollowSystem && !SystemUi.AnimationsEnabled;

    public static Visual Visual(UIElement e) => ElementCompositionPreview.GetElementVisual(e);

    /// <summary>Lets the "Translation" property of the element's visual be animated on top of layout.</summary>
    public static Visual Movable(UIElement e)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(e, true);
        return Visual(e);
    }

    /// <summary>Most of the way at once, then it settles: after a tenth of the time 45 percent are done. A curve that begins slowly looks late.</summary>
    public static CompositionEasingFunction Ease(Compositor c) =>
        c.CreateCubicBezierEasingFunction(new Vector2(0, 0), new Vector2(0, 1));

    public static void SpringTo(CompositionObject target, string property, float value, TimeSpan period)
    {
        if (Reduced) { Set(target, property, value); return; }
        var a = target.Compositor.CreateSpringScalarAnimation();
        a.FinalValue = value;
        a.DampingRatio = Damping;
        a.Period = period;
        a.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
        target.StartAnimation(property, a);
    }

    public static void SpringTo(CompositionObject target, string property, Vector3 value, TimeSpan period)
    {
        if (Reduced) { Set(target, property, value); return; }
        var a = target.Compositor.CreateSpringVector3Animation();
        a.FinalValue = value;
        a.DampingRatio = Damping;
        a.Period = period;
        a.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
        target.StartAnimation(property, a);
    }

    public static void Settle(CompositionObject target, string property, float value) => SpringTo(target, property, value, SettlePeriod);
    public static void Settle(CompositionObject target, string property, Vector3 value) => SpringTo(target, property, value, SettlePeriod);
    public static void Morph(CompositionObject target, string property, float value) => SpringTo(target, property, value, MorphPeriod);
    public static void Morph(CompositionObject target, string property, Vector3 value) => SpringTo(target, property, value, MorphPeriod);

    private static void Set(CompositionObject target, string property, float value)
    {
        // A one-tick key frame replaces a running animation and also reaches properties of a CompositionPropertySet.
        var a = target.Compositor.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(1, value);
        a.Duration = TimeSpan.FromMilliseconds(1);
        target.StartAnimation(property, a);
    }

    private static void Set(CompositionObject target, string property, Vector3 value)
    {
        var a = target.Compositor.CreateVector3KeyFrameAnimation();
        a.InsertKeyFrame(1, value);
        a.Duration = TimeSpan.FromMilliseconds(1);
        target.StartAnimation(property, a);
    }

    public static void Fade(UIElement e, float to, TimeSpan? duration = null) => Fade(Visual(e), to, duration);

    /// <summary>From the present opacity to the given one.</summary>
    public static void Fade(Visual v, float to, TimeSpan? duration = null)
    {
        var a = v.Compositor.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(1, to, Ease(v.Compositor));
        a.Duration = duration ?? (to > 0 ? FadeIn : FadeOut);
        v.StartAnimation("Opacity", a);
    }

    /// <summary>Shows a collapsed element: it is there at once and settles from a small offset. What is on its way out turns round
    /// where it is, and what is already there stays as it is, so a new text in a notice does not blink.</summary>
    public static void Enter(FrameworkElement e, Vector3 from)
    {
        var s = States.GetOrCreateValue(e);
        bool visible = e.Visibility == Visibility.Visible;
        if (visible && s.Shown) return;
        var v = Movable(e);
        if (!visible || !s.Leaving)
        {
            v.StopAnimation("Opacity");
            v.Opacity = 0;
            v.StopAnimation("Translation");
            v.Properties.InsertVector3("Translation", Reduced ? Vector3.Zero : from);
        }
        s.Ticket++;
        s.Stay(e);
        s.Shown = true;
        e.Visibility = Visibility.Visible;
        Fade(v, 1);
        SpringTo(v, "Translation", Vector3.Zero, SettlePeriod);
    }

    /// <summary>Shows an element without any motion.</summary>
    public static void Stand(FrameworkElement e)
    {
        var s = States.GetOrCreateValue(e);
        s.Ticket++;
        s.Stay(e);
        s.Shown = true;
        e.Visibility = Visibility.Visible;
        var v = Movable(e);
        v.StopAnimation("Opacity");
        v.StopAnimation("Translation");
        v.Opacity = 1;
        v.Properties.InsertVector3("Translation", Vector3.Zero);
    }

    /// <summary>Takes an element away without any motion, also one that is just coming or going.</summary>
    public static void Gone(FrameworkElement e)
    {
        var s = States.GetOrCreateValue(e);
        s.Ticket++;
        s.Stay(e);
        s.Shown = false;
        e.Visibility = Visibility.Collapsed;
    }

    /// <summary>Fades out, moves a little, and collapses the element unless it was shown again meanwhile. From the first moment it takes no
    /// clicks any more: they belong to what lies behind it.</summary>
    public static void Exit(FrameworkElement e, Vector3 to, Action? done = null)
    {
        if (e.Visibility == Visibility.Collapsed) { done?.Invoke(); return; }
        var s = States.GetOrCreateValue(e);
        if (s.Leaving) { s.Done += done; return; }
        int ticket = ++s.Ticket;
        (s.Shown, s.Leaving, s.Hit, s.Done) = (false, true, e.IsHitTestVisible, done);
        e.IsHitTestVisible = false;
        var v = Movable(e);
        var batch = v.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        Fade(v, 0);
        if (!Reduced)
        {
            var a = v.Compositor.CreateVector3KeyFrameAnimation();
            a.InsertKeyFrame(1, to, Ease(v.Compositor));
            a.Duration = FadeOut;
            v.StartAnimation("Translation", a);
        }
        batch.End();
        // The batch may outlive the animation; keep the element reachable only while someone else uses it.
        var keep = new WeakReference<FrameworkElement>(e);
        batch.Completed += (_, _) =>
        {
            if (!keep.TryGetTarget(out var target) || !States.TryGetValue(target, out var now) || now.Ticket != ticket) return;
            target.Visibility = Visibility.Collapsed;
            var run = now.Done;
            now.Stay(target);
            run?.Invoke();
        };
    }

    /// <summary>Neighbours glide to their new place when layout moves them. Not while somebody types: then the result has to stand still.</summary>
    public static void GlideOnLayout(UIElement e, bool on = true)
    {
        var v = Visual(e);
        if (!on || Reduced) { v.ImplicitAnimations = null; return; }
        if (v.ImplicitAnimations != null) return;
        var c = v.Compositor;
        var a = c.CreateVector3KeyFrameAnimation();
        a.Target = "Offset";
        a.InsertExpressionKeyFrame(1, "this.FinalValue", Ease(c));
        a.Duration = TimeSpan.FromMilliseconds(120);
        var set = c.CreateImplicitAnimationCollection();
        set["Offset"] = a;
        v.ImplicitAnimations = set;
    }

    /// <summary>Runs work once the first picture of what has just been changed is on its way to the screen, so that no click waits for it.</summary>
    public static void AfterFrame(Action run)
    {
        var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        int frames = 0;
        void OnFrame(object? sender, object e)
        {
            // The first call comes before the layout of the changed frame, the second one after it has been handed over.
            if (++frames == 2) Finish();
        }
        // A window that is not drawn has no frames.
        var timer = queue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(80);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => Finish();
        void Finish()
        {
            if (frames < 0) return;
            frames = int.MinValue;
            CompositionTarget.Rendering -= OnFrame;
            timer.Stop();
            queue.TryEnqueue(() => run());
        }
        CompositionTarget.Rendering += OnFrame;
        timer.Start();
    }

    private sealed class State
    {
        public int Ticket;
        public bool Shown, Leaving, Hit;
        public Action? Done;
        /// <summary>It does not go away after all, or has gone: clicks are treated as before.</summary>
        public void Stay(UIElement e)
        {
            if (!Leaving) return;
            (Leaving, Done) = (false, null);
            e.IsHitTestVisible = Hit;
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<UIElement, State> States = new();
}

/// <summary>Attached behaviour: the element gives way under the finger and springs back.</summary>
public static class Press
{
    public static readonly DependencyProperty OnProperty = DependencyProperty.RegisterAttached(
        "On", typeof(bool), typeof(Press), new PropertyMetadata(false, OnChanged));
    public static bool GetOn(DependencyObject o) => (bool)o.GetValue(OnProperty);
    public static void SetOn(DependencyObject o, bool value) => o.SetValue(OnProperty, value);

    // On a small button three percent are half a pixel, which nobody sees.
    private static readonly PointerEventHandler Down = (s, _) => To((FrameworkElement)s, ((FrameworkElement)s).ActualWidth < 72 ? 0.94f : 0.97f);
    private static readonly PointerEventHandler Up = (s, _) => To((FrameworkElement)s, 1f);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement f || !(bool)e.NewValue || (bool)e.OldValue) return;
        f.AddHandler(UIElement.PointerPressedEvent, Down, true);
        f.AddHandler(UIElement.PointerReleasedEvent, Up, true);
        f.AddHandler(UIElement.PointerCaptureLostEvent, Up, true);
        f.AddHandler(UIElement.PointerCanceledEvent, Up, true);
        f.AddHandler(UIElement.PointerExitedEvent, Up, true);
    }

    private static void To(FrameworkElement f, float scale)
    {
        if (Moves.Reduced) return;
        var v = Moves.Visual(f);
        v.CenterPoint = new Vector3((float)f.ActualWidth / 2, (float)f.ActualHeight / 2, 0);
        Moves.SpringTo(v, "Scale", new Vector3(scale, scale, 1), Moves.PressPeriod);
    }
}
