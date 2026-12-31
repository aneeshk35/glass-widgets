using System.Globalization;
using System.Text;

namespace GlassWidgets.Features.Agents;

/// <summary>Checks what the agent widgets make of made-up sessions and downloads, and how they say it.</summary>
internal sealed class AgentStoresSelfTest : SelfTest
{
    private static readonly DateTime Now = new(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
    private static DateTime Ago(double seconds) => Now.AddSeconds(-seconds);
    private static AgentSession S(string id, AgentState state = AgentState.Working, AgentTool tool = AgentTool.Claude, string folder = @"C:\Code\shop") =>
        new() { Id = id, State = state, Tool = tool, Folder = folder };

    private void Fits(Glance g, string what)
    {
        Check(g.Value.Length <= 6 && g.Caption.Length is > 0 and <= 26, $"{what}: \"{g.Value}\" \"{g.Caption}\"");
        Check(g.Value.Length > 0 || g.Art is Art.Icon, what + " shows something");
    }

    public override async Task Run()
    {
        Feed(); Monitor(); Plan(); Done(); Context(); Cache(); Downloading(); Alarm();
        await Watching();
        foreach (var s in new WidgetStore[] { new AIMonitorStore(true), new TasksStore(true, () => ""), new DoneNeedsReviewStore(true), new AgentPlanStore(true), new ContextGaugeStore(true), new CacheCountdownStore(true), new RunawayAlarmStore(true), new AISpendStore(true), new LiveDiffStore(true) })
            Fits(s.Glance(DateTime.UtcNow), "sample " + s.Kinds[0]);
        foreach (var s in new WidgetStore[] { new AIMonitorStore(false), new TasksStore(false, () => ""), new DoneNeedsReviewStore(false), new AgentPlanStore(false), new ContextGaugeStore(false), new CacheCountdownStore(false), new RunawayAlarmStore(false), new AISpendStore(false), new LiveDiffStore(false) })
        {
            var g = s.Glance(Now);
            Fits(g, "unknown " + s.Kinds[0]);
            Check(!g.Caption.StartsWith("no") && !g.Caption.Contains("caught") && g.Value != "0", $"{s.Kinds[0]} claims nothing before the first look: {g.Caption}");
        }
    }

    private static T Told<T>(T store, params AgentSession[] sessions) where T : AgentFeedStore { store.Take(new(sessions, Now, true, false), Now); return store; }

    private void Feed()
    {
        var s = new AgentPlanStore(false);
        s.Take(new([S("a")], Ago(3600), true, false), Now);
        Check(!s.Loaded && s.Sessions.Count == 0, "an old look isn't shown");
        Told(s, S("a"));
        Check(s is { Loaded: true, Failed: false } && s.Sessions.Count == 1, "a fresh one is");
        s.Take(new([S("a")], Ago(3600), true, true), Now);
        Check(s is { Loaded: false, Failed: true } && s.Sessions.Count == 0 && s.Glance(Now).Caption == "couldn't look", "a failed look says so");

        var clock = new AgentTurnClock();
        clock.Update([S("a") with { TurnStarted = Ago(90) }, S("b")], Now);
        Check(clock.Start("a") == Ago(90) && clock.Start("b") == Now, "turn starts");
        clock.Update([S("a"), S("b", AgentState.Idle)], Now.AddSeconds(9));
        Check(clock.Start("a") == Ago(90) && clock.Start("b") == null, "the start is kept until the session is idle");
    }

    private void Monitor()
    {
        var s = Told(new AIMonitorStore(false), S("a"), S("b", folder: @"C:\Code\api"), S("c", AgentState.Waiting, folder: @"C:\Code\docs"), S("d", AgentState.Idle, AgentTool.Codex));
        var claude = s.Of(AgentTool.Claude);
        Check(claude.Words == "2 working, 1 waiting" && claude.Where == "shop, api +1", $"both kinds: {claude.Words}, {claude.Where}");
        Equal(s.Of(AgentTool.Codex).Words, "1 idle", "idle");
        var g = s.Glance(Now);
        Check(g.Value == "2" && g.Alert && g.Caption == "1 agent needs you" && g.Art is Art.Dots { On: 2, Of: 5 }, "two prompts");
        s.SetShows(AgentTool.Claude, false);
        Check(s.Glance(Now) is { Value: "0", Caption: "agent prompts running", Alert: false }, "a hidden one doesn't count");
        Check(!new AIMonitorStore(false).Shows(AgentTool.Claude), "the choice is saved");
        s.SetShows(AgentTool.Codex, false);
        Equal(s.Glance(Now).Caption, "nothing chosen", "nothing to count");
        s.SetShows(AgentTool.Codex, true);
        s.SetShows(AgentTool.Claude, true);
        Equal(Told(s).Of(AgentTool.Claude).Words, "not open", "none open");
        Equal(Told(s, S("a", AgentState.Waiting)).Of(AgentTool.Claude).Words, "needs you", "one waiting");
    }

    private void Plan()
    {
        AgentStep Step(string t, AgentStepState s) => new(t, s);
        var steps = new[] { Step("A", AgentStepState.Done), Step("B", AgentStepState.Doing), Step("C", AgentStepState.Pending) };
        var s = Told(new AgentPlanStore(false), S("a") with { Steps = steps }, S("b") with { Action = "Editing x.cs", TurnStarted = Ago(60) }, S("c", AgentState.Idle));
        Check(s.Rows.Count == 2 && s.Rows[0] is { Position: 2, Done: 1, Now: "B" } && s.Rows[1].Now == "Editing x.cs", "where each one is");
        Check(s.Glance(Now) is { Value: "2/3", Caption: "shop +1" }, "the first with a plan");
        Equal(new AgentPlanStore.Row(S("a") with { Steps = [steps[0]] }, null).Position, 1, "all done");
        Equal(new AgentPlanStore.Row(S("a") with { Steps = [steps[0], steps[2]] }, null).Now, "C", "between two steps");
        Equal(new AgentPlanStore.Row(S("a") with { Helpers = 1 }, null).Now, "Waiting on helpers", "helpers");
        Equal(new AgentPlanStore.Row(S("a"), null).Now, "Thinking", "nothing said");
        Equal(Told(s).Glance(Now).Caption, "no agents working", "none");
    }

    private void Done()
    {
        AgentSession D(AgentState state, double request, double turn = 9999, long output = 10) => S("s", state) with { LastRequest = Ago(request), TurnStarted = Ago(turn), TurnOutput = output };
        var (working, idle) = (D(AgentState.Working, 9), D(AgentState.Idle, 8));
        int Quiet(AgentSession[]? old, params AgentSession[] now) => DoneNeedsReviewStore.Quiet(old, now).Count;
        Equal(Quiet([working], idle), 1, "working to idle may be done");
        Equal(Quiet([working]), 1, "so may one that quit");
        Equal(Quiet([idle]), 0, "closing an idle session isn't news");
        Equal(Quiet(null, idle), 0, "idle at the start isn't news");
        Equal(Quiet([idle], idle), 0, "still idle isn't news");
        Equal(Quiet([D(AgentState.Waiting, 8)], idle), 0, "saying no isn't done");
        Equal(Quiet([working], D(AgentState.Idle, 8, output: 0)), 0, "stopped by hand isn't done");
        Equal(Quiet([idle], D(AgentState.Idle, 5, 7)), 1, "a very short turn counts");
        DoneNeedsReviewStore.Item? Item(AgentTurnEnd end, long output = 10) => DoneNeedsReviewStore.ItemFor(D(AgentState.Idle, 8, output: output) with { TurnEnd = end }, Now);
        Check(Item(AgentTurnEnd.Finished) is { FailureWords: null } && Item(AgentTurnEnd.Limit)?.FailureWords == "Stopped by a usage limit" && Item(AgentTurnEnd.Error)?.FailureWords == "Stopped by an error", "finished and failed");
        Check(Item(AgentTurnEnd.Open) == null && Item(AgentTurnEnd.Stopped) == null && Item(AgentTurnEnd.Unknown) == null && Item(AgentTurnEnd.Finished, 0) == null, "not done");
        var s = Told(new DoneNeedsReviewStore(false), idle);
        Equal(s.Glance(Now).Caption, "all caught up", "none");
        Equal(s.NameOf(new("gone", Now, "", true)), "Codex", "a name without a folder");
        Equal(s.NameOf(new("gone", Now, @"C:\Code\api", true)), "api", "a name with one");
    }

    private void Context()
    {
        foreach (var (model, size) in new[] { ("claude-opus-5-6", 1_000_000L), ("claude-opus-4-8", 1_000_000), ("claude-opus-4-6", 200_000), ("claude-opus-4-6[1m]", 1_000_000), ("claude-opus-4-20250514", 200_000),
            ("claude-sonnet-5", 1_000_000), ("claude-sonnet-4-6", 200_000), ("claude-haiku-4-5-20251001", 200_000), ("claude-haiku-5-5", 1_000_000), ("claude-fable-5-2", 1_000_000), ("claude-mythos-5", 1_000_000),
            ("claude-3-5-sonnet-20241022", 200_000), ("claude-opus-7", 1_000_000), ("", 200_000) }) Equal(AgentWindow.Claude(model), size, "window of " + model);
        Equal(AgentWindow.Size(S("a") with { Model = "claude-opus-4-6", ContextTokens = 300_000 }), 1_000_000, "more than fits in 200K");
        Equal(AgentWindow.Size(S("a", tool: AgentTool.Codex)), 272_000, "Codex");
        var s = Told(new ContextGaugeStore(false), S("a") with { ContextTokens = 300_000, Model = "claude-opus-5-6" }, S("b", tool: AgentTool.Codex) with { ContextTokens = 240_000, LoggedWindow = 258_400 }, S("c"));
        Check(s.Rows.Count == 2 && s.Rows[0].Session.Id == "b" && s.Rows[0].Full && s.Rows[0].LimitWords == "258k", "fullest first");
        Check(s.Glance(Now) is { Value: "93", Unit: "%", Alert: true }, "glance");
        s.SetToCompact(true);
        Check(s.Rows[1] is { LimitWords: "400k", Fraction: 0.75 }, "up to auto-compact");
        s.SetToCompact(false);
        Equal(Told(s, S("c")).Glance(Now).Caption, "nothing to measure yet", "a new session");
    }

    private void Cache()
    {
        CacheCountdownStore.Phase P(AgentSession? s) => CacheCountdownStore.PhaseOf(s, Now);
        var warm = S("a") with { LastRequest = Ago(600), CacheLife = TimeSpan.FromHours(1) };
        Check(P(warm) is CacheCountdownStore.Phase.Warm { Left.TotalMinutes: 50, Low: false }, "warm");
        Check(P(warm with { LastRequest = Ago(3500) }) is CacheCountdownStore.Phase.Warm { Low: true }, "nearly over");
        Check(P(warm with { LastRequest = Ago(3600) }) is CacheCountdownStore.Phase.Cold { Since.Ticks: 0 }, "over");
        Check(P(warm with { LastRequest = Ago(-30) }) is CacheCountdownStore.Phase.Warm { Left.TotalMinutes: 60 }, "a clock that's a little off");
        Check(P(warm with { CacheLife = null }) is CacheCountdownStore.Phase.Unknown && P(null) is CacheCountdownStore.Phase.None, "unknown and none");
        Check(P(S("a") with { ContextTokens = 21_000 }) is CacheCountdownStore.Phase.Compacted, "compacted");
        string Text(double s) { var (v, u) = CacheCountdownStore.Clock(TimeSpan.FromSeconds(s)); return v + u; }
        Equal(new[] { 3000, 601, 600, 59.4 }.Select(Text).ToArray(), ["50min", "11min", "10:00", "1:00"], "clock text");
        double? Tick(double left) => CacheCountdownStore.Ticks(new CacheCountdownStore.Phase.Warm("", TimeSpan.FromSeconds(left), TimeSpan.FromHours(1)))?.TotalSeconds;
        Check(Tick(3000) == 15 && Tick(605) == 5 && Tick(20) == 1 && CacheCountdownStore.Ticks(new CacheCountdownStore.Phase.None()) == null, "ticks only as often as it shows");
        var s = Told(new CacheCountdownStore(false), S("x", tool: AgentTool.Codex) with { LastRequest = Now }, warm, S("b") with { LastRequest = Ago(900), CacheLife = TimeSpan.FromMinutes(5) });
        Equal(s.Session?.Id, "a", "the Claude session used last");
    }

    private void Downloading()
    {
        DownloadFile F(string name, long size, double made, double? written = null) => new(name, size, Ago(made), Ago(written ?? made));
        var w = new DownloadWatch();
        List<Download> At(double later, params DownloadFile[] files) => w.Update(files, Now.AddSeconds(later));
        var first = At(0, F("big.iso.crdownload", 100, 50, 1), F("old.zip.crdownload", 5, 90_000), F("notes.txt", 9, 5));
        Check(first.Count == 1 && first[0] is { Name: "big.iso", Size: 100, Running: true } && first[0].Started == Ago(50), "only the one being written");
        Equal(At(3, F("big.iso.crdownload", 200, 50, 1), F("old.zip.crdownload", 5, 90_000))[0].Size, 200, "it grows");
        Equal(At(20, F("big.iso.crdownload", 200, 50, 1)).Count, 1, "a short pause");
        Equal(At(34, F("big.iso.crdownload", 200, 50, 1)).Count, 0, "a long one: it stopped");
        Equal(At(37, F("big.iso.crdownload", 300, 50, 1)).Count, 1, "it goes on");
        var done = At(40, F("big.iso", 320, 50, 0));
        Check(done.Count == 1 && done[0] is { Running: false, Name: "big.iso", Size: 320 } && done[0].Done == Now.AddSeconds(40), "done");
        Equal(At(43).Count, 1, "it stays for a while");
        for (var t = 60; t < 160; t += 20) At(t);
        Equal(At(161).Count, 0, "then goes");
        At(164, F("a.zip.crdownload", 10, -164));
        Equal(At(167).Count, 0, "cancelled");
        At(170, F("a.zip.crdownload", 10, -170));
        Equal(At(173, F("a.zip", 5, 9999)).Count, 0, "an older, smaller file of that name isn't it");
        At(176, F("b.zip.crdownload", 10, -176));
        w.ClearFinished();
        Equal(At(179, F("b.zip", 10, -176)).Count, 1, "a new file");
        w.ClearFinished();
        Equal(At(182).Count, 0, "cleared");
        // Off for an hour: whatever finished meanwhile isn't news.
        At(185, F("c.zip.crdownload", 10, -185));
        Equal(At(3785, F("c.zip", 90, -185)).Count, 0, "after a break");
        // Two made at the same moment.
        var two = At(3788, F("x.pdf.crdownload", 1, -3788), F("y.pdf.crdownload", 2, -3788));
        Equal(two.Select(d => d.Name).Order().ToArray(), ["x.pdf", "y.pdf"], "two at once");

        DownloadFile[] firefox = [F("kYz3.zip.part", 50, 10), F("Photos.zip", 0, 11), F("Other.zip", 0, 500), F("Empty.txt", 0, 10)];
        Equal(DownloadWatch.TitleOf(firefox[0], firefox), "Photos.zip", "Firefox holds the name with an empty file");
        Equal(DownloadWatch.TitleOf(firefox[0], [firefox[0]]), "kYz3.zip", "or not");
        Equal(DownloadWatch.TitleOf(F("Unconfirmed 48213.crdownload", 1, 1), []), "New download", "Chrome while it checks");
        Check(DownloadWatch.IsPartial("a.CRDOWNLOAD") && !DownloadWatch.IsPartial(".part") && !DownloadWatch.IsPartial("a.party"), "endings");

        Equal(new TasksStore(false, () => "").FolderOpens, null, "not looked at yet");
        Check(DownloadWatch.List(Path.Combine(AppPaths.Data, "not-there")) == null, "a missing folder isn't an empty one");
    }

    private async Task Watching()
    {
        var dir = Path.Combine(AppPaths.Data, "downloads-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var s = new TasksStore(false, () => dir);
            await s.Refresh();
            Check(s.FolderOpens == true && s.Downloads.Count == 0, "an empty folder");
            await File.WriteAllTextAsync(Path.Combine(dir, "a.zip.crdownload"), "x");
            await s.Refresh();
            Check(s.Downloads is [{ Name: "a.zip", Size: 1, Running: true }] && s.Glance(Now) is { Value: "1", Caption: "download running" }, "a download");
            File.Move(Path.Combine(dir, "a.zip.crdownload"), Path.Combine(dir, "a.zip"));
            await s.Refresh();
            Check(s.Downloads is [{ Running: false }], "it finished");
            s.ClearFinished();
            Equal(s.Downloads.Count, 0, "cleared");
            var gone = new TasksStore(false, () => dir + "-gone");
            await gone.Refresh();
            Told(gone);
            Equal(gone.Glance(Now).Caption, "can't see downloads", "a folder that doesn't open");
        }
        finally { Directory.Delete(dir, true); }
    }

    private void Alarm()
    {
        var clock = new AgentTurnClock();
        var d = S("s") with { TurnStarted = Ago(120), RepeatedFailures = 4 };
        List<RunawayAlarmStore.Flag> Flags(double? rate = null, double? usual = null, RunawayAlarmStore.Rules? rules = null, DateTime? fine = null)
        {
            clock.Update([d], Now);
            return RunawayAlarmStore.Find([d], clock, rate is { } r ? new Dictionary<string, double> { ["s"] = r } : [], usual, rules ?? new(), fine is { } f ? new Dictionary<string, DateTime?> { ["s"] = f } : [], Now);
        }
        Equal(Flags().Single().Words, "The same step failed 4 times in a row", "four failures in a row");
        Equal(Flags(fine: d.TurnStarted).Count, 0, "the person said it's fine");
        Equal(Flags(fine: Ago(9999)).Count, 1, "only for that turn");
        d = d with { RepeatedFailures = 3 };
        Equal(Flags().Count, 0, "three is not enough");
        Equal(Flags(2, 0.4).Single().Words, "Using tokens 5x faster than usual", "burning tokens");
        Check(Flags(2).Count == 0 && Flags(0.05, 0.001).Count == 0, "without knowing what's usual, or for small sums");
        d = d with { TurnStarted = Ago(3700) };
        Equal(Flags().Single().Words, "On one turn for 1h 1m", "a long turn");
        Equal(Flags(rules: new(LongOn: false)).Count, 0, "a rule can be off");
        d = d with { State = AgentState.Idle };
        Equal(Flags().Count, 0, "idle agents aren't flagged");
        Check(RunawayAlarmStore.Typical([.. Enumerable.Repeat(1.0, 11)]) == null && RunawayAlarmStore.Typical([.. Enumerable.Range(1, 16).Select(i => (double)i)]) == 13, "what's usual");
        Equal(RunawayAlarmStore.RateOf([(Now, 5)], Ago(30), Now), null, "a turn that just began has no rate");
        Equal(RunawayAlarmStore.RateOf([(Ago(60), 2), (Ago(700), 8), (Ago(1000), 9)], Ago(900), Now), 0.2, "the last ten minutes of this turn");
        Equal(RunawayAlarmStore.CostOf(new(1, Now, SpendUse.Of("claude-opus-5-6", 900_000), new(Write60: 900_000))), 0, "filling a cold cache isn't burning");
        RunawayAlarmStore.Flag F(string id, int n = 4) => new(id, id, RunawayAlarmStore.Why.Failing, n);
        Equal(RunawayAlarmStore.Steady([F("b"), F("c"), F("a", 5)], [F("a"), F("x"), F("b")]), [F("a", 5), F("b"), F("c")], "flags keep their place");
        var list = RunawayAlarmStore.Parse(J.Parse("""[{"kind":"background","id":"7c5dcf5d","sessionId":"s1","startedAt":5},{"kind":"interactive","sessionId":"s2","startedAt":5},{"kind":"background","id":"--all","sessionId":"s3","startedAt":5},{"kind":"background","id":"a b","sessionId":"s4","startedAt":5},7]"""));
        Check(list is { Count: 1 } && list["s1"] == new RunawayAlarmStore.Background("7c5dcf5d", "s1", 5), "only background sessions can be stopped");
        Check(RunawayAlarmStore.Parse(J.Parse("")) == null && RunawayAlarmStore.Parse(J.Parse("{}")) == null && RunawayAlarmStore.Parse(J.Parse("[]"))?.Count == 0, "no reply isn't an empty list");

        var s = Told(new RunawayAlarmStore(false), S("a") with { RepeatedFailures = 5, Title = "One" }, S("b") with { RepeatedFailures = 4, Title = "Two" });
        Check(s.Current?.Id == "a" && !s.CanStop(s.Current), "a session in a terminal can't be stopped from here");
        s.ShowNext();
        Equal(s.Current?.Id, "b", "the next one");
        s.MarkFine(s.Current!);
        Check(s.Flags.Count == 1 && s.Current?.Id == "a", "fine");
        s.SetRules(s.Limits with { Fails = 6 });
        Check(s.Flags.Count == 0 && new RunawayAlarmStore(false).Limits.Fails == 6 && s.Glance(Now).Caption == "nothing out of hand", "rules");
        s.SetRules(new());
    }
}

/// <summary>Checks prices, and the counting of tokens in made-up logs.</summary>
internal sealed class AgentSpendSelfTest : SelfTest
{
    private static bool Near(double? a, double b) => a is { } x && Math.Abs(x - b) < 1e-9;
    private static double? Cost(SpendTokens t, SpendUse use) => SpendPrices.BuiltIn.TryGetValue(SpendPrices.Plain(use.Model), out var r) ? SpendPrices.Cost(t, use, r) : null;

