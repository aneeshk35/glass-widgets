using System.Globalization;

namespace GlassWidgets.Features.Accounts;

/// <summary>Usage parsers, the questions asked, the words shown and the account rules, all on made-up replies.</summary>
public sealed class AiLimitsSelfTest : SelfTest
{
    private static readonly DateTime Now = DateTime.UnixEpoch.AddSeconds(1_795_000_000);
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US"), De = CultureInfo.GetCultureInfo("de-DE");

    public override async Task Run()
    {
        Claude();
        Codex();
        Grok();
        GrokBot();
        Dates();
        Words();
        await Questions();
        Script();
        Logs();
        await Accounts();
        Signed();
    }

    private void Claude()
    {
        var w = UsageParsers.Claude(J.Parse("""
            {"five_hour":{"utilization":37.5,"resets_at":"2026-11-26T20:00:00.123456+00:00"},"seven_day":{"utilization":12,"resets_at":"2026-11-30T09:00:00Z"},
             "seven_day_oauth_apps":null,"seven_day_opus":null,"seven_day_sonnet":{"utilization":3,"resets_at":null},"extra_usage":{"utilization":null},"some_new_field":{"x":1}}
            """))!;
        Equal(w.Select(x => x.Id).ToArray(), ["five_hour", "seven_day", "seven_day_sonnet"], "claude: three windows");
        Equal(w[0].Used, 0.375, "claude: session");
        Check(Math.Abs((w[0].ResetsAt!.Value - new DateTime(2026, 11, 26, 20, 0, 0, DateTimeKind.Utc)).TotalSeconds - 0.123) < 0.01, "claude: microseconds in the reset time");
        Equal(w[1].ResetsAt, new DateTime(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc), "claude: plain reset time");
        Equal(w[2].ResetsAt, null, "claude: missing reset");
        Equal(UsageParsers.Claude(J.Parse("""{"five_hour":null,"seven_day":null}"""))?.Count, 0, "claude: all null is empty");
        Equal(UsageParsers.Claude(J.Parse("""{"five_hour":{"utilization":"40"},"seven_day":{"utilization":250}}"""))!.Select(x => x.Used).ToArray(), [1.0], "claude: text skipped, over 100 is full");
        Check(UsageParsers.Claude(J.Parse("""{"type":"error","error":{"type":"permission_error"}}""")) == null, "claude: error body");
        Check(UsageParsers.Claude(J.Parse("[]")) == null && UsageParsers.Claude(J.Parse("<html>Just a moment...</html>")) == null && UsageParsers.Claude(J.Parse("")) == null, "claude: not usage at all");
        var listed = UsageParsers.Claude(J.Parse("""
            {"five_hour":null,"seven_day":{"utilization":10},"limits":[{"kind":"session","percent":25},{"kind":"weekly_all","percent":99},
             {"kind":"weekly_scoped","percent":60,"scope":{"model":{"id":"x","display_name":"Opus"}}},{"kind":"weekly_scoped","percent":5,"scope":{"model":{"display_name":"All models"}}},{"kind":"other","percent":5},7]}
            """))!;
        Equal(listed.Select(x => x.Label).ToArray(), ["Weekly", "Session", "Weekly Opus"], "claude: the list only fills gaps");
        Equal(listed[0].Used, 0.1, "claude: the named weekly wins");

        var orgs = UsageParsers.ClaudeOrganizations(J.Parse("""
            [{"uuid":"11111111-2222-3333-4444-555555555555","capabilities":["api"]},
             {"uuid":"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee","capabilities":["chat","claude_max"],"rate_limit_tier":"default_claude_max_20x"},
             {"uuid":"../../evil","capabilities":["chat"]},{"name":"no uuid"},5,null]
            """))!;
        Equal(orgs.Select(o => o.Uuid[..8]).ToArray(), ["aaaaaaaa", "11111111"], "claude orgs: chat first, bad ids dropped");
        Equal(orgs[0].Plan, "Max plan", "claude orgs: plan");
        Check(UsageParsers.ClaudeOrganizations(J.Parse("""{"error":"x"}""")) == null, "claude orgs: error body");
    }

