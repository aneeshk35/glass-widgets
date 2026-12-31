using System.Globalization;
using System.Text.RegularExpressions;

namespace GlassWidgets.Features.Day;

/// <summary>Reads a timer typed as text: "tea 4m", "10:30", "1h 20m deploy", "eggs 7".</summary>
public static class TimerText
{
    public sealed record Result(string Name, int Seconds);

    public const int Longest = 100 * 3600 - 1;

    private const string Unit = "(?:hours?|hrs?|h|minutes?|mins?|m|seconds?|secs?|s)";
    private const string Days = "(?:days?|d|weeks?|w|months?|years?)";
    private const string Number = "[0-9]{1,5}(?:[.,][0-9]{1,2})?";
    private const string Piece = Number + @"\s*" + Unit + @"(?!\p{L})";
    private const string Ends = @"(?![\p{L}\p{N}/]|[.,:][0-9])";
    private static readonly string[] Joining = ["for", "in", "-", ":", ","];

    private static Regex Make(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex UnitsPattern = Make(@"(?<![\p{L}\p{N}.,:/])" + Piece + @"(?:\s*(?:and\s+)?" + Piece + ")*");
    private static readonly Regex NumberPattern = Make(Number);
    private static readonly Regex BareAfterHours = Make(@"^(?:[0-9]{1,2}" + Ends + @"|\s+[0-9]{1,2}$|\s+[0-5][0-9]" + Ends + ")");
    private static readonly Regex BareAfterMinutes = Make(@"^(?:[0-9]{1,2}" + Ends + @"|\s+[0-9]{1,2}$)");
    private static readonly Regex ColonsPattern = Make(@"(?<![\p{L}\p{N}.,:/])[0-9]{1,3}(?::[0-5][0-9]){1,2}(?![\p{L}\p{N}:/])");
    private static readonly Regex[] BarePatterns = [Make(@"(?<!\S)" + Number + "$"), Make("^" + Number + @"(?!\S)")];
    private static readonly Regex DaysBefore = Make(@"(?<![\p{L}\p{N}])[0-9]+\s*" + Days + @"\s*(?:,|and)?\s*$");
    private static readonly Regex AtBefore = Make(@"(?:^|\s)(?:at|by|until|till|@)\s*$");
    private static readonly Regex ClockAfter = Make(@"^\s*(?:(?:[ap]\.?\s?m|o['’]?clock|" + Days + @")(?!\p{L})|" + Unit + @"(?!\p{L})|[0-9]+/[0-9])");

    /// <summary>Null when there's no length in it.</summary>
    public static Result? Parse(string text)
    {
        text = text.Trim();
        if (text.Length > 200) return null;
        if ((Units(text) ?? Colons(text) ?? Bare(text)) is not var (from, to, seconds) || seconds < 1 || seconds > Longest || IsSomethingElse(text, from, to)) return null;
        // What's left on either side is the name.
        var words = (text[..from] + " " + text[to..]).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();
        while (words.Count > 0 && Joining.Contains(words[^1].ToLowerInvariant())) words.RemoveAt(words.Count - 1);
        while (words.Count > 0 && Joining.Contains(words[0].ToLowerInvariant())) words.RemoveAt(0);
        return new Result(string.Join(" ", words).Trim(' ', ',', ':', '-'), (int)Math.Round(seconds, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// Whether the number is a clock time, a fraction or a count of days: "3 pm", "at 10:30", "1 1/2 hours", "2 days".
    /// Better to ask again than to start a timer that rings at the wrong time.
    /// </summary>
    private static bool IsSomethingElse(string text, int from, int to)
    {
        string before = text[..from], after = text[to..];
        if (DaysBefore.IsMatch(before)) return true;
        // After a unit, the same words are the name: "10m PM sync".
        return char.IsDigit(text[to - 1]) && (AtBefore.IsMatch(before) || ClockAfter.IsMatch(after));
    }

    private static double Value(string s) => double.Parse(s.Trim().Replace(',', '.'), CultureInfo.InvariantCulture);

    /// <summary>"1h 20m", "1h20", "90s", "1.5 hours", "5 min 30", "1h 20 deploy".</summary>
    private static (int, int, double)? Units(string text)
    {
        var whole = UnitsPattern.Match(text);
        if (!whole.Success) return null;
        double total = 0, last = 0;
        foreach (Match n in NumberPattern.Matches(whole.Value))
        {
            last = char.ToLowerInvariant(whole.Value[(n.Index + n.Length)..].TrimStart()[0]) switch { 'h' => 3600, 'm' => 60, _ => 1 };
            total += Value(n.Value) * last;
        }
        // A bare number after it is the next unit down: 1h20 is an hour and twenty minutes. With a space it can also
        // start the name, so "5m 3 eggs" is left alone, but after hours two digits are minutes.
        int end = whole.Index + whole.Length;
        var after = text[end..];
        if (last > 1 && (last == 3600 ? BareAfterHours : BareAfterMinutes).Match(after) is { Success: true } r) return (whole.Index, end + r.Length, total + Value(r.Value) * last / 60);
        return after.Length > 0 && char.IsDigit(after[0]) ? null : (whole.Index, end, total);
    }

    /// <summary>"10:30" is minutes and seconds, "1:10:30" has hours.</summary>
    private static (int, int, double)? Colons(string text)
    {
        var m = ColonsPattern.Match(text);
        return m.Success ? (m.Index, m.Index + m.Length, m.Value.Split(':').Aggregate(0.0, (sum, part) => sum * 60 + Value(part))) : null;
    }

    /// <summary>A lone number at the start or end is minutes.</summary>
    private static (int, int, double)? Bare(string text)
    {
        foreach (var p in BarePatterns) if (p.Match(text) is { Success: true } m) return (m.Index, m.Index + m.Length, Value(m.Value) * 60);
        return null;
    }

    /// <summary>"4 min", "1 h 20 min", for a timer without a name.</summary>
    public static string Describe(int seconds)
    {
        int h = seconds / 3600, m = seconds % 3600 / 60, s = seconds % 60;
        return string.Join(" ", new[] { h > 0 ? $"{h} h" : "", m > 0 ? $"{m} min" : "", s > 0 ? $"{s} s" : "" }.Where(p => p.Length > 0));
    }
}
