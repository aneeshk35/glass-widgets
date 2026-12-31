using System.Text.Json;
using System.Text.RegularExpressions;

namespace GlassWidgets.Features.Agents;

/// <summary>Points out agents that keep failing, take very long or burn tokens. Never stops anything by itself.</summary>
public sealed partial class RunawayAlarmStore : AgentFeedStore
{
    public sealed record Rules(bool FailsOn = true, int Fails = 4, bool LongOn = true, int Minutes = 60, bool BurnOn = true, int Burn = 5);

    public enum Why { Failing, Long, Burning }

    /// <param name="Amount">How many failures, minutes, or times faster than usual.</param>
    public sealed record Flag(string Id, string Name, Why Why, double Amount)
    {
        public string Words => Why switch
        {
            Why.Failing => $"The same step failed {Amount:0} times in a row",
            Why.Long => $"On one turn for {AgentWords.Elapsed(TimeSpan.FromMinutes(Amount))}",
            _ => $"Using tokens {Math.Round(Amount):0}x faster than usual",
        };
        public string Short => Why switch { Why.Failing => "keeps failing", Why.Long => "is taking long", _ => "burns tokens" };
    }

    /// <summary>A session of Claude Code's own background service, the only kind that can be stopped from here.</summary>
    public sealed record Background(string Id, string Session, double Started);

    public IReadOnlyList<Flag> Flags { get; private set; } = [];
    public string? Stopping { get; private set; }
    /// <summary>What came of pressing Stop, and which agent it's about.</summary>
    public (string Id, string Text)? Note { get; private set; }
    public Rules Limits { get; private set; }

    private IReadOnlyDictionary<string, Background> _background = new Dictionary<string, Background>();
    /// <summary>The flag on show, kept while others come and go.</summary>
    private string? _shown;
    private readonly AgentTurnClock _clock = new();
    /// <summary>Session -> the turn the person said is fine.</summary>
    private Dictionary<string, DateTime?> _fine = [];
    /// <summary>Dollars a minute at API prices, for turns that have kept it up. A yardstick for tokens of all kinds.</summary>
    private IReadOnlyDictionary<string, double> _rates = new Dictionary<string, double>();
    /// <summary>What this PC's agents usually use, once there's enough to go by.</summary>
    private double? _typical;

    // Only touched inside Refresh, which never overlaps.
    private sealed class Pace { public SpendFile File { get; } = new(); public Dictionary<ulong, (DateTime At, double Cost)> Spent { get; } = []; }
    private Dictionary<string, Pace> _paces = new(StringComparer.OrdinalIgnoreCase);
    private List<double> _usual;
    private readonly Dictionary<string, DateTime> _sampled = [];
    /// <summary>Session -> since when its turn has been over the limit.</summary>
    private readonly Dictionary<string, DateTime> _fast = [];
    private DateTime _asked;

    internal static readonly TimeSpan Window = TimeSpan.FromMinutes(10), Hold = TimeSpan.FromSeconds(270);
    internal const double Floor = 0.10;
    internal const int Needed = 12;

    public RunawayAlarmStore(bool sample) : base(sample, "runawayAlarm")
    {
        Limits = Load("rules", new Rules());
        _usual = [.. Load("pace", Array.Empty<double>()).Where(double.IsFinite)];
        if (sample) Flags = [new("a", "Checkout redesign", Why.Failing, 6)];
        if (sample) _background = new Dictionary<string, Background> { ["a"] = new("a", "a", 0) };
    }

    public override TimeSpan Interval => TimeSpan.FromSeconds(30);
    public override bool RunsWhenCovered => true;

    public void SetRules(Rules r) => Publish(() => { Limits = r; Save("rules", r); Judge(); });

    protected override void SessionsChanged(IReadOnlyList<AgentSession>? old, IReadOnlyList<AgentSession> now)
    {
        _clock.Update(now, DateTime.UtcNow);
        Judge();
    }

    /// <summary>Looks at every working session again. UI thread.</summary>
    private void Judge()
    {
        if (IsSample) return;
        Flags = Steady(Find(Sessions, _clock, _rates, _typical, Limits, _fine, DateTime.UtcNow), Flags);
        if (Note is { } n && !Flags.Any(f => f.Id == n.Id)) Note = null;
        if (!Flags.Any(f => f.Id == _shown)) _shown = null;
    }

    /// <summary>The order they were raised in. The sessions themselves trade places whenever one of them writes.</summary>
    internal static List<Flag> Steady(IReadOnlyList<Flag> next, IReadOnlyList<Flag> old) =>
        [.. old.Select(o => next.FirstOrDefault(n => n.Id == o.Id)).OfType<Flag>(), .. next.Where(n => !old.Any(o => o.Id == n.Id))];