    private void Codex()
    {
        var c = UsageParsers.Codex(J.Parse("""
            {"plan_type":"plus","rate_limit":{"allowed":true,"primary_window":{"used_percent":42,"limit_window_seconds":18000,"reset_after_seconds":3600,"reset_at":1795003600},
             "secondary_window":{"used_percent":7.5,"limit_window_seconds":604800,"reset_after_seconds":86400}},"credits":{"has_credits":false,"unlimited":false},"new_thing":[1,2]}
            """), Now)!;
        Equal(c.Windows.Select(w => w.Label).ToArray(), ["Codex 5-hour", "Codex weekly"], "codex: labels");
        Equal(c.Windows.Select(w => w.Used).ToArray(), [0.42, 0.075], "codex: used");
        Equal(c.Windows[0].ResetsAt, Now.AddSeconds(3600), "codex: reset_at first");
        Equal(c.Windows[1].ResetsAt, Now.AddDays(1), "codex: reset_after_seconds next");
        Equal(c.Plan, "Plus plan", "codex: plan");
        var cli = UsageParsers.Codex(J.Parse("""{"rate_limits":{"primary":{"used_percent":100.0,"window_minutes":300,"resets_in_seconds":120},"secondary":null}}"""), Now)!;
        Check(cli.Windows is [{ Used: 1, Id: "codex_primary", Label: "Codex 5-hour" }] && cli.Windows[0].ResetsAt == Now.AddSeconds(120), "codex: the shape Codex writes");
        var free = UsageParsers.Codex(J.Parse("""{"plan_type":"free","rate_limit":null}"""), Now)!;
        Check(free.Windows.Count == 0 && free is { Plan: "Free plan", Note: null }, "codex: no meter is empty");
        Equal(UsageParsers.Codex(J.Parse("""{"plan_type":"enterprise","rate_limit":null,"credits":{"unlimited":true}}"""), Now)!.Note, "Unlimited", "codex: unlimited is said, not drawn as 0%");
        Check(UsageParsers.Codex(J.Parse("""{"plan_type":"<b>x</b>","rate_limit":{}}"""), Now)!.Plan == null, "codex: odd plan ignored");
        Check(UsageParsers.Codex(J.Parse("""{"detail":"Unauthorized"}"""), Now) == null, "codex: error body");
        Equal(UsageParsers.Codex(J.Parse("""{"rate_limit":{"primary_window":{"used_percent":true}}}"""), Now)!.Windows.Count, 0, "codex: true isn't a percentage");
        Equal(new[] { 18000.0, 604800, 259200, 5400, 60 }.Select(UsageParsers.WindowName).ToArray(), ["5-hour", "weekly", "3-day", "90-minute", "1-minute"], "window names");
    }

    private void Grok()
    {
        var g = UsageParsers.Grok(J.Parse("""{"windowSizeSeconds":7200,"remainingQueries":24,"totalQueries":25,"remainingTokens":80000}"""), "expert", Now);
        Check(g is { Remaining: 24, Total: 25, ResetsAt: null, Label: "Expert", Used: null }, "grok: counts");
        Equal(UsageParsers.Grok(J.Parse("""{"remainingQueries":0,"totalQueries":25,"waitTimeSeconds":600}"""), "fast", Now)!.ResetsAt, Now.AddSeconds(600), "grok: wait time");
        foreach (var bad in new[] { """{"remainingQueries":0,"totalQueries":0}""", """{"error":"unknown model"}""", "", """{"remainingQueries":-1,"totalQueries":5}""", """{"remainingQueries":900,"totalQueries":5}""", """{"remainingQueries":"4","totalQueries":5}""" })
            Check(UsageParsers.Grok(J.Parse(bad), "x", Now) == null, "grok: nothing made up from " + bad);
        Equal(UsageParsers.GrokModeName("grok-4-heavy"), "Grok 4 Heavy", "grok: mode name");
    }

