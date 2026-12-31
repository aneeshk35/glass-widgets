using System.Globalization;
using System.IO.Enumeration;

namespace GlassWidgets.Features.Agents;

/// <summary>What this week's Claude Code and Codex work on this PC would cost at API prices, counted from their logs.</summary>
public sealed class AISpendStore : WidgetStore
{
    public sealed record Model(string Name, double Cost);
    public sealed record Day(string Letter, double Cost);
    /// <param name="Days">Oldest first; the last one is today.</param>
    /// <param name="Unpriced">Used today, but without a known price.</param>
    /// <param name="CodexBlank">Codex worked today without logging its tokens.</param>
    /// <param name="Filling">Earlier days are still being read.</param>
    public sealed record Summary(IReadOnlyList<Model> Models, IReadOnlyList<Day> Days, IReadOnlyList<string> Unpriced, bool CodexBlank, bool Filling)
    {
        public double Today => Days.Count == 0 ? 0 : Days[^1].Cost;
        public double Week => Days.Sum(d => d.Cost);
        public string? Gaps => Unpriced.Count > 0 ? $"Without {Unpriced[0]}{(Unpriced.Count > 1 ? $" +{Unpriced.Count - 1}" : "")}, no price" : CodexBlank ? "Without Codex, no counts" : null;
    }
    public enum Trouble { None, NothingHere, Unreadable }

    public Summary? Now { get; private set; }
    public Trouble Problem { get; private set; }

    public AISpendStore(bool sample) : base(sample, "aiSpend")
    {
        if (!sample) return;
        var today = SpendLedger.Day(DateTime.UtcNow);
        double[] costs = [9.1, 14.8, 6.2, 21.4, 17.9, 4.6, 12.46];
        Now = new([new("Opus 5.6", 9.12), new("GPT-6.2 Sol", 2.05), new("Sonnet 5.6", 1.29)], [.. costs.Select((c, i) => new Day(LetterOf(today - 6 + i), c))], [], false, false);
    }

    public override TimeSpan Interval => TimeSpan.FromMinutes(1);

    // Only touched inside Refresh, which never overlaps.
    private SpendLedger? _ledger;
    private DateTime _savedAt;
    private bool _unsaved, _filled;
    private static string FilePath => AppPaths.File("ai-spend.json");

