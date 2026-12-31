using System.Globalization;
using System.Text.Json;
using Item = GlassWidgets.Features.Day.MultiTimerStore.Item;
using Phase = GlassWidgets.Features.Day.FocusSessionStore.Phase;
using Session = GlassWidgets.Features.Day.FocusSessionStore.Session;

namespace GlassWidgets.Features.Day;

/// <summary>Timers, focus, time zones and the clock, on made-up data.</summary>
public sealed class DaySelfTest : SelfTest
{
    private static readonly DateTime T0 = DateTime.UnixEpoch.AddSeconds(1_800_000_000);      // Friday 15 January 2027, 08:00 UTC
    private static DateTime After(double s) => T0.AddSeconds(s);
    private static readonly CultureInfo American = Named("en-US", "h:mm tt"), British = Named("en-GB", "HH:mm");

    private static CultureInfo Named(string name, string time)
    {
        var c = (CultureInfo)CultureInfo.GetCultureInfo(name).Clone();
        c.DateTimeFormat.ShortTimePattern = time;
        return c;
    }

    public override async Task Run()
    {
        TypedTimers();
        Timers();
        Focus();
        Zones();
        Clock();
        Captions();
        Asleep();
        await Alarm();
        await Notes();
    }

    private void TypedTimers()
    {
        (string, string, int)[] good =
        [
            ("tea 4m", "tea", 240), ("10:30", "", 630), ("1h 20m deploy", "deploy", 4800), ("1h20m", "", 4800), ("1h20", "", 4800),
            ("4m tea", "tea", 240), ("90s", "", 90), ("1.5h review", "review", 5400), ("1,5h", "", 5400), ("eggs 7", "eggs", 420), ("7 eggs", "eggs", 420),
            ("25", "", 1500), ("tea for 4 min", "tea", 240), ("iPhone 15 10m", "iPhone 15", 600), ("5 minutes", "", 300), ("1 hour and 5 minutes nap", "nap", 3900),
            ("5m30 plank", "plank", 330), ("1:10:30 film", "film", 4230), ("Pasta: 9 min", "Pasta", 540), ("2 hrs", "", 7200), ("TEA 4M", "TEA", 240),
            ("  bread   40 mins  ", "bread", 2400), ("call mom in 10m", "call mom", 600), ("0:45", "", 45), ("1h 0m", "", 3600), ("café 3m", "café", 180),
            ("5m 3 eggs", "3 eggs", 300), ("v2 launch 15m", "v2 launch", 900),
            ("1h 20", "", 4800), ("5 min 30", "", 330), ("tea 5m 30", "tea", 330), ("1h 20 deploy", "deploy", 4800), ("deploy 1h 20", "deploy", 4800),
            ("1h20, deploy", "deploy", 4800), ("1h 3 eggs", "3 eggs", 3600), ("10m PM sync", "PM sync", 600), ("7 am walk 20m", "7 am walk", 1200),
            ("2 week review 15m", "2 week review", 900), ("25 admin", "admin", 1500), ("90s plank", "plank", 90),
        ];
        foreach (var (text, name, seconds) in good) Equal(TimerText.Parse(text), new TimerText.Result(name, seconds), $"timer \"{text}\"");
        string[] bad =
        [
            "", "tea", "0m", "0", "4mb", "10:75", "999h", "v2 launch", "12:3", "-", "h", "1e9", "call mom 3:30 pm", "3 pm", "3 pm call", "3:30 p.m.", "10 AM", "3 o'clock", "call at 3:30",
            "meet at 5", "1/2 hour", "1 1/2 hours", "tea 1/2", "2 days", "2 weeks", "2 days 3h", "2d 3h", "1h200", "1:20 h", new string('9', 5000),
        ];
        foreach (var text in bad) Equal(TimerText.Parse(text), null, $"timer \"{(text.Length > 40 ? "long" : text)}\"");
        Equal(TimerText.Describe(4800), "1 h 20 min", "timer description");
        Equal(TimerText.Describe(90), "1 min 30 s", "timer description with seconds");
        Equal((DayCountdown.Text(243.2), DayCountdown.Text(4800), DayCountdown.Text(-3)), ("4:04", "1:20:00", "0:00"), "countdown text");
    }