    public override Task Run() { Prices(); Claude(); Codex(); Files(); return Task.CompletedTask; }

    private void Prices()
    {
        var million = new SpendTokens(1_000_000, 1_000_000, 1_000_000, 1_000_000, 1_000_000, 1000);
        Check(Near(Cost(million, SpendUse.Of("claude-opus-5-6", 1)), 4 + 0.2 + 5 + 8 + 20 + 10), "Opus 5.6");
        Check(Near(Cost(million, SpendUse.Of("claude-opus-5-6", 1, fast: true)), (4 + 0.2 + 5 + 8 + 20) * 2 + 10), "fast mode");
        Check(Near(Cost(million, SpendUse.Of("claude-opus-5-6", 1, us: true)), 37.2 * 1.1 + 10), "US only");
        Check(Near(Cost(million, SpendUse.Of("claude-opus-5-6", 900_000)), 47.2), "no long price on Opus 5.6");
        var output = new SpendTokens(Output: 1_000_000);
        Check(Near(Cost(output, SpendUse.Of("claude-haiku-5-5", 100_000)), 0.5) && Near(Cost(output, SpendUse.Of("claude-haiku-5-5", 100_001)), 2.5), "Haiku 5.5 over 100k");
        Check(Near(Cost(output, SpendUse.Of("gpt-6.2-sol", 272_000)), 10) && Near(Cost(output, SpendUse.Of("gpt-6.2-sol", 272_001)), 15), "GPT over 272k");
        Check(Cost(output, SpendUse.Of("mystery-1", 1)) == null, "no made-up price");
        foreach (var (from, to) in new[] { ("claude-opus-4-5-20251101", "claude-opus-4-5"), ("us.anthropic.claude-opus-4-5-20251101-v1:0", "claude-opus-4-5"), ("anthropic/claude-opus-5-6[1m]", "claude-opus-5-6"),
            ("claude-sonnet-4-5@20250929", "claude-sonnet-4-5"), ("gpt-6.2-sol", "gpt-6.2-sol"), ("gpt-5.4-2026-03-05", "gpt-5.4") }) Equal(SpendPrices.Plain(from), to, "same model");
        foreach (var (from, to) in new[] { ("claude-opus-5-6", "Opus 5.6"), ("claude-opus-5", "Opus 5"), ("gpt-6.2-sol", "GPT-6.2 Sol"), ("gpt-5.3-codex", "GPT-5.3 Codex"), ("claude-3-5-haiku-20241022", "Haiku 3.5") }) Equal(SpendUse.TitleOf(from), to, "name");
        var use = SpendUse.Of("claude-opus-5-6", 250_000, fast: true);
        Equal(SpendUse.Parse(use.Key), use, "kinds of request survive saving");
        Check(SpendUse.Parse("x|9|") == null && SpendUse.Parse("x") == null, "odd keys");
        var rates = SpendPrices.Parse(J.Parse("""
            {"anthropic":{"models":{"claude-new-9":{"cost":{"input":3,"output":15,"cache_read":0.3,"cache_write":3.75}},
             "claude-tier-9":{"cost":{"input":1,"output":2,"cache_read":0.1,"cache_write":1.25,"tiers":[{"input":5,"output":10,"cache_read":0.5,"cache_write":6.25,"tier":{"type":"context","size":100000}}]}},
             "claude-free":{"name":"no cost"},"claude-odd":{"cost":{"input":-1,"output":2}},"claude-text":{"cost":"3"}}},
             "openai":{"models":{"gpt-9":{"cost":{"input":2,"output":8,"cache_read":0.5}}}}}
            """));
        Check(rates?.Count == 3 && rates["claude-new-9"].Base == new SpendPrice(3, 15, 0.3, 3.75, 6), "price list");
        Check(rates?["claude-tier-9"] is { Above: 100_000, Long.Output: 10 } && rates["gpt-9"].Base.Write5 == 2, "price list tiers");
        var saved = System.Text.Json.JsonSerializer.Deserialize<SpendPrices.Saved>(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new SpendPrices.Saved(DateTime.UnixEpoch, "x", rates!)));
        Check(saved?.Rates["claude-tier-9"] == rates!["claude-tier-9"] && saved.Checked == DateTime.UnixEpoch, "the price list survives saving");
        rates = SpendPrices.Parse(J.Parse("""{"anthropic":{"models":{}},"openai":{"models":{"gpt-9":{"cost":{"input":2,"output":8}},"gpt-9-2026-01-02":{"cost":{"input":5,"output":15}},"gpt-8-2026-01-02":{"cost":{"input":1,"output":3}}}}}"""));
        Check(rates?["gpt-9"].Base.Output == 8 && rates["gpt-8"].Base.Output == 3, "an old dated version doesn't set the price of the plain name");
        Check(SpendPrices.Parse(J.Parse("""{"x":1}""")) == null && SpendPrices.Parse(J.Parse("<html>")) == null, "a strange reply is ignored");
    }

