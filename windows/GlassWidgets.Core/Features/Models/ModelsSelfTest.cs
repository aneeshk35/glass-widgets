using System.Text;
using System.Text.Json;

namespace GlassWidgets.Features.Models;

// Checks the parsers and sums of this folder against made-up replies in each service's documented shape. No network, no
// keys, nothing from this PC.

internal static class ModelsTests
{
    public static DateTime At(string iso) => DateText.Parse(iso)!.Value;
    public static bool Near(double? got, double want, double within = 1e-9) => got is { } g && Math.Abs(g - want) <= within;
}

internal sealed class ModelsStatusSelfTest : SelfTest
{
    private static string Say(AiHealth h) => $"{h.Level} {h.Title ?? "-"}";
    private static string Summary(string json) => Say(AiStatusStore.Summary(J.Parse(json)));

    public override Task Run()
    {
        Equal(Summary("""{"status":{"indicator":"none","description":"All Systems Operational"},"components":[{"name":"API","status":"operational"}],"incidents":[]}"""), "Fine -", "status fine");
        Equal(Summary(""), "Unknown -", "status no reply");
        Equal(Summary("""{"hello":1}"""), "Unknown -", "status other shape");
        Equal(Summary("""{"status":"up"}"""), "Unknown -", "status as a word");
        Equal(Summary("""{"status":{"indicator":"purple"}}"""), "Unknown -", "status new indicator");
        Equal(Summary("""{"status":{"indicator":"none"},"components":[{"name":"Actions","status":"partial_outage"},{"name":"All","status":"major_outage","group":true}]}"""),
            "Issues Trouble with Actions", "component trouble under a calm headline");
        Equal(Summary("""{"status":{"indicator":"minor"},"components":[{"name":"A","status":"partial_outage"},{"name":"B","status":"major_outage"},{"name":"C","status":"degraded_performance"}]}"""),
            "Issues Trouble with A and 2 more", "several components");
        Equal(Summary("""
            {"status":{"indicator":"minor","description":"Partial"},"components":[],"incidents":[
            {"name":"Old","status":"resolved","impact":"critical","created_at":"2026-12-27T10:00:00Z"},
            {"name":"Slow","status":"investigating","impact":"minor","created_at":"2026-12-27T12:00:00Z"},
            {"name":"Down","status":"identified","impact":"major","created_at":"2026-12-27T11:00:00.123Z"}]}
            """), "Outage Down", "worst open incident");
        Equal(Summary("""{"status":{"indicator":"none"},"incidents":[{"name":"A","impact":"none","created_at":"2026-12-27T10:00:00Z"},{"name":"B","status":"monitoring","created_at":"2026-12-27T11:00:00Z"}]}"""), "Issues B", "newest of equals");
        Equal(Summary("""{"status":{"indicator":"major","description":"Partial System Outage"}}"""), "Outage Partial System Outage", "status without details");
        Equal(Summary("""{"status":{"indicator":"maintenance","description":"Maintenance"}}"""), "Maintenance Maintenance", "status maintenance");

        static string Item(string title, string state, string severity) =>
            $"<item><title>{title}</title><description><![CDATA[<h3>Status: {state}</h3>]]></description><category>{severity}</category><category>{state.ToLowerInvariant()}</category></item>";
        static string Read(string xml) => Say(AiStatusStore.ReadFeed(Encoding.UTF8.GetBytes(xml)));
        static string Feed(string items) => Read($"<?xml version=\"1.0\"?><rss version=\"2.0\"><channel><title>x</title>{items}</channel></rss>");
        Equal(Feed(""), "Fine -", "feed empty");
        Equal(Feed(Item("[Grok: iOS] Gone", "RESOLVED", "outage")), "Fine -", "feed all over");
        Equal(Feed(Item("[Grok API: Chat] Errors", "INVESTIGATING", "disruption") + Item("[Grok: Voice] Down", "MONITORING", "outage")), "Outage Down", "feed worst open one");
        Equal(Feed(Item("[Grok Build: Cloud Agents] Slow", "INVESTIGATING", "outage") + Item("[IDE] Slow", "INVESTIGATING", "outage")), "Fine -", "feed leaves Cursor's parts to Cursor");
        Equal(Feed(Item("[Ideas] Slow", "INVESTIGATING", "disruption")), "Issues Slow", "a part that only starts the same");
        Equal(Read("<html><body>Blocked</body></html>"), "Unknown -", "feed blocked page");
        Equal(Read("<rss><channel><item><title>cut"), "Unknown -", "feed cut short");
        Equal(Read(""), "Unknown -", "feed empty reply");
        Equal(Read("""<!DOCTYPE rss [<!ENTITY a SYSTEM "file:///etc/passwd">]><rss><channel><item><title>&a;</title></item></channel></rss>"""), "Unknown -", "feed never reads other files");

        var s = new AiStatusStore(true);
        var now = ModelsTests.At("2026-12-27T12:00:00Z");
        Equal(s.Line(now) + "|" + s.Glance(now).Caption, "Slow replies on several APIs|OpenAI issues", "sample");
        Dictionary<AiService, AiHealth> All(AiLevel l) => AiStatusStore.Everything.ToDictionary(x => x, _ => new AiHealth(l));
        s.Show(All(AiLevel.Fine), now);
        Equal(s.Line(now) + "|" + s.Glance(now).Caption, "All working|all working", "all fine");
        s.Show(All(AiLevel.Unknown), now.AddMinutes(9));
        Equal(s.Line(now.AddMinutes(9)) + "|" + s.Glance(now).Caption, "Couldn't check. Last reply 9m ago.|couldn't check", "nobody replied isn't all fine");
        var some = All(AiLevel.Fine);
        some[AiService.Grok] = AiHealth.Unknown;
        s.Show(some, now);
        Equal(s.Line(now) + "|" + s.Glance(now).Caption, "The others are working|1 didn't reply", "one didn't reply");
        some[AiService.Cursor] = new(AiLevel.Maintenance);
        s.Show(some, now);
        Equal(s.Line(now), "1 didn't reply", "upkeep isn't working");
        some[AiService.Cursor] = new(AiLevel.Fine);
        some[AiService.Grok] = new(AiLevel.Outage);
        some[AiService.Claude] = new(AiLevel.Issues, "Slow");
        s.Show(some, now);
        Equal(s.Line(now) + "|" + s.Glance(now).Caption + "|" + s.Glance(now).Alert, "Grok reports trouble|2 have trouble|True", "worst first");
        s.Show([], now);
        Equal(s.Line(now) + "|" + s.Glance(now).Caption, "Checking|checking", "before the first check");
        foreach (var x in AiStatusStore.Everything) s.SetShown(x, false);
        Equal(s.Services, [AiService.GitHub], "one always stays on");
        s.SetShown(AiService.Claude, true);
        Equal(s.Services, [AiService.Claude, AiService.GitHub], "turned back on, in order");
        return Task.CompletedTask;
    }
}