    private void Timers()
    {
        List<Item> items = [new() { Name = "b", Length = 60, End = After(60) }, new() { Name = "a", Length = 30, End = After(30) }, new() { Name = "p", Length = 90, Left = 5 }];
        Check(MultiTimerStore.Settle(items, After(29)).Done.Count == 0, "timer ended early");
        var (now, done) = MultiTimerStore.Settle(items, After(30));
        Equal(done.Select(d => (d.Name, d.Finished)), [("a", After(30))], "timer didn't end on time");
        Check(MultiTimerStore.Settle(now, After(31)).Done.Count == 0, "timer ended twice");
        Equal(MultiTimerStore.Sorted(now).Select(i => i.Name), ["a", "b", "p"], "timer order");
        Equal(MultiTimerStore.Settle(now, After(9000)).Done.Select(d => d.Finished), [After(60)], "timer after sleep, or a paused one ended");
        Equal(MultiTimerStore.Message(done), "Your 30 s timer is done", "message for one timer keeps its name out");
        Equal(MultiTimerStore.Message([.. done, .. done]), "2 timers are done", "message for two timers");

        static Item Make(string name, bool done) => new() { Name = name, Length = 9, End = done ? null : After(9), Finished = done ? After(0) : null };
        static string Shown(int done, int going) =>
            string.Join(" ", MultiTimerStore.Shown([.. Enumerable.Range(0, done).Select(i => Make($"d{i}", true)), .. Enumerable.Range(0, going).Select(i => Make($"g{i}", false))], 4).Select(i => i.Name));
        Equal((Shown(4, 3), Shown(4, 1), Shown(5, 0), Shown(1, 5)), ("d0 d1 g0 g1", "d0 d1 d2 g0", "d0 d1 d2 d3", "d0 g0 g1 g2"), "finished timers hide running ones");
        Check(DaySystem.IsFresh(After(60), After(360), After(0)) && !DaySystem.IsFresh(After(60), After(20_000), After(0)), "ring after sleep");
        Check(!DaySystem.IsFresh(After(60), After(360), After(350)) && DaySystem.IsFresh(After(60), After(100), After(90)), "ring for one that ended before the app opened");
        Equal(MultiTimerStore.DoneText(new() { Finished = After(0) }, After(30)), "Done", "just done");
        Equal(MultiTimerStore.DoneText(new() { Finished = After(0) }, After(400)), "Done 6m ago", "done a while ago");
        Equal(JsonSerializer.Deserialize<List<Item>>(JsonSerializer.Serialize(items)), items, "timers don't survive saving");

        var sample = new MultiTimerStore(true);
        Equal(sample.Glance(DateTime.UtcNow.AddHours(1)).Value, "2:43", "the gallery's timer stands still");
        Equal(sample.Add("tea 4m"), MultiTimerStore.Added.NoLength, "a sample takes nothing");
    }

    private void Focus()
    {
        var s = new Session { Phase = Phase.Focus, Task = "x", Length = 1500, BreakLength = 300, End = After(1500) };
        Check(s.Settle(After(1499)).Done.Count == 0, "focus ended early");
        var (rest, done) = s.Settle(After(1500));
        Equal(done, [(Phase.Focus, After(1500))], "focus end");
        Check(rest.Phase == Phase.Rest && rest.End == After(1800) && rest.Span == 300, "break didn't follow focus");
        var (idle, over) = rest.Settle(After(1800));
        Equal(over, [(Phase.Rest, After(1800))], "break end");
        Check(idle is { Phase: Phase.Idle, Task: "x", End: null }, "break didn't end");
        var (after, both) = s.Settle(After(90_000));
        Equal(both, [(Phase.Focus, After(1500)), (Phase.Rest, After(1800))], "focus and break while asleep");
        Check(after.Phase == Phase.Idle, "idle after a night");
        Check((s with { BreakLength = 0 }).Settle(After(1500)).Now.Phase == Phase.Idle, "focus without a break");
        var paused = s with { End = null, Left = 400 };
        Check(paused.Settle(After(90_000)).Done.Count == 0 && paused.Paused && paused.SecondsLeft(After(1)) == 400, "paused focus moved");
        Equal(JsonSerializer.Deserialize<Session>(JsonSerializer.Serialize(paused)), paused, "focus session doesn't survive saving");
        Equal((FocusSessionStore.BreakAfter(1500), FocusSessionStore.BreakAfter(3000), FocusSessionStore.BreakAfter(600)), (300.0, 600.0, 120.0), "break length");
        Equal((FocusSessionStore.Step(15, 5), FocusSessionStore.Step(20, 5), FocusSessionStore.Step(30, -5), FocusSessionStore.Step(5, -5), FocusSessionStore.Step(17, -5), FocusSessionStore.Step(180, 5)), (20, 30, 20, 5, 15, 180), "own length in steps");
        Equal(FocusSessionStore.Message(Phase.Focus, 300), "Session done. Take a 5 minute break", "message before a break");
        Equal(FocusSessionStore.Message(Phase.Focus, 0), "Session done", "message without a break");
        Equal(FocusSessionStore.Message(Phase.Rest, 0), "Your break is over", "message after a break");
        Equal(new FocusSessionStore(true).Glance(DateTime.UtcNow).Value, "18:42", "sample focus");
    }