    private static List<SpendEvent> Read(string s) => SpendFile.Claude(Encoding.UTF8.GetBytes(s));
    private static string Reply(string id, int output, string at = "2026-12-27T12:00:00.000Z", string extra = "") => $$$"""
        {"type":"assistant","timestamp":"{{{at}}}","requestId":"r","message":{"id":"{{{id}}}","model":"claude-opus-5-6","usage":{"input_tokens":2,"cache_read_input_tokens":100,"cache_creation_input_tokens":30,"cache_creation":{"ephemeral_5m_input_tokens":10,"ephemeral_1h_input_tokens":20},"output_tokens":{{{output}}}{{{extra}}}} }}
        """;

    private void Claude()
    {
        var one = Read(Reply("m1", 5));
        Check(one.Count == 1 && one[0].Tokens == new SpendTokens(2, 100, 10, 20, 5), "reads a reply");
        var two = Read(Reply("m2", 5, extra: ""","iterations":[{"type":"message","input_tokens":1},{"type":"advisor_message","model":"claude-fable-5-2","input_tokens":7,"output_tokens":3}]"""));
        Check(two.Count == 2 && two[1].Use.Model == "claude-fable-5-2" && two[1].Tokens == new SpendTokens(7, Output: 3) && two[0].Key != two[1].Key, "an advisor is counted by itself");
        Equal(Read(Reply("m3", 5).Replace("claude-opus-5-6", "<synthetic>")).Count, 0, "made-up replies cost nothing");
        Equal(Read("""{"type":"user","toolUseResult":{"usage":{},"type":"assistant"}}""").Count + Read(Reply("m", 1)[..90]).Count, 0, "only whole replies count");
        Equal(SpendFile.Hash(""), 0xcbf29ce484222325, "hash"); Equal(SpendFile.Hash("a"), 0xaf63dc4c8601ec8c, "hash of a letter");

        var today = SpendLedger.Day(new(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc), TimeZoneInfo.Local);
        var ledger = new SpendLedger();
        Check(ledger.Add(one[0], today) && !ledger.Add(one[0], today), "a reply counts once");
        Check(ledger.Add(Read(Reply("m1", 9))[0], today), "a longer copy adds the rest");
        var key = one[0].Use.Key;
        var day = SpendLedger.Day(one[0].At);
        Equal(ledger.Used[day][key], new SpendTokens(2, 100, 10, 20, 9), "totals");
        Check(!ledger.Add(Read(Reply("old", 9, "2026-12-10T12:00:00.000Z"))[0], today), "older than the chart");
        var back = SpendLedger.Load(ledger.Save());
        Check(back.Used[day][key] == ledger.Used[day][key] && !back.Add(one[0], today), "remembers after a restart");
        back.Trim(today + 10);
        Equal(back.Used.Count, 0, "old days go");
        foreach (var broken in new[] { "", "{", "[]", "null", """{"Version":1,"Files":null}""", """{"Version":1,"Files":{"a":null}}""", """{"Version":0}""" }) Equal(SpendLedger.Load(Encoding.UTF8.GetBytes(broken)).Used.Count, 0, "a broken file: " + broken);
        Equal(SpendLedger.Day(DateTime.UnixEpoch.AddHours(23), TimeZoneInfo.CreateCustomTimeZone("x", TimeSpan.FromHours(2), "x", "x")), 1, "days follow the local clock");

        var s = AISpendStore.Summarize(ledger, day, Cost);
        Check(s.Days.Count == 7 && s.Models.Select(m => m.Name).SequenceEqual(["Opus 5.6"]) && s.Today > 0 && s.Week == s.Today && s.Gaps == null, "a day's summary");
        Equal(s.Days[^1].Letter, StringInfo.GetNextTextElement(CultureInfo.CurrentCulture.DateTimeFormat.ShortestDayNames[(int)DateTime.UnixEpoch.AddDays(day).DayOfWeek]), "its letter");
        Equal(AISpendStore.Summarize(ledger, day, (_, _) => null).Gaps, "Without Opus 5.6, no price", "says what's left out");
    }