internal sealed class ModelsBillsSelfTest : SelfTest
{
    private static double? Cost(BillOutcome o) => (o as BillOutcome.Cost)?.Dollars;
    private static readonly BillOutcome Odd = new BillOutcome.Failed(ModelsProblem.Unexpected), NotYet = new BillOutcome.NotYet();
    private void Near(double? got, double want, string what, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => Check(ModelsTests.Near(got, want), $"{what}: got {got}, want {want}", line);

    public override Task Run()
    {
        Near(Cost(ProviderBillsStore.AnthropicCost(J.Parse("""{"data":[{"cost":{"currency":"USD","amount":"41280.000000"}}],"data_refreshed_at":"2026-12-27T10:00:00Z"}"""))), 412.8, "Anthropic cents");
        Equal(ProviderBillsStore.AnthropicCost(J.Parse("""{"data":[],"data_refreshed_at":null}""")), NotYet, "Anthropic nothing counted yet");
        Near(Cost(ProviderBillsStore.AnthropicCost(J.Parse("""{"data":[],"data_refreshed_at":"2026-12-27T10:00:00Z"}"""))), 0, "Anthropic a real zero");
        Equal(ProviderBillsStore.AnthropicCost(J.Parse("""{"data":[{"cost":{}}]}""")), Odd, "Anthropic amount missing isn't zero");
        Equal(ProviderBillsStore.AnthropicCost(J.Parse("""{"data":[{"cost":{"amount":"NaN"}}]}""")), Odd, "Anthropic not a number");
        Equal(ProviderBillsStore.AnthropicCost(J.Parse("[]")), Odd, "Anthropic other shape");
        DateTime first = ModelsTests.At("2026-12-01T09:00:00Z"), second = ModelsTests.At("2026-12-02T09:00:00Z");
        Near(Cost(ProviderBillsStore.AnthropicReport(J.Parse("""{"data":[{"results":[{"amount":"123.45"},{"amount":"76.55"}]},{"results":[]}]}"""), second)), 2, "Anthropic older report");
        Near(Cost(ProviderBillsStore.AnthropicReport(J.Parse("""{"data":[{"results":[]}]}"""), second)), 0, "Anthropic older report, a real zero");
        Equal(ProviderBillsStore.AnthropicReport(J.Parse("""{"data":[{"results":[]}]}"""), first), NotYet, "Anthropic older report on the 1st");
        Equal(ProviderBillsStore.AnthropicReport(J.Parse("""{"data":[{"results":[{"amount":"123.45"},{"amount":null}]}]}"""), second), Odd, "Anthropic older report, half an answer");
        Equal(ProviderBillsStore.OpenRouterActivity(J.Parse("""{"data":[{"date":"2026-12-01","usage":0.5},{"date":"2026-12-02"}]}"""), second), Odd, "OpenRouter account, half an answer");
        Near(ProviderBillsStore.OpenAICosts(J.Parse("""{"data":[{"results":[{"amount":{"value":0.054,"currency":"usd"}}]},{"results":[]},{"results":[{"amount":{"value":"1.946","currency":"usd"}}]}]}""")), 2, "OpenAI dollars");
        Equal(ProviderBillsStore.OpenAICosts(J.Parse("""{"data":[{"results":[{"amount":{"value":5,"currency":"eur"}}]}]}""")), null, "OpenAI other currency");
        Near(Cost(ProviderBillsStore.OpenRouterKey(J.Parse("""{"usage":25.5,"usage_monthly":7.25,"byok_usage_monthly":17}"""))), 7.25, "OpenRouter key month");
        Near(Cost(ProviderBillsStore.OpenRouterActivity(J.Parse("""{"data":[{"date":"2026-11-30","usage":9},{"date":"2026-12-01","usage":0.5},{"date":"2026-12-02","usage":0.25}]}"""), second)), 0.75, "OpenRouter account month");
        Equal(ProviderBillsStore.OpenRouterActivity(J.Parse("""{"data":[{"date":"2026-11-30","usage":9}]}"""), first), NotYet, "OpenRouter account on the 1st");
        Near(Cost(ProviderBillsStore.XaiUsage(J.Parse("""{"timeSeries":[{"group":[],"dataPoints":[{"values":[0.75]},{"values":[0]},{"values":[1.25]}]}],"limitReached":false}"""))), 2, "xAI dollars");
        Near(Cost(ProviderBillsStore.XaiUsage(J.Parse("""{"limitReached":false}"""))), 0, "xAI nothing used");
        Equal(ProviderBillsStore.XaiUsage(J.Parse("""{"message":"hm"}""")), Odd, "xAI other shape isn't zero");
        Equal(ProviderBillsStore.XaiUsage(default), Odd, "xAI no JSON");
        Equal(new[] { "../keys", "65c1e471-205f", "", null, "a b", "é" }.Select(ProviderBillsStore.XaiTeam), [null, "65c1e471-205f", null, null, null, null], "xAI team ID");
        Equal(new[] { "200", "200,50", "1,000", "1,000.25", " $75 ", "", "none", "-5", "0", "1e400" }.Select(ProviderBillsStore.ParseBudget), [200, 200.5, 1000, 1000.25, 75, null, null, null, null, null], "typed budgets");
        Equal(new[] { 74.12, 200, 412.8, 12_345, 0.5 }.Select(ProviderBillsStore.Money), ["$74.12", "$200", "$413", "$12.3k", "$0.50"], "short money");

        var now = ModelsTests.At("2026-12-05T12:00:00Z");
        Dictionary<string, Dictionary<string, double>> history = new() { ["a"] = new() { ["2026-11-29"] = 90, ["2026-11-30"] = 100, ["2026-12-01"] = 4, ["2026-12-03"] = 10, ["2026-12-05"] = 12 } };
        Equal(ProviderBillsStore.Daily(history, now), [10, 4, 3, 3, 1, 1], "daily spending across a month and gaps");
        Equal(ProviderBillsStore.Daily(new Dictionary<string, Dictionary<string, double>> { ["a"] = new() { ["2026-12-05"] = 12 } }, now), [], "daily spending needs more than one reading");

        Merging();
        var sample = new ProviderBillsStore(true);
        Check(ProviderBillsStore.Daily(sample.State.History, DateTime.UtcNow) is { Count: 14 } d && d.All(v => v is > 0 and < 20), "the sample's bars look right on any day");

        // What's saved can be read back.
        var state = ProviderBillsStore.Merge(BillsState.Empty, new Dictionary<BillProvider, BillOutcome> { [BillProvider.Xai] = new BillOutcome.Cost(3, "x"), [BillProvider.OpenAI] = Odd }, new Dictionary<BillProvider, string> { [BillProvider.Xai] = "t" }, now);
        var text = JsonSerializer.Serialize(state);
        Equal(JsonSerializer.Serialize(JsonSerializer.Deserialize<BillsState>(text)), text, "saved state");
        Check(text.Contains("\"Xai\"") && text.Contains("\"Unexpected\""), "names, not numbers, are saved");

        // Read back at launch, but only while it's still the same month.
        Prefs.Set("feature.providerBills.state", state with { Month = ModelsCalendar.Month(DateTime.UtcNow) });
        var back = new ProviderBillsStore(false);
        Equal($"{back.Loaded} {back.Total}", "True 3", "kept costs");
        Prefs.Set("feature.providerBills.state", state with { Month = "2001-01" });
        back = new ProviderBillsStore(false);
        Equal($"{back.Loaded} {back.Rows.Count} {back.State.Accounts.Count}", "False 0 1", "last month's costs are left out");
        Prefs.Remove("feature.providerBills.state");

        Equal(ModelsCalendar.Iso(ModelsCalendar.MonthStart(now)), "2026-12-01T00:00:00Z", "month start in UTC");
        Equal(ModelsKeys.Account(new() { ["key"] = "abc" }), "ba7816bf8f01cfea", "account mark");
        Equal(ModelsKeys.Account(new() { ["key"] = "" }) ?? ModelsKeys.Account(null), null, "no account mark");
        Equal(ModelsJson.Url("https://x.test/a", ("q", "a+b c&d=é")), "https://x.test/a?q=a%2Bb%20c%26d%3D%C3%A9", "address with a query");
        return Task.CompletedTask;
    }

    private void Merging()
    {
        var store = new ProviderBillsStore(true);
        var fine = ModelsTests.At("2026-12-20T12:00:00Z");
        var state = BillsState.Empty;
        void Apply(DateTime at, BillOutcome anthropic, BillOutcome router, string routerAccount = "o")
        {
            state = ProviderBillsStore.Merge(state, new Dictionary<BillProvider, BillOutcome> { [BillProvider.Anthropic] = anthropic, [BillProvider.OpenRouter] = router },
                new Dictionary<BillProvider, string> { [BillProvider.Anthropic] = "a", [BillProvider.OpenRouter] = routerAccount }, at);
            store.Show(state);
        }
        string Say(DateTime at) => $"{store.Glance(at).Caption} {store.Pace(at) == null}";

        store.SetBudget(new BillBudget(200));
        Apply(fine, new BillOutcome.Failed(ModelsProblem.Rejected), new BillOutcome.Cost(12));
        Equal(Say(fine), "without Anthropic True", "budget doesn't hide a missing provider");
        Apply(fine, new BillOutcome.Cost(40), new BillOutcome.Cost(12));
        Equal(Say(fine), "of $200 this month False", "budget with every provider");
        Check(ModelsTests.Near(store.Pace(fine), 52 / (19.5 / 31), 1e-6), "pace");
        var later = fine.AddDays(3);
        Apply(later, new BillOutcome.Failed(ModelsProblem.Offline), new BillOutcome.Cost(13));
        Equal(Say(later), "Anthropic is 3d old True", "budget doesn't hide an old number");
        Equal(ProviderBillsStore.Detail(store.Rows[0], later), "3d old", "an old row says so");
        Equal(store.Interval, TimeSpan.FromMinutes(5), "sooner again when offline");
        Apply(later, new BillOutcome.Failed(ModelsProblem.Offline), new BillOutcome.Cost(900), "other");
        Equal($"{state.History["OpenRouter"].Count} {state.History["Anthropic"].Count}", "1 1", "another account starts a new history");
        Check(store.OverBudget && store.Glance(later).Alert && store.Glance(later).Caption == "of $200 this month", "over the budget");
        Apply(later, new BillOutcome.Failed(ModelsProblem.Offline), new BillOutcome.Failed(ModelsProblem.Offline), "third");
        Equal(store.Rows[1].Cost, null, "another account's cost isn't shown");
        var january = ModelsTests.At("2027-01-01T00:10:00Z");
        Apply(january, new BillOutcome.NotYet(), new BillOutcome.Failed(ModelsProblem.Offline), "third");
        Equal($"{store.Total == null} {store.Glance(january).Caption} {ProviderBillsStore.Value(store.Rows[0])}", "True couldn't check not yet", "last month's cost isn't this month's");
        store.Show(ProviderBillsStore.Merge(state, new Dictionary<BillProvider, BillOutcome>(), new Dictionary<BillProvider, string>(), january));
        Equal(store.Glance(january).Caption, "add an API key", "no keys");
    }
}

internal sealed class ModelsCreditsSelfTest : SelfTest
{
    private static double? Left(CreditOutcome o) => o.Balance?.Dollars;
    private static readonly DateTime Start = ModelsTests.At("2026-12-20T00:00:00Z");
    private static DateTime H(double hours) => Start.AddHours(hours);
    private static CreditReading R(double hours, double dollars, double? spent = null) => new(H(hours), dollars, spent);
    private void Near(double? got, double want, string what, double within = 1e-9, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => Check(ModelsTests.Near(got, want, within), $"{what}: got {got}, want {want}", line);

    public override Task Run()
    {
        Near(Left(CreditsLeftStore.OpenRouter(J.Parse("""{"data":{"total_credits":100.5,"total_usage":25.75}}"""))), 74.75, "OpenRouter balance");
        Equal(CreditsLeftStore.OpenRouter(J.Parse("""{"data":{"total_credits":100.5}}""")), CreditOutcome.Failed(ModelsProblem.Unexpected), "OpenRouter half an answer");
        var books = J.Parse("""{"changes":[{"changeOrigin":"PURCHASE","amount":{"val":"-5000"}}],"total":{"val":"-5000"}}""");
        var preview = J.Parse("""{"coreInvoice":{"prepaidCredits":{"val":"-5000"},"prepaidCreditsUsed":{"val":"1200"}},"billingCycle":{"year":2026,"month":12}}""");
        var booked = J.Parse("""{"changes":[{"changeOrigin":"SPEND","spendBpKeyYear":2026,"spendBpKeyMonth":12,"amount":{"val":"1200"}}],"total":{"val":"-3800"}}""");
        Near(Left(CreditsLeftStore.Xai(books, J.Parse("{}"))), 50, "xAI cents, credit is negative");
        Near(Left(CreditsLeftStore.Xai(books, preview)), 38, "xAI this month's use taken off");
        Near(Left(CreditsLeftStore.Xai(booked, preview)), 38, "xAI use already booked");
        Equal(CreditsLeftStore.Runpod(J.Parse("""{"balanceAmount":42.18,"billingMode":"POSTPAID"}"""), J.Parse("""{"spendRate":{"limit":80,"current":0.5}}""")),
            new CreditOutcome(new CreditBalance(42.18, null, 0.5, true)), "Runpod");
        Equal(CreditsLeftStore.Runpod(J.Parse("""{"balanceAmount":"7"}"""), default), new CreditOutcome(new CreditBalance(7)), "Runpod without its limits");
        Near(Left(CreditsLeftStore.HuggingFace(J.Parse("""{"balanceUsd":9.5,"billingMode":"prepaid","balances":[]}"""))), 9.5, "Hugging Face");

        Near(CreditsLeftStore.Burn([R(0, 50), R(24, 46), R(30, 96), R(48, 90)], H(48)), 5, "burn ignores top-ups");
        Near(CreditsLeftStore.Burn([R(0, 50, 100), R(48, 90, 110)], H(48)), 5, "burn from a running total");
        Equal(CreditsLeftStore.Burn([R(0, 50), R(3, 40)], H(3)) ?? CreditsLeftStore.Burn([], H(0)), null, "burn needs half a day");
        List<CreditReading> list = [];
        for (var i = 0; i < 200; i++) list = CreditsLeftStore.Adding(R(i * 0.25, 100 - i * 0.1), list);
        Check(list.Count < 25, "readings are thinned");
        Near(list[^1].Dollars, 80.1, "newest reading kept");
        Near(CreditsLeftStore.Burn(list, H(49.75)), 9.6, "burn after thinning", 0.01);
        Equal(CreditsLeftStore.Adding(R(20, 400, 5), [R(0, 50, 20), R(15, 48, 22)]).Count, 1, "less spent than before is another account");

        var state = CreditsState.Empty;
        CreditRow Apply(double hours, CreditOutcome o, string account)
        {
            state = CreditsLeftStore.Merge(state, new Dictionary<CreditProvider, CreditOutcome> { [CreditProvider.OpenRouter] = o }, new Dictionary<CreditProvider, string> { [CreditProvider.OpenRouter] = account }, H(hours));
            return state.Rows[0];
        }
        Apply(0, new(new CreditBalance(30, 20)), "home");
        Near(Apply(24, new(new CreditBalance(26, 24)), "home").PerDay, 4, "same account keeps its pace");
        var store = new CreditsLeftStore(true);
        store.Show(state);
        Equal($"{store.Glance(H(24)).Value} {store.Glance(H(24)).Caption}", "$26.00 about 6 days left", "one provider");
        var failed = Apply(27, CreditOutcome.Failed(ModelsProblem.Offline), "home");
        store.Show(state);
        Equal($"{store.Glance(H(27)).Caption}|{CreditsLeftStore.Line(failed, H(27))}|{store.Footer(H(27))}", "3h old|From 3h ago, no reply|OpenRouter is from 3h ago", "an old balance says so");
        var text = JsonSerializer.Serialize(state);
        Equal(JsonSerializer.Serialize(JsonSerializer.Deserialize<CreditsState>(text)), text, "saved state");
        var moved = Apply(28, new(new CreditBalance(400, 1000)), "work");
        Equal($"{moved.PerDay == null} {moved.Low(5)}", "True False", "another account's spending isn't a burn rate");
        Equal(Apply(29, CreditOutcome.Failed(ModelsProblem.Offline), "third").Dollars, null, "another account's balance isn't shown");
        store.Show(state);
        Equal($"{store.Glance(H(29)).Caption}|{store.Footer(H(29))}", "couldn't check|Couldn't check any balance", "no balance to show");

        CreditRow low = new(CreditProvider.Xai, 20, 10), idle = new(CreditProvider.Xai, 20, 0), owed = new(CreditProvider.Runpod, 0, Invoiced: true);
        Equal(new[] { low.Low(5), idle.Low(5), idle.Low(25), owed.Low(5) }, [true, false, true, false], "low balance");
        Equal(new[] { low, idle, owed, low with { PerDay = null }, low with { Dollars = -1 }, low with { PerDay = 15 }, low with { PerDay = 40 }, low with { PerDay = 0.01 } }.Select(CreditsLeftStore.Outlook),
            ["about 2 days left", "not being spent", "billed monthly", "learning your pace", "used up", "about a day left", "less than a day left", "over a year left"], "outlook");
        store.Show(CreditsState.Empty with { Rows = [owed, idle, low, new(CreditProvider.HuggingFace, Problem: ModelsProblem.Rejected)] });
        Equal($"{store.Glance(H(0)).Caption} {store.Glance(H(0)).Alert}", "xAI is low True", "the tightest one first");
        Equal(new[] { -0.001, -3.5, 12_000 }.Select(CreditsLeftStore.Money), ["$0.00", "-$3.50", "$12.0k"], "money");
        return Task.CompletedTask;
    }
}

internal sealed class ModelsCatalogSelfTest : SelfTest
{
    public override Task Run()
    {
        var list = ModelsCatalog.Parse(J.Parse("""
            {"data":[
            {"id":"a/one","name":"Acme: One","created":1798000000,"context_length":1048576,"expiration_date":null,"pricing":{"prompt":"0.0000003","completion":"0.0000012","overrides":[{"min_prompt_tokens":200000,"prompt":"0.0000006","completion":"0.0000024"}]}},
            {"id":"a/one:batch","name":"Acme: One (batch)","created":1798000000,"context_length":1048576,"pricing":{"prompt":"0.00000015","completion":"0.0000006"}},
            {"id":"~a/latest","name":"Acme: Latest","created":1798000001,"context_length":1,"pricing":{"prompt":"1","completion":"1"}},
            {"id":"r/auto","name":"Router","created":1798000002,"context_length":1,"pricing":{"prompt":"-1","completion":"-1"}},
            {"id":"a/two","name":"Two","created":1798000003,"context_length":200000,"expiration_date":"2027-01-08","pricing":{"prompt":"0","completion":"0","request":"0.1"}},
            {"id":"a/broken","name":"Acme: Broken","pricing":{"prompt":"0","completion":"0"}}, 7, null,
            {"id":"a/night","name":"Acme: Night","created":1690000000,"context_length":8000,"pricing":{"prompt":"0.00000015","completion":"0.0000006","overrides":[{"utc_start":1500,"utc_end":100,"prompt":"0.000000075","completion":"0.0000003"}]}},
            {"id":"a/old","name":"Acme: Old","created":1700000000,"context_length":8000,"expiration_date":"2026-12-20","pricing":{"prompt":"0.00004","completion":"0.0002"}}]}
            """));
        Equal(list.Select(m => m.Id), ["a/two", "a/one", "a/old", "a/night"], "model list keeps real models, newest first");
        Equal(ModelsCatalog.Parse(J.Parse("""{"error":"x"}""")).Count + ModelsCatalog.Parse(default).Count, 0, "model list other shape");
        if (list.Count != 4) return Task.CompletedTask;
        Equal(list[0].Maker + " " + list[0].PriceText, "Acme $0.10 each", "maker from its other models, price per request");
        Equal($"{list[3].Varies} {list[1].Varies} {list[3].Tiers.Count}", "True False 0", "price that changes by the hour");
        Equal(list[1].PriceText + " " + ModelsPrice.Context(list[1].Context), "$0.30 / $1.20 1M", "price text");
        Check(ModelsTests.Near(list[1].InputCost(100_000), 0.03) && ModelsTests.Near(list[1].InputCost(200_000), 0.12), "a long prompt costs more");
        var now = ModelsTests.At("2026-12-27T23:30:00Z");
        Equal(ModelBoardStore.Retiring(list, now).Select(m => $"{m.Id} {m.DaysLeft(now)}"), ["a/two 12"], "retiring list");
        Equal(new[] { 0, 4, 0.3, 0.035, 0.07, 0.0002, 2.5 }.Select(ModelsPrice.Text), ["$0", "$4", "$0.30", "$0.035", "$0.07", "$0.0002", "$2.50"], "prices");
        Equal(new[] { 0, 0.00001, 0.0004, 0.0496, 1.236, 250 }.Select(ModelsPrice.Cost), ["$0", "<$0.0001", "$0.0004", "$0.050", "$1.24", "$250"], "costs");
        Equal(new long[] { 512, 8000, 200_000, 1_000_000, 1_150_000, 10_000_000 }.Select(ModelsPrice.Context), ["512", "8k", "200k", "1M", "1.1M", "10M"], "contexts");

        var saved = ModelsCatalog.Read(ModelsCatalog.Write(new(now, list)));
        Equal(saved == null ? "" : $"{saved.At == now} {saved.Models[1].Tiers.Count} {saved.Models[0].Expires} {saved.Models[3].Varies} {saved.Models[1].Created.Kind}", "True 1 2027-01-08 True Utc", "saved list");
        Check(ModelsCatalog.Read("{}"u8.ToArray()) == null && ModelsCatalog.Read("not json"u8.ToArray()) == null && ModelsCatalog.Read("""{"At":"2026-12-27T10:00:00Z","Models":[{}]}"""u8.ToArray()) == null, "a broken saved list is ignored");

        var board = new ModelBoardStore(true);
        Equal($"{board.NewCount} {board.Glance(DateTime.UtcNow).Value} {board.Glance(DateTime.UtcNow).Caption}", "3 3 new models", "board sample");
        Equal(ModelBoardStore.Retiring(board.Shown, DateTime.UtcNow).Select(m => m.Name), ["Codestral 2508", "GPT-4.1 Mini"], "board sample retiring");
        board.SetMaker("MoonshotAI", true);
        Equal(board.Glance(DateTime.UtcNow).Caption, "Kimi K3.2 Flash", "one new model is named");
        board.SetMakers(["Mistral"]);
        Equal(board.Glance(DateTime.UtcNow).Caption, "Codestral 2508", "nothing new");
        board.SetMakers(["Nobody"]);
        Equal($"{board.Glance(DateTime.UtcNow).Caption} {board.AllMakers.Any(m => m.Name == "Nobody")}", "none from your makers True", "a picked maker that's gone can still be unpicked");
        Equal(board.AllMakers[0].Name, "Anthropic", "biggest maker first");
        return Task.CompletedTask;
    }
}

internal sealed class ModelsLocalSelfTest : SelfTest
{
    public override Task Run()
    {
        var now = ModelsTests.At("2026-12-27T12:00:00Z");
        var ps = LocalModelsStore.ReadOllama(J.Parse("""{"models":[{"name":"gemma4:latest","size":6591830464,"size_vram":1,"expires_at":"2026-12-27T13:04:00.93355123+01:00"},{"name":"q:2b","size":10,"expires_at":"2318-04-08T10:00:00.1-07:00"},{"size":3},{"model":"m"}]}"""), now) ?? [];
        Equal(ps.Select(m => $"{m.Name} {m.Handle} {m.Stays} {LocalModelsStore.Remaining(m, now) ?? "-"}"), ["gemma4 gemma4:latest False 4m left", "q:2b q:2b True stays", "m m False -"], "Ollama");
        Equal(LocalModelsStore.ReadOllama(J.Parse("""{"error":"x"}"""), now), null, "Ollama other shape");
        Equal(LocalModelsStore.ReadOllama(J.Parse("""{"models":[]}"""), now)?.Count, 0, "Ollama with nothing loaded");
        var lm = LocalModelsStore.ReadLmStudio(J.Parse("""{"models":[{"key":"g","display_name":"Gemma","size_bytes":5,"loaded_instances":[{"id":"g:1"},{"id":"g:2"}]},{"key":"d","display_name":"D","size_bytes":9,"loaded_instances":[]}]}""")) ?? [];
        Equal(lm.Select(m => $"{m.Name} {m.Handle}"), ["Gemma g:1", "Gemma g:2"], "LM Studio");
        Check(LocalModelsStore.ReadLmStudio(J.Parse("""{"detail":"Not Found"}""")) == null && LocalModelsStore.ReadLmStudio(J.Parse("""{"models":[{"id":"x"}]}""")) == null, "another program on LM Studio's port");

        LocalModel Until(double s) => new(LocalApp.Ollama, "x", "x", 1, now.AddSeconds(s));
        Equal(new[] { -5, 0, 42.9, 61, 3569, 3590, 7300 }.Select(s => LocalModelsStore.Remaining(Until(s), now)), ["leaving", "leaving", "42s left", "1m left", "59m left", "1h left", "2h left"], "time left");
        Equal(new[] { 0, 5_300_000_000, 9_960_000_000, 24_400_000_000 }.Select(LocalModelsStore.Gigabytes), ["0.0", "5.3", "10", "24"], "sizes");
        Equal(new[] { "11435", " 80 ", "0", "70000", "x", "-1", "" }.Select(t => LocalModelsStore.Port(t, 7)), [11435, 80, 7, 7, 7, 7, 7], "typed ports");

        var local = Path.Combine("L", "Local");
        var old = Path.Combine(local, "LM-Studio", "LM Studio.exe");
        Equal($"{LocalModelsStore.ProgramOf(LocalApp.LmStudio, local, "P", p => p == old) == old} {LocalModelsStore.ProgramOf(LocalApp.Ollama, local, "P", _ => false) == null}", "True True", "where the programs are");

        var s = new LocalModelsStore(true);
        Equal($"{s.Glance(now).Value} {s.Glance(now).Unit} {s.Glance(now).Caption}", "13 GB 2 models loaded", "sample");
        string With(LocalAppState a, LocalAppState b) { s.Show((a, []), (b, []), []); return s.Glance(now).Caption; }
        Equal(new[] { With(LocalAppState.Running, LocalAppState.NotInstalled), With(LocalAppState.NotRunning, LocalAppState.NotInstalled), With(LocalAppState.NotInstalled, LocalAppState.Refused), With(LocalAppState.NotInstalled, LocalAppState.NotInstalled) },
            ["nothing loaded", "Ollama is off", "LM Studio is locked", "no local models"], "states");
        return Task.CompletedTask;
    }
}

internal sealed class ModelsPulseSelfTest : SelfTest
{
    private static List<JsonElement> Rows(string json) => [.. J.Parse(json).Get("data").Items];

