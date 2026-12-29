using Lumio.App.Controls;
using Lumio.App.Services;
using Lumio.App.Theme;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace Lumio.App;

internal sealed partial class Checks
{
    // ------------------------------------------------------------------ rendered tree audit

    private async Task AuditAsync()
    {
        await _hub.Node.StartAsync();
        _hub.Settings.Theme = Theme;
        _hub.SaveSettings();
        var size = _options.Size ?? (1080, 720);
        _main.Chrome.SizeToExact(size.W, size.H);
        var harness = new Harness(_hub, _main, _options);
        await harness.Prepare(State);
        await Task.Delay(450);
        _main.View.UpdateLayout();
        await Task.Delay(120);
        AuditTree(size.W, size.H);
    }

    private static void Walk(DependencyObject node, List<DependencyObject> into)
    {
        into.Add(node);
        int n = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < n; i++) Walk(VisualTreeHelper.GetChild(node, i), into);
    }

    /// <summary>Visible in the presentation sense: Visibility along the chain and the animated opacity.</summary>
    private static double EffectiveOpacity(DependencyObject d, DependencyObject root)
    {
        double opacity = 1;
        for (DependencyObject? cur = d; cur != null; cur = cur == root ? null : VisualTreeHelper.GetParent(cur))
        {
            if (cur is UIElement u)
            {
                if (u.Visibility != Visibility.Visible) return 0;
                opacity *= u.Opacity;
                try { opacity *= ElementCompositionPreview.GetElementVisual(u).Opacity; } catch (Exception) { }
            }
        }
        return opacity;
    }

    private static Color? FillOf(DependencyObject d) => d switch
    {
        Border b => (b.Background as SolidColorBrush)?.Color,
        Panel p => (p.Background as SolidColorBrush)?.Color,
        Control c => (c.Background as SolidColorBrush)?.Color,
        _ => null,
    };

    private Color BackgroundOf(DependencyObject start, DependencyObject root)
    {
        var layers = new List<Color>();
        bool inSegments = false;
        for (DependencyObject? a = VisualTreeHelper.GetParent(start); a != null; a = a == root ? null : VisualTreeHelper.GetParent(a))
            if (a is Segments) { inSegments = true; break; }
        for (DependencyObject? cur = VisualTreeHelper.GetParent(start); cur != null; cur = cur == root ? null : VisualTreeHelper.GetParent(cur))
        {
            // The selected pill of a Segments control is painted by a composition SlideMark, not by a Brush.
            if (inSegments && cur is RadioButton { IsChecked: true } pill) layers.Add(Look.Color("TealFill", pill));
            if (FillOf(cur) is { } c && c.A > 0) layers.Add(c);
        }
        Color result = Color.FromArgb(0, 0, 0, 0);
        for (int i = layers.Count - 1; i >= 0; i--) result = Over(layers[i], result);
        return result;
    }

    private static bool Inside(Rect bounds, double left, double top, double right, double bottom, double tolerance = 1.0) =>
        left >= bounds.Left - tolerance && top >= bounds.Top - tolerance && right <= bounds.Right + tolerance && bottom <= bounds.Bottom + tolerance;

    private void AuditTree(int targetWidth, int targetHeight)
    {
        var root = _main.View;
        var all = new List<DependencyObject>();
        Walk(root, all);
        double rw = root.ActualWidth, rh = root.ActualHeight;
        Line($"audit {State}/{Theme} layout={rw:0.##}x{rh:0.##} target={targetWidth}x{targetHeight} elements={all.Count}");
        if (Math.Abs(rw - targetWidth) > 1.5 || Math.Abs(rh - targetHeight) > 1.5)
            Line($"audit window laid out at {rw:0.##}x{rh:0.##} instead of {targetWidth}x{targetHeight}", true);

        int texts = 0, icons = 0, scrolled = 0, clipped = 0, outside = 0, contrastChecked = 0, contrastBad = 0, noFg = 0, noBg = 0;
        double worst = 99;
        string worstWho = "";
        var clipRows = new List<string>();
        var outsideRows = new List<string>();
        var contrastRows = new List<string>();
        foreach (var d in all)
        {
            if (d is not TextBlock tb || string.IsNullOrWhiteSpace(tb.Text) || tb.ActualWidth <= 0.5 || tb.ActualHeight <= 0.5) continue;
            double opacity = EffectiveOpacity(tb, root);
            if (opacity < 0.05) continue;
            // Glyphs inside a FontIcon are pictograms, not running text; their threshold is the 3:1 non-text one.
            string family = tb.FontFamily?.Source ?? "";
            if (family.Contains("Fluent Icons", StringComparison.OrdinalIgnoreCase) || family.Contains("MDL2", StringComparison.OrdinalIgnoreCase) || family.Contains("LumioIcons", StringComparison.OrdinalIgnoreCase))
            {
                icons++;
                continue;
            }
            Rect r;
            try { r = tb.TransformToVisual(root).TransformBounds(new Rect(0, 0, tb.ActualWidth, tb.ActualHeight)); } catch (Exception) { continue; }
            if (r.Right <= 0 || r.Bottom <= 0 || r.Left >= rw || r.Top >= rh) continue; // scrolled out of sight
            texts++;
            string who = "\"" + Short(tb.Text) + "\"";
            bool partialByScroll = false, hidden = false;
            for (DependencyObject? a = VisualTreeHelper.GetParent(tb); a != null; a = a == root ? null : VisualTreeHelper.GetParent(a))
            {
                if (a is not FrameworkElement anc || anc.ActualWidth <= 0 || anc.ActualHeight <= 0) continue;
                Rect box = anc.TransformToVisual(root).TransformBounds(new Rect(0, 0, anc.ActualWidth, anc.ActualHeight));
                bool fullyOut = r.Right <= box.Left + 0.5 || r.Left >= box.Right - 0.5 || r.Bottom <= box.Top + 0.5 || r.Top >= box.Bottom - 0.5;
                bool inside = Inside(box, r.Left, r.Top, r.Right, r.Bottom, 1.5);
                if (!inside && a is ScrollViewer)
                {
                    if (fullyOut) { hidden = true; break; }
                    partialByScroll = true;
                }
            }
            if (hidden) { texts--; continue; }
            if (partialByScroll) { scrolled++; continue; }

            // (1) Does the text need more room than its TextBlock actually got?
            try
            {
                var probe = new TextBlock
                {
                    Text = tb.Text, FontSize = tb.FontSize, FontFamily = tb.FontFamily, FontWeight = tb.FontWeight, FontStyle = tb.FontStyle,
                    CharacterSpacing = tb.CharacterSpacing, LineHeight = tb.LineHeight, LineStackingStrategy = tb.LineStackingStrategy,
                    TextWrapping = tb.TextWrapping, IsTextScaleFactorEnabled = false, TextTrimming = TextTrimming.None, MaxLines = 0,
                };
                bool short_;
                if (tb.TextWrapping == TextWrapping.NoWrap)
                {
                    probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    short_ = probe.DesiredSize.Width > tb.ActualWidth + 1.0;
                }
                else
                {
                    // A single line is arranged at exactly its natural width. Re-measuring at that exact
                    // float value can round the other way and produce a phantom wrap; allow sub-pixel slack.
                    // Glyph advances are fractional: a single-line title can render completely at the
                    // width layout gave it while a re-measure at that width reports a tiny overflow.
                    probe.Measure(new Size(tb.ActualWidth + 2.0, double.PositiveInfinity));
                    short_ = probe.DesiredSize.Height > tb.ActualHeight + 1.0;
                }
                if (short_)
                {
                    clipped++;
                    if (clipRows.Count < 40)
                        clipRows.Add($"{who} {tb.ActualWidth:0.#}x{tb.ActualHeight:0.#} needs {probe.DesiredSize.Width:0.#}x{probe.DesiredSize.Height:0.#} wrap={tb.TextWrapping} parent={VisualTreeHelper.GetParent(tb)?.GetType().Name}");
                }
            }
            catch (Exception e) { Line("audit measure failed " + who + ": " + e.Message, true); }

            // (2) Is the arranged text box inside its immediate layout parent?
            DependencyObject? p = VisualTreeHelper.GetParent(tb);
            while (p != null && p is not FrameworkElement) p = VisualTreeHelper.GetParent(p);
            if (p is FrameworkElement pe && !ReferenceEquals(pe, root) && pe.ActualWidth > 0 && pe.ActualHeight > 0)
            {
                Rect pr = tb.TransformToVisual(pe).TransformBounds(new Rect(0, 0, tb.ActualWidth, tb.ActualHeight));
                if (pr.Left < -1.01 || pr.Top < -1.01 || pr.Right > pe.ActualWidth + 1.01 || pr.Bottom > pe.ActualHeight + 1.01)
                {
                    outside++;
                    if (outsideRows.Count < 40)
                        outsideRows.Add($"{who} at ({pr.Left:0.#},{pr.Top:0.#},{pr.Right:0.#},{pr.Bottom:0.#}) parent {pe.GetType().Name} {pe.ActualWidth:0.#}x{pe.ActualHeight:0.#}");
                }
            }

            // (3) Contrast of this text against the fills behind it.
            if (tb.Foreground is SolidColorBrush fsb)
            {
                Color fg = fsb.Color;
                byte alpha = (byte)Math.Round(fg.A * Math.Clamp(opacity, 0, 1));
                if (alpha > 0)
                {
                    Color bg = BackgroundOf(tb, root);
                    if (bg.A < 250) { noBg++; }
                    else
                    {
                        contrastChecked++;
                        Color shown = Over(Color.FromArgb(alpha, fg.R, fg.G, fg.B), bg);
                        double ratio = Ratio(shown, bg);
                        if (ratio < worst) { worst = ratio; worstWho = who + " " + tb.FontSize + "px on " + Hex(bg); }
                        if (ratio < 4.49)
                        {
                            contrastBad++;
                            if (contrastRows.Count < 60)
                                contrastRows.Add($"{who} {tb.FontSize:0.#}px fg {Hex(fg)} a={alpha} on {Hex(bg)} = {ratio:0.00}:1 parent={tb.Parent?.GetType().Name ?? "?"} op={opacity:0.##}");
                        }
                    }
                }
            }
            else noFg++;
        }
        Line($"texts visible={texts} icons={icons} scrolled={scrolled} clipped={clipped} outsideParent={outside} noForeground={noFg} noBackground={noBg}");
        Line($"contrast checked={contrastChecked} below4.5={contrastBad} worst={worst:0.00}:1 ({worstWho})");
        foreach (var row in clipRows) Line("clipped " + row, true);
        foreach (var row in outsideRows) Line("outside " + row, true);
        foreach (var row in contrastRows) Line("contrast " + row, true);
        if (clipped + outside + contrastBad > 0) { /* already counted per row; do not double count summary */ }
        SpacingAudit(all, root);
    }

    private static string Short(string s)
    {
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length <= 22 ? s : s[..21] + "…";
    }

    private void SpacingAudit(List<DependencyObject> all, DependencyObject root)
    {
        var found = new Dictionary<string, (int Count, string Example)>(StringComparer.Ordinal);
        void Off(string what, double a, double b, double c, double d, FrameworkElement fe)
        {
            static bool Bad(double v) => Math.Abs(v) > 0.01 && Math.Abs(v % 4) > 0.01;
            if (!Bad(a) && !Bad(b) && !Bad(c) && !Bad(d)) return;
            string key = $"{what} {a:0.#},{b:0.#},{c:0.#},{d:0.#}";
            string example = fe.GetType().Name + (string.IsNullOrEmpty(fe.Name) ? "" : "#" + fe.Name) + (string.IsNullOrEmpty(AutomationProperties.GetName(fe)) ? "" : $" [{AutomationProperties.GetName(fe)}]");
            found[key] = found.TryGetValue(key, out var cur) ? (cur.Count + 1, cur.Example) : (1, example);
        }
        int templateInternal = 0;
        foreach (var d in all)
        {
            if (d is not FrameworkElement fe || fe is TextBlock or FontIcon or RichTextBlock || fe.ActualWidth <= 0.5) continue;
            if (EffectiveOpacity(fe, root) < 0.05) continue;
            // Parts of a stock control template (ScrollViewer's content host, our switch's centred knob)
            // are fixed by the control's metric, not layout spacing chosen by the page.
            if (fe.Name is "ContentElement" or "KnobHost") { templateInternal++; continue; }
            var m = fe.Margin;
            Off("Margin", m.Left, m.Top, m.Right, m.Bottom, fe);
            if (fe is Border b)
            {
                var p = b.Padding;
                if (p.Left + p.Top + p.Right + p.Bottom > 0) Off("Border.Padding", p.Left, p.Top, p.Right, p.Bottom, fe);
            }
            if (fe is Control c)
            {
                var p = c.Padding;
                if (p.Left + p.Top + p.Right + p.Bottom > 0) Off("Control.Padding", p.Left, p.Top, p.Right, p.Bottom, fe);
            }
            if (fe is StackPanel sp && Math.Abs(sp.Spacing) > 0.01 && Math.Abs(sp.Spacing % 4) > 0.01)
            {
                string key = $"StackPanel.Spacing {sp.Spacing:0.#}";
                string example = sp.Name + (string.IsNullOrEmpty(sp.Name) ? "unnamed" : "");
                found[key] = found.TryGetValue(key, out var cur) ? (cur.Count + 1, cur.Example) : (1, example);
            }
            if (fe is Grid g)
            {
                foreach (var (name, v) in new[] { ("Grid.RowSpacing", g.RowSpacing), ("Grid.ColumnSpacing", g.ColumnSpacing) })
                    if (Math.Abs(v) > 0.01 && Math.Abs(v % 4) > 0.01)
                    {
                        string key = $"{name} {v:0.#}";
                        string example = g.Name + (string.IsNullOrEmpty(g.Name) ? "unnamed" : "");
                        found[key] = found.TryGetValue(key, out var cur) ? (cur.Count + 1, cur.Example) : (1, example);
                    }
            }
        }
        var ordered = found.OrderByDescending(k => k.Value.Count).ToList();
        Line($"spacing non4x distinct={ordered.Count} instances={ordered.Sum(p => p.Value.Count)} templateInternalsSkipped={templateInternal}");
        int shown = 0;
        foreach (var (key, info) in ordered)
        {
            if (shown++ >= 70) break;
            Line($"spacing {key} x{info.Count} e.g. {info.Example}", true);
        }
    }
}