    private void Codex()
    {
        var file = new SpendFile();
        var blanks = 0;
        SpendEvent? Next(string s) => file.Codex(Encoding.UTF8.GetBytes(s), _ => blanks++);
        string U((int In, int Cached, int Out) t, int all) => $$"""{"input_tokens":{{t.In}},"cached_input_tokens":{{t.Cached}},"output_tokens":{{t.Out}},"total_tokens":{{all}}}""";
        string Line((int, int, int) sum, (int, int, int) last, int all = 1) => $$$"""{"timestamp":"2026-12-27T12:00:00.000Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{{{U(sum, all)}}},"last_token_usage":{{{U(last, all)}}}}} }""";
        Check(Next("""{"type":"turn_context","payload":{"model":"gpt-6.2-sol","x":"turn_context"}}""") == null && file.Model == "gpt-6.2-sol", "Codex model");
        var a = Next(Line((100, 40, 10), (100, 40, 10)));
        Check(a?.Tokens == new SpendTokens(60, 40, Output: 10) && a.Use.Model == "gpt-6.2-sol", "cached tokens aren't counted twice");
        Equal(Next(Line((100, 40, 10), (100, 40, 10))), null, "a repeat adds nothing");
        Equal(Next(Line((300, 200, 25), (200, 160, 15)))?.Tokens, new SpendTokens(40, 160, Output: 15), "the difference is counted");
        Equal(Next(Line((50, 0, 5), (50, 0, 5)))?.Tokens, new SpendTokens(50, Output: 5), "totals that started over");
        Check(Next(Line((0, 0, 0), (0, 0, 0), 5000)) == null && blanks == 1, "missing counts are noticed");
        Check(Next("""{"type":"event_msg","payload":{"type":"token_count","info":null}}""") == null, "limits only");
    }

