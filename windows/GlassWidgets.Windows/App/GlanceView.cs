using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace GlassWidgets.Windows;

/// <summary>The simple look of any widget: one big value or shape, and a few words.</summary>
internal sealed class GlanceView : ContentControl
{
    private readonly WidgetStore _store;
    private readonly DispatcherTimer _timer = new();
    private Glance? _shown;
    private string _font = "";

    public GlanceView(WidgetStore store)
    {
        _store = store;
        Focusable = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        _timer.Tick += (_, _) => { if (AppHost.AnyVisible) Rebuild(); };
        Loaded += (_, _) => { _store.Changed -= Rebuild; _store.Changed += Rebuild; Rebuild(); _timer.Start(); };
        Unloaded += (_, _) => { _store.Changed -= Rebuild; _timer.Stop(); };
    }

    public void Rebuild()
    {
        Glance g;
        try { g = _store.Glance(DateTime.UtcNow); }
        catch (Exception e) { Log.Error("Glance " + _store.GetType().Name, e); Broken = e; g = new Glance("–", "try again soon"); }
        _timer.Interval = TimeSpan.FromSeconds(Math.Max(0.5, _store.GlanceInterval.TotalSeconds));
        if (g == _shown && _font == SimpleFont.Current && g.Art is null or Art.Icon or Art.Ring or Art.Dots && Content != null) return;
        (_shown, _font) = (g, SimpleFont.Current);
        Content = Draw(g);
        AutomationProperties.SetName(this, string.Join(" ", new[] { g.Value, g.Unit, g.Caption }.Where(s => !string.IsNullOrEmpty(s))));
    }

    public Exception? Broken { get; private set; }

    private static Grid Draw(Glance g)
    {
        var root = new Grid { ClipToBounds = true };
        var accent = g.Alert ? Ui.Alert : Ui.Primary;
        if (g.Art is Art.Picture { Source: ImageSource image })
        {
            var clip = new Border { CornerRadius = new CornerRadius(20), Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill } };
            root.Children.Add(clip);
            root.Children.Add(new Border { CornerRadius = new CornerRadius(20), Background = new LinearGradientBrush(Color.FromArgb(0, 0, 0, 0), Color.FromArgb(180, 0, 0, 0), new Point(0, 0.45), new Point(0, 1)) });
        }
        if (g.Art is Art.Line line)
        {
            var s = W.SparkLine(line.Values, 1.2);
            s.Height = 30; s.Opacity = 0.6; s.VerticalAlignment = VerticalAlignment.Bottom;
            // Between the value and the caption, so it never runs through the words.
            s.Margin = new Thickness(4, 0, 4, 40);
            root.Children.Add(s);
        }
        UIElement? hero = g.Art switch
        {
            Art.Ring r => new Grid { Width = 92, Height = 92, Children = { W.Ring(r.Value, 92, 3, accent), Fit(Value(g, 28), 62) } },
            Art.Icon i => Icons.Make(i.Name, 42, accent),
            Art.Drawing d => d.Make() as UIElement is { } made ? new Grid { Width = 84, Height = 84, Children = { made } } : null,
            Art.Swatches s => Overlapping(s.Hex),
            Art.Dots d => Centered(10, Fit(Value(g, 44), 136), Dots(d, accent)),
            Art.Bars b => Centered(8, Fit(Value(g, 36), 136), new Grid { Width = 84, Height = 24, Children = { W.SparkBars(b.Values.TakeLast(16).ToList()) } }),
            Art.Picture => null,
            Art.Line => Fit(Value(g, 46), 136, 26),
            _ => Fit(Value(g, 52), 136),
        };
        if (hero is FrameworkElement h) { h.HorizontalAlignment = HorizontalAlignment.Center; h.VerticalAlignment = VerticalAlignment.Center; h.Margin = new Thickness(h.Margin.Left, 0, h.Margin.Right, h.Margin.Bottom + 20); }
        if (hero != null) root.Children.Add(hero);
        var caption = SimpleFont.Caption(g.Caption, g.Alert ? Ui.Alert : g.Art is Art.Picture ? Ui.Primary : Ui.Secondary);
        var words = Fit(caption, 136);
        words.VerticalAlignment = VerticalAlignment.Bottom;
        words.Margin = new Thickness(0, 0, 0, 16);
        root.Children.Add(words);
        return root;
    }

    /// <summary>Shrinks what's wider than `width` instead of cutting it.</summary>
    private static Viewbox Fit(UIElement e, double width, double bottom = 0) =>
        new() { Child = e, MaxWidth = width, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, bottom) };

    private static StackPanel Value(Glance g, double size)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        var v = SimpleFont.Hero(g.Value, size);
        p.Children.Add(v);
        if (!string.IsNullOrEmpty(g.Unit))
        {
            var small = Math.Max(size * 0.34, 12);
            var u = SimpleFont.Hero(g.Unit, small, Ui.Secondary);
            u.VerticalAlignment = VerticalAlignment.Bottom;
            u.Margin = new Thickness(2, 0, 0, size * 0.17);
            p.Children.Add(u);
        }
        return p;
    }

    private static StackPanel Centered(double gap, params UIElement[] children)
    {
        var s = W.Stack(gap, children);
        foreach (FrameworkElement c in s.Children) c.HorizontalAlignment = HorizontalAlignment.Center;
        return s;
    }

    private static StackPanel Dots(Art.Dots d, Brush on) =>
        W.Line(5, [.. Enumerable.Range(0, Math.Clamp(d.Of, 0, 12)).Select(i => W.Dot(i < d.On ? on : Ui.Track, 5))]);

    private static StackPanel Overlapping(IReadOnlyList<string> hex)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var h in hex.Take(4))
            p.Children.Add(new Ellipse { Width = 40, Height = 40, Fill = Ui.Hex(h), Stroke = Ui.White(0.25), StrokeThickness = 0.7, Margin = new Thickness(p.Children.Count > 0 ? -10 : 0, 0, 0, 0) });
        return p;
    }
}

/// <summary>The lettering of the simple look.</summary>
internal static class SimpleFont
{
    public static readonly (string Id, string Title)[] All = [("thin", "Thin"), ("bold", "Bold"), ("serif", "Serif"), ("mono", "Mono")];
    public static string Current { get; set; } = "thin";

    private static readonly FontFamily Thin = new("Segoe UI Variable Display Light, Segoe UI Light"), Serif = new("Georgia"), Mono = new("Cascadia Mono, Consolas");

    public static TextBlock Hero(string text, double size, Brush? color = null) => Current switch
    {
        "bold" => Ui.Text(text, size, color, FontWeights.SemiBold, Ui.Display),
        "serif" => Ui.Text(text, size, color, FontWeights.Normal, Serif),
        "mono" => Ui.Text(text, size * 0.86, color, FontWeights.Light, Mono),
        _ => Ui.Text(text, size, color, FontWeights.Light, Thin),
    };

    public static TextBlock Caption(string text, Brush color)
    {
        var t = Current switch
        {
            "serif" => Ui.Text(text, 12.5, color, null, Serif),
            "mono" => Ui.Text(text, 10.5, color, null, Mono),
            "bold" => Ui.Text(text, 11.5, color, FontWeights.SemiBold),
            _ => Ui.Text(text, 11.5, color),
        };
        if (Current == "serif") t.FontStyle = FontStyles.Italic;
        return t;
    }
}