    private void Zones()
    {
        TimeZoneInfo Z(string id) => CitySearch.Zone(id) ?? throw new InvalidOperationException("no zone " + id);
        TimeZoneInfo london = Z("Europe/London"), tokyo = Z("Asia/Tokyo"), york = Z("America/New_York"), angeles = Z("America/Los_Angeles");
        var hours = new TimeZonesStore.Hours();
        var winter = TimeZonesStore.Day(T0, london);
        var shared = TimeZonesStore.Best([london, york], hours, winter);
        Equal(shared, new TimeZonesStore.Overlap(winter.Start.AddHours(14), winter.Start.AddHours(17), 2, 2), "London and New York share 14 to 17");
        Equal(TimeZonesStore.Best([london, tokyo], hours, winter), null, "London and Tokyo share nothing");
        Equal(TimeZonesStore.Best([angeles, london, london], hours, TimeZonesStore.Day(T0, angeles)), null, "the best time is in the middle of your night");
        Equal(TimeZonesStore.Best([york, london, london], hours, TimeZonesStore.Day(T0, york))?.Count, 3, "a shared time with two people");
        var fall = TimeZonesStore.Day(DateTime.UnixEpoch.AddSeconds(1_793_520_000), angeles);      // 1 November 2026, the clocks go back
        Check(fall.Seconds == 25 * 3600 && TimeZonesStore.Moment(12, fall, angeles) == fall.Start.AddHours(13) && TimeZonesStore.Moment(0, fall, angeles) == fall.Start, "noon on a 25-hour day");
        // 10:00 in Riyadh, from Friday 15 January 2027
        bool Working(double days, string zone) => TimeZonesStore.IsWorking(T0.AddHours(-1).AddDays(days), Z(zone), zone, hours);
        Check(!Working(0, "Asia/Riyadh") && !Working(1, "Asia/Riyadh") && Working(2, "Asia/Riyadh"), "weekend in Riyadh");
        Check(!Working(0, "Asia/Dhaka") && Working(2, "Asia/Dhaka") && !Working(0.1, "Africa/Algiers") && Working(2.1, "Africa/Algiers"), "weekend in Dhaka and Algiers");
        Check(Working(0.1, "Europe/London") && !Working(2.1, "Europe/London"), "weekend in London");
        var late = T0.AddHours(12);      // 20:00 in London, 05:00 the next day in Tokyo
        Equal((TimeZonesStore.DayOffset(late, tokyo, london), TimeZonesStore.DayOffset(late, london, tokyo), TimeZonesStore.DayOffset(T0, york, london)), (1, -1, 0), "day offset");
        var spring = TimeZonesStore.Day(DateTime.UnixEpoch.AddSeconds(1_806_231_600), london);      // 28 March 2027, the clocks go forward
        Check(spring.Seconds == 23 * 3600 && TimeZonesStore.Counts([london], hours, spring).Sum() == 32, $"a 23-hour day, got {spring.Seconds / 3600}");
        Check(TimeZonesStore.DateAt(0.5, winter) == winter.Start.AddHours(12) && TimeZonesStore.DateAt(1, winter) < winter.End, "place on the strip");
        Check(new TimeZonesStore.Hours(22, 6).Contains(23) && !new TimeZonesStore.Hours(22, 6).Contains(12), "night shift");
        // Clocks that change
        Equal(DayClock.ToUtc(new DateTime(2027, 3, 14, 2, 30, 0), york), new DateTime(2027, 3, 14, 7, 30, 0), "a time the clocks skip");
        Equal(DayClock.ToUtc(new DateTime(2026, 11, 1, 1, 30, 0), york), new DateTime(2026, 11, 1, 5, 30, 0), "a time that comes twice");

        CitySearch.City? First(string text) => CitySearch.Find(text).FirstOrDefault();
        Equal(First("san fr")?.Zone, "America/Los_Angeles", "San Francisco");
        Equal(First("tok")?.Name, "Tokyo", "Tokyo");
        Equal(First("sao pa")?.Zone, "America/Sao_Paulo", "accents");
        Equal(First("York")?.Name, "New York", "second words");
        Equal(First("pst")?.Zone, "America/Los_Angeles", "zone letters");
        Equal(First("Mumbai")?.Zone, "Asia/Kolkata", "a city without a zone of its own");
        Equal(First("utc")?.Name, "UTC", "UTC");
        Check(CitySearch.Find("zzzz").Count == 0 && CitySearch.Find(" ").Count == 0, "no city");
        Equal(CitySearch.All.Length, CitySearch.All.Distinct().Count(), "a city is listed twice");
        Equal(new CitySearch.City("Tokyo", "Asia/Tokyo").Region, "Asia", "region");
        var unknown = CitySearch.All.Where(c => CitySearch.Zone(c.Zone) == null).Select(c => c.Zone).Distinct().ToList();
        Check(unknown.Count < 5, "zones this computer doesn't know: " + string.Join(" ", unknown));
    }