    private void Files()
    {
        var path = Path.Combine(AppPaths.Data, Guid.NewGuid().ToString("N") + ".jsonl");
        var now = DateTime.UtcNow;
        var today = SpendLedger.Day(now);
        var at = now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        try
        {
            Directory.CreateDirectory(AppPaths.Data);
            var ledger = new SpendLedger();
            File.WriteAllText(path, Reply("m1", 5, at) + "\n" + Reply("m2", 5, at));
            Check(ledger.Read(path, false, today) && ledger.Used[today].Values.Single().Output == 5, "whole lines only");
            File.AppendAllText(path, "\n" + Reply("m1", 5, at) + "\n");
            ledger = SpendLedger.Load(ledger.Save());
            Check(ledger.Read(path, false, today) && ledger.Used[today].Values.Single().Output == 10, "it goes on after a restart, and a copy isn't counted");
            Check(!ledger.Read(path, false, today, new FileInfo(path).Length) && !ledger.Read(path, false, today), "nothing new");
            Check(!ledger.Read(path + "-gone", false, today), "a missing file");
            Check(!Encoding.UTF8.GetString(ledger.Save()).Contains(Path.GetFileNameWithoutExtension(path)), "no names are saved");
        }
        finally { File.Delete(path); }
    }
}

/// <summary>Checks line counts against real repositories in a temporary folder.</summary>
internal sealed class LiveDiffSelfTest : SelfTest
{
    public override async Task Run()
    {
        Equal(LiveDiffStore.Numstat("3\t1\ta.txt\0-\t-\tp.png\0" + "2\t2\t\0old\0new\0"), new(5, 3, 3), "numstat");
        Equal(LiveDiffStore.Numstat("9\t9\t\0cut"), new(9, 9, 1), "numstat that's cut off");
        Check(LiveDiffStore.Lines("a\nb"u8) == 2 && LiveDiffStore.Lines("a\n"u8) == 1 && LiveDiffStore.Lines([]) == 0 && LiveDiffStore.Lines([1, 0, 10]) == 0, "line counts");
        Equal(LiveDiffStore.RootTrouble("fatal: detected dubious ownership in repository at 'C:/x'"), LiveDiffStore.Trouble.NotTrusted, "someone else's folder");
        Equal(LiveDiffStore.RootTrouble("fatal: not a git repository (or any of the parent directories): .git"), LiveDiffStore.Trouble.NotGit, "no repository");
        Equal(LiveDiffStore.RootTrouble("fatal: something"), LiveDiffStore.Trouble.Failed, "anything else");
        Check(new LiveDiffStore.Project(@"C:\x", 1, false, new(1, 0, 1)).Detail == "1 file" && new LiveDiffStore.Project(@"C:\x", 1, false, new(1, 0, 300, true)).Detail == "300+ files"
            && new LiveDiffStore.Project(@"C:\x", 1, false, new()).Detail == "no changes" && new LiveDiffStore.Project(@"C:\x", 1, false, null, LiveDiffStore.Trouble.NotGit).Detail == "not a git project", "words");

        if (Shell.Which("git") == null) return;
        Shell.AllowInTests = true;
        var top = Path.Combine(AppPaths.Data, "diff-" + Guid.NewGuid().ToString("N"));
        var repo = Path.Combine(top, "shop");
        Directory.CreateDirectory(Path.Combine(repo, "sub"));
        Directory.CreateDirectory(Path.Combine(top, "plain"));
        try
        {
            async Task<bool> Git(params string[] args) => await Shell.Run("git", ["-C", repo, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args]) is { Ok: true };
            void Write(string name, string text) => File.WriteAllText(Path.Combine(repo, name), text);
            if (!await Git("init", "-q")) return;
            Write("a.txt", "1\n2\n3\n");
            Equal(await LiveDiffStore.CountIn(repo), new(3, 0, 1), "before the first commit");
            Check(await Git("add", ".") && await LiveDiffStore.CountIn(repo) == new LiveDiffStore.Count(3, 0, 1), "staged before the first commit");
            Check(await Git("commit", "-qm", "x") && await LiveDiffStore.CountIn(repo) == new LiveDiffStore.Count(), "clean");
            Write("a.txt", "1\nchanged\n3\n4\n");
            Write("new ü.txt", "x\ny\n");
            Equal(await LiveDiffStore.CountIn(repo), new(4, 1, 2), "with a new file");
            Write("big.txt", string.Concat(Enumerable.Repeat("x\n", 400_000)));
            Equal(await LiveDiffStore.CountIn(repo), new(4, 1, 3, true), "huge new files aren't read");
            AgentSession S(string folder, AgentState state) => new() { Id = Guid.NewGuid().ToString(), Tool = AgentTool.Claude, Folder = folder, State = state, LastActivity = DateTime.UtcNow };
            var projects = await new LiveDiffStore(false).Measure([S(Path.Combine(top, "plain"), AgentState.Idle), S(repo, AgentState.Idle), S(Path.Combine(repo, "sub"), AgentState.Working), S(Path.Combine(top, "gone"), AgentState.Idle)], DateTime.UtcNow);
            Check(projects.Count == 3 && projects[0] is { Name: "shop", Agents: 2, Working: true, Lines.Files: 3 }, "agents in one repository are one project");
            Check(projects.Exists(p => p is { Name: "plain", Trouble: LiveDiffStore.Trouble.NotGit }) && projects.Exists(p => p is { Name: "gone", Trouble: LiveDiffStore.Trouble.Failed }), "no repository, and no folder");
            Equal(await LiveDiffStore.CountIn(Path.Combine(top, "plain")), null, "not a repository");
        }
        finally
        {
            foreach (var f in new DirectoryInfo(top).EnumerateFiles("*", SearchOption.AllDirectories)) f.Attributes = FileAttributes.Normal;
            Directory.Delete(top, true);
        }
    }
}
