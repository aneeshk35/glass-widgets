namespace GlassWidgets.Features.Agents;

/// <summary>How long until the prompt cache of the Claude Code session used last goes cold. Codex doesn't log how long its cache lives.</summary>
public sealed class CacheCountdownStore(bool sample) : AgentFeedStore(sample, "cacheCountdown")
{
    public abstract record Phase
    {
        public sealed record None : Phase;
        /// <summary>The session hasn't used a cache, or its log doesn't say.</summary>
        public sealed record Unknown(string Name) : Phase;
        /// <summary>Compacting throws the cache away, and nothing was sent since.</summary>
        public sealed record Compacted(string Name) : Phase;
        public sealed record Warm(string Name, TimeSpan Left, TimeSpan Life) : Phase { public bool Low => Left < Life * 0.1; }
        public sealed record Cold(string Name, TimeSpan Since) : Phase;
    }

    public AgentSession? Session => Sessions.Where(s => s.Tool == AgentTool.Claude).MaxBy(Used);

    /// <summary>A size with no request behind it is what compacting left.</summary>
    internal static bool IsCompacted(AgentSession s) => s.LastRequest == null && s.ContextTokens != null;
    private static DateTime Used(AgentSession s) => IsCompacted(s) ? s.LastActivity : s.LastRequest ?? DateTime.MinValue;

    public Phase At(DateTime now) => IsSample ? new Phase.Warm(Sessions[0].Name, TimeSpan.FromMinutes(42), TimeSpan.FromHours(1)) : PhaseOf(Session, now);

    internal static Phase PhaseOf(AgentSession? s, DateTime now)
    {
        if (s == null) return new Phase.None();
        if (IsCompacted(s)) return new Phase.Compacted(s.Name);
        if (s.LastRequest is not { } last || s.CacheLife is not { Ticks: > 0 } life) return new Phase.Unknown(s.Name);
        var left = life - (now - last);
        return left > TimeSpan.Zero ? new Phase.Warm(s.Name, left < life ? left : life, life) : new Phase.Cold(s.Name, -left);
    }

    /// <summary>How long what's shown stays right: minutes are enough until the end is near. Null when nothing is counting.</summary>
    public static TimeSpan? Ticks(Phase p)
    {
        if (p is not Phase.Warm { Left: var left }) return null;
        return TimeSpan.FromSeconds(left.TotalSeconds > 600 ? Math.Clamp(left.TotalSeconds - 600, 0.5, 15) : 1);
    }

    public static (string Value, string? Unit) Clock(TimeSpan left) =>
        left.TotalSeconds > 600 ? ($"{(int)Math.Ceiling(left.TotalMinutes)}", "min") : (Format.Clock(Math.Ceiling(left.TotalSeconds)), null);

    public override TimeSpan GlanceInterval => Ticks(At(DateTime.UtcNow)) ?? TimeSpan.FromSeconds(30);

    public override Glance Glance(DateTime now)
    {
        switch (At(now))
        {
            case Phase.Unknown: return new("", "no cache yet", Art: new Art.Icon("stopwatch"));
            case Phase.Compacted: return new("", "compacted", Art: new Art.Icon("stopwatch"));
            case Phase.Cold: return new("", "cache is cold", Art: new Art.Icon("snow"));
            case Phase.Warm w:
                var (value, unit) = Clock(w.Left);
                return new(value, AgentWords.Cut(w.Name, 22), unit == null ? null : "m", new Art.Ring(w.Left / w.Life), w.Low);
            default: return new("", Unless("no Claude session"), Art: new Art.Icon("stopwatch"));
        }
    }
}
