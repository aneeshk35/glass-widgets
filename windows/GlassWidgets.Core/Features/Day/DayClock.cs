using System.Globalization;

namespace GlassWidgets.Features.Day;

/// <summary>Times written the way this PC writes them: 12 or 24 hour follows Windows Settings. Dates given here are UTC.</summary>
public static class DayClock
{
    /// <summary>"14:05", or "2:05" on a 12-hour PC (see <see cref="Suffix"/>).</summary>
    public static string Time(DateTime utc, TimeZoneInfo? zone = null, CultureInfo? culture = null) =>
        Local(utc, zone).ToString(WithoutSuffix(Pattern(culture)), Gregorian(culture));

    /// <summary>"PM" on a 12-hour PC, empty on a 24-hour one.</summary>
    public static string Suffix(DateTime utc, TimeZoneInfo? zone = null, CultureInfo? culture = null) =>
        Pattern(culture).Contains('t') ? Local(utc, zone).ToString("tt", Gregorian(culture)) : "";

    public static string Full(DateTime utc, TimeZoneInfo? zone = null, CultureInfo? culture = null) => Local(utc, zone).ToString(Pattern(culture), Gregorian(culture));

    /// <summary>"4 PM", or "16:00" where the day has 24 hours.</summary>
    public static string Hour(DateTime utc, TimeZoneInfo? zone = null, CultureInfo? culture = null)
    {
        var local = Local(utc, zone);
        return local.Minute == 0 && Pattern(culture).Contains('t') ? local.ToString("h tt", Gregorian(culture)) : Full(utc, zone, culture);
    }

    /// <summary>A date in a format of .NET's, such as "ddd" or "MMMM".</summary>
    public static string Date(DateTime utc, string format, TimeZoneInfo? zone = null, CultureInfo? culture = null) => Local(utc, zone).ToString(format, Gregorian(culture));

    /// <summary>"27 Dec" or "Dec 27", in the order this PC's region uses.</summary>
    public static string DayMonth(DateTime utc, bool full = false, TimeZoneInfo? zone = null, CultureInfo? culture = null)
    {
        var c = Gregorian(culture);
        var pattern = c.DateTimeFormat.MonthDayPattern;
        return Local(utc, zone).ToString(full || !pattern.Contains("MMMM") ? pattern : pattern.Replace("MMMM", "MMM"), c);
    }

    /// <summary>"14:05" today, "Tue 14:05" on another day this week.</summary>
    public static string When(DateTime utc, DateTime now, TimeZoneInfo? zone = null, CultureInfo? culture = null) =>
        SameDay(utc, now, zone) ? Full(utc, zone, culture) : Date(utc, "ddd", zone, culture) + " " + Full(utc, zone, culture);

    public static DateTime Local(DateTime utc, TimeZoneInfo? zone = null) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone ?? TimeZoneInfo.Local);
    public static bool SameDay(DateTime a, DateTime b, TimeZoneInfo? zone = null) => Local(a, zone).Date == Local(b, zone).Date;

    /// <summary>
    /// A wall-clock time as UTC, also on the days clocks change: a time that happens twice is the first of the two, and
    /// one that's skipped counts on from before the change, as calendars do.
    /// </summary>
    public static DateTime ToUtc(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        var offset = zone.IsInvalidTime(wall) ? zone.GetUtcOffset(wall.AddDays(-1)) : zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
        return DateTime.SpecifyKind(wall - offset, DateTimeKind.Utc);
    }

    /// <summary>From now to the next full minute, for clocks: a minute that turns over late looks broken.</summary>
    public static TimeSpan ToNextMinute(DateTime now) => TimeSpan.FromMilliseconds(Math.Clamp(60_000 - now.TimeOfDay.TotalMilliseconds % 60_000 + 15, 15, 60_015));
    public static TimeSpan ToNextSecond(DateTime now) => TimeSpan.FromMilliseconds(1000 - now.TimeOfDay.TotalMilliseconds % 1000 + 5);

    private static string Pattern(CultureInfo? culture) => (culture ?? CultureInfo.CurrentCulture).DateTimeFormat.ShortTimePattern;

    /// <summary>"h:mm tt" to "h:mm". The space can be a narrow one.</summary>
    public static string WithoutSuffix(string pattern) => pattern.Replace("t", "").Trim();

    private static CultureInfo? _from, _gregorian;

    /// <summary>The culture with everyone's calendar, since these widgets draw that one's months.</summary>
    public static CultureInfo Gregorian(CultureInfo? culture = null)
    {
        var c = culture ?? CultureInfo.CurrentCulture;
        if (c.DateTimeFormat.Calendar is GregorianCalendar) return c;
        if (ReferenceEquals(_from, c) && _gregorian is { } known) return known;
        var copy = (CultureInfo)c.Clone();
        try { copy.DateTimeFormat.Calendar = c.OptionalCalendars.OfType<GregorianCalendar>().FirstOrDefault() ?? new GregorianCalendar(); }
        catch (ArgumentException) { copy = CultureInfo.InvariantCulture; }
        (_gregorian, _from) = (copy, c);
        return copy;
    }
}

