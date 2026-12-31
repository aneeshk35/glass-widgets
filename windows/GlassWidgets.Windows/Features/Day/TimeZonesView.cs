using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using GlassWidgets.Features.Day;

namespace GlassWidgets.Windows.Features.Day;

internal sealed class TimeZonesView : FeatureView<TimeZonesStore>
{
    /// <summary>One column has room for the city; more people go in two.</summary>
    private const int OneColumn = 4, Most = 8;

    private readonly Border _top = new(), _people = new() { Margin = new Thickness(0, 4, 0, 0) };
    private readonly DayStrip _strip = new();
    private readonly DockPanel _root;

    public TimeZonesView(TimeZonesStore store) : base(store)
    {
        _root = DayUi.Dock(_top, _strip, _people);
        // Drawn right away: a redraw by the store waits until the mouse is let go.
        _strip.Moved += place => { Store.ScrubTo(place); Fill(); };
    }

    protected override TimeSpan? Tick => DayClock.ToNextMinute(DateTime.UtcNow);

    protected override UIElement Build()
    {
        if (Store.People.Count == 0)
            return W.Frame(W.Header("timeZones"), W.Hint("See what time it is for the people you work with, and when you're all awake.", "Add someone", () => DayUi.OpenOptions(Store)));
        Fill();
        return _root;
    }

    private void Fill()
    {
        var now = DateTime.UtcNow;
        var day = TimeZonesStore.Day(now);
        var shown = Store.Scrub is { } place ? TimeZonesStore.DateAt(place, day) : now;
        List<TimeZoneInfo> zones = [TimeZoneInfo.Local, .. Store.People.Select(p => p.TimeZone).OfType<TimeZoneInfo>()];
        var best = TimeZonesStore.Best(zones, Store.Working, day);
        if (Store.Scrub != null)
            _top.Child = W.Header("timeZones", Ui.Text($"At {DayClock.Full(shown)} your time", 10.5), DayUi.InHeader(W.IconButton("undo", "Back to now", () => Store.ScrubTo(null), 9.5)));
        else
        {
            var more = Store.People.Count - Most;
            var words = W.Quiet((more > 0 ? $"+{more} more · " : "") + (best == null ? "No shared hours" : $"Best {DayClock.Full(best.Start)} to {DayClock.Full(best.End)}"));
            if (best != null) words.ToolTip = $"{best.Count} of {best.Total} are in working hours then, counting you";
            _top.Child = W.Header("timeZones", words);
        }

        var people = Store.People.Take(Most).ToList();
        StackPanel Column(IEnumerable<TimeZonesStore.Person> part, bool wide) => W.Stack(0, [.. part.Select(p => Line(p, shown, wide))]);
        var half = (people.Count + 1) / 2;
        _people.Child = people.Count <= OneColumn ? Column(people, true) : W.Columns(18, Column(people.Take(half), false), Column(people.Skip(half), false));
        _strip.Show(TimeZonesStore.Counts(zones, Store.Working, day), day, shown);
    }

    private FrameworkElement Line(TimeZonesStore.Person p, DateTime shown, bool wide)
    {
        if (p.TimeZone is not { } zone) return W.Row(p.Title, mark: Mark.Colored(Ui.Track), value: "–", tip: "This PC doesn't know this time zone");
        var working = TimeZonesStore.IsWorking(shown, zone, p.Zone, Store.Working);
        var offset = TimeZonesStore.DayOffset(shown, zone);
        var detail = wide ? string.Join(", ", new[] { p.Name.Length > 0 ? p.City : "", TimeZonesStore.DayWord(offset) }.Where(t => t.Length > 0)) : null;
        // In two columns there's only room for a short word about the day, and it matters more than the end of a name.
        var row = W.Row(p.Title, detail, Mark.Colored(working ? Ui.Primary : Ui.Track), trailing: [wide || offset == 0 ? null : W.Quiet($"{(offset > 0 ? "+" : "−")}{Math.Abs(offset)}d"), W.Number(DayClock.Full(shown, zone), 12.5, Ui.Primary)]);
        row.Opacity = working ? 1 : 0.62;
        AutomationProperties.SetName(row, $"{p.Title}, {DayClock.Full(shown, zone)}{(working ? ", working hours" : "")}");
        return row;
    }
}

/// <summary>Today, midnight to midnight where you are. Brighter means more people at work. Drag to look ahead.</summary>
internal sealed class DayStrip : FrameworkElement
{
    private int[] _counts = [];
    private TimeZonesStore.Span _day;
    private DateTime _shown;

    /// <summary>0 to 1 along the day.</summary>
    public event Action<double>? Moved;

    public DayStrip()
    {
        Height = 25;
        Focusable = true;
        FocusVisualStyle = null;
        Cursor = Cursors.SizeWE;
        ToolTip = "Drag to see another hour";
        AutomationProperties.SetName(this, "Hour of the day");
    }

