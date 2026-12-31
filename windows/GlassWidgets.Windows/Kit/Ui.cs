using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace GlassWidgets.Windows;

/// <summary>Shared look: colours, type and small controls, matching the Mac widgets.</summary>
internal static class Ui
{
    public static readonly FontFamily Font = new("Segoe UI Variable Text, Segoe UI");
    public static readonly FontFamily Display = new("Segoe UI Variable Display, Segoe UI");

    public static Brush White(double opacity) => Frozen(new SolidColorBrush(Color.FromArgb((byte)(opacity * 255), 255, 255, 255)));
    public static readonly Brush Primary = White(1);
    public static readonly Brush Secondary = White(0.58);
    public static readonly Brush Tertiary = White(0.32);
    public static readonly Brush Track = White(0.14);
    public static readonly Brush Chip = White(0.12);
    /// <summary>The one accent: something needs the person.</summary>
    public static readonly Brush Alert = Frozen(new SolidColorBrush(Color.FromRgb(255, 184, 107)));
    /// <summary>Dark text on a white button.</summary>
    public static readonly Brush Ink = Frozen(new SolidColorBrush(Color.FromRgb(24, 24, 26)));
    /// <summary>Off in offscreen drawings, and when the person turned animations off in Windows.</summary>
    public static bool Motion => !AppPaths.IsTemporary && SystemParameters.ClientAreaAnimation;

    public static Brush Hex(string hex) { try { return Frozen(new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex))); } catch (FormatException) { return Track; } }

    private static Brush Frozen(SolidColorBrush b) { b.Freeze(); return b; }

    public static TextBlock Text(string text, double size = 12, Brush? color = null, FontWeight? weight = null, FontFamily? family = null) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = color ?? Primary,
        FontWeight = weight ?? FontWeights.Normal,
        FontFamily = family ?? Font,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    public static TextBlock Label(string text) => Text(text, 11, Secondary, FontWeights.SemiBold);

    public static TextBlock Hint(string text) => new()
    {
        Text = text, FontSize = 10.5, Foreground = Tertiary, FontFamily = Font, TextWrapping = TextWrapping.Wrap,
    };

    /// <summary>
    /// Makes an element act like a button: it fires only when the press began on it and the release lands
    /// on it. Without this, releasing a drag that started elsewhere (or on a pill a rebuild has since
    /// replaced) over "Unpair" would unpair. Marks the mouse events handled so they don't start a window drag.
    /// </summary>
    public static void OnClick(UIElement target, Action onClick)
    {
        var pressed = false;
        target.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            pressed = target.CaptureMouse();
        };
        target.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (!pressed) return;
            pressed = false;
            // While captured, the release is routed here wherever the cursor is, so check it's still over us.
            var p = e.GetPosition(target);
            var inside = p.X >= 0 && p.Y >= 0 && p.X < target.RenderSize.Width && p.Y < target.RenderSize.Height;
            target.ReleaseMouseCapture();
            if (inside) onClick();
        };
        // Capture is lost when the element leaves the tree (a rebuild) or another window takes the mouse.
        target.LostMouseCapture += (_, _) => pressed = false;
    }

    /// <summary>A rounded pill button.</summary>
    public static Border Pill(string text, Action onClick, bool primary = true, double size = 12)
    {
        var label = Text(text, size, primary ? Brushes.Black : Primary, FontWeights.SemiBold);
        var pill = new Capsule
        {
            Child = label,
            Background = primary ? White(0.9) : Chip,
            Padding = new Thickness(12, 4, 12, 5),
            Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        OnClick(pill, onClick);
        return pill;
    }

    /// <summary>A dashed rounded rectangle with content centred in it.</summary>
    public static Grid DashedBox(UIElement content, double radius = 14)
    {
        var grid = new Grid();
        grid.Children.Add(new Rectangle
        {
            Stroke = White(0.35), StrokeThickness = 1, StrokeDashArray = [4, 3], RadiusX = radius, RadiusY = radius,
        });
        grid.Children.Add(content);
        return grid;
    }

    public static string Percent(double v) => $"{Math.Round(v * 100)}%";

    public static string Bits(double bytesPerSecond)
    {
        var bits = bytesPerSecond * 8;
        if (bits >= 1e9) return $"{bits / 1e9:0.0} Gb/s";
        if (bits >= 1e6) return $"{bits / 1e6:0.0} Mb/s";
        return $"{bits / 1e3:0} Kb/s";
    }

    public static string Ago(DateTime utc)
    {
        var s = (int)(DateTime.UtcNow - utc).TotalSeconds;
        if (s < 60) return "just now";
        if (s < 3600) return $"{s / 60}m ago";
        return $"{s / 3600}h ago";
    }
}

/// <summary>Thin rounded progress bar.</summary>
internal sealed class Meter : FrameworkElement
{
    private double _value;
    public double Value { get => _value; set { _value = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0; InvalidateVisual(); } }
    public Brush? Fill { get; set; }

    public Meter(double height = 4)
    {
        Height = height;
        VerticalAlignment = VerticalAlignment.Center;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var h = ActualHeight;
        var r = h / 2;
        dc.DrawRoundedRectangle(Ui.Track, null, new Rect(0, 0, ActualWidth, h), r, r);
        if (_value > 0.001)
            dc.DrawRoundedRectangle(Fill ?? Ui.White(0.88), null, new Rect(0, 0, Math.Max(h, ActualWidth * _value), h), r, r);
    }
}

/// <summary>Label, bar, value: one row of a stats widget.</summary>
internal sealed class StatRow : Grid
{
    private readonly TextBlock _name = Ui.Text("", 10.5, Ui.Secondary);
    private readonly Meter _meter = new();
    private readonly TextBlock _value = Ui.Text("", 11, Ui.Primary, FontWeights.SemiBold, Ui.Display);

    public StatRow()
    {
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        _value.TextAlignment = TextAlignment.Right;
        _meter.Margin = new Thickness(0, 0, 8, 0);
        SetColumn(_meter, 1);
        SetColumn(_value, 2);
        Children.Add(_name);
        Children.Add(_meter);
        Children.Add(_value);
        Margin = new Thickness(0, 4, 0, 4);
    }

    public void Set(string name, double fraction, string value)
    {
        _name.Text = name;
        _meter.Value = fraction;
        _value.Text = value;
    }
}

internal static class NumberFormat
{
    public static string Gb(double bytes) => (bytes / 1073741824).ToString("0.0", CultureInfo.InvariantCulture) + "G";
}

/// <summary>A border with fully round ends. A corner radius that's simply too big turns into an oval in WPF.</summary>
internal sealed class Capsule : Border
{
    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        CornerRadius = new CornerRadius(Math.Min(info.NewSize.Width, info.NewSize.Height) / 2);
    }
}