    private void GrokBot()
    {
        UsageRead? Read(string json) => UsageParsers.GrokBot(J.Parse(json), Now);
        var bot = Read("""{"usagePercent":37.5,"nextResetTimestampUtc":"2026-12-30T08:00:00Z","hasNonZeroIncludedLimit":true,"grokPlanLabel":"SuperGrok Heavy"}""")!;
        Check(bot.Windows is [{ Used: 0.375, Label: "Weekly" }] && bot.Plan == "SuperGrok Heavy plan", "grok bot: weekly");
        Equal(bot.Windows[0].ResetsAt, new DateTime(2026, 12, 30, 8, 0, 0, DateTimeKind.Utc), "grok bot: reset");
        Equal(Read("""{"usagePercent":1,"grokPlanLabel":"Grok Bot Plan"}""")!.Plan, "Grok Bot Plan", "grok bot: plan isn't doubled");
        var trial = Read("""{"cursorPlanName":"free","sandTrialCredits":{"remainingCents":"250","totalCents":"1000"}}""")!;
        Check(trial.Windows is [{ Used: 0.75 }] && trial.Plan == "Free plan", "grok bot: credit sent as text");
        var pool = Read("""{"usagePercent":10,"usesPooledEnterpriseAllowance":true}""")!;
        Check(pool.Windows.Count == 0 && pool.Note == "Shared team allowance", "grok bot: a team's pool has no meter of its own");
        Equal(Read("""{"usagePercent":140}""")!.Windows[0].Used, 1.0, "grok bot: over the limit is full");
        Check(Read("""{"usagePercent":0,"includedLimitZero":true}""") is { Windows.Count: 0, Note: "No plan" }, "grok bot: no plan, no meter");
        Equal(Read("""{"usagePercent":20,"includedLimitZero":true,"sandTrialExpiresAt":"2999-01-01T00:00:00Z"}""")!.Windows[0].Label, "Trial", "grok bot: free trial");
        Check(Read("""{"usagePercent":20,"includedLimitZero":true,"sandTrialExpiresAt":"2020-01-01T00:00:00Z"}""")!.Windows.Count == 0, "grok bot: trial over");
        Check(Read("""{"error":"nope"}""") == null && Read("[]") == null && Read("{}") is { Windows.Count: 0 }, "grok bot: odd bodies");
    }

    private void Dates()
    {
        DateTime? D(string json) => UsageParsers.Date(J.Parse(json));
        Equal(D("1795000000"), Now, "date: seconds");
        Equal(D("1795000000000"), Now, "date: milliseconds");
        Equal(D("\"1795000000\""), Now, "date: number as text");
        Check(D("3600") == null && D("\"soon\"") == null && D("true") == null && D("\"\"") == null && D("1e300") == null, "date: not dates");
        Equal(D("\"2026-11-26T22:00:00+02:00\""), D("\"2026-11-26T20:00:00Z\""), "date: offset");
        Equal(new[] { "https://claude.ai/login?x=1", "https://claude.ai.sign-in.account-check.example.com/", "https://cl\u0430ude.ai/", "http://claude.ai/", "about:blank", null }.Select(AiSites.HostShown).ToArray(),
            ["claude.ai", "…n.account-check.example.com", "xn--clude-5ve.ai", null, null, null], "address: the end is what counts");
        Check(!UsageParsers.IsSafeId("abc/def-0000") && UsageParsers.IsSafeId("abcdef12-3456"), "ids");
    }

    private void Words()
    {
        var utc = TimeZoneInfo.Utc;
        // 2026-11-18 11:06:40 UTC
        string Say(UsageWindow w, DateTime? at = null, CultureInfo? c = null) => Usage.Describe(w, at ?? Now, c ?? Us, utc);
        var session = new UsageWindow("a", "Session", 0.62, ResetsAt: new DateTime(2026, 11, 18, 15, 40, 0, DateTimeKind.Utc));
        Equal(Say(session), "62% · resets 3:40 PM", "words: percent");
        Equal(Say(session, c: De), "62% · resets 15:40", "words: 24-hour clock");
        Equal(Say(session with { ResetsAt = session.ResetsAt!.Value.AddMinutes(20) }), "62% · resets 4 PM", "words: whole hour");
        Equal(Say(session with { ResetsAt = session.ResetsAt!.Value.AddMinutes(20) }, c: De), "62% · resets 16:00", "words: whole hour, 24-hour clock");
        Equal(Say(session with { ResetsAt = Now.AddDays(3) }), "62% · resets Sat", "words: this week");
        Equal(Say(session with { ResetsAt = Now.AddDays(20) }), "62% · resets Dec 8", "words: later");
        Equal(Say(session with { ResetsAt = null }), "62% used", "words: no reset time");
        Equal(Say(session with { Used = 1 }), "Limit hit · until 3:40 PM", "words: used up");
        Equal(Say(session with { Used = 1, ResetsAt = null }), "Limit hit", "words: used up, no time");
        Equal(Say(new("g", "Auto", null, 24, 25)), "24 of 25 left", "words: counts");
        Equal(Say(new("g", "Auto", null, 0, 25, Now.AddMinutes(10))), "Limit hit · until 11:16 AM", "words: counts used up");
        // Past the reset nobody has looked yet, so there's no number to give.
        Equal(Say(session, Now.AddHours(8)), "Just reset", "words: past the reset");
        Equal(Usage.Tightest([session, new("g", "Auto", null, 24, 25), new("u", "?", null)], Now)?.Id, "a", "the tightest window");
        Check(Usage.Tightest([new("u", "?", null)], Now) == null, "a window without numbers isn't one");
    }

