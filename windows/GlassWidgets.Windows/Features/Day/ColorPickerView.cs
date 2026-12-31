using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using GlassWidgets.Features.Day;

namespace GlassWidgets.Windows.Features.Day;

internal sealed class ColorPickerView(ColorPickerStore store) : FeatureView<ColorPickerStore>(store)
{
    private void Pick() => _ = Store.Pick();

    protected override UIElement Build()
    {
        if (Store.Current is not { } now)
            return W.Frame(W.HeaderNamed("Colors", Icons.Of("colorPicker")), W.Hint(Store.Message ?? "Pick any color on your screen. It's copied for you.", "Pick a color", Pick));
        var dots = W.Stack(7, Row(0), Store.Swatches.Count > 4 ? Row(4) : null);
        dots.VerticalAlignment = VerticalAlignment.Center;
        return W.Frame(W.HeaderNamed("Colors", Icons.Of("colorPicker"), DayUi.InHeader(W.Chip("Pick", Pick, prominent: true, tip: "Pick a color on your screen"))), DayUi.Dock(null, Details(now), dots), 4);
    }

    private Grid Row(int from)
    {
        var g = new Grid();
        for (var i = 0; i < 4; i++)
        {
            // Even space between them, and none at the edges.
            if (i > 0) g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var e = from + i < Store.Swatches.Count ? Dot(from + i) : new Ellipse { Width = 25, Height = 25, Stroke = Ui.Track, StrokeThickness = 1 };
            Grid.SetColumn(e, i * 2);
            g.Children.Add(e);
        }
        return g;
    }

    private FrameworkElement Dot(int index)
    {
        var s = Store.Swatches[index];
        var circle = new Grid { Width = 25, Height = 25, Children = { new Ellipse { Fill = Paint(s), Stroke = Ui.White(0.25), StrokeThickness = 0.5 } } };
        if (index == Store.Selected) circle.Children.Add(new Ellipse { Margin = new Thickness(-3), Stroke = Ui.White(0.9), StrokeThickness = 1.5 });
        var b = W.Flat(circle, () => Store.Copy(index), ColorMath.Text(s, ColorForm.Hex));
        b.ToolTip = $"Copy {ColorMath.Text(s, Store.Form)}";
        return b;
    }

    private UIElement Details(Swatch s)
    {
        var (white, black) = ColorMath.Contrast(s);
        return W.Stack(3, DayUi.Shrink(W.Number(Store.Message ?? ColorMath.Text(s, Store.Form), 12, Ui.Primary)), W.Line(8, Ratio(white, Brushes.White, "white"), Ratio(black, Brushes.Black, "black")));
    }

    /// <summary>4.5 is what small text needs to be readable (WCAG AA).</summary>
    private static UIElement Ratio(double v, Brush on, string name)
    {
        var dot = new Ellipse { Width = 8, Height = 8, Fill = on, Stroke = Ui.White(0.4), StrokeThickness = 0.5 };
        var line = W.Line(4, dot, W.Number(ColorMath.Ratio(v), 10.5, v >= 4.5 ? Ui.Primary : Ui.Tertiary));
        line.Background = Brushes.Transparent;
        line.ToolTip = $"Contrast with {name}: {ColorMath.Ratio(v)} to 1. {ColorMath.Advice(v)}";
        return line;
    }

    private static SolidColorBrush Paint(Swatch s) => new(Color.FromRgb(s.R, s.G, s.B));
}

internal static class ColorPickerOptions
{
    public static UIElement Make(ColorPickerStore store) => O.Stack(
        O.Pick("Copy as", ColorMath.Forms, store.Form, store.SetForm),
        store.Current is { } s ? Ui.Text(ColorMath.Text(s, store.Form), 11.5, Ui.Secondary, null, new FontFamily("Cascadia Mono, Consolas")) : null,
        O.Note("While picking, the arrow keys move by one pixel, Enter picks and Esc cancels."),
        O.Note("The numbers under a color are its contrast with white and with black. Small text needs 4.5 or more."),
        O.Button("Clear colors", store.Clear, enabled: store.Swatches.Count > 0));
}
