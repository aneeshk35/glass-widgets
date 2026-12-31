using System.Globalization;

namespace GlassWidgets.Features.Day;

/// <summary>
/// What's next in your calendar. Windows gives ordinary programs no calendar to read, so this reads the private address
/// Google, Outlook and iCloud give each calendar. Whoever has that address can read the calendar, so it's kept with the
/// keys, asked for over https only, and never written anywhere or shown again.
/// </summary>
public sealed class NextMeetingStore : WidgetStore
{
    public sealed record Meeting(string Id, string Title, DateTime Start, DateTime End, int People = 0, MeetingLink? Link = null)
    {
        public bool Running(DateTime now) => Start <= now && now < End;
        /// <summary>Something with others in it, rather than a block of your own time.</summary>
        public bool Shared => Link != null || People > 1;
    }

    public enum Trouble { None, Offline, Gone, NotCalendar, Server }

    /// <summary>One calendar as it's shown. `Address` is the secret: it's only here to know which one to remove.</summary>
    public sealed record Calendar(string Address, string Title, string Service, Trouble Trouble, DateTime? Read, int Unreadable)
    {
        public override string ToString() => Service;
    }

    public const string SecretName = "calendarLinks";
    public const int MostLinks = 3, HoursAhead = 48;
    private static readonly TimeSpan Between = TimeSpan.FromMinutes(10), WhenOffline = TimeSpan.FromMinutes(1), TooOld = TimeSpan.FromHours(24);

    /// <summary>Null until the first look.</summary>
    public List<Calendar>? Calendars { get; private set; }
    public List<Meeting> Meetings { get; private set; } = [];
    public bool CallsOnly { get; private set; }
    /// <summary>The meeting you pressed Join for.</summary>
    public string? Joined { get; private set; }
    /// <summary>An address that couldn't be saved.</summary>
    public string? SaveProblem { get; private set; }
    /// <summary>The gallery's picture stands still at this moment.</summary>
    public DateTime? Still { get; }

    private sealed class Feed
    {
        public IcsCalendar? Data;
        public DateTime? Read;
        public DateTime Next;
        public Trouble Trouble;
    }

    private readonly Dictionary<string, Feed> _feeds = [];      // only touched in Refresh
    private int _version, _retry;