    private async Task Questions()
    {
        async Task<CheckOutcome> Ask(AiSite site, Func<SiteRequest, SiteReply> answer) => await UsageClient.Check(site, r => Task.FromResult(answer(r)), Now);
        const string org = """[{"uuid":"aaaaaaaa-bbbb","capabilities":["chat","claude_pro"]},{"uuid":"cccccccc-dddd","capabilities":["chat"]}]""";
        var claude = await Ask(AiSite.Claude, r => r.Path == "/api/organizations" ? new(200, org) : r.Path.Contains("aaaaaaaa") ? new(200, """{"five_hour":null}""") : new(200, """{"five_hour":{"utilization":50}}"""));
        Check(claude is { Result: CheckResult.Ok, Windows.Count: 1, Plan: null, PlanKnown: true }, "claude: the organization that reports usage");
        Check(await Ask(AiSite.Claude, r => r.Path == "/api/organizations" ? new(200, org) : new(200, """{"five_hour":null}""")) is { Result: CheckResult.Ok, Windows.Count: 0, Plan: "Pro plan" }, "claude: nothing used yet");
        Check(await Ask(AiSite.Claude, r => r.Path == "/api/organizations" ? new(200, org) : new(500)) is { Result: CheckResult.Unreadable, Plan: "Pro plan" }, "claude: a failed usage call isn't \"no usage\"");
        Equal((await Ask(AiSite.Claude, _ => new(403, "{}"))).Result, CheckResult.SignedOut, "claude: signed out");
        Equal((await Ask(AiSite.Claude, _ => new(403, "<html>", Html: true, Blocked: true))).Result, CheckResult.Blocked, "claude: a bot check isn't signed out");
        Equal((await Ask(AiSite.Claude, _ => new(403, "<html>", Html: true))).Result, CheckResult.Failed, "claude: another page isn't signed out");
        Equal((await Ask(AiSite.Claude, _ => new(0))).Result, CheckResult.Failed, "claude: no connection");
        Equal((await Ask(AiSite.Claude, _ => new(429))).Result, CheckResult.Throttled, "claude: slow down");

        var paths = new List<string>();
        var chat = await Ask(AiSite.ChatGpt, r => { paths.Add(r.Path); return r.Path.Contains("wham") ? new(404) : new(200, """{"plan_type":"pro","rate_limits":{"primary":{"used_percent":5}}}"""); });
        Check(chat is { Result: CheckResult.Ok, Windows.Count: 1, Plan: "Pro plan" } && paths.Count == 2, "chatgpt: the older address");
        Equal((await Ask(AiSite.ChatGpt, _ => new(401, AtToken: true))).Result, CheckResult.SignedOut, "chatgpt: no session");
        Equal((await Ask(AiSite.ChatGpt, _ => new(401))).Result, CheckResult.Unreadable, "chatgpt: a session but no numbers");
        Check(await Ask(AiSite.ChatGpt, _ => new(403, "{}")) is { Result: CheckResult.Ok, Windows.Count: 0 }, "chatgpt: no Codex meter");
        Equal((await Ask(AiSite.ChatGpt, _ => new(200, "[]"))).Result, CheckResult.Unreadable, "chatgpt: unknown shape");

        var bodies = new List<string?>();
        var grok = await Ask(AiSite.Grok, r => { bodies.Add(r.Body); return r.Body!.Contains("heavy") ? new(403, "{}") : new(200, """{"remainingQueries":3,"totalQueries":10}"""); });
        Check(grok is { Result: CheckResult.Ok, Windows.Count: 3 } && bodies.Count == 4 && bodies[0] == """{"requestKind":"DEFAULT","modelName":"auto"}""", "grok: each mode");
        Equal((await Ask(AiSite.Grok, _ => new(403, """{"code":"unauthenticated"}"""))).Result, CheckResult.SignedOut, "grok: refused by name");
        Equal((await Ask(AiSite.Grok, _ => new(403, "denied"))).Result, CheckResult.Blocked, "grok: refused");
        Equal((await Ask(AiSite.Grok, _ => new(0))).Result, CheckResult.Failed, "grok: no connection");
        Equal((await Ask(AiSite.Grok, _ => new(200, "{}"))).Result, CheckResult.Unreadable, "grok: unknown shape");
        Equal((await Ask(AiSite.GrokBot, _ => new(401, "{}"))).Result, CheckResult.SignedOut, "grok bot: signed out");
        Check(await Ask(AiSite.GrokBot, r => new(200, r is { Method: "POST", Body: "{}" } ? """{"usagePercent":10,"cursorPlanName":"pro"}""" : "")) is { Result: CheckResult.Ok, Plan: "Pro plan" }, "grok bot: usage");
    }

