using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace GlassWidgets.Windows;

/// <summary>What starts a row: nothing, a dot, a pulsing dot or an icon.</summary>
internal sealed record Mark(string? Icon = null, Brush? Dot = null, bool Pulse = false)
{
    public static readonly Mark Pulsing = new(Pulse: true);
    public static Mark Of(string icon) => new(icon);
    public static Mark Colored(Brush b) => new(Dot: b);
}

/// <summary>
/// The pieces every widget is built from, so they look like one family. A detailed widget has 132 of height (326 wide
/// when it's a wide one, 132 when it's not): a header of 16 and up to four rows of 20. Everything is white on dark
/// glass; Ui.Alert is the one accent, for "this needs you".
/// </summary>
internal static class W
{
    // ---- Layout

    /// <summary>Children under each other with even gaps. Nulls are skipped.</summary>
    public static StackPanel Stack(double gap, params UIElement?[] children) => Pile(Orientation.Vertical, gap, children);
    /// <summary>Children beside each other with even gaps, centered on one line. Nulls are skipped.</summary>
    public static StackPanel Line(double gap, params UIElement?[] children) => Pile(Orientation.Horizontal, gap, children);

    private static StackPanel Pile(Orientation o, double gap, UIElement?[] children)
    {
        var p = new StackPanel { Orientation = o };
        foreach (var c in children)
        {
            if (c == null) continue;
            if (c is FrameworkElement f)
            {
                if (o == Orientation.Horizontal && f.ReadLocalValue(FrameworkElement.VerticalAlignmentProperty) == DependencyProperty.UnsetValue) f.VerticalAlignment = VerticalAlignment.Center;
                if (p.Children.Count > 0) f.Margin = o == Orientation.Vertical ? new Thickness(f.Margin.Left, gap, f.Margin.Right, f.Margin.Bottom) : new Thickness(gap, f.Margin.Top, f.Margin.Right, f.Margin.Bottom);
            }
            p.Children.Add(c);
        }
        return p;
    }

    /// <summary>`left` takes what `right` leaves, and is cut with an ellipsis when it's too long.</summary>
    public static DockPanel Split(UIElement left, params UIElement?[] right)
    {
        var d = new DockPanel { LastChildFill = true };
        var r = Line(6, right);
        r.VerticalAlignment = VerticalAlignment.Center;
        if (r.Children.Count > 0) { r.Margin = new Thickness(8, 0, 0, 0); DockPanel.SetDock(r, Dock.Right); d.Children.Add(r); }
        d.Children.Add(left);
        return d;
    }

    /// <summary>A widget's whole content: the header on top, then `body` in the rest.</summary>
    public static DockPanel Frame(UIElement header, UIElement body, double gap = 8)
    {
        var d = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(header, Dock.Top);
        d.Children.Add(header);
        d.Children.Add(new Border { Child = body, Margin = new Thickness(0, gap, 0, 0) });
        return d;
    }

    /// <summary>Equal columns.</summary>
    public static Grid Columns(double gap, params UIElement[] children)
    {
        var g = new Grid();
        for (var i = 0; i < children.Length; i++)
        {
            if (i > 0) g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(gap) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(children[i], i * 2);
            g.Children.Add(children[i]);
        }
        return g;
    }

    // ---- Words

    public static TextBlock Body(string t) => Ui.Text(t, 12);
    public static TextBlock Strong(string t) => Ui.Text(t, 12, null, FontWeights.SemiBold);
    public static TextBlock Quiet(string t) => Ui.Text(t, 10.5, Ui.Secondary);
    public static TextBlock Number(string t, double size = 10.5, Brush? color = null) => Ui.Text(t, size, color ?? Ui.Secondary, FontWeights.SemiBold, Ui.Display);
    /// <summary>Text that wraps onto at most `lines` lines.</summary>
    public static TextBlock Wrapped(string t, double size = 12, Brush? color = null, int lines = 3)
    {
        var b = Ui.Text(t, size, color);
        b.TextWrapping = TextWrapping.Wrap;
        b.LineHeight = Math.Ceiling(size * 1.36);
        b.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        b.MaxHeight = b.LineHeight * lines;
        return b;
    }

