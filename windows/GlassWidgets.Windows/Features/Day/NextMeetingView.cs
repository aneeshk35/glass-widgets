using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GlassWidgets.Features.Day;
using Trouble = GlassWidgets.Features.Day.NextMeetingStore.Trouble;

namespace GlassWidgets.Windows.Features.Day;

internal sealed class NextMeetingView(NextMeetingStore store) : FeatureView<NextMeetingStore>(store)
{
    protected override TimeSpan? Tick => Store.Still != null || !Store.Ready ? null : DayClock.ToNextMinute(DateTime.UtcNow);

    private static UIElement Page(UIElement body, string? note = null) => W.Frame(W.Header("nextMeeting", note == null ? null : W.Quiet(note)), body, 4);

    protected override UIElement Build()
    {
        if (Store.Calendars is not { } all) return Page(W.Hint("Looking at your calendar"));
        if (all.Count == 0) return Page(W.Hint("See a countdown to your next call and join it in one click. Your calendar is only read by this PC.", "Add your calendar", () => DayUi.OpenOptions(Store)));
        if (Store.Failure is { } failure)
            return Page(all.Any(c => c.Trouble == Trouble.Offline) ? W.Hint(failure, "Try again", Store.TryAgain) : all.Any(c => c.Trouble is Trouble.Gone or Trouble.NotCalendar) ? W.Hint(failure, "Open options", () => DayUi.OpenOptions(Store)) : W.Hint(failure));
        if (!Store.Ready) return Page(W.Hint("Looking at your calendar"));

        var now = Store.Still ?? DateTime.UtcNow;
        var note = Store.Note(now);
        var (hero, after) = NextMeetingStore.Pick(Store.Meetings, now);
        if (hero == null)
        {
            var (title, detail) = Store.Nothing(now);
            return Page(W.Empty("calendar", title, detail), note);
        }
        var rows = W.Stack(0, [.. after.Take(2).Select(m => W.Row(m.Title, mark: Mark.Of(m.Link == null ? "calendar" : "video"), value: m.Running(now) ? "now" : DayClock.When(m.Start, now), strong: false))]);
        var big = Hero(hero, now);
        big.VerticalAlignment = VerticalAlignment.Center;
        return Page(DayUi.Dock(null, rows, big), note ?? (DayClock.SameDay(hero.Start, now) || hero.Start <= now ? null : "Nothing else today"));
    }

    private FrameworkElement Hero(NextMeetingStore.Meeting m, DateTime now)
    {
        var (value, unit) = NextMeetingStore.Countdown(m, now);
        var alert = Store.NeedsYou(m, now);
        var number = Ui.Text(value, value.Length > 5 ? 22 : 32, alert ? Ui.Alert : Ui.Primary, FontWeights.Light, Ui.Display);
        // The font's own line is much taller than its digits.
        number.LineHeight = Math.Ceiling(number.FontSize * 1.15);
        number.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        var count = W.Stack(0, number, Ui.Text(unit, 10.5, alert ? Ui.Alert : Ui.Secondary));
        (count.MinWidth, count.VerticalAlignment, count.Margin) = (46, VerticalAlignment.Center, new Thickness(0, 0, 14, 0));

        string[] parts = [m.Running(now) ? $"Ends {DayClock.Full(m.End)}" : $"{DayClock.Full(m.Start)} to {DayClock.Full(m.End)}", .. m.People > 1 ? [$"{m.People} people"] : Array.Empty<string>(), .. m.Link != null ? [m.Link.Service] : Array.Empty<string>()];
        var detail = new FitText(W.Quiet(""), [.. Enumerable.Range(0, parts.Length).Select(cut => string.Join(" · ", parts.Take(parts.Length - cut)))]);
        var words = W.Stack(3, Ui.Text(m.Title, 14.5, null, FontWeights.SemiBold), detail);
        words.VerticalAlignment = VerticalAlignment.Center;
        words.ToolTip = m.Title;

        var join = m.Link == null ? null : W.Chip("Join", () => { if (Store.Join(m) is { } url) OpenIn.Url(url); }, "video", (m.Start - now).TotalMinutes <= 10, $"Join on {m.Link.Service}");
        var left = new DockPanel { Children = { count, words } };
        return W.Split(left, join);
    }
}

/// <summary>The calendars that are read, never with their address.</summary>
internal sealed class CalendarList(NextMeetingStore store) : FeatureView<NextMeetingStore>(store)
{
    protected override TimeSpan? Tick => TimeSpan.FromMinutes(1);

    private static string Ago(DateTime then, DateTime now) => DateText.Short(then, now) is var t && t == "now" ? "just now" : t + " ago";

    protected override UIElement Build()
    {
        var now = DateTime.UtcNow;
        var all = W.Stack(10);
        foreach (var c in Store.Calendars ?? [])
        {
            var state = c.Trouble switch
            {
                Trouble.Offline => "Couldn't be reached",
                Trouble.Gone => "This link no longer works. Remove it and add a new one",
                Trouble.NotCalendar => "This link isn't a calendar. Copy the one that ends in .ics",
                Trouble.Server => "Its server had a problem. Asked again in a few minutes",
                _ => c.Read == null ? "Reading" : c.Unreadable > 0 ? $"{c.Unreadable} repeating {(c.Unreadable == 1 ? "event" : "events")} couldn't be read" : $"Read {Ago(c.Read.Value, now)}",
            };
            if (c.Trouble != Trouble.None && c.Read is { } read) state += $". Shows what was read {Ago(read, now)}";
            var words = W.Stack(1, Ui.Text(c.Title, 13), O.Note(c.Title == c.Service ? state : $"{c.Service}. {state}"));
            var row = W.Split(words, Confirm(c.Address, "Remove", () => Store.Remove(c), "Remove it?"));
            if (all.Children.Count > 0) row.Margin = new Thickness(0, 10, 0, 0);
            all.Children.Add(row);
        }
        if (Store.SaveProblem != null) all.Children.Add(O.Text(Store.SaveProblem, 11.5, Ui.Alert));
        all.Visibility = all.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        return all;
    }
}

internal static class NextMeetingOptions
{
    public static UIElement Make(NextMeetingStore store)
    {
        // Dots, like a key: whoever has the address can read the calendar.
        var box = O.Secret("Private calendar address");
        var problem = O.Text("", 11.5, Ui.Alert);
        problem.Visibility = Visibility.Collapsed;
        void Add()
        {
            problem.Text = store.Add(box.Password) ?? "";
            problem.Visibility = problem.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (problem.Text.Length == 0) box.Clear();
        }
        box.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Add(); } };
        return O.Stack(
            new CalendarList(store),
            W.Stack(6, O.Text("Add a calendar by its private address"), W.Split(box, O.Button("Add", Add)), problem),
            O.Note("Google Calendar: open Settings, choose your calendar and copy the Secret address in iCal format."),
            O.Note("Outlook on the web: open Settings, Calendar, Shared calendars, publish your calendar and copy the ICS link."),
            W.Line(16, O.Link("Google Calendar settings", () => OpenIn.Url("https://calendar.google.com/calendar/r/settings")), O.Link("Outlook calendar", () => OpenIn.Url("https://outlook.live.com/calendar/"))),
            DayUi.Divider(),
            O.Toggle("Only meetings", store.CallsOnly, store.SetCallsOnly, "Hide events without a call link or other people"),
            O.Note($"Anyone with the address can read that calendar, so it's stored encrypted on this PC and not shown again. Up to {NextMeetingStore.MostLinks} calendars, read every 10 minutes. Google and Outlook can take a while to put a change in the link."));
    }
}