    public void Show(int[] counts, TimeZonesStore.Span day, DateTime shown) { (_counts, _day, _shown) = (counts, day, shown); InvalidateVisual(); }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        // Handled, so it doesn't drag the widget itself.
        e.Handled = true;
        if (CaptureMouse()) Follow(e);
    }

    protected override void OnMouseMove(MouseEventArgs e) { if (IsMouseCaptured) Follow(e); }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { if (!IsMouseCaptured) return; e.Handled = true; ReleaseMouseCapture(); }
    private void Follow(MouseEventArgs e) => Moved?.Invoke(Math.Clamp(e.GetPosition(this).X / Math.Max(ActualWidth, 1), 0, 1));

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right)) return;
        e.Handled = true;
        Moved?.Invoke(Math.Clamp(_day.Place(_shown) + (e.Key == Key.Right ? 1 : -1) / 24.0, 0, 1));
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        if (w <= 0 || _counts.Length == 0) return;
        // Something to press on everywhere, not only on the bars.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, ActualHeight));
        // One bar an hour; a day the clocks change has 23 or 25.
        var hours = Math.Max(_counts.Length / 4, 1);
        double step = w / hours, most = Math.Max(_counts.Max(), 1);
        for (var h = 0; h < hours; h++)
        {
            var share = _counts.Skip(h * 4).Take(4).DefaultIfEmpty(0).Average() / most;
            dc.DrawRoundedRectangle(Ui.White(0.09 + 0.6 * share * share), null, new Rect(h * step + 1, 3, Math.Max(step - 2, 1), 9), 2.5, 2.5);
        }
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (var hour in new[] { 0, 6, 12, 18 })
        {
            var at = TimeZonesStore.Moment(hour, _day);
            var suffix = DayClock.Suffix(at);
            var label = suffix.Length == 0 ? $"{hour}" : $"{(hour % 12 == 0 ? 12 : hour % 12)} {suffix.ToLower(CultureInfo.CurrentCulture)}";
            dc.DrawText(new FormattedText(label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(Ui.Font, FontStyles.Normal, FontWeights.Medium, FontStretches.Normal), 8.5, Ui.Tertiary, dpi), new Point(w * _day.Place(at) + 1, 13));
        }
        var x = Math.Clamp(w * _day.Place(_shown) - 1.25, 0, w - 2.5);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(90, 0, 0, 0)), null, new Rect(x - 1, 0, 4.5, 16), 2.25, 2.25);
        dc.DrawRoundedRectangle(Ui.Primary, null, new Rect(x, 0, 2.5, 15), 1.25, 1.25);
    }
}

/// <summary>Everyone in the list, with a name that can be changed.</summary>
internal sealed class PeopleList(TimeZonesStore store) : FeatureView<TimeZonesStore>(store)
{
    protected override UIElement Build()
    {
        var count = Store.People.Count;
        return DayUi.Scroll(W.Stack(7, [.. Store.People.Select((p, i) =>
        {
            var name = Keep(p.Id.ToString(), () =>
            {
                var f = O.Field(p.City, p.Name, onEnter: t => Store.Rename(p.Id, t));
                (f.Width, f.MaxLength) = (130, 60);
                f.LostKeyboardFocus += (_, _) => Store.Rename(p.Id, f.Text);
                return f;
            });
            Button Arrow(string icon, string way, int by, bool works) { var b = W.IconButton(icon, $"Move {p.Title} {way}", () => Store.Move(p.Id, by), 9.5); b.IsEnabled = works; return b; }
            var city = Ui.Text(p.City, 12, Ui.Secondary);
            city.VerticalAlignment = VerticalAlignment.Center;
            city.Margin = new Thickness(8, 0, 0, 0);
            return (UIElement)W.Split(new DockPanel { Children = { name, city } }, Arrow("chevronUp", "up", -1, i > 0), Arrow("chevronDown", "down", 1, i < count - 1), W.IconButton("x", $"Remove {p.Title}", () => Store.Remove(p.Id), 9.5));
        })]), 260);
    }
}

internal static class TimeZonesOptions
{
    // Kept here because the window is drawn anew when the list changes.
    private static string _name = "", _city = "";

    public static UIElement Make(TimeZonesStore store)
    {
        var results = new StackPanel();
        TextBox name = null!, city = null!;
        void Add(CitySearch.City c)
        {
            if (!store.Add(c, name.Text)) { results.Children.Clear(); results.Children.Add(O.Text($"The list is full. {TimeZonesStore.Most} people fit.", 11.5)); return; }
            // Also when the window was just drawn anew and these fields are the old ones.
            (_name, _city) = ("", "");
            (name.Text, city.Text) = ("", "");
        }
        void Find()
        {
            results.Children.Clear();
            var found = CitySearch.Find(city.Text, 5);
            foreach (var c in found)
            {
                var zone = CitySearch.Zone(c.Zone);
                var row = W.Row(c.Name, c.Region, Mark.Of("plus"), zone == null ? null : DayClock.Full(DateTime.UtcNow, zone), onClick: () => Add(c), tip: $"Add {c.Name}");
                row.Height = 26;
                results.Children.Add(row);
            }
            if (found.Count == 0 && city.Text.Trim().Length > 0) results.Children.Add(O.Text("No city by that name. Try a bigger one nearby.", 11.5));
        }
        name = O.Field("Name (optional)", _name, t => _name = t);
        name.MaxLength = 60;
        city = O.Field("City", _city, t => { _city = t; Find(); }, _ => { if (CitySearch.Find(city.Text, 1).FirstOrDefault() is { } first) Add(first); });
        city.MaxLength = 60;
        Find();

        (int, string)[] hours = [.. Enumerable.Range(0, 24).Select(h => (h, DayClock.Full(new DateTime(2025, 1, 1, h, 0, 0), TimeZoneInfo.Utc)))];
        ComboBox Hour(string title, int chosen, Action<int> pick) { var c = O.Choice(hours, chosen, pick, title); c.MinWidth = 88; return c; }
        return O.Stack(
            W.Stack(8, W.Columns(8, name, city), results),
            store.People.Count > 0 ? DayUi.Divider() : null,
            new PeopleList(store),
            DayUi.Divider(),
            O.Setting("Working hours", null, W.Line(6, Hour("Working hours start", store.Working.From, h => store.SetHours(store.Working with { From = h })), Ui.Text("to", 12, Ui.Secondary),
                Hour("Working hours end", store.Working.To, h => store.SetHours(store.Working with { To = h })))),
            O.Note("Working hours are in each person's own time. Drag along the strip in the widget to see everyone's time at another hour. The simple look shows the first in the list."));
    }
}