    public Flag? Current => Flags.FirstOrDefault(f => f.Id == _shown) ?? Flags.FirstOrDefault();
    public AgentSession? SessionOf(Flag f) => Sessions.FirstOrDefault(s => s.Id == f.Id);
    public bool CanStop(Flag f) => _background.ContainsKey(f.Id);

    public void ShowNext()
    {
        if (Current is not { } c) return;
        Publish(() => _shown = Flags[(Flags.ToList().IndexOf(c) + 1) % Flags.Count].Id);
    }

    internal static List<Flag> Find(IReadOnlyList<AgentSession> sessions, AgentTurnClock clock, IReadOnlyDictionary<string, double> rates, double? usual, Rules rules, IReadOnlyDictionary<string, DateTime?> fine, DateTime now)
    {
        var all = new List<Flag>();
        foreach (var s in sessions.Where(s => s.State == AgentState.Working))
        {
            var start = clock.Start(s.Id);
            if (fine.TryGetValue(s.Id, out var ok) && ok == start) continue;
            if (rules.FailsOn && s.RepeatedFailures >= rules.Fails) all.Add(new(s.Id, s.Name, Why.Failing, s.RepeatedFailures));
            else if (rules.BurnOn && usual > 0 && rates.TryGetValue(s.Id, out var rate) && rate >= Floor && rate >= usual * rules.Burn) all.Add(new(s.Id, s.Name, Why.Burning, rate / usual.Value));
            // To the minute, so the widget isn't redrawn for every second.
            else if (rules.LongOn && start is { } since && now - since >= TimeSpan.FromMinutes(rules.Minutes)) all.Add(new(s.Id, s.Name, Why.Long, Math.Floor((now - since).TotalMinutes)));
        }
        return all;
    }

    /// <summary>The pace three quarters of the work stays under. The middle is too low a bar: a turn with a few helpers is
    /// often several times that.</summary>
    internal static double? Typical(IReadOnlyCollection<double> v) => v.Count < Needed ? null : v.Order().ElementAt(v.Count * 3 / 4);

    /// <summary>Dollars a minute over the last ten minutes, from this turn's requests only. Null until the turn is that old, so
    /// one large request can't make up a rate by itself.</summary>
    internal static double? RateOf(IEnumerable<(DateTime At, double Cost)> spent, DateTime start, DateTime now) =>
        now - start < Window ? null : spent.Where(s => s.At >= start && now - s.At < Window).Sum(s => s.Cost) / Window.TotalMinutes;

    /// <summary>What a request says about pace. Writing the cache is left out: a big chat that has gone cold is written again in
    /// one go, which costs a lot and means nothing.</summary>
    internal static double? CostOf(SpendEvent e) => SpendPrices.Shared.Cost(e.Tokens with { Write5 = 0, Write60 = 0 }, e.Use);

    public override async Task Refresh()
    {
        var (now, limits, starts) = (DateTime.UtcNow, Limits, _clock.Starts);
        var work = Sessions.Where(s => s.State == AgentState.Working).ToList();
        var (next, keep) = (new Dictionary<string, double>(), new Dictionary<string, Pace>(StringComparer.OrdinalIgnoreCase));
        var typical = Typical(_usual);
        foreach (var s in limits.BurnOn ? work : [])
        {
            if (s.Log == null) continue;
            var spent = new List<(DateTime At, double Cost)>();
            foreach (var path in Files(s, now))
            {
                var pace = _paces.GetValueOrDefault(path) ?? new();
                pace.File.Read(path, s.Tool == AgentTool.Codex, e =>
                {
                    if (now - e.At < Window && CostOf(e) is { } cost) pace.Spent[e.Key] = (e.At, Math.Max(cost, pace.Spent.GetValueOrDefault(e.Key).Cost));
                }, tail: 4 << 20);
                foreach (var old in pace.Spent.Where(p => now - p.Value.At >= Window).Select(p => p.Key).ToList()) pace.Spent.Remove(old);
                spent.AddRange(pace.Spent.Values);
                keep[path] = pace;
            }
            if (!starts.TryGetValue(s.Id, out var start) || RateOf(spent, start, now) is not { } rate) { _fast.Remove(s.Id); continue; }
            if (typical is { } usual && rate >= Math.Max(Floor, usual * limits.Burn))
            {
                if (!_fast.TryGetValue(s.Id, out var since)) _fast[s.Id] = since = now;
                if (now - since >= Hold) next[s.Id] = rate;
            }
            else _fast.Remove(s.Id);
            // One sample per five minutes of work.
            if (rate > 0 && now - _sampled.GetValueOrDefault(s.Id) >= TimeSpan.FromMinutes(5))
            {
                _sampled[s.Id] = now;
                _usual = [.. _usual.Append(rate).TakeLast(200)];
                Save("pace", _usual.ToArray());
            }
        }
        _paces = keep;
        foreach (var list in new[] { _sampled, _fast }) foreach (var gone in list.Keys.Where(k => !work.Exists(s => s.Id == k)).ToList()) list.Remove(gone);

        Dictionary<string, Background>? found = null;
        if (now - _asked > TimeSpan.FromMinutes(1) && Flags.Any(f => SessionOf(f)?.Tool == AgentTool.Claude))
        {
            _asked = now;
            found = await Backgrounds();
        }
        Publish(() =>
        {
            (_rates, _typical, _background) = (next, typical, found ?? _background);
            Judge();
        });
    }

