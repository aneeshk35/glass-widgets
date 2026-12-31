using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using GlassWidgets.Features.Models;

namespace GlassWidgets.Windows.Features.Models;

/// <summary>Filled is working, amber is trouble, hollow is "couldn't check".</summary>
internal static class StatusDots
{
    public static Ellipse Dot(AiLevel level, double size = 7) => new()
    {
        Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center, StrokeThickness = 1, Stroke = level == AiLevel.Unknown ? Ui.Secondary : null,
        Fill = level switch { AiLevel.Unknown => null, AiLevel.Fine => Ui.White(0.9), AiLevel.Maintenance => Ui.Tertiary, _ => Ui.Alert },
    };

    /// <summary>One dot per service in a circle, for the simple look (84 x 84).</summary>
    public static object Ring(IReadOnlyList<AiLevel> levels, bool waiting)
    {
        const double middle = 42;
        var all = new Canvas { Width = middle * 2, Height = middle * 2 };
        var radius = levels.Count > 1 ? 31 : 0;
        for (var i = 0; i < levels.Count; i++)
        {
            var angle = i * 2 * Math.PI / levels.Count - Math.PI / 2;
            var dot = Dot(levels[i], AiStatusStore.Bad(levels[i]) ? 17 : 12);
            Canvas.SetLeft(dot, middle + Math.Cos(angle) * radius - dot.Width / 2);
            Canvas.SetTop(dot, middle + Math.Sin(angle) * radius - dot.Height / 2);
            all.Children.Add(dot);
        }
        if (levels.Count < 2) return all;
        var bad = levels.Any(AiStatusStore.Bad);
        var icon = Icons.Make(waiting ? "more" : bad ? "warning" : levels.Contains(AiLevel.Unknown) ? "question" : "check", 17, bad ? Ui.Alert : Ui.Secondary);
        all.Children.Add(new Grid { Width = middle * 2, Height = middle * 2, Children = { icon } });
        return all;
    }
}

internal sealed class AiStatusView(AiStatusStore store) : FeatureView<AiStatusStore>(store)
{
    protected override TimeSpan? Tick => TimeSpan.FromMinutes(1);

    protected override UIElement Build()
    {
        var footer = W.Wrapped(Store.Line(DateTime.UtcNow), 10.5, Store.Worst == null ? Ui.Secondary : Ui.Primary, 2);
        return W.Frame(W.HeaderNamed("AI Status", Icons.Of("aiStatus")), M.Ends(W.Stack(0, [.. Store.Services.Select(Row)]), footer), 5);
    }

    private UIElement Row(AiService service)
    {
        // Null until it was checked for the first time.
        var health = Store.Health.GetValueOrDefault(service);
        var level = health?.Level ?? AiLevel.Unknown;
        var word = health == null ? "" : AiStatusStore.Word(level);
        var name = Ui.Text(AiStatusStore.Title(service), 11.5, health != null && level == AiLevel.Unknown ? Ui.Secondary : Ui.Primary, FontWeights.Medium);
        var line = W.Split(W.Line(7, StatusDots.Dot(level), name), Ui.Text(word, 10.5, AiStatusStore.Bad(level) ? Ui.Alert : Ui.Secondary));
        var b = W.Flat(line, () => OpenIn.Url(AiStatusStore.Page(service)), $"{AiStatusStore.Title(service)}, {(health == null ? "checking" : level == AiLevel.Fine ? "working" : word)}");
        b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        b.Height = 15.5;
        return M.Tip(b, health?.Title ?? $"Open {AiStatusStore.Title(service)}'s status page");
    }

    public static UIElement Options(AiStatusStore store)
    {
        var rows = AiStatusStore.Everything.Select(s =>
        {
            var on = O.Switch(!store.Hidden.Contains(s), v => store.SetShown(s, v), AiStatusStore.Title(s));
            // At least one always stays on.
            on.IsEnabled = store.Services.Count > 1 || store.Hidden.Contains(s);
            return O.Setting(AiStatusStore.Title(s), null, on);
        });
        return O.Stack([.. rows, O.Note("Checked every 3 minutes while you can see the widget. A hollow dot means the page didn't reply.")]);
    }
}