    private void Script()
    {
        var s = UsageClient.Script(new SiteRequest("/a'\"</script>`${1}", "POST", "{\"x\":\"');alert(1)//\"}", "/t"));
        Check(!s.Contains("alert(1)//\"}") || s.Contains("\\u0022"), "script: the request goes in as JSON");
        Check(!s.Contains("</script>") && s.StartsWith("(async (q) =>") && s.EndsWith("})"), "script: one expression");
        Check(UsageClient.ReadReply("""{"status":200,"html":false,"blocked":true,"atToken":true,"body":"{}"}""") is { Status: 200, Blocked: true, AtToken: true, Html: false, Body: "{}" }, "reply: read back");
        Check(UsageClient.ReadReply(null).Status == 0 && UsageClient.ReadReply("[1]").Status == 0 && UsageClient.ReadReply("oops").Status == 0, "reply: anything else is no answer");
    }

    private void Logs()
    {
        static string Event(string at, double used, string extra = "\"window_minutes\":300,\"resets_at\":1795003600") =>
            $$$"""{"timestamp":"{{{at}}}","type":"event_msg","payload":{"type":"token_count","info":{},"rate_limits":{"primary":{"used_percent":{{{used.ToString(CultureInfo.InvariantCulture)}}},{{{extra}}} },"secondary":null} } }""";
        var newest = CodexLog.Newest([Event("2026-11-18T10:00:00Z", 10), "{\"type\":\"response_item\"}", Event("2026-11-18T11:00:00Z", 42), "{\"broken\":\"rate_limits\"", """{"type":"event_msg","payload":{"type":"token_count","rate_limits":null}}"""]);
        Check(newest is { Windows: [{ Used: 0.42, Id: "codex_primary", Label: "Codex 5-hour" }] } && newest.At == new DateTime(2026, 11, 18, 11, 0, 0, DateTimeKind.Utc), "codex files: the last limits win");
        Check(CodexLog.Newest(["{\"type\":\"response_item\",\"text\":\"\\\"rate_limits\\\"\"}"]) == null, "codex files: words in a chat aren't limits");

        var home = Path.Combine(AppPaths.Data, "codex-test");
        Check(CodexLog.Read(home, Now) == null, "codex files: not installed");
        var day = Directory.CreateDirectory(Path.Combine(home, "sessions", "2026", "11", "18")).FullName;
        Directory.CreateDirectory(Path.Combine(home, "sessions", "notes"));
        void Put(string name, string text, DateTime written) { var p = Path.Combine(day, name); File.WriteAllText(p, text); File.SetLastWriteTimeUtc(p, written); }
        Put("rollout-1.jsonl", new string('x', 300_000) + "\n" + Event("2026-11-18T10:00:00Z", 10) + "\n", Now.AddHours(-1));
        Put("rollout-2.jsonl", Event("2026-11-18T10:30:00Z", 20) + "\n{\"half", Now.AddMinutes(-30));
        Equal(CodexLog.Read(home, Now)?.Windows[0].Used, 0.2, "codex files: newest file");
        Check(CodexLog.Read(home, Now.AddHours(2)) == null, "codex files: numbers from before a reset are dropped");
        Put("rollout-3.jsonl", Event("2026-11-18T10:40:00Z", 30, "\"window_minutes\":300"), Now);
        Check(CodexLog.Read(home, Now) is { Windows.Count: 1 } && CodexLog.Read(home, Now.AddHours(9)) == null, "codex files: without a reset time they're only good for a while");
        // A running session's file is open, so Windows still shows the time it began.
        Put("rollout-4.jsonl", Event("2026-11-18T11:00:00Z", 90) + "\n", Now.AddHours(-3));
        for (var i = 5; i < 9; i++) Put($"rollout-0{i}.jsonl", Event("2026-11-18T10:50:00Z", 40) + "\n", Now.AddMinutes(-5));
        Equal(CodexLog.Read(home, Now)?.Windows[0].Used, 0.9, "codex files: a session that's still open counts");
        Directory.Delete(home, true);
    }

