using System.Globalization;

namespace GlassWidgets.Features.Day;

/// <summary>How much work a calendar may cause. A file can hold thousands of rules that go back decades.</summary>
public sealed class IcsBudget(int steps)
{
    public int Left { get; private set; } = steps;
    public bool Spend(int amount = 1) => Left >= 0 && (Left -= amount) >= 0;
}

/// <summary>A repeating rule (RRULE, RFC 5545) worked out in the event's own wall-clock time.</summary>
public sealed class IcsRule
{
    private enum Every { Day, Week, Month, Year }

    private Every _every;
    private int _interval = 1;
    private int? _count;
    private (int Which, DayOfWeek Day)[] _days = [];
    private int[] _monthDays = [], _months = [], _positions = [];
    private DayOfWeek _weekStart = DayOfWeek.Monday;
    /// <summary>What one period costs. A rule can name every day of the year by its number.</summary>
    private int _cost = 1;

    /// <summary>The last moment, in the rule's own words: "20260401T000000Z" or a date.</summary>
    public IcsTime? Until { get; private set; }
    public bool Counts => _count != null;

    /// <summary>Null for a rule this can't work out (by the hour, by week number and the like). Better none than a wrong one.</summary>
    public static IcsRule? Parse(string text)
    {
        var r = new IcsRule();
        var known = false;
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cut = part.IndexOf('=');
            if (cut < 0) continue;
            var values = part[(cut + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (values.Length == 0) continue;
            switch (part[..cut].ToUpperInvariant())
            {
                case "FREQ":
                    Every? every = values[0].ToUpperInvariant() switch { "DAILY" => Every.Day, "WEEKLY" => Every.Week, "MONTHLY" => Every.Month, "YEARLY" => Every.Year, _ => null };
                    if (every is not { } e) return null;
                    (r._every, known) = (e, true);
                    break;
                case "INTERVAL": if (Number(values[0]) is not (> 0 and var n)) return null; r._interval = Math.Min(n, 100_000); break;
                case "COUNT": if (Number(values[0]) is not (> 0 and var c)) return null; r._count = c; break;
                case "UNTIL": if (IcsTime.Parse(values[0]) is not { } until) return null; r.Until = until; break;
                case "WKST": if (Day(values[0]) is not (0, var w)) return null; r._weekStart = w; break;
                case "BYDAY":
                    var days = values.Select(Day).ToList();
                    if (days.Contains(null)) return null;
                    r._days = [.. days.Select(d => d!.Value).Distinct()];
                    break;
                case "BYMONTHDAY": if (Numbers(values, 31) is not { } md) return null; r._monthDays = md; break;
                case "BYMONTH": if (Numbers(values, 12) is not { } mo || mo.Any(m => m < 0)) return null; r._months = mo; break;
                case "BYSETPOS": if (Numbers(values, 366) is not { } p) return null; r._positions = p; break;
                // One value only repeats the time the event starts at anyway.
                case "BYHOUR" or "BYMINUTE" or "BYSECOND": if (values.Length > 1) return null; break;
                case "BYWEEKNO" or "BYYEARDAY": return null;
                // Another calendar's months (RFC 7529), or the 30th for the 31st.
                case "RSCALE" or "SKIP": if (values[0].ToUpperInvariant() is not ("GREGORIAN" or "OMIT")) return null; break;
            }
        }
        r._cost += (r._days.Length + r._monthDays.Length * Math.Max(1, r._months.Length)) / 8;
        return known ? r : null;
    }

    private static int? Number(string s) => int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null;
    private static int[]? Numbers(string[] values, int most)
    {
        var n = values.Select(Number).ToList();
        return n.All(v => v is { } x && x != 0 && Math.Abs(x) <= most) ? [.. n.Select(v => v!.Value).Distinct()] : null;
    }

    /// <summary>"TU" is every Tuesday (0), "2TU" the second, "-1TU" the last.</summary>
    private static (int, DayOfWeek)? Day(string s)
    {
        if (s.Length < 2) return null;
        DayOfWeek? day = s[^2..].ToUpperInvariant() switch
        {
            "SU" => DayOfWeek.Sunday, "MO" => DayOfWeek.Monday, "TU" => DayOfWeek.Tuesday, "WE" => DayOfWeek.Wednesday, "TH" => DayOfWeek.Thursday, "FR" => DayOfWeek.Friday, "SA" => DayOfWeek.Saturday, _ => null,
        };
        if (day is not { } d) return null;
        if (s.Length == 2) return (0, d);
        return Number(s[..^2]) is { } n && n != 0 && Math.Abs(n) <= 53 ? (n, d) : null;
    }

    /// <summary>
    /// Every start from `from` to `to`, in order. `start` is always the first one, whether the rule names it or not.
    /// `until` is the rule's end in the same wall-clock time.
    /// </summary>
    public IEnumerable<DateTime> Between(DateTime start, DateTime from, DateTime to, DateTime? until, IcsBudget budget)
    {
        if (start >= from && start <= to) yield return start;
        if (start > to) yield break;
        var seen = 1;
        // A rule that counts has to be counted from its start; any other can begin close to `from`.
        for (var period = _count == null ? Math.Max(0, Periods(start, from) - 1) : 0; ; period++)
        {
            if (!budget.Spend(_cost)) yield break;
            if (First(start, period * _interval) is not { } first || first > to) yield break;
            foreach (var day in Dates(start, first))
            {
                var t = day + start.TimeOfDay;
                if (t <= start) continue;
                if (t > until || (_count is { } most && ++seen > most)) yield break;
                if (t > to) yield break;
                if (t >= from) yield return t;
            }
        }
    }

    /// <summary>Whole periods of the rule between two times.</summary>
    private long Periods(DateTime start, DateTime from) => (_every switch
    {
        Every.Day => (from.Date - start.Date).Days, Every.Week => (from.Date - start.Date).Days / 7,
        Every.Month => (from.Year - start.Year) * 12 + from.Month - start.Month, _ => from.Year - start.Year,
    }) / _interval;

    /// <summary>The first day of the period that many days, weeks, months or years after the one `start` is in.</summary>
    private DateTime? First(DateTime start, long units)
    {
        if (units > 4_000_000) return null;
        var n = (int)units;
        try
        {
            return _every switch
            {
                Every.Day => start.Date.AddDays(n),
                Every.Week => start.Date.AddDays(-(((int)start.DayOfWeek - (int)_weekStart + 7) % 7)).AddDays(7L * n),
                Every.Month => new DateTime(start.Year, start.Month, 1).AddMonths(n),
                _ => new DateTime(start.Year + n, 1, 1),
            };
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private List<DateTime> Dates(DateTime start, DateTime first)
    {
        IEnumerable<DateTime> days;
        switch (_every)
        {
            case Every.Day:
                days = Suits(first) && Named(first) ? [first] : [];
                break;
            case Every.Week:
                days = Enumerable.Range(0, 7).Select(i => first.AddDays(i)).Where(d => (_days.Length == 0 ? d.DayOfWeek == start.DayOfWeek : _days.Any(x => x.Day == d.DayOfWeek)) && Suits(d));
                break;
            case Every.Month:
                days = InMonth(start, first.Year, first.Month);
                break;
            default:
                if (_days.Length > 0 && _months.Length == 0 && _monthDays.Length == 0) days = Picked(first, first.AddYears(1));
                else
                {
                    var months = _months.Length > 0 ? _months : _monthDays.Length > 0 ? Enumerable.Range(1, 12) : [start.Month];
                    days = months.SelectMany(m => InMonth(start, first.Year, m));
                }
                break;
        }
        var all = days.Distinct().Order().ToList();
        return _positions.Length == 0 ? all : [.. _positions.Select(p => p > 0 ? p - 1 : all.Count + p).Where(i => i >= 0 && i < all.Count).Distinct().Order().Select(i => all[i])];
    }

    private bool Named(DateTime d) => _days.Length == 0 || _days.Any(x => x.Day == d.DayOfWeek);
    private bool Suits(DateTime d) => (_months.Length == 0 || _months.Contains(d.Month)) && (_monthDays.Length == 0 || _monthDays.Any(m => (m > 0 ? m : DateTime.DaysInMonth(d.Year, d.Month) + 1 + m) == d.Day));

    private IEnumerable<DateTime> InMonth(DateTime start, int year, int month)
    {
        if (_months.Length > 0 && !_months.Contains(month)) return [];
        var first = new DateTime(year, month, 1);
        if (_days.Length > 0) return Picked(first, first.AddMonths(1)).Where(Suits);
        if (_monthDays.Length > 0) return Enumerable.Range(0, DateTime.DaysInMonth(year, month)).Select(i => first.AddDays(i)).Where(Suits);
        // The 31st is left out in months that don't have one.
        return start.Day <= DateTime.DaysInMonth(year, month) ? [first.AddDays(start.Day - 1)] : [];
    }

    /// <summary>The days BYDAY names between two dates: all of them, or the nth from either end.</summary>
    private IEnumerable<DateTime> Picked(DateTime from, DateTime to)
    {
        foreach (var (which, day) in _days)
        {
            var first = from.AddDays(((int)day - (int)from.DayOfWeek + 7) % 7);
            var count = ((to - first).Days + 6) / 7;
            if (which == 0) for (var i = 0; i < count; i++) yield return first.AddDays(7 * i);
            else if ((which > 0 ? which - 1 : count + which) is var i and >= 0 && i < count) yield return first.AddDays(7 * i);
        }
    }
}

/// <summary>A date or a time as written in a calendar file, before its zone is applied.</summary>
public readonly record struct IcsTime(DateTime Wall, bool IsDate, bool IsUtc, string? Zone = null)
{
    /// <summary>"20260104", "20260104T090000" or "20260104T090000Z".</summary>
    public static IcsTime? Parse(string s, string? zone = null)
    {
        s = s.Trim();
        static int? Part(string s, int at, int length)
        {
            var n = 0;
            for (var i = at; i < at + length; i++) { if (i >= s.Length || !char.IsAsciiDigit(s[i])) return null; n = n * 10 + s[i] - '0'; }
            return n;
        }
        if (Part(s, 0, 4) is not { } y || Part(s, 4, 2) is not { } m || Part(s, 6, 2) is not { } d || y < 1 || m is < 1 or > 12 || d < 1 || d > DateTime.DaysInMonth(y, m)) return null;
        // "No end" is written as 9999 and "no start" as 1. A little inside of that there's room to count with them, and
        // both of these years have a 29 February.
        var day = new DateTime(Math.Clamp(y, 1600, 8800), m, d);
        if (s.Length == 8) return new(day, true, false);
        if (s[8] is not ('T' or 't') || Part(s, 9, 2) is not { } h || Part(s, 11, 2) is not { } min || h > 24 || min > 59) return null;
        // A leap second counts as the one before it.
        return new(day.AddHours(h).AddMinutes(min).AddSeconds(Math.Min(Part(s, 13, 2) ?? 0, 59)), false, s[^1] is 'Z' or 'z', s[^1] is 'Z' or 'z' ? null : zone);
    }

    /// <summary>"PT1H30M", "P1D", "-PT15M", "P2W".</summary>
    public static TimeSpan? Duration(string s)
    {
        s = s.Trim().ToUpperInvariant();
        var minus = s.StartsWith('-');
        s = s.TrimStart('+', '-');
        if (!s.StartsWith('P')) return null;
        double seconds = 0, n = -1;
        foreach (var c in s.AsSpan(1))
        {
            if (char.IsAsciiDigit(c)) { n = Math.Max(n, 0) * 10 + (c - '0'); continue; }
            if (c == 'T') continue;
            var unit = c switch { 'W' => 604_800, 'D' => 86_400, 'H' => 3600, 'M' => 60, 'S' => 1, _ => 0 };
            if (unit == 0 || n < 0) return null;
            seconds += n * unit;
            n = -1;
        }
        return n >= 0 || seconds > 1e9 ? null : TimeSpan.FromSeconds(minus ? -seconds : seconds);
    }
}
