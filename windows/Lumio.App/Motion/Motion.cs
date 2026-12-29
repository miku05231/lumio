using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Lumio.App.Motion;

/// <summary>The named motions of docs/DESIGN.md. Everything runs on the compositor, never on the UI thread.</summary>
public static class Moves
{
    // Measured from recordings: the compositor uses 1 / Period as angular frequency, so a spring is
    // within 2 percent of its goal after about 5 periods, not after one.
    public const float SettleDamping = 0.82f, PressDamping = 0.7f, MorphDamping = 0.9f;
    /// <summary>At rest after about 260 ms.</summary>
    public static readonly TimeSpan SettlePeriod = TimeSpan.FromMilliseconds(56);
    /// <summary>At rest after about 150 ms.</summary>
    public static readonly TimeSpan PressPeriod = TimeSpan.FromMilliseconds(34);
    /// <summary>At rest after about 420 ms.</summary>
    public static readonly TimeSpan MorphPeriod = TimeSpan.FromMilliseconds(80);
    public static readonly TimeSpan MorphTotal = TimeSpan.FromMilliseconds(420);
    public static readonly TimeSpan FadeIn = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan FadeOut = TimeSpan.FromMilliseconds(140);
    public static readonly TimeSpan ReducedFade = TimeSpan.FromMilliseconds(120);
    public const int StaggerMs = 28, StaggerMax = 8;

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

    public static CompositionEasingFunction Ease(Compositor c) =>
        c.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0), new Vector2(0, 1));

    public static void SpringTo(CompositionObject target, string property, float value, float damping, TimeSpan period, TimeSpan delay = default)
    {
        if (Reduced) { Set(target, property, value); return; }
        var a = target.Compositor.CreateSpringScalarAnimation();
        a.FinalValue = value;
        a.DampingRatio = damping;
        a.Period = period;
        a.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
        if (delay > TimeSpan.Zero) { a.DelayTime = delay; a.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay; }
        target.StartAnimation(property, a);
    }

    public static void SpringTo(CompositionObject target, string property, Vector3 value, float damping, TimeSpan period, TimeSpan delay = default)
    {
        if (Reduced) { Set(target, property, value); return; }
        var a = target.Compositor.CreateSpringVector3Animation();
        a.FinalValue = value;
        a.DampingRatio = damping;
        a.Period = period;
        a.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
        if (delay > TimeSpan.Zero) { a.DelayTime = delay; a.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay; }
        target.StartAnimation(property, a);
    }

    public static void Settle(CompositionObject target, string property, float value) => SpringTo(target, property, value, SettleDamping, SettlePeriod);
    public static void Settle(CompositionObject target, string property, Vector3 value) => SpringTo(target, property, value, SettleDamping, SettlePeriod);
    public static void Morph(CompositionObject target, string property, float value) => SpringTo(target, property, value, MorphDamping, MorphPeriod);
    public static void Morph(CompositionObject target, string property, Vector3 value) => SpringTo(target, property, value, MorphDamping, MorphPeriod);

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

    public static void Fade(UIElement e, float to, TimeSpan? duration = null, TimeSpan delay = default) => Fade(Visual(e), to, duration, delay);

    public static void Fade(Visual v, float to, TimeSpan? duration = null, TimeSpan delay = default)
    {
        var a = v.Compositor.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(1, to, Ease(v.Compositor));
        a.Duration = Reduced ? ReducedFade : duration ?? (to > 0 ? FadeIn : FadeOut);
        if (delay > TimeSpan.Zero && !Reduced) a.DelayTime = delay;
        v.StartAnimation("Opacity", a);
    }

    /// <summary>Shows a collapsed element: fade in while it settles from a small offset.</summary>
    public static void Enter(FrameworkElement e, Vector3 from, TimeSpan delay = default)
    {
        Tickets.Next(e);
        e.Visibility = Visibility.Visible;
        var v = Movable(e);
        v.StopAnimation("Opacity");
        v.Opacity = 0;
        Fade(v, 1, null, delay);
        if (Reduced) { v.Properties.InsertVector3("Translation", Vector3.Zero); return; }
        v.Properties.InsertVector3("Translation", from);
        SpringTo(v, "Translation", Vector3.Zero, SettleDamping, SettlePeriod, delay);
    }

    /// <summary>Fades out, moves a little, and collapses the element unless it was shown again meanwhile.</summary>
    public static void Exit(FrameworkElement e, Vector3 to, Action? done = null)
    {
        if (e.Visibility == Visibility.Collapsed) { done?.Invoke(); return; }
        var v = Movable(e);
        int ticket = Tickets.Next(e);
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
            if (!keep.TryGetTarget(out var target) || Tickets.Current(target) != ticket) return;
            target.Visibility = Visibility.Collapsed;
            done?.Invoke();
        };
    }

    /// <summary>First appearance of list items, 28 ms apart, at most eight steps.</summary>
    public static void Stagger(FrameworkElement e, int index) =>
        Enter(e, new Vector3(0, 12, 0), TimeSpan.FromMilliseconds(StaggerMs * Math.Min(index, StaggerMax)));

    /// <summary>Neighbours glide to their new place when layout moves them.</summary>
    public static void GlideOnLayout(UIElement e)
    {
        var v = Visual(e);
        var c = v.Compositor;
        var a = c.CreateVector3KeyFrameAnimation();
        a.Target = "Offset";
        a.InsertExpressionKeyFrame(1, "this.FinalValue", Ease(c));
        a.Duration = TimeSpan.FromMilliseconds(320);
        var set = c.CreateImplicitAnimationCollection();
        set["Offset"] = a;
        v.ImplicitAnimations = Reduced ? null : set;
    }

    private static class Tickets
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<UIElement, System.Runtime.CompilerServices.StrongBox<int>> Table = new();
        public static int Next(UIElement e) => ++Table.GetOrCreateValue(e).Value;
        public static int Current(UIElement e) => Table.GetOrCreateValue(e).Value;
    }
}

/// <summary>Attached behaviour: the element gives way under the finger and springs back.</summary>
public static class Press
{
    public static readonly DependencyProperty OnProperty = DependencyProperty.RegisterAttached(
        "On", typeof(bool), typeof(Press), new PropertyMetadata(false, OnChanged));
    public static bool GetOn(DependencyObject o) => (bool)o.GetValue(OnProperty);
    public static void SetOn(DependencyObject o, bool value) => o.SetValue(OnProperty, value);

    private static readonly PointerEventHandler Down = (s, _) => To((FrameworkElement)s, 0.97f);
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
        Moves.SpringTo(v, "Scale", new Vector3(scale, scale, 1), Moves.PressDamping, Moves.PressPeriod);
    }
}