    private void Clock()
    {
        static DateTime At(int h, int m) => new(2026, 12, 27, h, m, 0);
        foreach (var (h, m, words) in new[] { (16, 10, "ten past|four"), (16, 0, "|four o'clock"), (0, 0, "|midnight"), (12, 1, "|noon"), (23, 58, "|midnight"), (23, 35, "twenty five to|twelve"),
            (11, 45, "quarter to|twelve"), (12, 30, "half past|twelve"), (12, 40, "twenty to|one"), (9, 58, "|ten o'clock") })
        {
            var w = ClockText.Words(At(h, m));
            Equal($"{w.Lead}|{w.Hour}", words, $"{h}:{m:00} in words");
        }
        var month = ClockText.MonthOf(At(12, 0), British);      // December 2026 starts on a Tuesday
        Check(month.Weeks.Count == 5 && month.Today == 27, "weeks in a month");
        Equal(month.Weeks[0], [null, 1, 2, 3, 4, 5, 6], "month from Monday");
        Equal(month.Weeks[4].OfType<int>(), [28, 29, 30, 31], "last week");
        Equal(month.Letters, ["M", "T", "W", "T", "F", "S", "S"], "letters from Monday");
        Equal(ClockText.MonthOf(At(12, 0), American).Weeks[0], [null, null, 1, 2, 3, 4, 5], "month from Sunday");
        Equal(ClockText.Letters(["周日", "周一", "周二", "周三", "周四", "周五", "周六"])[1], "一", "letters that differ only at the end");

        var utc = TimeZoneInfo.Utc;
        Equal((DayClock.WithoutSuffix("h:mm\u202Ftt"), DayClock.WithoutSuffix("tt h:mm"), DayClock.WithoutSuffix("HH:mm")), ("h:mm", "h:mm", "HH:mm"), "time pattern");
        var t = new DateTime(2027, 1, 15, 14, 5, 0, DateTimeKind.Utc);
        Equal((DayClock.Time(t, utc, American), DayClock.Suffix(t, utc, American), DayClock.Full(t, utc, American)), ("2:05", "PM", "2:05 PM"), "12-hour time");
        Equal((DayClock.Time(t, utc, British), DayClock.Suffix(t, utc, British), DayClock.Full(t, utc, British)), ("14:05", "", "14:05"), "24-hour time");
        Equal((DayClock.DayMonth(t, false, utc, American), DayClock.DayMonth(t, false, utc, British)), ("Jan 15", "15 Jan"), "day and month");
        Equal(DayClock.When(t, t.AddDays(-1), utc, British), "Fri 14:05", "another day");
        Equal(DayClock.Gregorian(CultureInfo.GetCultureInfo("th-TH")).DateTimeFormat.Calendar.GetYear(t), 2027, "everyone's calendar");
        Check(DayClock.ToNextMinute(new DateTime(2027, 1, 1, 0, 0, 59, 500)).TotalMilliseconds is > 500 and < 600, "next minute");
    }