    // ---- Header and rows

    /// <summary>The widget's icon and name, with room for one or two small controls on the right.</summary>
    public static FrameworkElement Header(string kind, params UIElement?[] trailing) => HeaderNamed(WidgetCatalog.Find(kind)?.Title ?? kind, Icons.Of(kind), trailing);

    public static FrameworkElement HeaderNamed(string title, string icon, params UIElement?[] trailing)
    {
        var label = new DockPanel();
        var i = Icons.Make(icon, 11, Ui.Secondary);
        i.Margin = new Thickness(0, 1, 6, 0);
        label.Children.Add(i);
        var t = Ui.Label(title);
        t.VerticalAlignment = VerticalAlignment.Center;
        label.Children.Add(t);
        var s = Split(label, trailing);
        s.Height = 16;
        return s;
    }

    /// <summary>One line of a list, 20 high: a mark, a title, a quiet detail, then a short value and any buttons.</summary>
    public static FrameworkElement Row(string title, string? detail = null, Mark? mark = null, string? value = null, bool alert = false,
        bool strong = true, Action? onClick = null, string? tip = null, params UIElement?[] trailing)
    {
        // The title keeps its room and the detail gives way first.
        var text = new Lead { VerticalAlignment = VerticalAlignment.Center };
        var name = strong ? Strong(title) : Body(title);
        name.VerticalAlignment = VerticalAlignment.Center;
        text.Children.Add(name);
        if (!string.IsNullOrEmpty(detail))
        {
            var d = Quiet(detail);
            d.VerticalAlignment = VerticalAlignment.Center;
            d.Margin = new Thickness(7, 1, 0, 0);
            text.Children.Add(d);
        }
        var left = new DockPanel();
        if (mark != null)
        {
            FrameworkElement m = mark.Icon != null ? Icons.Make(mark.Icon, 11, mark.Dot ?? Ui.Secondary) : mark.Pulse ? PulsingDot() : Dot(mark.Dot ?? Ui.Primary);
            m.Margin = new Thickness(0, 0, 7, 0);
            if (mark.Icon != null) m.Width = 15;
            left.Children.Add(m);
        }
        left.Children.Add(text);
        UIElement lead = left;
        if (onClick != null) { var b = Flat(left, onClick, tip ?? title); b.HorizontalContentAlignment = HorizontalAlignment.Stretch; lead = b; }
        var all = new List<UIElement?>();
        if (value != null) all.Add(Number(value, 10.5, alert ? Ui.Alert : Ui.Secondary));
        all.AddRange(trailing);
        var row = Split(lead, [.. all]);
        row.Height = 20;
        if (tip != null) row.ToolTip = tip;
        return row;
    }

    /// <summary>Texts side by side that never ask for more than there is, so a long one ends in dots instead of being cut.</summary>
    private sealed class Lead : Panel
    {
        protected override Size MeasureOverride(Size available)
        {
            double x = 0, tall = 0;
            foreach (UIElement c in InternalChildren)
            {
                c.Measure(new Size(Math.Max(0, available.Width - x), available.Height));
                x += c.DesiredSize.Width;
                tall = Math.Max(tall, c.DesiredSize.Height);
            }
            return new Size(Math.Min(x, available.Width), tall);
        }

        protected override Size ArrangeOverride(Size final)
        {
            var x = 0.0;
            foreach (UIElement c in InternalChildren)
            {
                var w = Math.Min(c.DesiredSize.Width, Math.Max(0, final.Width - x));
                c.Arrange(new Rect(x, 0, w, final.Height));
                x += w;
            }
            return final;
        }
    }

    public static Ellipse Dot(Brush color, double size = 6) => new() { Width = size, Height = size, Fill = color, VerticalAlignment = VerticalAlignment.Center };

