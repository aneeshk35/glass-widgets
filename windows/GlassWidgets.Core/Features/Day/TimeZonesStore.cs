namespace GlassWidgets.Features.Day;

/// <summary>Teammates and their cities, and which hours everyone shares.</summary>
public sealed class TimeZonesStore : WidgetStore
{
    public sealed record Person
    {
        public Guid Id { get; init; } = Guid.NewGuid();
        /// <summary>Empty for just a city.</summary>
        public string Name { get; init; } = "";
        public string City { get; init; } = "";
        public string Zone { get; init; } = "";

        [System.Text.Json.Serialization.JsonIgnore]
        public string Title => Name.Length == 0 ? City : Name;
        /// <summary>Null when this PC doesn't know the zone.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public TimeZoneInfo? TimeZone => CitySearch.Zone(Zone);
    }

    /// <summary>Working hours, by the clock where each person is.</summary>
    public sealed record Hours(int From = 9, int To = 17)
    {
        public bool Contains(int hour) => From < To ? hour >= From && hour < To : hour >= From || hour < To;
    }

    public const int Most = 30;

    public List<Person> People { get; private set; } = [];
    public Hours Working { get; private set; } = new();
    /// <summary>Where on today's strip the person has dragged to, 0 to 1. Null is now.</summary>
    public double? Scrub { get; private set; }
    private Timer? _release;

    public TimeZonesStore(bool sample) : base(sample, "timeZones")
    {
        if (sample)
        {
            People = [new() { Name = "Maya", City = "London", Zone = "Europe/London" }, new() { Name = "Kenji", City = "Tokyo", Zone = "Asia/Tokyo" },
                new() { Name = "Sofia", City = "New York", Zone = "America/New_York" }, new() { City = "Sydney", Zone = "Australia/Sydney" }];
            return;
        }
        People = Load("people", People);
        Working = Load("hours", Working);
    }

    public override TimeSpan Interval => Never;
    public override TimeSpan GlanceInterval => DayClock.ToNextMinute(DateTime.UtcNow);

    protected override void ActiveChanged(bool active)
    {
        DaySystem.ClockChanged -= Redraw;
        if (!active) return;
        DaySystem.Watch();
        DaySystem.ClockChanged += Redraw;
        // It shows the time from before it was covered, until the next minute it counted then.
        Redraw();
    }

    private void Redraw() => Publish(() => { });

    /// <summary>Another hour stays up for a minute, then the widget goes back to now: old times left on a desktop would
    /// be read as the real ones.</summary>
    public void ScrubTo(double? value)
    {
        _release?.Dispose();
        _release = value == null ? null : new Timer(_ => AppHost.Post(() => ScrubTo(null)), null, 60_000, Timeout.Infinite);
        if (Scrub != value) Publish(() => Scrub = value);
    }

    public bool Add(CitySearch.City city, string name)
    {
        if (People.Count >= Most) return false;
        name = name.Trim();
        Set([.. People, new Person { Name = name.Length > 60 ? name[..60] : name, City = city.Name, Zone = city.Zone }]);
        return true;
    }

    public void Rename(Guid id, string name) => Set([.. People.Select(p => p.Id == id ? p with { Name = name.Trim() } : p)]);
    public void Remove(Guid id) => Set([.. People.Where(p => p.Id != id)]);

    public void Move(Guid id, int step)
    {
        var i = People.FindIndex(p => p.Id == id);
        if (i < 0 || i + step < 0 || i + step >= People.Count) return;
        var list = People.ToList();
        (list[i], list[i + step]) = (list[i + step], list[i]);
        Set(list);
    }

    public void SetHours(Hours h) { Save("hours", h); Publish(() => Working = h); }

    private void Set(List<Person> people)
    {
        if (IsSample || people.SequenceEqual(People)) return;
        Save("people", people);
        Publish(() => People = people);
    }

    // ---- Time

    /// <summary>One day where you are. 23 or 25 hours long when the clocks change.</summary>
    public readonly record struct Span(DateTime Start, DateTime End)
    {
        public double Seconds => (End - Start).TotalSeconds;
        public double Place(DateTime utc) => Math.Clamp((utc - Start).TotalSeconds / Seconds, 0, 1);
    }

    public static Span Day(DateTime now, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var today = DayClock.Local(now, zone).Date;
        return new(DayClock.ToUtc(today, zone), DayClock.ToUtc(today.AddDays(1), zone));
    }