    /// <summary>The session's own log and the ones of helpers that were busy just now.</summary>
    private static List<string> Files(AgentSession s, DateTime now)
    {
        var all = new List<string> { s.Log! };
        if (s.Tool == AgentTool.Codex) return all;
        try
        {
            var folder = new DirectoryInfo(Path.Combine(Path.ChangeExtension(s.Log!, null), "subagents"));
            if (folder.Exists)
                all.AddRange(folder.EnumerateFiles("*.jsonl", new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 6 })
                    .Take(5000).Where(f => now - f.LastWriteTimeUtc < Window).Take(200).Select(f => f.FullName));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return all;
    }

    // ---- Stopping

    /// <summary>Null when Claude Code couldn't be asked, which says nothing about what's running.</summary>
    private static async Task<Dictionary<string, Background>?> Backgrounds() =>
        await Shell.Run("claude", ["agents", "--json"], timeout: 15) is { Ok: true } reply ? Parse(reply.Json) : null;

    [GeneratedRegex(@"\A[A-Za-z0-9_][A-Za-z0-9_-]*\z")] private static partial Regex PlainId();

    internal static Dictionary<string, Background>? Parse(JsonElement list)
    {
        if (!list.IsArray) return null;
        var all = new Dictionary<string, Background>();
        foreach (var a in list.Items)
            if (a.Get("kind").Str == "background" && a.Get("id").Str is { } id && PlainId().IsMatch(id) && a.Get("sessionId").Str is { } session && a.Get("startedAt").Num is { } started)
                all[session] = new(id, session, started);
        return all;
    }

    /// <summary>Only from the person's second click. Asks Claude Code again first, so nothing but this very session is stopped.</summary>
    public void Stop(Flag flag)
    {
        if (IsSample || Stopping != null || !_background.TryGetValue(flag.Id, out var target)) return;
        Publish(() => (Stopping, Note) = (flag.Id, null));
        _ = Task.Run(async () =>
        {
            var words = "Couldn't stop it";
            var gone = false;
            try
            {
                var running = await Backgrounds();
                if (running == null) words = "Couldn't check, so nothing was stopped";
                else if (running.GetValueOrDefault(flag.Id) != target) (words, gone) = ("It's no longer running", true);
                else if (await Shell.Run("claude", ["stop", target.Id], timeout: 30) is { Ok: true }) (words, gone) = ("Stopped. The chat is kept.", true);
            }
            catch (Exception e) { Log.Error(nameof(RunawayAlarmStore), e); }
            Publish(() =>
            {
                Stopping = null;
                if (gone) _background = _background.Where(b => b.Key != flag.Id).ToDictionary();
                if (Flags.Any(f => f.Id == flag.Id)) Note = (flag.Id, words);
            });
            await Task.Delay(TimeSpan.FromSeconds(8));
            Publish(() => { if (Note == (flag.Id, words)) Note = null; });
        });
    }

    public void MarkFine(Flag flag) => Publish(() =>
    {
        _fine = _fine.Where(f => Sessions.Any(s => s.Id == f.Key)).ToDictionary();
        _fine[flag.Id] = _clock.Start(flag.Id);
        if (IsSample) return;
        Judge();
    });

    public override Glance Glance(DateTime now)
    {
        if (Failed) return new("", Unless(""), Art: new Art.Icon("eye"));
        if (Current is { } f) return new("", Flags.Count > 1 ? $"{Flags.Count} agents need a look" : $"{AgentWords.Cut(f.Name, 11)} {f.Short}", Art: new Art.Icon("warning"), Alert: true);
        if (!Loaded) return new("", Unless(""), Art: new Art.Icon("eye"));
        return Working.Any() ? new("", "nothing out of hand", Art: new Art.Icon("check")) : new("", "no agents working", Art: new Art.Icon("moon"));
    }
}