    private void Captions()
    {
        Equal(DayText.Short("Tea"), "Tea", "short caption");
        Equal(DayText.Short("Prepare the slides for the quarterly review", 20), "Prepare the slides…", "long caption");
        Check(!DayText.Short(new string('a', 24) + "😀😀😀").Contains('\uFFFD') && !char.IsHighSurrogate(DayText.Short(new string('a', 24) + "😀😀😀")[^2]), "emoji cut in half");
    }

    private void Asleep()
    {
        var (notify, ring) = (DaySystem.Notify, DaySystem.Ring);
        List<string> said = [];
        var rings = 0;
        (DaySystem.Notify, DaySystem.Ring) = ((title, _) => said.Add(title), () => rings++);
        try
        {
            DaySystem.Slept();
            DaySystem.Announce("Timers", "Your 4 min timer is done", true);
            DaySystem.Announce("Focus", "Your break is over", false);
            Check(DaySystem.Asleep && said.Count == 0 && rings == 0, "a message while nobody's there");
            DaySystem.Woke();
            Equal(said, ["Timers", "Focus"], "both messages after waking");
            DaySystem.Woke();
            Check(!DaySystem.Asleep && said.Count == 2 && rings == 1, "each only once");
        }
        finally { (DaySystem.Notify, DaySystem.Ring) = (notify, ring); }
    }

    private async Task Alarm()
    {
        var rung = 0;
        using var alarm = new DayAlarm(() => Interlocked.Increment(ref rung));
        alarm.Set(DateTime.UtcNow.AddSeconds(60));
        var at = DateTime.UtcNow.AddMilliseconds(120);
        alarm.Set(at);
        for (var i = 0; i < 100 && rung == 0; i++) await Task.Delay(20);
        Check(rung == 1 && DateTime.UtcNow >= at, "alarm");
        alarm.Set(DateTime.UtcNow.AddMilliseconds(60));
        alarm.Set(null);
        await Task.Delay(200);
        Equal(rung, 1, "alarm after it was taken back");
    }

    private async Task Notes()
    {
        var notes = QuickCaptureStore.Parse("""[{"id":"6B1C2D3E-0000-4000-8000-000000000001","text":"from the Mac","created":820000000.5},{"text":""},{"text":"no id"}]"""u8.ToArray())!;
        Equal(notes.Select(n => n.Text), ["from the Mac", "no id"], "notes from a file");
        Equal(notes[0].Created, new DateTime(2001, 1, 1).AddSeconds(820000000.5), "a note's date");
        Equal(QuickCaptureStore.Parse(QuickCaptureStore.Write(notes)), notes, "notes don't survive saving");
        Equal(QuickCaptureStore.Parse("{}"u8.ToArray()), null, "not notes");

        var path = AppPaths.File($"notes-{Guid.NewGuid():N}.json");
        AppPaths.WriteSafely(path, QuickCaptureStore.Write([new(Guid.NewGuid(), "old", T0)]));
        var store = new QuickCaptureStore(false, path);
        Equal(store.Glance(T0).Caption, "one moment", "before the notes are read");
        store.Add("  typed early ");
        await store.Refresh();
        await store.Saving;
        store.Add("new");
        await store.Saving;
        Equal(store.Notes.Select(n => n.Text), ["new", "typed early", "old"], "notes in order");
        store.Remove(store.Notes[1]);
        await store.Saving;
        Equal(QuickCaptureStore.Parse(await File.ReadAllBytesAsync(path))!.Select(n => n.Text), ["new", "old"], "a deleted note");
        store.Undo();
        await store.Saving;
        Equal(QuickCaptureStore.Parse(await File.ReadAllBytesAsync(path))!.Select(n => n.Text), ["new", "typed early", "old"], "a note put back");
        await File.WriteAllTextAsync(path, "not json");
        var broken = new QuickCaptureStore(false, path);
        await broken.Refresh();
        Check(broken.Loaded && broken.Notes.Count == 0 && File.Exists(path + ".bad"), "a broken file is kept aside");
        File.Delete(path + ".bad");
    }
}