    public override Task Run()
    {
        var now = ModelsTests.At("2026-12-27T12:00:30Z");
        var hour = LlmPulseStore.ReadHour(Rows("""{"data":[{"count_count":"1200","sum_totalCost":3.5,"p50_latency":1240,"p95_latency":"4800"}]}"""),
            Rows("""{"data":[{"time_dimension":"2026-12-27T11:01:00.000Z","level":"DEFAULT","count_count":"700"},{"time_dimension":"2026-12-27 11:59:00","level":"ERROR","count_count":12},{"time_dimension":"2026-12-27T11:59:00Z","level":"DEFAULT","count_count":488}]}"""), now);
        Equal($"{hour?.Requests} {hour?.Errors} {LlmPulseStore.Seconds(hour?.P50)} {LlmPulseStore.Seconds(hour?.P95)} {LlmPulseStore.Rate(hour?.ErrorRate ?? -1)}", "1200 12 1.2s 4.8s 1.0%", "Langfuse hour");
        Equal(hour?.Line, [700, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 500], "Langfuse five minute steps");
        Equal(LlmPulseStore.ReadHour([], [], now)?.Requests, 0, "Langfuse quiet hour");
        Equal(LlmPulseStore.ReadHour(Rows("""{"data":[{"count":3}]}"""), [], now), null, "Langfuse other shape");
        Equal(LlmPulseStore.ReadHour([], Rows("""{"data":[{"count_count":3}]}"""), now), null, "Langfuse answers that disagree");
        Equal(LlmPulseStore.ReadHour(Rows("""{"data":[{"count_count":2,"p50_latency":null}]}"""), Rows("""{"data":[{"level":"error","count_count":5}]}"""), now) is { Errors: 2, P50: null }, true, "Langfuse without latencies");

        static string Server(string s) => Secrets.Server(s, "cloud.langfuse.com") ?? "null";
        Equal(new[] { "", "us.cloud.langfuse.com", "https://lf.example.com/project/1", "lf.example.com:3000", "http://localhost:3000", "localhost:3000" }.Select(Server),
            ["https://cloud.langfuse.com", "https://us.cloud.langfuse.com", "https://lf.example.com", "https://lf.example.com:3000", "http://localhost:3000", "http://localhost:3000"], "Langfuse server");
        Equal(new[] { "lf.example.com, prod", "lang fuse.example.com", "lf.example.com,prod", "http://lf.example.com", "ftp://lf.example.com", "https://" }.Select(Server).Distinct(), ["null"], "keys never fall back to the cloud");
        var q = J.Parse(LlmPulseStore.Query(now, true, ("latency", "p95")));
        Equal($"{q.Get("fromTimestamp").Str} {q.Get("filters").At(0).Get("operator").Str} {q.Get("dimensions").At(0).Get("field").Str} {q.Get("metrics").At(0).Get("measure").Str} {q.Get("config", "row_limit").Int}", "2026-12-27T11:00:30Z any of level latency 1000", "Langfuse question");
        Equal(J.Parse(LlmPulseStore.Query(now, false)) is var plain && plain.Get("dimensions").IsArray && !plain.Get("config").Exists, true, "Langfuse question without levels");
        Equal(new double?[] { 0.32, 1.24, 12.4, 75, 130, null }.Select(LlmPulseStore.Seconds), ["320ms", "1.2s", "12s", "75s", "2m 10s", "none"], "seconds");
        Equal(new[] { 0, 0.0004, 0.0126, 0.25 }.Select(LlmPulseStore.Rate), ["0%", "<0.1%", "1.3%", "25%"], "rates");
        Equal(new[] { "60", "", null, "-5", "Wed, 21 Oct 2026 07:28:00 GMT", "999999999" }.Select(LlmPulseStore.RetryAfter), [60, 900, 900, 900, 900, 86_400], "how long to wait");

        var s = new LlmPulseStore(true);
        Equal($"{s.Glance(now.AddYears(1)).Value} {s.Glance(now.AddYears(1)).Caption} {s.Age(now)}", "1.3k requests this hour just now", "the sample never gets old");
        var live = new Live();
        live.Show(hour, "a", null, null);
        Equal(live.Say(now), "1.2k|requests this hour|False", "fresh");
        Equal(live.Say(now.AddHours(2)), "1.2k|requests, 2h old|False", "old");
        live.Show(null, "a", ModelsProblem.Rejected, null);
        Equal(live.Say(now.AddHours(2)) + "|" + live.Age(now.AddHours(2)), "1.2k|key refused, 2h old|True|key refused, 2h old", "refused keeps the old numbers and says so");
        live.Show(null, "b", ModelsProblem.Offline, null);
        Equal(live.Say(now), "|couldn't check|False", "another project's numbers aren't shown");
        live.Show(hour! with { Errors = 120 }, "b", null, null);
        Equal(live.Say(now), "10|requests failing|True", "failing");
        live.Show(new PulseHour(now), "b", null, null);
        Equal(live.Say(now), "|quiet this hour|False", "quiet");

        // What was kept from the last launch.
        Prefs.Set("feature.llmPulse.hour", new { Account = "a", Hour = hour with { At = DateTime.UtcNow.AddHours(-3) } });
        var back = new LlmPulseStore(false);
        Equal($"{back.HasKey} {back.Hour?.Requests} {back.Hour?.Line.Count} {back.Age(DateTime.UtcNow)}", "True 1200 12 3h ago", "kept hour");
        Prefs.Set("feature.llmPulse.hour", new { Account = "a", Hour = hour with { At = DateTime.UtcNow.AddDays(-2) } });
        Equal(new LlmPulseStore(false).Hour, null, "too old to keep");
        Prefs.Remove("feature.llmPulse.hour");
        return Task.CompletedTask;
    }