    private sealed class FakeSignIns : IAiSignIns
    {
        public bool Available { get; set; } = true;
        public bool SignedIn { get; set; } = true;
        public bool CanSignOut { get; set; } = true;
        public Func<AiSite, Task<CheckOutcome>> Answer { get; set; } = _ => Task.FromResult(CheckOutcome.Failed);
        public List<string> Asked { get; } = [];
        public Task<bool> SignIn(AiSite site, bool again) { lock (Asked) Asked.Add($"in {site.Id()}{(again ? " again" : "")}"); return Task.FromResult(SignedIn); }
        public Task Visiting { get; set; } = Task.CompletedTask;
        public Task Visit(AiSite site) => Visiting;
        public Action? WhileSigningOut { get; set; }
        public Task<bool> SignOut(AiSite site) { WhileSigningOut?.Invoke(); return Task.FromResult(CanSignOut); }
        public Task<CheckOutcome> Check(AiSite site) { lock (Asked) Asked.Add("check " + site.Id()); return Answer(site); }
    }

    private async Task Accounts()
    {
        var fake = new FakeSignIns();
        var store = new AiLimitsStore(false, fake);
        string Text(AiSite s, DateTime? at = null) => store.Line(s, at ?? DateTime.UtcNow, Us, TimeZoneInfo.Utc).Text;
        Check(store.Line(AiSite.Claude, Now) is { SignIn: true, Used: null, Text: "Sign in" }, "signed out: a button, no number");
        Equal(store.Glance(Now).Caption, "sign in for limits", "signed out: simple look");
        await store.Refresh();
        Equal(fake.Asked.Count, 0, "signed out: nobody is asked");

        fake.SignedIn = false;
        await store.SignIn(AiSite.Claude);
        Equal(store.Account(AiSite.Claude).State, AiAccountState.SignedOut, "window closed: still signed out");
        fake.SignedIn = true;
        store.Apply(AiSite.Claude, new(CheckResult.Ok, [new("five_hour", "Session", 0.4, ResetsAt: Now.AddHours(1))], "Pro plan", true), Now);
        Equal(Text(AiSite.Claude, Now), "40% · resets 12:06 PM", "after a good check");
        Equal(Text(AiSite.Claude, Now.AddMinutes(45)), "40% · 45m ago", "old numbers say so");
        Check(store.Account(AiSite.Claude).NextCheck == Now.AddMinutes(5), "next check in 5 minutes");
        store.Apply(AiSite.Claude, CheckOutcome.Failed, Now.AddMinutes(5));
        Equal(Text(AiSite.Claude, Now.AddMinutes(6)), "40% · resets 12:06 PM", "one failure keeps recent numbers");
        Equal(Text(AiSite.Claude, Now.AddMinutes(40)), "Couldn't connect", "but not for long");
        store.Apply(AiSite.Claude, CheckOutcome.Failed, Now.AddMinutes(7));
        Equal(store.Account(AiSite.Claude).NextCheck, Now.AddMinutes(11), "failures wait longer each time");
        for (var i = 0; i < 9; i++) store.Apply(AiSite.Claude, CheckOutcome.Blocked, Now);
        Equal(store.Account(AiSite.Claude).NextCheck, Now.AddHours(1), "but never more than an hour");
        Equal(Text(AiSite.Claude, Now.AddMinutes(40)), "Blocked · VPN?", "blocked is said");
        store.Apply(AiSite.Claude, CheckOutcome.Unreadable, Now);
        Equal(store.Account(AiSite.Claude).Plan, "Pro plan", "an unknown plan keeps the label");
        store.Apply(AiSite.Claude, new(CheckResult.Ok, [], null, true), Now);
        Check(store.Account(AiSite.Claude).Plan == null && Text(AiSite.Claude, Now) == "No usage yet", "a downgrade removes it");
        store.Apply(AiSite.ChatGpt, new(CheckResult.Ok, [], Note: "Unlimited"), Now);
        Equal(Text(AiSite.ChatGpt, Now), "Unlimited", "notes are shown");
        store.Apply(AiSite.ChatGpt, new(CheckResult.Ok, []), Now);
        Equal(Text(AiSite.ChatGpt, Now), "No usage meter", "no Codex meter");
        store.Apply(AiSite.ChatGpt, new(CheckResult.Ok, [new("codex_primary", "Codex 5-hour", 1, ResetsAt: Now.AddHours(1))]), Now);
        Check(store.Line(AiSite.ChatGpt, Now, Us, TimeZoneInfo.Utc) is { Text: "Codex limit hit · until 12:06 PM", Tone: LineTone.Strong, Used: 1 }, "used up");
        Check(store.Glance(Now) is { Value: "100", Unit: "%", Alert: true, Caption: "ChatGPT used" }, "simple look: the worst one");
        Equal(store.Glance(Now.AddHours(2)).Value, "", "simple look: a passed reset isn't a number");
        Equal(store.Glance(Now.AddMinutes(45)).Caption, "ChatGPT · 45m ago", "simple look: old numbers say so");
        Equal(Text(AiSite.ChatGpt, Now.AddMinutes(45)), "Codex limit hit · until 12:06 PM", "a limit with a time is still hit");
        store.Apply(AiSite.Grok, new(CheckResult.Ok, [new("grok_auto", "Auto", null, 0, 25)]), Now);
        Check(Text(AiSite.Grok, Now) == "Limit hit" && Text(AiSite.Grok, Now.AddHours(9)) == "Limit hit · 9h ago", "a limit without a time says how old it is");
        store.Apply(AiSite.Claude, CheckOutcome.SignedOut, Now);
        Check(store.Line(AiSite.Claude, Now) is { SignIn: true, Text: "Sign in again" }, "session over");
        Equal(new AiLimitsStore(false, fake).Account(AiSite.Claude).State, AiAccountState.SignInAgain, "remembered after a restart");
        Equal(new AiLimitsStore(false, fake).Account(AiSite.ChatGpt).State, AiAccountState.SignedIn, "sign-in remembered after a restart");
        fake.SignedIn = false;
        await store.SignIn(AiSite.Claude);
        Check(fake.Asked.Contains("in claude again"), "a dead sign-in is forgotten first");

        // Signing out while a check runs: its answer comes too late.
        store = new AiLimitsStore(false, fake);
        var slow = new TaskCompletionSource<CheckOutcome>();
        fake.Answer = s => s == AiSite.ChatGpt ? slow.Task : Task.FromResult(CheckOutcome.Throttled);
        store.Apply(AiSite.ChatGpt, CheckOutcome.Unreadable, Now.AddDays(-3000));
        var running = store.Refresh();
        Check(store.Account(AiSite.ChatGpt).Checking || store.Account(AiSite.Claude).Checking, "a check says it's running");
        for (var i = 0; i < 100 && !store.Account(AiSite.ChatGpt).Checking; i++) await Task.Delay(10);
        await store.SignOut(AiSite.ChatGpt);
        slow.SetResult(new(CheckResult.Ok, [new("codex_primary", "Codex", 0.5)]));
        await running;
        Check(store.Account(AiSite.ChatGpt) is { State: AiAccountState.SignedOut, Windows.Count: 0 }, "a late answer doesn't sign back in");

        // The person answers the site's check while one of ours, about to be turned away, is still running.
        store.Apply(AiSite.ChatGpt, CheckOutcome.Unreadable, Now.AddDays(-3000));
        var (late, visit, first) = (new TaskCompletionSource<CheckOutcome>(), new TaskCompletionSource(), true);
        fake.Answer = s => { if (s != AiSite.ChatGpt) return Task.FromResult(CheckOutcome.Throttled); if (!first) return Task.FromResult(new CheckOutcome(CheckResult.Ok, [])); first = false; return late.Task; };
        fake.Visiting = visit.Task;
        var visited = store.Visit(AiSite.ChatGpt);
        running = store.Refresh();
        for (var i = 0; i < 100 && !store.Account(AiSite.ChatGpt).Checking; i++) await Task.Delay(10);
        visit.SetResult();
        await visited;
        for (var i = 0; i < 100 && store.Account(AiSite.ChatGpt).Updated == null; i++) await Task.Delay(10);
        late.SetResult(CheckOutcome.Blocked);
        await running;
        Check(store.Account(AiSite.ChatGpt) is { Problem: null, Updated: not null, Checking: false }, "answering a site's check is followed by a fresh look");

        string? saved = null;
        fake.WhileSigningOut = () => saved = new AiLimitsStore(false, fake).Account(AiSite.Grok).State.ToString();
        store.Apply(AiSite.Grok, new(CheckResult.Ok, []), Now);
        await store.SignOut(AiSite.Grok);
        Check(saved == "SignInAgain" && new AiLimitsStore(false, fake).Account(AiSite.Grok).State == AiAccountState.SignedOut, "signed out is only saved once it's cleared");
        fake.CanSignOut = false;
        store.Apply(AiSite.Grok, new(CheckResult.Ok, []), Now);
        await store.SignOut(AiSite.Grok);
        Check(store.Message?.Contains("Grok") == true && store.Account(AiSite.Grok).State != AiAccountState.SignedOut, "a sign-in that couldn't be cleared is said");
        AiSites.SetShows(AiSite.Claude, false);
        Check(!store.Shown.Contains(AiSite.Claude) && store.Shown.Count == 3, "hidden services are left out");
        AiSites.SetShows(AiSite.Claude, true);
        Equal(store.Shown.Count, 4, "and come back");
    }