    public NextMeetingStore(bool sample) : base(sample, "nextMeeting")
    {
        if (!sample) { CallsOnly = Load("callsOnly", false); return; }
        var now = DateTime.UtcNow;
        var minute = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMinute));
        var zoom = new MeetingLink("https://zoom.us/j/0000000000", "Zoom");
        Still = minute;
        Calendars = [new("", "Work", "Google Calendar", Trouble.None, minute, 0)];
        Meetings = [new("1", "Design review", minute.AddMinutes(12), minute.AddMinutes(42), 5, zoom), new("2", "Lunch with Maya", minute.AddMinutes(75), minute.AddMinutes(135)),
            new("3", "Weekly planning", minute.AddMinutes(210), minute.AddMinutes(240), 8, zoom)];
    }

    public override TimeSpan Interval => Calendars?.Any(c => c.Trouble == Trouble.Offline) == true ? WhenOffline : Between;
    public override TimeSpan GlanceInterval => DayClock.ToNextMinute(DateTime.UtcNow);

    protected override void ActiveChanged(bool active)
    {
        Secrets.Changed -= RefreshNow;
        DaySystem.ClockChanged -= RefreshNow;
        if (!active) return;
        DaySystem.Watch();
        Secrets.Changed += RefreshNow;
        DaySystem.ClockChanged += RefreshNow;
        // The countdown stood still while it was covered, and reading a calendar can take a while.
        Publish(() => { });
        // The two days ahead have moved on too.
        RefreshNow();
    }

    // ---- Links

    private static List<string> Saved() => [.. (Secrets.Get(SecretName) ?? []).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Value)];

    /// <summary>The address to use, or what's wrong with what was pasted.</summary>
    public static (string? Address, string? Problem) Check(string typed)
    {
        var text = typed.Trim().Trim('<', '>', '"');
        if (text.Length == 0) return (null, "Paste the address first.");
        if (text.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase)) text = "https://" + text["webcal://".Length..];
        if (text.Length > 2000 || text.Any(char.IsWhiteSpace) || !Uri.TryCreate(text, UriKind.Absolute, out var u) || u.Host.Length == 0) return (null, "That isn't a web address.");
        if (u.Scheme != "https") return (null, "That address isn't private enough. It has to start with https.");
        if (u.UserInfo.Length > 0 || !u.Host.Contains('.')) return (null, "That address can't be used.");
        if (u.Host == "calendar.google.com" && !u.AbsolutePath.Contains("/ical/")) return (null, "That's the calendar's page. Copy the secret address in iCal format, which ends in .ics.");
        if (u.AbsolutePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) return (null, "That's the calendar's page. Copy the ICS link, which ends in .ics.");
        return (u.AbsoluteUri, null);
    }

    /// <summary>Null when it's being added, or what's wrong.</summary>
    public string? Add(string typed)
    {
        if (IsSample) return null;
        var (address, problem) = Check(typed);
        if (address == null) return problem;
        if (Calendars?.Any(c => c.Address == address) == true) return "That calendar is already here.";
        if (Calendars?.Count >= MostLinks) return $"Up to {MostLinks} calendars fit. Remove one first.";
        Publish(() => { SaveProblem = null; Calendars = [.. Calendars ?? [], new(address, ServiceOf(address), ServiceOf(address), Trouble.None, null, 0)]; });
        Change(all => all.Contains(address) || all.Count >= MostLinks ? all : [.. all, address]);
        return null;
    }

    public void Remove(Calendar c)
    {
        if (IsSample) return;
        Publish(() => { Calendars = Calendars?.Where(o => o.Address != c.Address).ToList(); if (Calendars is { Count: 0 }) Meetings = []; });
        Change(all => [.. all.Where(a => a != c.Address)]);
    }

    private static readonly SemaphoreSlim Saving = new(1, 1);

    /// <summary>Off the UI thread, since locking the secret writes a file.</summary>
    private void Change(Func<List<string>, List<string>> work)
    {
        Interlocked.Increment(ref _version);
        _ = Task.Run(async () =>
        {
            await Saving.WaitAsync();
            var ok = true;
            try
            {
                var all = work(Saved());
                if (all.Count == 0) Secrets.Remove(SecretName);
                else ok = Secrets.Set(SecretName, all.Select((a, i) => (a, i)).ToDictionary(p => p.i.ToString(CultureInfo.InvariantCulture), p => p.a));
            }
            finally { Saving.Release(); }
            if (!ok) Publish(() => SaveProblem = "The address couldn't be saved.");
            RefreshNow();
        });
    }

    public void SetCallsOnly(bool on) { Save("callsOnly", on); Publish(() => CallsOnly = on); RefreshNow(); }

    /// <summary>"Google Calendar", from an address that must not be shown itself.</summary>
    public static string ServiceOf(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var u)) return "Calendar";
        bool On(string d) => u.Host == d || u.Host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase);
        return u.Host == "calendar.google.com" ? "Google Calendar" : On("outlook.office365.com") || On("outlook.office.com") || On("outlook.live.com") ? "Outlook" : On("icloud.com") ? "iCloud" : u.Host;
    }

    /// <summary>The addresses that mean you: Google puts yours in the link.</summary>
    public static string[] OwnersIn(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var u) ? [.. u.AbsolutePath.Split('/').Select(Uri.UnescapeDataString).Where(p => p.Contains('@'))] : [];

    // ---- Reading

    /// <summary>Asks again now for what couldn't be reached. Anything else keeps to its ten minutes.</summary>
    public void TryAgain() { Interlocked.Exchange(ref _retry, 1); RefreshNow(); }

    public override async Task Refresh()
    {
        var version = Volatile.Read(ref _version);
        var links = Saved();
        foreach (var old in _feeds.Keys.Except(links).ToList()) _feeds.Remove(old);
        var now = DateTime.UtcNow;
        var retry = Interlocked.Exchange(ref _retry, 0) == 1;
        // A clock set back must not stop the asking.
        await Task.WhenAll(links.Select(a => (a, Feed: _feeds.TryGetValue(a, out var f) ? f : _feeds[a] = new Feed()))
            .Where(f => f.Feed.Next <= now || f.Feed.Next > now + Between || (retry && f.Feed.Trouble == Trouble.Offline)).ToList().Select(f => Fetch(f.a, f.Feed, now)));

        now = DateTime.UtcNow;
        var found = new List<Meeting>();
        var shown = new List<Calendar>();
        foreach (var a in links)
        {
            var f = _feeds[a];
            if (f.Read is { } read && now - read > TooOld) (f.Data, f.Read) = (null, null);
            if (f.Data != null) found.AddRange(f.Data.Between(now, now.AddHours(HoursAhead)).Select(ToMeeting).OfType<Meeting>());
            var service = ServiceOf(a);
            shown.Add(new(a, string.IsNullOrWhiteSpace(f.Data?.Name) ? service : f.Data.Name, service, f.Trouble, f.Read, f.Data?.Unreadable ?? 0));
        }
        var calls = Load("callsOnly", false);
        var tidy = Tidy(found, calls);
        Publish(() =>
        {
            // A calendar was added or removed meanwhile: the refresh that's coming knows about it.
            if (version != Volatile.Read(ref _version)) return;
            (Calendars, Meetings) = (shown, tidy);
            UpdateActive();
        });
    }

    private static async Task Fetch(string address, Feed f, DateTime now)
    {
        // A redirect to another host isn't followed with headers of our own, so that one is asked again without.
        var reply = await Net.Send(address, headers: new() { ["Accept"] = "text/calendar, */*" }, timeout: 45, limit: 64 << 20);
        if (reply is { Status: >= 300 and < 400 }) reply = await Net.Send(address, timeout: 45, limit: 64 << 20);
        f.Next = now + (reply == null ? WhenOffline : Between) - TimeSpan.FromSeconds(5);
        var data = reply is { Ok: true } ? IcsCalendar.Read(reply.Data, now.AddDays(-1), now + TooOld + TimeSpan.FromHours(HoursAhead), OwnersIn(address)) : null;
        f.Trouble = reply switch { null => Trouble.Offline, { Ok: true } => data == null ? Trouble.NotCalendar : Trouble.None, { Status: 401 or 403 or 404 or 410 } => Trouble.Gone, _ => Trouble.Server };
        if (data != null) (f.Data, f.Read) = (data, now);
        // It was reset or was never one, so what it said before isn't your calendar any more.
        else if (f.Trouble is Trouble.Gone or Trouble.NotCalendar) (f.Data, f.Read) = (null, null);
    }

    /// <summary>Null for events that aren't something to turn up to.</summary>
    public static Meeting? ToMeeting(IcsEvent e)
    {
        // A trip or a rota that lasts for days is an all-day event in all but name.
        if (e.AllDay || (e.End - e.Start).TotalHours >= 24) return null;
        return new($"{e.Uid}|{e.Start.Ticks}", e.Title.Length == 0 ? "Untitled event" : e.Title, e.Start, e.End, e.People, e.Link);
    }

    /// <summary>In order, with a meeting that sits on two calendars shown once.</summary>
    public static List<Meeting> Tidy(IEnumerable<Meeting> list, bool callsOnly)
    {
        var all = new Dictionary<(string, DateTime, DateTime), Meeting>();
        foreach (var m in list.Where(m => !callsOnly || m.Shared))
        {
            var key = (m.Title, m.Start, m.End);
            all[key] = all.TryGetValue(key, out var same) ? same with { Link = same.Link ?? m.Link, People = Math.Max(same.People, m.People) } : m;
        }
        return [.. all.Values.OrderBy(m => m.Start).ThenBy(m => m.End).ThenBy(m => m.Title, StringComparer.Ordinal).Take(200)];
    }

    // ---- What to show

    /// <summary>
    /// The one to show big, then what follows. A running meeting gives way five minutes before the next. "On call" or
    /// "Focus time" gives way to anything that starts during it or later today.
    /// </summary>
    public static (Meeting? Hero, List<Meeting> After) Pick(List<Meeting> all, DateTime now, TimeZoneInfo? zone = null)
    {
        var live = all.Where(m => m.End > now || m.Start > now).ToList();
        var running = live.Where(m => m.Running(now)).OrderByDescending(m => m.Shared).ThenByDescending(m => m.Start).FirstOrDefault();
        var next = live.Where(m => m.Start > now).MinBy(m => m.Start);
        var soon = next != null && (next.Start - now).TotalSeconds <= 300;
        var block = running is { Shared: false } && next != null && (next.Start < running.End || DayClock.SameDay(next.Start, now, zone));
        var hero = soon || block ? next : running ?? next;
        return (hero, [.. live.Where(m => m.Id != hero?.Id).OrderBy(m => m.Start)]);
    }

    /// <summary>From five minutes before until five minutes in, unless you've joined.</summary>
    public bool NeedsYou(Meeting m, DateTime now)
    {
        var s = (m.Start - now).TotalSeconds;
        return s is <= 300 and > -300 && now < (m.End > m.Start ? m.End : m.Start.AddSeconds(1)) && Joined != m.Id;
    }

    /// <summary>What the big number says: whole minutes, rounded up like a clock counting down.</summary>
    public static (string Value, string Unit) Countdown(Meeting m, DateTime now, TimeZoneInfo? zone = null, CultureInfo? culture = null)
    {
        var running = m.Running(now);
        var minutes = Minutes((running ? m.End : m.Start) - now);
        if (minutes <= 0) return ("Now", "starting");
        if (minutes < 60) return ($"{minutes}", running ? "min left" : minutes == 1 ? "minute" : "minutes");
        if (running) return ($"{minutes / 60}h {minutes % 60}m", "left");
        if (DayClock.SameDay(m.Start, now, zone) || minutes < 6 * 60) return ($"{minutes / 60}h {minutes % 60}m", "to go");
        var tomorrow = (DayClock.Local(m.Start, zone).Date - DayClock.Local(now, zone).Date).Days == 1;
        return (DayClock.Time(m.Start, zone, culture), $"{DayClock.Suffix(m.Start, zone, culture)} {(tomorrow ? "tomorrow" : DayClock.Date(m.Start, "dddd", zone, culture))}".Trim());
    }

    private static int Minutes(TimeSpan t) => (int)Math.Ceiling(Math.Round(t.TotalMinutes, 6));

    /// <summary>Marks a meeting as joined and gives the address to open, checked once more so that only a call page ever is.</summary>
    public string? Join(Meeting m)
    {
        if (IsSample || MeetingLink.Check(m.Link?.Url) is not { } link) return null;
        Publish(() => Joined = m.Id);
        return link.Url;
    }

    /// <summary>At least one calendar was read, so there's something to say about the days ahead.</summary>
    public bool Ready => Calendars?.Any(c => c.Read != null) == true;

    /// <summary>Why nothing can be shown, once every calendar was tried. Null while still looking.</summary>
    public string? Failure => Calendars is { Count: > 0 } all && !Ready && all.FirstOrDefault(c => c.Trouble != Trouble.None) is { } bad && all.All(c => c.Trouble != Trouble.None) ? bad.Trouble switch
    {
        Trouble.Offline => "Couldn't reach your calendar. Check your connection.",
        Trouble.Gone => "Your calendar's link no longer works. Paste a new one.",
        Trouble.NotCalendar => "That link isn't a calendar. Copy the one that ends in .ics.",
        _ => "Your calendar's server had a problem. It's asked again in a few minutes.",
    } : null;

    /// <summary>A few words for the header when what's shown isn't the whole or the newest story.</summary>
    public string? Note(DateTime now)
    {
        if (Calendars is not { } all) return null;
        var missing = all.Count(c => c.Read == null && c.Trouble != Trouble.None);
        if (missing > 0) return missing == 1 ? "1 calendar can't be read" : $"{missing} calendars can't be read";
        if (all.Any(c => c.Read == null)) return "Reading a calendar";
        return all.Min(c => c.Read) is { } oldest && (now - oldest).TotalMinutes > 45 ? $"{DateText.Short(oldest, now)} old" : null;
    }

    /// <summary>What to say with no meetings, without claiming more than was looked at.</summary>
    public (string Title, string Detail) Nothing(DateTime now)
    {
        if (Calendars!.Any(c => c.Read == null)) return ("No meetings found", "Not every calendar could be read");
        if (Calendars!.Any(c => c.Unreadable > 0)) return ("No meetings found", "Some repeating events couldn't be read");
        // All-day events, trips and the like are left out.
        return ("No meetings coming up", $"No {(CallsOnly ? "calls or meetings" : "timed events")} in the next 2 days");
    }

    public override Glance Glance(DateTime now)
    {
        if (Calendars == null) return new("", "checking", Art: new Art.Icon("calendar"));
        if (Calendars.Count == 0) return new("", "add your calendar", Art: new Art.Icon("calendar"));
        if (!Ready) return new("", Failure == null ? "checking" : Calendars.Any(c => c.Trouble == Trouble.Offline) ? "no connection" : "check the link", Art: new Art.Icon("calendar"));
        now = Still ?? now;
        if (Pick(Meetings, now).Hero is not { } m) return new("", Calendars.Any(c => c.Read == null || c.Unreadable > 0) ? "no meetings found" : "no meetings ahead", Art: new Art.Icon("calendar"));
        var (alert, title) = (NeedsYou(m, now), DayText.Short(m.Title));
        if (m.Running(now))
        {
            var minutes = Minutes(m.End - now);
            return new(minutes < 60 ? $"{minutes}" : $"{minutes / 60}h {minutes % 60}m", $"left in {DayText.Short(m.Title, 20)}", minutes < 60 ? "min" : null, new Art.Ring((m.End - now) / (m.End - m.Start)), alert);
        }
        if (m.Start - now is { TotalHours: <= 1 } t)
        {
            var minutes = Minutes(t);
            return new(minutes <= 0 ? "Now" : $"{minutes}", title, minutes <= 0 ? null : "min", new Art.Ring(t.TotalHours), alert);
        }
        var suffix = DayClock.Suffix(m.Start);
        return new(DayClock.Time(m.Start), DayClock.SameDay(m.Start, now) ? title : $"{DayClock.Date(m.Start, "ddd")}, {DayText.Short(m.Title, 20)}", suffix.Length > 0 ? suffix : null);
    }
}