    public override async Task Refresh()
    {
        if (_ledger == null) { try { _ledger = SpendLedger.Load(File.ReadAllBytes(FilePath)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _ledger = new(); } }
        var now = DateTime.UtcNow;
        var today = SpendLedger.Day(now);
        _ledger.Trim(today);
        var (logs, found, readable) = Logs(now.AddDays(-SpendLedger.Days));
        if (!found || !readable) { Publish(() => Problem = found ? Trouble.Unreadable : Trouble.NothingHere); return; }
        // Meanwhile, so a slow connection doesn't hold up the counting: until it's in, the prices known so far do.
        var prices = SpendPrices.Shared.RefreshIfNeeded();
        // Today first, so the number people look for doesn't wait for last week.
        var midnight = now.ToLocalTime().Date.ToUniversalTime();
        foreach (var l in logs.Where(l => l.Changed >= midnight)) _unsaved |= _ledger.Read(l.Path, l.Codex, today, l.Size);
        var (first, older) = (!_filled, logs.Where(l => l.Changed < midnight).ToList());
        if (first) Show(today, older.Count > 0);
        foreach (var l in older)
        {
            // Turned off or covered in the middle of the first long read.
            if (!Active) return;
            _unsaved |= _ledger.Read(l.Path, l.Codex, today, l.Size);
        }
        _filled = true;
        Show(today, false);
        if (!prices.IsCompleted) { await prices; Show(today, false); }
        if (!_unsaved || !first && now - _savedAt < TimeSpan.FromMinutes(10)) return;
        if (AppPaths.WriteSafely(FilePath, _ledger.Save())) (_savedAt, _unsaved) = (now, false);
    }

    private void Show(int today, bool filling)
    {
        var s = Summarize(_ledger!, today, SpendPrices.Shared.Cost) with { Filling = filling };
        Publish(() => (Now, Problem) = (s, Trouble.None));
    }

    private static string LetterOf(int day)
    {
        // Day 0 was a Thursday.
        var name = CultureInfo.CurrentCulture.DateTimeFormat.ShortestDayNames[((day + 4) % 7 + 7) % 7];
        return StringInfo.GetNextTextElement(name);
    }

    internal static Summary Summarize(SpendLedger ledger, int today, Func<SpendTokens, SpendUse, double?> cost)
    {
        var models = new Dictionary<string, double>();
        var unpriced = new Dictionary<string, long>();
        var days = new List<Day>();
        for (var day = today - SpendLedger.Days + 1; day <= today; day++)
        {
            var sum = 0.0;
            foreach (var (key, tokens) in ledger.Used.GetValueOrDefault(day) ?? [])
            {
                if (SpendUse.Parse(key) is not { } use) continue;
                var title = SpendUse.TitleOf(use.Model);
                if (cost(tokens, use) is not { } c) { if (day == today) unpriced[title] = unpriced.GetValueOrDefault(title) + tokens.Prompt() + tokens.Output; continue; }
                sum += c;
                if (day == today) models[title] = models.GetValueOrDefault(title) + c;
            }
            days.Add(new(LetterOf(day), sum));
        }
        return new([.. models.Select(m => new Model(m.Key, m.Value)).OrderByDescending(m => m.Cost).ThenBy(m => m.Name, StringComparer.Ordinal)], days,
            [.. unpriced.OrderByDescending(u => u.Value).ThenBy(u => u.Key, StringComparer.Ordinal).Select(u => u.Key)], ledger.Unlogged.Contains(today), false);
    }

    private readonly record struct Written(string Path, bool Codex, DateTime Changed, long? Size);

    /// <summary>Logs written to since then, newest first.</summary>
    private static (List<Written> Logs, bool Found, bool Readable) Logs(DateTime since)
    {
        var roots = AgentRoots.Claude().Select(r => (Path: Path.Combine(r, "projects"), Codex: false))
            .Concat(AgentRoots.Codex().SelectMany(r => new[] { (Path: Path.Combine(r, "sessions"), Codex: true), (Path: Path.Combine(r, "archived_sessions"), Codex: true) })).Where(r => Directory.Exists(r.Path)).ToList();
        var all = new List<Written>();
        var readable = false;
        foreach (var (root, codex) in roots)
        {
            try
            {
                // Fails when the folder itself doesn't open; ones inside it that don't are left out below.
                using (var look = Directory.EnumerateFileSystemEntries(root).GetEnumerator()) look.MoveNext();
                readable = true;
                var walk = new FileSystemEnumerable<Written>(root, (ref FileSystemEntry e) => new(e.ToFullPath(), codex, e.LastWriteTimeUtc.UtcDateTime, codex ? null : e.Length),
                    new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 8 })
                {
                    // Codex keeps its log open, and then the listing can be days behind: when it was made counts too.
                    ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory && e.FileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
                        && (e.LastWriteTimeUtc.UtcDateTime >= since || codex && e.CreationTimeUtc.UtcDateTime >= since),
                    ShouldRecursePredicate = (ref FileSystemEntry e) => !e.FileName.SequenceEqual("tool-results"),
                };
                all.AddRange(walk.Take(50_000));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return ([.. all.OrderByDescending(l => l.Changed)], roots.Count > 0, readable);
    }

    public override Glance Glance(DateTime now)
    {
        var icon = new Art.Icon("card");
        var state = Problem switch { Trouble.None => "adding it up", Trouble.NothingHere => "no agent work here", _ => "couldn't read the logs" };
        // What was counted before the trouble may be from another day.
        if (Now is not { } s || Problem != Trouble.None) return new("", state, Art: icon);
        if (s.Today == 0) return new("", s.Gaps == null ? "nothing yet today" : "no price for today", Art: icon);
        return new(Format.Money(s.Today), "today at API prices", Art: s.Filling ? null : new Art.Bars([.. s.Days.Select(d => d.Cost)]));
    }
}
