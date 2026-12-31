using System.Globalization;
using System.Text.RegularExpressions;

namespace GlassWidgets.Features.Agents;

/// <summary>
/// Context window sizes in Claude Code, from code.claude.com/docs/en/model-config (December 2026): Fable, Mythos, Sonnet 5
/// and later, Haiku 5.5 and later and Opus 4.7 and later run with 1M. Everything else has 200K, except the "[1m]" variants
/// of Opus 4.6 and Sonnet 4.6, which only show themselves once a session goes past 200K.
/// </summary>
public static partial class AgentWindow
{
    public const long AutoCompact = 400_000;
    public const double Alert = 0.85;

    public static long Size(AgentSession s) => s.LoggedWindow is > 0 and var logged ? logged : s.Tool == AgentTool.Codex ? 272_000
        : s.ContextTokens > 200_000 ? 1_000_000 : Claude(s.Model ?? "");

    [GeneratedRegex(@"(fable|mythos|opus|sonnet|haiku)-(\d{1,2})(?!\d)(?:-(\d{1,2})(?!\d))?")] private static partial Regex Family();

    public static long Claude(string model)
    {
        var m = model.ToLowerInvariant();
        if (m.Contains("[1m]")) return 1_000_000;
        // Claude Code takes a Claude it doesn't know to have 1M; the old "claude-3-5-…" names have 200K.
        if (Family().Match(m) is not { Success: true } r) return m.Length == 0 || m.Contains("claude-3") || m.Contains("claude-2") ? 200_000 : 1_000_000;
        var version = int.Parse(r.Groups[2].Value, CultureInfo.InvariantCulture) * 100 + (r.Groups[3].Success ? int.Parse(r.Groups[3].Value, CultureInfo.InvariantCulture) : 0);
        var from = r.Groups[1].Value switch { "opus" => 407, "sonnet" => 500, "haiku" => 505, _ => 0 };
        return version >= from ? 1_000_000 : 200_000;
    }
}

/// <summary>How full each open session's context is.</summary>
public sealed class ContextGaugeStore : AgentFeedStore
{
    public ContextGaugeStore(bool sample) : base(sample, "contextGauge") => ToCompact = Load("toCompact", false);

    /// <summary>Measure 1M sessions against the point where Claude Code compacts by itself, not the full window.</summary>
    public bool ToCompact { get; private set; }
    public void SetToCompact(bool on) => Publish(() => { ToCompact = on; Save("toCompact", on); });

    public sealed record Row(AgentSession Session, long Used, long Limit)
    {
        public double Fraction => Math.Min(1, (double)Used / Math.Max(Limit, 1));
        public bool Full => Fraction > AgentWindow.Alert;
        public string LimitWords => Limit >= 1_000_000 ? $"{Limit / 1_000_000}M" : $"{Limit / 1000}k";
    }

    /// <summary>Fullest first. Sessions whose log doesn't say how much they hold are left out, not shown as empty.</summary>
    public List<Row> Rows => [.. Sessions.Where(s => s.ContextTokens > 0).Select(s =>
    {
        var limit = AgentWindow.Size(s);
        if (ToCompact && s.Tool == AgentTool.Claude && limit == 1_000_000 && s.ContextTokens <= AgentWindow.AutoCompact) limit = AgentWindow.AutoCompact;
        return new Row(s, s.ContextTokens!.Value, limit);
    }).OrderByDescending(r => r.Fraction)];

    public override Glance Glance(DateTime now)
    {
        if (Rows.FirstOrDefault() is not { } top) return new("", Unless(Sessions.Count == 0 ? "no sessions open" : "nothing to measure yet"), Art: new Art.Icon("gauge"));
        return new($"{(int)Math.Round(top.Fraction * 100, MidpointRounding.AwayFromZero)}", AgentWords.Cut(top.Session.Name, 22), "%", new Art.Ring(top.Fraction), top.Full);
    }
}