    public static Ellipse PulsingDot()
    {
        var e = Dot(Ui.Primary, 7);
        if (!Ui.Motion) return e;
        var pulse = new DoubleAnimation(1, 0.25, TimeSpan.FromSeconds(0.8)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
        // Every step redraws the whole see-through window, so a few a second are enough.
        Timeline.SetDesiredFrameRate(pulse, 20);
        e.Loaded += (_, _) => e.BeginAnimation(UIElement.OpacityProperty, pulse);
        // Views are redrawn all the time, and a dot that was replaced would keep pulsing until memory is next cleaned up.
        e.Unloaded += (_, _) => e.BeginAnimation(UIElement.OpacityProperty, null);
        return e;
    }

    // ---- Buttons

    private static readonly ControlTemplate FlatTemplate = (ControlTemplate)XamlReader.Parse("""
        <ControlTemplate TargetType="Button" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Border x:Name="b" Background="{TemplateBinding Background}" CornerRadius="9" Padding="{TemplateBinding Padding}">
            <ContentPresenter HorizontalAlignment="{TemplateBinding HorizontalContentAlignment}" VerticalAlignment="Center"/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="b" Property="Opacity" Value="0.82"/></Trigger>
            <Trigger Property="IsPressed" Value="True"><Setter TargetName="b" Property="Opacity" Value="0.6"/></Trigger>
            <Trigger Property="IsEnabled" Value="False"><Setter TargetName="b" Property="Opacity" Value="0.4"/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """);

    /// <summary>Makes anything clickable without changing how it looks. `name` is what a screen reader says.</summary>
    public static Button Flat(object content, Action onClick, string name)
    {
        var b = new Button { Content = content, Template = FlatTemplate, Background = Brushes.Transparent, Cursor = Cursors.Hand, Focusable = true, Padding = new Thickness(0), FocusVisualStyle = null };
        AutomationProperties.SetName(b, name);
        b.Click += (_, _) => onClick();
        return b;
    }

    /// <summary>A small capsule button, 18 high.</summary>
    public static Button Chip(string title, Action onClick, string? icon = null, bool prominent = false, string? tip = null)
    {
        var color = prominent ? Ui.Ink : Ui.Primary;
        var label = Ui.Text(title, 10.5, color, FontWeights.SemiBold);
        var b = Flat(icon == null ? label : Line(4, Icons.Make(icon, 9, color), label), onClick, tip ?? title);
        b.Background = prominent ? Ui.White(0.9) : Ui.Chip;
        b.Padding = new Thickness(8, 0, 8, 1);
        b.Height = 18;
        b.HorizontalAlignment = HorizontalAlignment.Left;
        b.VerticalAlignment = VerticalAlignment.Center;
        if (tip != null) b.ToolTip = tip;
        return b;
    }

    /// <summary>Copies text and says so for a moment.</summary>
    public static Button Copy(string title, Func<string> text)
    {
        Button? b = null;
        b = Chip(title, () =>
        {
            var ok = Clip.Copy(text());
            ((TextBlock)b!.Content).Text = ok ? "Copied" : "Try again";
            Later(1.5, () => ((TextBlock)b.Content).Text = title);
        });
        return b;
    }

    /// <summary>An icon alone, 18 x 18. `tip` says what it does.</summary>
    public static Button IconButton(string icon, string tip, Action onClick, double size = 11, bool lit = false)
    {
        var b = Flat(Icons.Make(icon, size, lit ? Ui.Primary : Ui.Secondary), onClick, tip);
        b.Width = b.Height = 18;
        b.ToolTip = tip;
        b.VerticalAlignment = VerticalAlignment.Center;
        return b;
    }

    /// <summary>Small words in the header that switch what's shown. The chosen one is lit.</summary>
    public static StackPanel Tabs<T>(IEnumerable<(T Value, string Title)> tabs, T chosen, Action<T> pick) =>
        Line(10, [.. tabs.Select(t => Flat(Ui.Text(t.Title, 10.5, Equals(t.Value, chosen) ? Ui.Primary : Ui.Tertiary, FontWeights.SemiBold), () => pick(t.Value), t.Title))]);

    // ---- Nothing to show yet

    /// <summary>What a widget shows before it's set up: a sentence, and a button if there's a next step.</summary>
    public static UIElement Hint(string text, string? button = null, Action? onClick = null)
    {
        var s = Stack(9, Wrapped(text, 12, Ui.Secondary), button != null ? Chip(button, onClick ?? (() => { }), prominent: true) : null);
        s.VerticalAlignment = VerticalAlignment.Center;
        return s;
    }

    /// <summary>"All done" and the like: an icon, a line and a quieter one.</summary>
    public static UIElement Empty(string icon, string title, string? detail = null)
    {
        var text = Stack(2, Strong(title), detail != null ? Wrapped(detail, 10.5, Ui.Secondary, 2) : null);
        text.VerticalAlignment = VerticalAlignment.Center;
        var d = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        var i = Icons.Make(icon, 20, Ui.Secondary);
        i.Margin = new Thickness(2, 0, 14, 0);
        d.Children.Add(i);
        d.Children.Add(text);
        return d;
    }

    // ---- Gauges

    public static Meter MeterBar(double value, double height = 4, Brush? color = null) => new(height) { Value = value, Fill = color };
    public static RingGauge Ring(double value, double size, double line = 5, Brush? color = null) => new() { Value = value, Width = size, Height = size, Line = line, Color = color ?? Ui.Primary };
    public static Spark SparkLine(IReadOnlyList<double> values, double line = 1.5) => new() { Values = values, Line = line };
    public static Spark SparkBars(IReadOnlyList<double> values) => new() { Values = values, AsBars = true };

    // ---- Typing

    /// <summary>
    /// The underlined text field used inside widgets. Make it through FeatureView.Keep, so it isn't replaced while
    /// someone types. Enter calls `onEnter` with the text.
    /// </summary>
    public static TextBox Field(string placeholder, Action<string>? onEnter = null, string text = "", bool lines = false)
    {
        var box = new TextBox
        {
            Text = text, FontSize = 12.5, FontFamily = Ui.Font, Foreground = Ui.Primary, CaretBrush = Ui.Primary, Background = Brushes.Transparent, BorderBrush = Ui.Track,
            BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(-2, 3, 0, 3), AcceptsReturn = lines, TextWrapping = lines ? TextWrapping.Wrap : TextWrapping.NoWrap,
            SelectionBrush = Ui.White(0.4), VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
        };
        box.Template = FieldTemplate;
        box.Tag = placeholder;
        AutomationProperties.SetName(box, placeholder);
        if (onEnter != null) box.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter && !(lines && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))) { e.Handled = true; onEnter(box.Text); } };
        return box;
    }

    private static readonly ControlTemplate FieldTemplate = (ControlTemplate)XamlReader.Parse("""
        <ControlTemplate TargetType="TextBox" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Border x:Name="line" BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="{TemplateBinding BorderThickness}" Background="{TemplateBinding Background}">
            <Grid>
              <TextBlock x:Name="hint" Text="{Binding Tag, RelativeSource={RelativeSource TemplatedParent}}" Foreground="#73FFFFFF" Margin="0,3,0,3" TextTrimming="CharacterEllipsis" Visibility="Collapsed" IsHitTestVisible="False"/>
              <ScrollViewer x:Name="PART_ContentHost" Margin="{TemplateBinding Padding}" Focusable="False"/>
            </Grid>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="Text" Value=""><Setter TargetName="hint" Property="Visibility" Value="Visible"/></Trigger>
            <Trigger Property="IsKeyboardFocused" Value="True"><Setter TargetName="line" Property="BorderBrush" Value="#66FFFFFF"/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """);

    // ---- Helpers

    /// <summary>Runs something once, a little later, on the UI thread.</summary>
    public static DispatcherTimer Later(double seconds, Action work)
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        t.Tick += (_, _) => { t.Stop(); work(); };
        t.Start();
        return t;
    }
}

