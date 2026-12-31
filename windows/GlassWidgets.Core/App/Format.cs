using System.Globalization;

namespace GlassWidgets;

public static class Format
{
    private static string F(double v, string f) => v.ToString(f, CultureInfo.InvariantCulture);

    public static string Percent(double v) => $"{(int)Math.Round(v * 100, MidpointRounding.AwayFromZero)}%";

    public static (string Value, string Unit) Bits(double bytesPerSecond)
    {
        var bits = Math.Max(0, bytesPerSecond) * 8;
        if (bits >= 1e9) return (F(bits / 1e9, "0.0"), "Gb/s");
        if (bits >= 1e6) return (F(bits / 1e6, bits >= 1e8 ? "0" : "0.0"), "Mb/s");
        return (F(bits / 1e3, "0"), "Kb/s");
    }

    /// <summary>"2h 5m", "4m 09s", "12s"</summary>
    public static string Duration(double seconds)
    {
        var s = (long)Math.Max(0, seconds);
        if (s >= 3600) return $"{s / 3600}h {s % 3600 / 60}m";
        return s >= 60 ? $"{s / 60}m {s % 60:00}s" : $"{s}s";
    }

    /// <summary>"4:09", or "1:04:09" from an hour up</summary>
    public static string Clock(double seconds)
    {
        var s = (long)Math.Max(0, seconds);
        return s >= 3600 ? $"{s / 3600}:{s % 3600 / 60:00}:{s % 60:00}" : $"{s / 60}:{s % 60:00}";
    }

    public static string Money(double v, string currency = "$")
    {
        var sign = v < 0 ? "-" : "";
        v = Math.Abs(v);
        return sign + currency + (v >= 10_000 ? F(v / 1000, "0.0") + "k" : F(v, v >= 100 ? "0" : "0.00"));
    }

    /// <summary>950, 12.4k, 1.2M</summary>
    public static string Compact(double v)
    {
        if (v >= 1e9) return F(v / 1e9, "0.0") + "B";
        if (v >= 1e6) return F(v / 1e6, v >= 1e7 ? "0" : "0.0") + "M";
        if (v >= 1e3) return F(v / 1e3, v >= 1e5 ? "0" : "0.0") + "k";
        return F(v, "0");
    }

    /// <summary>Sizes the way Windows shows them: 1 GB is 1,073,741,824 bytes.</summary>
    public static string Size(double bytes)
    {
        var gb = bytes / 1073741824;
        if (gb >= 1000) return F(gb / 1024, "0.0") + " TB";
        if (gb >= 100) return F(gb, "0") + " GB";
        if (gb >= 1) return F(gb, "0.0") + " GB";
        return bytes >= 1048576 ? F(bytes / 1048576, "0") + " MB" : F(bytes / 1024, "0") + " KB";
    }
}

public static class DateText
{
    public static DateTime? Parse(string? s) =>
        DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    public static DateTime? FromUnix(double v)
    {
        var ms = Math.Abs(v) > 1e11 ? v : v * 1000;
        return Math.Abs(ms) < 2.5e14 && ms > -6.2e13 ? DateTime.UnixEpoch.AddMilliseconds(ms) : null;
    }

    /// <summary>"now", "4m", "3h", "2d": how long ago, or how long until, for narrow columns. Both in UTC.</summary>
    public static string Short(DateTime date, DateTime? now = null)
    {
        var s = (long)Math.Abs(((now ?? DateTime.UtcNow) - date).TotalSeconds);
        return s < 60 ? "now" : s < 3600 ? $"{s / 60}m" : s < 86_400 ? $"{s / 3600}h" : $"{s / 86_400}d";
    }
}