    /// <summary>Codex's own files beside the account.</summary>
    private void Signed()
    {
        var home = Path.Combine(AppPaths.Data, "codex-home");
        var day = Directory.CreateDirectory(Path.Combine(home, "sessions", "2026", "11", "18")).FullName;
        var now = DateTime.UtcNow;
        var line = $$$"""{"timestamp":"{{{now.AddHours(-2).ToString("O", CultureInfo.InvariantCulture)}}}","type":"event_msg","payload":{"type":"token_count","rate_limits":{"primary":{"used_percent":31,"window_minutes":300,"resets_at":{{{(long)(now.AddHours(2) - DateTime.UnixEpoch).TotalSeconds}}} } } } }""";
        File.WriteAllText(Path.Combine(day, "rollout-a.jsonl"), line + "\n");
        var store = new AiLimitsStore(false, null, home);
        store.Refresh().Wait();
        Check(store.Numbers(AiSite.ChatGpt, now) is { FromCodex: true, Windows.Count: 1 }, "codex files: used without a sign-in");
        Equal(store.Line(AiSite.ChatGpt, now).Text, "Codex 31% · 2h ago", "codex files: old numbers say so");
        store.Apply(AiSite.ChatGpt, new(CheckResult.Ok, []), now);
        Check(store.Numbers(AiSite.ChatGpt, now).FromCodex, "an empty account doesn't hide them");
        store.Apply(AiSite.ChatGpt, new(CheckResult.Ok, [new("codex_primary", "Codex", 0.5)]), now);
        Check(!store.Numbers(AiSite.ChatGpt, now).FromCodex, "a fresher account wins");
        Directory.Delete(home, true);
        var sample = new AiLimitsStore(true);
        Check(AiSites.All.All(s => sample.Line(s, DateTime.UtcNow).Used != null) && sample.Glance(DateTime.UtcNow).Value == "62", "sample data");
    }
}