/// <summary>A ring that fills clockwise from the top.</summary>
internal sealed class RingGauge : FrameworkElement
{
    public double Value { get; set; }
    public double Line { get; set; } = 5;
    public Brush Color { get; set; } = Ui.Primary;

    protected override void OnRender(DrawingContext dc)
    {
        var r = Math.Max(0, (Math.Min(ActualWidth, ActualHeight) - Line) / 2);
        var c = new Point(ActualWidth / 2, ActualHeight / 2);
        dc.DrawEllipse(null, new Pen(Ui.Track, Line), c, r, r);
        var v = double.IsFinite(Value) ? Math.Clamp(Value, 0, 1) : 0;
        if (v <= 0.001) return;
        var pen = new Pen(Color, Line) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        if (v > 0.999) { dc.DrawEllipse(null, pen, c, r, r); return; }
        var a = v * 2 * Math.PI;
        var g = new StreamGeometry();
        using (var s = g.Open())
        {
            s.BeginFigure(new Point(c.X, c.Y - r), false, false);
            s.ArcTo(new Point(c.X + r * Math.Sin(a), c.Y - r * Math.Cos(a)), new Size(r, r), 0, v > 0.5, SweepDirection.Clockwise, true, false);
        }
        dc.DrawGeometry(null, pen, g);
    }
}