    /// <summary>A real store that saves nothing here, since only Refresh does.</summary>
    private sealed class Live
    {
        private readonly LlmPulseStore _s = new(false);
        public void Show(PulseHour? h, string account, ModelsProblem? p, DateTime? wait) => _s.Show(h, account, p, wait);
        public string Say(DateTime at) => _s.Glance(at) is var g ? $"{g.Value}|{g.Caption}|{g.Alert}" : "";
        public string? Age(DateTime at) => _s.Age(at);
    }
}

internal sealed class ModelsTokensSelfTest : SelfTest
{
    private static string Times(string s, int n) => string.Concat(Enumerable.Repeat(s, n));

    public override async Task Run()
    {
        // Counted with Qwen 3.5's own tokenizer.
        (string Text, int Real)[] known =
        [
            ("The museum opens at nine on weekdays, and visitors who arrive early can walk through the garden before the first tour begins. Tickets are sold at the gate.", 31),
            ("func total(of items: [Item]) -> Double {\n    var sum = 0.0\n    for item in items where item.isVisible {\n        sum += item.price * Double(item.count)\n    }\n    return sum\n}\n", 51),
            ("""{"orders": [{"id": 48213, "total": 19.5, "paid": true}, {"id": 48214, "total": 7.25, "paid": false}]}""", 52),
        ];
        foreach (var (text, real) in known)
        {
            var guess = TokenEstimate.Of(text).Tokens("Qwen");
            Check(Math.Abs(guess - real) <= Math.Max(3, real * 15 / 100), $"token guess {guess} for {real}");
        }
        // These were counted many times too low.
        (string Name, string Text, int Real)[] odd =
        [
            ("Thai", "กาแฟเป็นเครื่องดื่มที่ทำจากเมล็ดซึ่งได้จากต้นกาแฟ นิยมดื่มร้อน ๆ แต่สามารถดื่มแบบเย็นได้ด้วย", 21),
            ("base64", "TWFuIGlzIGRpc3Rpbmd1aXNoZWQsIG5vdCBvbmx5IGJ5IGhpcyByZWFzb24sIGJ1dCBieSB0aGlzIHNpbmd1bGFyIHBhc3Npb24gZnJvbSBvdGhlciBhbmltYWxz", 82),
            ("emoji", Times("\U0001F600\U0001F389\U0001F525", 20), 140),
            ("Tamil", Times("தமிழ்நாடு இந்தியாவின் தென்கோடியில் அமைந்துள்ள மாநிலம் ஆகும் மக்கள் விவசாயம் செய்கிறார்கள்\n", 5), 200),
            ("box drawing", Times("┌──────────┬──────────┐\n│ name     │ value    │\n└──────────┴──────────┘\n", 20), 600),
        ];
        foreach (var (name, text, real) in odd)
        {
            var e = TokenEstimate.Of(text);
            var guess = e.Tokens("Qwen");
            Check(guess * 3 >= real * 2 && guess * 2 <= real * 3 && e.Margin("Qwen") == null, $"{name} guess {guess} for {real}");
        }
        Equal(TokenEstimate.Of("let kCGImageSourceThumbnailMaxPixelSize64 = snake_case_name_number_2 // x86_64-unknown-linux-gnu").Scrambled, 0L, "names in code aren't codes");
        Equal(TokenEstimate.Of("The museum opens at nine on weekdays, see you there \U0001F600. Tickets are sold at the gate, and it closes at six.").Margin("Qwen"), 15, "one emoji keeps the margin");
        Equal($"{TokenEstimate.Of("").Tokens("")} {TokenEstimate.Of("a").Tokens("")}", "0 1", "smallest texts");
        // Vowel signs stay with their word.
        Equal(TokenEstimate.Of("नमस्ते दुनिया").OtherWords, 2L, "words in Devanagari");
        Equal(TokenEstimate.Of("Привет, мир").OtherWords, 2L, "words in Cyrillic");
        Equal(TokenEstimate.Of("\uD800 a").Scalars, 3L, "half a character doesn't stop it");
        var longText = Times("Order 123456 shipped. ", 100);
        var whole = TokenEstimate.Of(longText);
        Check(whole.Tokens("OpenAI") < whole.Tokens("Qwen") && whole.Tokens("Anthropic") > whole.Tokens("Qwen"), "makers split differently");
        Equal(whole + whole, TokenEstimate.Of(longText + longText), "adding files");
        Equal(new long[] { 950, 1244, 9999, 12_439 }.Select(TokenEstimate.Rounded), ["950", "1,240", "10,000", "12.4k"], "rounded counts");
        Equal(new long[] { 0, 5_000, 99_900, 1_000_000, 1_000_001 }.Select(t => TokenCounterStore.Share(t, 1_000_000)).Append(TokenCounterStore.Share(5, 0)), ["<0.1%", "0.5%", "10%", "100%", "too long", "unknown"], "share of the context");

        static string Decoded(params byte[] b) => TokenCounterStore.Decode(b) ?? "null";
        Equal(new[] { Decoded(0x89, 0x50, 0x4E, 0x47, 0, 1), Decoded(0x63, 0x61, 0x66, 0xE9), Decoded(0xFF, 0xFE, 0x68, 0, 0x69, 0), Decoded(0xFE, 0xFF, 0, 0x68), Decoded(0xEF, 0xBB, 0xBF, 0x68), Decoded(0x89, 1, 2, 3, 0xFF), Decoded(0xFF, 0xFE, 0, 0, 1, 0), Decoded() },
            ["null", "caf\u00E9", "hi", "h", "h", "null", "null", ""], "text or not");
        await Counting();
    }

