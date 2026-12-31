using System.Globalization;

namespace GlassWidgets.Features.Accounts;

/// <summary>
/// One usage window a service reports, such as Claude's 5-hour session or Grok's query count. Used is 0 to 1 when the
/// service reports a percentage; Remaining and Total are for the ones that count. Times are UTC.
/// </summary>
public sealed record UsageWindow(string Id, string Label, double? Used, int? Remaining = null, int? Total = null, DateTime? ResetsAt = null)
{
    public bool HasReset(DateTime now) => ResetsAt is { } r && r <= now;

    /// <summary>Share used, 0 to 1. A window whose reset time has passed counts as unused until the next check.</summary>
    public double? Fraction(DateTime now) =>
        HasReset(now) ? 0 : Used is { } u ? Math.Clamp(u, 0, 1) : Remaining is { } left && Total is > 0 and var all ? Math.Clamp(1 - (double)left / all, 0, 1) : null;
}

public static class Usage
{
    /// <summary>Numbers this old say how old they are instead of when they reset.</summary>
    public static readonly TimeSpan Old = TimeSpan.FromMinutes(30);

    /// <summary>The window closest to its limit.</summary>
    public static UsageWindow? Tightest(IEnumerable<UsageWindow> windows, DateTime now) => windows.Where(w => w.Fraction(now) != null).MaxBy(w => w.Fraction(now));

    /// <summary>"62% · resets 3:40 PM", "24 of 25 left", "Limit hit · until 3 PM".</summary>
    public static string Describe(UsageWindow w, DateTime now, CultureInfo? culture = null, TimeZoneInfo? zone = null)
    {
        // Nobody has looked since, so this is all that's known.
        if (w.HasReset(now)) return "Just reset";
        var used = w.Fraction(now) ?? 0;
        var until = w.ResetsAt is { } r ? Time(r, now, culture, zone) : null;
        if (used >= 0.999) return until == null ? "Limit hit" : $"Limit hit · until {until}";
        if (w.Used == null && w is { Remaining: { } left, Total: { } all }) return $"{left} of {all} left";
        var percent = Math.Round(used * 100, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "%";
        return until == null ? $"{percent} used" : $"{percent} · resets {until}";
    }

    /// <summary>"3:40 PM" today or tomorrow morning, "Thu" this week, "Dec 3" after that, the way this PC writes times.</summary>
    public static string Time(DateTime date, DateTime now, CultureInfo? culture = null, TimeZoneInfo? zone = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(date, DateTimeKind.Utc), zone ?? TimeZoneInfo.Local);
        var ahead = date - now;
        if (ahead < TimeSpan.FromHours(20))
        {
            var twelve = culture.DateTimeFormat.ShortTimePattern.Contains('h') && culture.DateTimeFormat.AMDesignator.Length > 0;
            // Some systems put a narrow space before PM, which the widget's font draws as nothing.
            return local.ToString(twelve && local.Minute == 0 ? "h tt" : "t", culture).Replace('\u202f', ' ');
        }
        return ahead < TimeSpan.FromDays(6) ? local.ToString("ddd", culture) : local.ToString("MMM d", culture);
    }
}
