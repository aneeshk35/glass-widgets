using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GlassWidgets.Features.Models;

namespace GlassWidgets.Windows.Features.Models;

internal sealed class ModelBoardView : FeatureView<ModelBoardStore>
{
    public ModelBoardView(ModelBoardStore store) : base(store)
    {
        DateTime? arrived = null;
        MouseEnter += (_, _) => arrived = DateTime.UtcNow;
        MouseLeave += (_, _) =>
        {
            // A pointer that only passes over doesn't count as looking.
            if (DateTime.UtcNow - arrived > TimeSpan.FromSeconds(1)) Store.MarkSeen();
            arrived = null;
        };
    }

    protected override TimeSpan? Tick => TimeSpan.FromMinutes(10);

    /// <summary>On something clear, so the pointer counts as resting here between the rows too.</summary>
    protected override UIElement Build() => new Grid { Background = Brushes.Transparent, Children = { List(DateTime.UtcNow) } };

    private UIElement List(DateTime now)
    {
        var header = W.Header("modelBoard", W.Tabs([(BoardTab.New, "New"), (BoardTab.Retiring, "Retiring")], Store.Tab, Store.SetTab));
        if (Store.Models.Count == 0)
            return W.Frame(header, Store.Failed ? W.Hint("Couldn't reach OpenRouter's model list.", "Try again", Store.RefreshNow) : W.Hint("Getting the model list"));

        var retiring = Store.Tab == BoardTab.Retiring;
        var models = retiring ? ModelBoardStore.Retiring(Store.Shown, now) : Store.Shown;
        UIElement list = models.Count == 0
            ? W.Hint(retiring ? "No shutdowns announced." : "Nothing from the makers you picked.")
            : W.Stack(1, [.. models.Take(4).Select(m => retiring ? RetiringRow(m, now) : NewRow(m, now))]);
        var note = !retiring ? "Dollars per million tokens, in / out" : models.Count > 4 ? $"+{models.Count - 4} more. Dates can still move." : "Dates can still move.";
        var age = Store.UpdatedAt is { } at && now - at > ModelsCatalog.Stale ? W.Quiet($"list is {DateText.Short(at, now)} old") : null;
        return W.Frame(header, M.Ends(list, W.Split(W.Quiet(note), age)), 6);
    }

    private FrameworkElement NewRow(ModelsEntry m, DateTime now)
    {
        // Without a dot of its own a row still leaves room for one, so the names line up.
        var mark = Store.IsNew(m) ? Mark.Colored(Ui.Primary) : Store.NewCount > 0 ? Mark.Colored(Brushes.Transparent) : null;
        var tip = $"{m.Maker} {m.Name}: {m.PriceText} per million tokens in and out, {ModelsPrice.Context(m.Context)} context" + (m.Tiers.Count > 0 ? ", more for long prompts" : "") + (m.Varies ? ", changes by time of day" : "");
        return W.Row(m.Name, m.Maker, mark, onClick: () => OpenIn.Url(m.Page), tip: tip,
            trailing: W.Line(0, M.Cell(m.PriceText, 72, Ui.Primary, atLeast: true), M.Cell(ModelsPrice.Context(m.Context), 35), M.Cell(DateText.Short(m.Created, now), 29)));
    }

    private static FrameworkElement RetiringRow(ModelsEntry m, DateTime now)
    {
        var days = m.DaysLeft(now) ?? 0;
        var date = ModelsCalendar.Date(m.Expires)?.ToString("MMM d", CultureInfo.CurrentCulture) ?? "";
        return W.Row(m.Name, m.Maker, onClick: () => OpenIn.Url(m.Page), tip: $"OpenRouter may remove {m.Name} on this day.",
            trailing: W.Line(0, W.Number(date), M.Cell(days == 0 ? "today" : $"{days}d", 40, Ui.Primary)));
    }

    /// <summary>Where the list of makers was scrolled to: the options are made anew after every change.</summary>
    private static double _scrolled;

    public static UIElement Options(ModelBoardStore store)
    {
        var all = O.Button("Show all", () => store.SetMakers([]), enabled: store.Makers.Count > 0);
        var words = store.Makers.Count == 0 ? "Showing every maker" : $"Showing {store.Makers.Count} {(store.Makers.Count == 1 ? "maker" : "makers")}";
        return O.Stack(O.Setting(words, null, all),
            store.Models.Count == 0 ? O.Text("Turn the widget on once to load the list of makers.") : Makers(store),
            O.Note("Prices and dates come from OpenRouter's public list, checked every 6 hours. The dot means it's new since your pointer last rested here."));
    }

    private static ScrollViewer Makers(ModelBoardStore store)
    {
        var rows = W.Stack(9, [.. store.AllMakers.Select(m => W.Split(Ui.Text(m.Name, 13), O.Switch(store.Makers.Contains(m.Name), on => store.SetMaker(m.Name, on), m.Name)))]);
        rows.Margin = new Thickness(0, 2, 12, 2);
        var scroll = new ScrollViewer { Content = rows, Height = 210, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
        var back = _scrolled;
        scroll.Loaded += (_, _) => scroll.ScrollToVerticalOffset(back);
        scroll.ScrollChanged += (_, _) => { if (scroll.IsLoaded) _scrolled = scroll.VerticalOffset; };
        return scroll;
    }
}