    private async Task Counting()
    {
        var dir = Directory.CreateDirectory(Path.Combine(AppPaths.Data, "tokens-" + Guid.NewGuid().ToString("N"))).FullName;
        string Write(string name, byte[] data) { var p = Path.Combine(dir, name); File.WriteAllBytes(p, data); return p; }
        string a = Write("one.md", "Hello there, reader."u8.ToArray()), b = Write("two.md", "Second file."u8.ToArray()), empty = Write("empty.txt", []), picture = Write("p.png", [0x89, 0x50, 0, 1]);
        var s = new TokenCounterStore(true);
        string Say() => s.Trouble is { } t ? TokenCounterStore.Text(t) : s.Counted?.Source ?? "nothing";
        async Task<string> Files(params string[] files) { await s.Count(files); return Say(); }
        Equal(await Files(a), "one.md", "one file");
        Equal(await Files(a, b), "2 files", "two files");
        Equal(s.Counted!.Estimate, TokenEstimate.Of("Hello there, reader.") + TokenEstimate.Of("Second file."), "two files added up");
        Equal(await Files(a, picture), "That isn't a text file.", "a picture among them");
        Equal(await Files(empty), "That was empty.", "an empty file");
        Equal(await Files(dir), "Drop files rather than a folder.", "a folder");
        Equal(await Files(Path.Combine(dir, "gone.txt")), "Couldn't read that file.", "a missing file");
        Equal(await Files([.. Enumerable.Repeat(a, 201)]), "That's over 200 files, too many at once.", "too many files");
        using (var big = File.Create(Path.Combine(dir, "big.txt"))) big.SetLength(TokenCounterStore.MaxBytes + 1L);
        Equal(await Files(Path.Combine(dir, "big.txt")), "That's over 20 MB, too big to count here.", "a big file");
        await s.Count("some text", "pasted text");
        Equal(Say(), "pasted text", "pasted");
        Check(!s.Working, "done counting");
        await s.Count("", "pasted text");
        Equal(Say(), "That was empty.", "pasted nothing");
        var slow = s.Count(Times("word ", 1_000_000), "slow");
        s.Clear();
        await slow;
        Equal($"{Say()} {s.Working} {s.Glance(DateTime.UtcNow).Caption}", "nothing False count some text", "cleared while counting");
        s.Fail(CountTrouble.NothingCopied);
        Equal(s.Glance(DateTime.UtcNow).Caption, "couldn't count that", "trouble in the simple look");
        await s.Count("hello world", "x");
        Equal(s.Glance(DateTime.UtcNow).Caption, "tokens, <$0.0001", "price in the simple look");
        s.Show(new(DateTime.UtcNow.AddDays(-2), [new("x/a", "A", "Xco", DateTime.UtcNow, 0, 0, 0), new("x/b", "B", "Xco", DateTime.UtcNow, 1, 1, 100)]));
        Equal(s.OldPrices(DateTime.UtcNow), "Prices are 2d old", "old prices say so");
        Equal($"{s.Model?.Name} {s.Makers.Count} {s.Makers[0].Models.Count}", "A 1 1", "only models with a price can be picked");
        s.Choose(s.Models[1]);
        Equal(s.Model?.Name, "B", "picked model");
        Directory.Delete(dir, true);
    }
}