    /// <summary>A place on the strip as a time, to the quarter hour.</summary>
    public static DateTime DateAt(double place, Span day) =>
        day.Start.AddSeconds(Math.Clamp(Math.Round(day.Seconds * place / 900, MidpointRounding.AwayFromZero) * 900, 0, day.Seconds - 900));

    /// <summary>When it's `hour` o'clock that day, also on a day the clocks change.</summary>
    public static DateTime Moment(int hour, Span day, TimeZoneInfo? zone = null) =>
        DayClock.ToUtc(DayClock.Local(day.Start.AddHours(3), zone ?? TimeZoneInfo.Local).Date.AddHours(hour), zone ?? TimeZoneInfo.Local);

    public static bool IsWorking(DateTime utc, TimeZoneInfo zone, string id, Hours hours)
    {
        var local = DayClock.Local(utc, zone);
        return hours.Contains(local.Hour) && !Weekend(id).Contains(local.DayOfWeek);
    }

    private static readonly DayOfWeek[] Usual = [DayOfWeek.Saturday, DayOfWeek.Sunday], FridayFirst = [DayOfWeek.Friday, DayOfWeek.Saturday];

    /// <summary>The days off where the zone is.</summary>
    private static DayOfWeek[] Weekend(string id) => id switch
    {
        "Asia/Riyadh" or "Asia/Kuwait" or "Asia/Qatar" or "Asia/Bahrain" or "Asia/Muscat" or "Asia/Aden" or "Asia/Baghdad" or "Asia/Amman" or "Asia/Damascus" or "Asia/Jerusalem" or "Africa/Cairo"
            or "Africa/Khartoum" or "Africa/Tripoli" or "Africa/Algiers" or "Asia/Dhaka" => FridayFirst,
        "Asia/Tehran" => [DayOfWeek.Friday],
        "Asia/Kabul" => [DayOfWeek.Thursday, DayOfWeek.Friday],
        _ => Usual,
    };

    /// <summary>-1, 0 or 1 (or more, across the date line): their date against yours.</summary>
    public static int DayOffset(DateTime utc, TimeZoneInfo zone, TimeZoneInfo? home = null) => (DayClock.Local(utc, zone).Date - DayClock.Local(utc, home).Date).Days;

    public static string DayWord(int offset) => offset switch { 0 => "", 1 => "tomorrow", -1 => "yesterday", > 0 => $"+{offset} days", _ => $"{offset} days" };

    public sealed record Overlap(DateTime Start, DateTime End, int Count, int Total);

    /// <summary>How many are inside working hours at each quarter hour of the day. By the clock only, so the strip is just
    /// as useful for planning on a weekend.</summary>
    public static int[] Counts(IReadOnlyList<TimeZoneInfo> zones, Hours hours, Span day) =>
        [.. Enumerable.Range(0, (int)(day.Seconds / 900)).Select(i => zones.Count(z => hours.Contains(DayClock.Local(day.Start.AddSeconds(i * 900), z).Hour)))];

    /// <summary>The longest stretch of your own working hours (you're the first of `zones`) with the most people in it.
    /// Null when nobody shares any with you.</summary>
    public static Overlap? Best(IReadOnlyList<TimeZoneInfo> zones, Hours hours, Span day)
    {
        if (zones.Count == 0) return null;
        var you = Counts([zones[0]], hours, day);
        var counts = Counts(zones, hours, day).Select((c, i) => c * you[i]).ToArray();
        var most = counts.Max();
        if (most < 2) return null;
        var (from, to) = (0, 0);
        for (var i = 0; i < counts.Length; i++)
        {
            var j = i;
            while (j < counts.Length && counts[j] == most) j++;
            if (j - i > to - from) (from, to) = (i, j);
            i = Math.Max(i, j - 1);
        }
        return new(day.Start.AddSeconds(from * 900), day.Start.AddSeconds(to * 900), most, zones.Count);
    }

    public override Glance Glance(DateTime now)
    {
        if (People.Count == 0) return new("", "add a city", Art: new Art.Icon("globe"));
        var p = People[0];
        if (p.TimeZone is not { } zone) return new("–", DayText.Short(p.Title));
        var off = DayOffset(now, zone);
        var suffix = DayClock.Suffix(now, zone);
        return new(DayClock.Time(now, zone), DayText.Short(off != 0 ? $"{p.Title}, {DayWord(off)}" : p.Name.Length == 0 ? p.City : $"{p.Name}, {p.City}"), suffix.Length > 0 ? suffix : null);
    }
}
