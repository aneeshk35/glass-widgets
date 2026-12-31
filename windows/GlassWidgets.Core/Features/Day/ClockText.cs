using System.Globalization;

namespace GlassWidgets.Features.Day;

/// <summary>The words and the month under Clock and Calendar.</summary>
public static class ClockText
{
    private static readonly string[] Numbers = ["twelve", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven"];
    private static readonly string[] Fives = ["", "five", "ten", "quarter", "twenty", "twenty five", "half"];

    /// <summary>To the nearest five minutes, the way people say it: ("ten past", "four"). The first part is empty on the hour.</summary>
    public static (string Lead, string Hour) Words(DateTime local)
    {
        var five = (int)Math.Round(local.Minute / 5.0, MidpointRounding.AwayFromZero);
        var hour = local.Hour + (five > 6 ? 1 : 0);
        if (five is 0 or 12) return ("", hour % 24 == 0 ? "midnight" : hour == 12 ? "noon" : $"{Numbers[hour % 12]} o'clock");
        return (five > 6 ? $"{Fives[12 - five]} to" : $"{Fives[five]} past", Numbers[hour % 12]);
    }

    /// <summary>One letter a day from the region's first day of the week, and weeks of seven with null outside the month.</summary>
    public sealed record Month(string[] Letters, List<int?[]> Weeks, int Today);

    public static Month MonthOf(DateTime local, CultureInfo? culture = null)
    {
        var format = DayClock.Gregorian(culture).DateTimeFormat;
        var first = (int)format.FirstDayOfWeek;
        var start = new DateTime(local.Year, local.Month, 1);
        var cells = Enumerable.Repeat((int?)null, ((int)start.DayOfWeek - first + 7) % 7).Concat(Enumerable.Range(1, DateTime.DaysInMonth(local.Year, local.Month)).Select(d => (int?)d)).ToList();
        while (cells.Count % 7 != 0) cells.Add(null);
        var letters = Letters(format.ShortestDayNames);
        return new([.. Enumerable.Range(0, 7).Select(i => letters[(first + i) % 7])], [.. cells.Chunk(7)], local.Day);
    }

    /// <summary>The first letter of each day, or the last where the first is the same for all of them.</summary>
    public static string[] Letters(string[] days)
    {
        var parts = days.Select(d => { var e = StringInfo.GetTextElementEnumerator(d); var l = new List<string>(); while (e.MoveNext()) l.Add(e.GetTextElement()); return l; }).ToList();
        if (parts.Any(p => p.Count == 0)) return ["S", "M", "T", "W", "T", "F", "S"];
        return [.. parts.Select(p => parts.All(o => o[0] == p[0]) ? p[^1] : p[0])];
    }
}