/// <summary>Recent values as a filled line or slim bars, scaled from zero to their own peak.</summary>
internal sealed class Spark : FrameworkElement
{
    public IReadOnlyList<double> Values { get; set; } = [];
    public double Line { get; set; } = 1.5;
    public bool AsBars { get; set; }

    protected override void OnRender(DrawingContext dc)
    {
        var v = Values.Select(x => double.IsFinite(x) ? Math.Max(0, x) : 0).ToList();
        double w = ActualWidth, h = ActualHeight;
        if (v.Count == 0 || w <= 0 || h <= 0) return;
        var peak = Math.Max(v.Max(), 1e-12);
        if (AsBars)
        {
            var bar = Math.Max(1, (w - 2 * (v.Count - 1)) / v.Count);
            for (var i = 0; i < v.Count; i++)
            {
                var tall = Math.Max(2, h * v[i] / peak);
                dc.DrawRoundedRectangle(Ui.White(i == v.Count - 1 ? 0.92 : 0.34), null, new Rect(i * (bar + 2), h - tall, bar, tall), Math.Min(bar / 2, 2), Math.Min(bar / 2, 2));
            }
            return;
        }
        if (v.Count < 2) return;
        var points = v.Select((x, i) => new Point(i * w / (v.Count - 1), h - x / peak * (h - Line * 2) - Line)).ToList();
        StreamGeometry Shape(bool fill)
        {
            var g = new StreamGeometry();
            using var s = g.Open();
            s.BeginFigure(points[0], fill, fill);
            s.PolyLineTo(points.Skip(1).ToList(), true, true);
            if (fill) s.PolyLineTo([new Point(w, h), new Point(0, h)], false, false);
            return g;
        }
        dc.DrawGeometry(new LinearGradientBrush(Color.FromArgb(56, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90), null, Shape(true));
        dc.DrawGeometry(null, new Pen(Ui.White(0.9), Line) { LineJoin = PenLineJoin.Round }, Shape(false));
    }
}

/// <summary>Copies text the way Ctrl+C would.</summary>
internal static class Clip
{
    /// <summary>False when another program is holding the clipboard.</summary>
    public static bool Copy(string text)
    {
        try { Clipboard.SetDataObject(text, true); return true; } catch (System.Runtime.InteropServices.ExternalException) { return false; }
    }
}