public static class DayCountdown
{
    /// <summary>"4:05", "1:20:00". Rounded up, so it reads 0:00 only when time is up.</summary>
    public static string Text(double seconds) => Format.Clock(Math.Ceiling(Math.Max(0, seconds)));

    /// <summary>Until the text above changes next. A plain second drifts, and then a number is skipped now and then.</summary>
    public static TimeSpan ToNext(DateTime end, DateTime now)
    {
        var left = (end - now).TotalMilliseconds;
        return TimeSpan.FromMilliseconds(left <= 0 ? 1000 : left % 1000 + 5);
    }
}

public static class DayText
{
    /// <summary>Cut to what a caption has room for. The simple look shrinks longer text until nobody can read it.</summary>
    public static string Short(string s, int most = 26)
    {
        s = s.ReplaceLineEndings(" ").Trim();
        if (s.Length <= most) return s;
        var cut = most - 1;
        if (char.IsHighSurrogate(s[cut - 1])) cut--;       // not through the middle of an emoji
        return s[..cut].TrimEnd() + "…";
    }
}

/// <summary>What the everyday widgets need from Windows. The Windows app sets these; in tests they do nothing. UI thread.</summary>
public static class DaySystem
{
    /// <summary>Starts listening for sleep and clock changes. Safe to call again.</summary>
    public static Action Watch { get; set; } = () => { };
    public static Action<string, string> Notify { get; set; } = (_, _) => { };
    public static Action Ring { get; set; } = () => { };
    public static Func<string, bool> Copy { get; set; } = _ => false;
    /// <summary>Lets the person point at a pixel. Null when they pressed Esc.</summary>
    public static Func<Task<(byte R, byte G, byte B)?>> PickColor { get; set; } = () => Task.FromResult<(byte, byte, byte)?>(null);

    /// <summary>The PC woke up, or its clock, time zone or time format changed.</summary>
    public static event Action? ClockChanged;
    public static void RaiseClockChanged() => ClockChanged?.Invoke();

    /// <summary>Windows said it's going to sleep and hasn't yet said that the person is back.</summary>
    public static bool Asleep { get; private set; }
    private static bool _ring;
    private static readonly List<(string Title, string Body)> Owed = [];

    /// <summary>
    /// Tells the person that a timer ended. A sleeping PC wakes by itself now and then with the screen and sound off,
    /// and a timer can end just then; its message waits for the person.
    /// </summary>
    public static void Announce(string title, string body, bool ring)
    {
        if (Asleep) { Owed.Add((title, body)); _ring |= ring; return; }
        Notify(title, body);
        if (ring) Ring();
    }

    public static void Slept() => Asleep = true;

    public static void Woke()
    {
        var ring = _ring;
        (Asleep, _ring) = (false, false);
        foreach (var (title, body) in Owed) Notify(title, body);
        Owed.Clear();
        if (ring) Ring();
        RaiseClockChanged();
    }

    /// <summary>
    /// Whether a finish is worth a message. One that came while the PC slept is, for a few hours. One from before the
    /// widget was running (`since`) only if it has just happened.
    /// </summary>
    public static bool IsFresh(DateTime end, DateTime now, DateTime since)
    {
        var age = (now - end).TotalSeconds;
        return age < 120 || (end > since && age < 4 * 3600);
    }
}

/// <summary>
/// One wake-up at a wall-clock time. It looks at the clock again at least every 20 seconds, so sleep and clock changes
/// can't make it late, which they would with a plain timer. UI thread.
/// </summary>
public sealed class DayAlarm(Action work) : IDisposable
{
    private Timer? _timer;
    private DateTime? _at;

    public void Set(DateTime? at)
    {
        if (at == _at && _timer != null) return;
        _timer?.Dispose();
        _timer = null;
        _at = at;
        if (at is { } date) Wait(date);
    }

    private void Wait(DateTime at)
    {
        _timer?.Dispose();
        var left = Math.Clamp(Math.Ceiling((at - DateTime.UtcNow).TotalMilliseconds), 0, 20_000);
        _timer = new Timer(_ => AppHost.Post(() => Look(at)), null, (int)left, Timeout.Infinite);
    }

    private void Look(DateTime at)
    {
        if (_at != at) return;      // set to something else meanwhile
        if (DateTime.UtcNow < at) { Wait(at); return; }
        Set(null);
        work();
    }

    public void Dispose() => Set(null);
}
