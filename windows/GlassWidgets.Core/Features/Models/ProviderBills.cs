using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace GlassWidgets.Features.Models;

[JsonConverter(typeof(JsonStringEnumConverter<BillProvider>))]
public enum BillProvider { Anthropic, OpenAI, OpenRouter, Xai }

/// <summary>What one provider answered.</summary>
public abstract record BillOutcome
{
    /// <summary>Dollars so far, and what the number leaves out, if anything.</summary>
    public sealed record Cost(double Dollars, string? Note = null) : BillOutcome;
    /// <summary>The provider hasn't counted anything for this month yet, which isn't the same as $0.</summary>
    public sealed record NotYet : BillOutcome;
    public sealed record Failed(ModelsProblem Why) : BillOutcome;
}

/// <summary>`At` is when `Cost` was last read.</summary>
public sealed record BillRow(BillProvider Provider, double? Cost = null, string? Note = null, DateTime? At = null, ModelsProblem? Problem = null);

/// <summary>Everything the widget remembers. Never changed in place.</summary>
/// <param name="Month">The UTC month the rows are about, "2026-12".</param>
/// <param name="History">Month-to-date dollars as read on each UTC day, per provider. Stays on this PC.</param>
/// <param name="Accounts">Whose numbers these are, per provider.</param>
public sealed record BillsState(string Month, List<BillRow> Rows, Dictionary<string, Dictionary<string, double>> History, Dictionary<string, string> Accounts)
{
    public static BillsState Empty => new("", [], [], []);
}

public sealed record BillBudget(double? Amount = null, double WarnAt = 0.8);

/// <summary>This month's API cost at each provider with a key. All providers count UTC months.</summary>
public sealed partial class ProviderBillsStore : KeyedStore
{
    public static readonly BillProvider[] Everyone = Enum.GetValues<BillProvider>();

    public ProviderBillsStore(bool sample) : base(sample, "providerBills")
    {
        Budget = Load("budget", new BillBudget());
        if (sample) { LoadSample(); return; }
        State = Load("state", BillsState.Empty) is { Month: not null, Rows: not null, History: not null, Accounts: not null } saved ? saved : BillsState.Empty;
        if (State.Month != ModelsCalendar.Month(DateTime.UtcNow)) State = State with { Month = "", Rows = [] };
        Loaded = State.Rows.Count > 0;
    }

    public BillsState State { get; private set; } = BillsState.Empty;
    public List<BillRow> Rows => State.Rows;
    public bool Loaded { get; private set; }
    public BillBudget Budget { get; private set; }

    public static string Title(BillProvider p) => p == BillProvider.Xai ? "xAI" : p.ToString();

    private static ServiceKey KeyOf(BillProvider p) => p switch
    {
        BillProvider.Anthropic => ServiceKey.AnthropicAdmin, BillProvider.OpenAI => ServiceKey.OpenAIAdmin, BillProvider.OpenRouter => ServiceKey.OpenRouter, _ => ServiceKey.XAI,
    };

    public static string Page(BillProvider p) => p switch
    {
        BillProvider.Anthropic => "https://platform.claude.com/spending/cost", BillProvider.OpenAI => "https://platform.openai.com/usage",
        BillProvider.OpenRouter => "https://openrouter.ai/activity", _ => "https://console.x.ai",
    };

    public override TimeSpan Interval => TimeSpan.FromMinutes(Rows.Any(r => r.Problem == ModelsProblem.Offline) ? 5 : 30);

    public void SetBudget(BillBudget b)
    {
        if (b == Budget) return;
        Publish(() => Budget = b);
        Save("budget", b);
    }

    /// <summary>What was typed as the budget, or null for none. "200,50" has a decimal comma, "1,000" doesn't.</summary>
    public static double? ParseBudget(string text)
    {
        var point = DecimalComma().Replace(text.Trim().TrimStart('$'), ".$1").Replace(",", "");
        return double.TryParse(point, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out var v) && v > 0 && double.IsFinite(v) ? v : null;
    }

    [GeneratedRegex(@",(\d{1,2})$")]
    private static partial Regex DecimalComma();

    public override async Task Refresh()
    {
        var keys = SavedKeys(Everyone, KeyOf);
        var now = DateTime.UtcNow;
        var found = await AskAll(keys, (p, values) => Fetch(p, values, now), new BillOutcome.Failed(ModelsProblem.Unexpected));
        var next = Merge(State, found, Accounts(keys), now);
        Save("state", next);
        Publish(() => Show(next));
    }

    internal void Show(BillsState next)
    {
        var pause = Interval;
        State = next;
        Loaded = true;
        if (Interval != pause) UpdateActive();
    }

    internal static BillsState Merge(BillsState old, IReadOnlyDictionary<BillProvider, BillOutcome> found, IReadOnlyDictionary<BillProvider, string> accounts, DateTime now)
    {
        var month = ModelsCalendar.Month(now);
        var previous = old.Month == month ? old.Rows : [];
        var history = old.History.ToDictionary(h => h.Key, h => new Dictionary<string, double>(h.Value));
        var known = new Dictionary<string, string>(old.Accounts);
        // Another account's costs say nothing about this one's.
        foreach (var (p, account) in accounts)
        {
            var name = p.ToString();
            if (known.TryGetValue(name, out var before) && before != account)
            {
                previous = [.. previous.Where(r => r.Provider != p)];
                history.Remove(name);
            }
            known[name] = account;
        }
        var rows = new List<BillRow>();
        foreach (var p in Everyone)
        {
            if (!found.TryGetValue(p, out var outcome)) continue;
            switch (outcome)
            {
                case BillOutcome.Cost c:
                    if (!history.TryGetValue(p.ToString(), out var days)) history[p.ToString()] = days = [];
                    days[ModelsCalendar.Day(now)] = c.Dollars;
                    rows.Add(new BillRow(p, c.Dollars, c.Note, now));
                    break;
                case BillOutcome.Failed f:
                    rows.Add((previous.FirstOrDefault(r => r.Provider == p) ?? new BillRow(p)) with { Problem = f.Why });
                    break;
                default: rows.Add(new BillRow(p)); break;
            }
        }
        // Two months back is enough to compare this month with the last one.
        var oldest = ModelsCalendar.Day(now.AddDays(-70));
        history = history.Select(h => (h.Key, Value: h.Value.Where(d => string.CompareOrdinal(d.Key, oldest) >= 0).ToDictionary())).Where(h => h.Value.Count > 0).ToDictionary(h => h.Key, h => h.Value);
        return new BillsState(month, rows, history, known);
    }

    // ---- Asking each provider

    private static async Task<BillOutcome> Fetch(BillProvider provider, Dictionary<string, string>? values, DateTime now)
    {
        if (values?.GetValueOrDefault("key") is not { Length: > 0 } key) return new BillOutcome.Failed(ModelsProblem.Locked);
        return provider switch
        {
            BillProvider.OpenRouter => await OpenRouter(key, now),
            BillProvider.Anthropic => await Anthropic(key, now),
            BillProvider.OpenAI => await OpenAI(key, now),
            _ => await Xai(key, values.GetValueOrDefault("team"), now),
        };
    }

    private static BillOutcome Failed(Net.Reply? reply) => new BillOutcome.Failed(ModelsProblems.From(reply));
    private static readonly BillOutcome Unreadable = new BillOutcome.Failed(ModelsProblem.Unexpected);

    private static async Task<BillOutcome> OpenRouter(string key, DateTime now)
    {
        var reply = await Net.Send("https://openrouter.ai/api/v1/key", headers: ModelsJson.Bearer(key));
        if (reply is not { Ok: true } || reply.Json.Get("data") is not { IsObject: true } data) return Failed(reply);
        // A management key makes no requests itself, but can read the whole account's activity.
        if (data.Get("is_management_key").Bool != true) return OpenRouterKey(data);
        var rows = await Net.Send("https://openrouter.ai/api/v1/activity", headers: ModelsJson.Bearer(key));
        return rows is { Ok: true } ? OpenRouterActivity(rows.Json, now) : Failed(rows);
    }

    /// <summary>Credits this key spent this UTC month, in dollars. Requests on your own provider keys are billed by that
    /// provider, so they're left out here.</summary>
    internal static BillOutcome OpenRouterKey(JsonElement data) => ModelsJson.Amount(data.Get("usage_monthly")) is { } spent ? new BillOutcome.Cost(spent, "this key") : Unreadable;

    /// <summary>Only holds days that are over, so on the 1st there's nothing about this month yet.</summary>
    internal static BillOutcome OpenRouterActivity(JsonElement json, DateTime now)
    {
        if (!json.Get("data").IsArray) return Unreadable;
        if (now.Day == 1) return new BillOutcome.NotYet();
        var month = ModelsCalendar.Month(now);
        var spent = json.Get("data").Items.Where(r => r.Get("date").Str?.StartsWith(month, StringComparison.Ordinal) == true).Select(r => ModelsJson.Amount(r.Get("usage"))).ToList();
        return spent.Contains(null) ? Unreadable : new BillOutcome.Cost(spent.Sum() ?? 0, "a day old");
    }

    private static async Task<BillOutcome> Anthropic(string key, DateTime now)
    {
        var start = ModelsCalendar.MonthStart(now);
        // Ranges are cut to whole hours, so the first hour of a month is an empty range.
        if (now - start < TimeSpan.FromHours(1)) return new BillOutcome.NotYet();
        var headers = new Dictionary<string, string> { ["x-api-key"] = key, ["anthropic-version"] = "2026-10-21", ["anthropic-beta"] = "analytics-usage-cost-2026-08-24" };
        var from = ("starting_at", ModelsCalendar.Iso(start));
        var reply = await Net.Send(ModelsJson.Url("https://api.anthropic.com/v1/organizations/analytics/cost", from), headers: headers);
        if (reply is { Ok: true }) return AnthropicCost(reply.Json);
        if (reply is not { Status: 400 or 403 or 404 }) return Failed(reply);

        // Some organizations only have the older daily report.
        headers.Remove("anthropic-beta");
        var report = await Net.Send(ModelsJson.Url("https://api.anthropic.com/v1/organizations/cost_report", from, ("limit", "31")), headers: headers);
        return report is { Ok: true } ? AnthropicReport(report.Json, now) : Failed(report);
    }

    /// <summary>Amounts are strings of US cents. No rows and no refresh time means nothing has arrived yet.</summary>
    internal static BillOutcome AnthropicCost(JsonElement json)
    {
        if (!json.Get("data").IsArray) return Unreadable;
        var cents = json.Get("data").Items.Select(r => ModelsJson.Amount(r.Get("cost", "amount"))).ToList();
        if (cents.Contains(null)) return Unreadable;
        return cents.Count == 0 && json.Get("data_refreshed_at").Date == null ? new BillOutcome.NotYet() : new BillOutcome.Cost(cents.Sum() / 100 ?? 0);
    }

    internal static BillOutcome AnthropicReport(JsonElement json, DateTime now)
    {
        if (!json.Get("data").IsArray) return Unreadable;
        var days = json.Get("data").Items.ToList();
        var cents = days.SelectMany(d => d.Get("results").Items).Select(r => ModelsJson.Amount(r.Get("amount"))).ToList();
        if (cents.Contains(null)) return Unreadable;
        return days.Count == 0 || (cents.Count == 0 && now.Day == 1) ? new BillOutcome.NotYet() : new BillOutcome.Cost(cents.Sum() / 100 ?? 0, "a day old");
    }

    private static async Task<BillOutcome> OpenAI(string key, DateTime now)
    {
        var start = new DateTimeOffset(ModelsCalendar.MonthStart(now)).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var total = 0.0;
        string? page = null;
        for (var i = 0; i < 6; i++)
        {
            (string, string)[] query = [("start_time", start), ("bucket_width", "1d"), ("limit", "31"), .. page != null ? [("page", page)] : ((string, string)[])[]];
            var reply = await Net.Send(ModelsJson.Url("https://api.openai.com/v1/organization/costs", query), headers: ModelsJson.Bearer(key));
            if (reply is not { Ok: true }) return Failed(reply);
            var json = reply.Json;
            if (OpenAICosts(json) is not { } part) return Unreadable;
            total += part;
            if (json.Get("has_more").Bool != true || json.Get("next_page").Str is not { } next) return new BillOutcome.Cost(total);
            page = next;
        }
        return Unreadable;
    }

    /// <summary>Amounts are dollars here, not cents.</summary>
    internal static double? OpenAICosts(JsonElement json)
    {
        if (!json.Get("data").IsArray) return null;
        var total = 0.0;
        foreach (var result in json.Get("data").Items.SelectMany(d => d.Get("results").Items))
        {
            if (ModelsJson.Amount(result.Get("amount", "value")) is not { } v || !(result.Get("amount", "currency").Str ?? "usd").Equals("usd", StringComparison.OrdinalIgnoreCase)) return null;
            total += v;
        }
        return total;
    }

    private static async Task<BillOutcome> Xai(string key, string? typed, DateTime now)
    {
        if (XaiTeam(typed) is not { } team) return new BillOutcome.Failed(ModelsProblem.NeedsTeam);
        var body = new
        {
            analyticsRequest = new
            {
                timeRange = new { startTime = ModelsCalendar.Day(ModelsCalendar.MonthStart(now)) + " 00:00:00", endTime = ModelsCalendar.Day(now.AddDays(1)) + " 00:00:00", timezone = "Etc/GMT" },
                timeUnit = "TIME_UNIT_DAY",
                values = new[] { new { name = "usd", aggregation = "AGGREGATION_SUM" } },
                groupBy = Array.Empty<string>(),
                filters = Array.Empty<string>(),
            },
        };
        var reply = await Net.Send($"https://management-api.x.ai/v1/billing/teams/{team}/usage", "POST", ModelsJson.Bearer(key), body);
        if (reply is { Status: 400 or 404 }) return new BillOutcome.Failed(ModelsProblem.NeedsTeam);
        return reply is { Ok: true } ? XaiUsage(reply.Json) : Failed(reply);
    }

    /// <summary>The team ID goes into the address, so only let through what an ID can hold.</summary>
    internal static string? XaiTeam(string? s) => s is { Length: > 0 and <= 64 } && s.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? s : null;

    /// <summary>Dollars per day.</summary>
    internal static BillOutcome XaiUsage(JsonElement json)
    {
        if (!json.IsObject || json.Get("limitReached").Bool == true) return Unreadable;
        // Empty lists may be left out of the reply, but an answer about something else isn't $0.
        if (!json.Get("timeSeries").IsArray) return !json.Members.Any() || json.Get("limitReached").Exists ? new BillOutcome.Cost(0) : Unreadable;
        return new BillOutcome.Cost(json.Get("timeSeries").Items.SelectMany(s => s.Get("dataPoints").Items).Sum(p => ModelsJson.Amount(p.Get("values").At(0)) ?? 0));
    }

    // ---- Sums

    /// <summary>Null until at least one provider has given a number.</summary>
    public double? Total => Rows.Any(r => r.Cost != null) ? Rows.Sum(r => r.Cost ?? 0) : null;

    /// <summary>Why the total may be too low: "without Anthropic", "Anthropic is 3d old". Costs run hours behind anyway,
    /// so a check that failed just now isn't worth a word.</summary>
    public string? Gap(DateTime now)
    {
        var missing = Rows.Where(r => r.Cost == null).ToList();
        if (missing.Count > 0) return "without " + (missing.Count == 1 ? Title(missing[0].Provider) : $"{missing.Count} providers");
        var old = Rows.Where(r => r.Problem != null && now - r.At > TimeSpan.FromHours(1)).OrderBy(r => r.At).ToList();
        if (old.Count == 0) return null;
        var age = DateText.Short(old[0].At!.Value, now);
        return old.Count == 1 ? $"{Title(old[0].Provider)} is {age} old" : $"{old.Count} are up to {age} old";
    }

    public double? BudgetUsed => Total is { } total && Budget.Amount is > 0 and var amount ? total / amount : null;
    public bool OverBudget => BudgetUsed >= Budget.WarnAt;

    /// <summary>What the month comes to at this rate. Says nothing in the first days, when it would swing wildly.</summary>
    public double? Pace(DateTime now)
    {
        if (Total is not (> 0 and var total) || Gap(now) != null || State.Month != ModelsCalendar.Month(now)) return null;
        var start = ModelsCalendar.MonthStart(now);
        var done = (now - start) / (start.AddMonths(1) - start);
        return done > 3.0 / 31 ? total / done : null;
    }

    /// <summary>Spending per day over the last two weeks. A gap in the readings is spread over its days.</summary>
    public static List<double> Daily(IReadOnlyDictionary<string, Dictionary<string, double>> history, DateTime now, int days = 14)
    {
        var output = new double[days];
        var known = 0;
        foreach (var readings in history.Values)
        {
            var sorted = readings.Select(r => (Day: ModelsCalendar.Date(r.Key), Dollars: r.Value)).Where(r => r.Day != null).Select(r => (Day: r.Day!.Value, r.Dollars)).OrderBy(r => r.Day).ToList();
            foreach (var (a, b) in sorted.Zip(sorted.Skip(1)))
            {
                var sameMonth = ModelsCalendar.Month(a.Day) == ModelsCalendar.Month(b.Day);
                var from = sameMonth ? a.Day : ModelsCalendar.MonthStart(b.Day).AddDays(-1);
                var span = Math.Max(1, (b.Day - from).Days);
                var spent = Math.Max(0, sameMonth ? b.Dollars - a.Dollars : b.Dollars) / span;
                for (var i = 0; i < span; i++)
                {
                    var ago = (now.Date - b.Day).Days + i;
                    if (ago >= 0 && ago < days) { output[days - 1 - ago] += spent; known++; }
                }
            }
        }
        var first = Array.FindIndex(output, v => v > 0);
        return known < 3 || first < 0 ? [] : [.. output[Math.Min(first, days - 5)..]];
    }

    public static string Money(double v) => (v >= 100 && v < 10_000) || (v == Math.Round(v) && v < 10_000) ? "$" + v.ToString("F0", CultureInfo.InvariantCulture) : Format.Money(v);

    public override Glance Glance(DateTime now)
    {
        if (Rows.Count == 0) return new("", Loaded ? "add an API key" : "checking", Art: new Art.Icon("card"));
        if (Total is not { } total) return new("", Rows.Any(r => r.Problem != null) ? "couldn't check" : "no costs yet", Art: new Art.Icon("card"));
        var gap = Gap(now);
        if (BudgetUsed is { } used) return new(Money(total), (OverBudget ? null : gap) ?? $"of {Money(Budget.Amount ?? 0)} this month", Art: new Art.Ring(used), Alert: OverBudget);
        var bars = Daily(State.History, now);
        return new(Money(total), gap ?? "this month", Art: bars.Count == 0 ? null : new Art.Bars(bars));
    }

    // ---- Words for the detailed look

    /// <summary>Under the total.</summary>
    public string Caption(DateTime now) => Total == null
        ? Rows.FirstOrDefault(r => r.Problem != null) is { Problem: { } why } bad ? why.Sentence(Title(bad.Provider)) : "Costs show up here a few hours after you spend."
        : Gap(now) ?? "this month so far";

    public static string Value(BillRow r) => r.Cost is { } cost ? Format.Money(cost) : r.Problem?.Short() ?? "not yet";

    public static string? Detail(BillRow r, DateTime now) => r.Cost == null ? null : r.Problem != null && r.At is { } at ? ModelsWords.Old(at, now) : r.Note;

    public static string Help(BillRow r)
    {
        var name = Title(r.Provider);
        if (r.Problem is { } problem) return problem.Sentence(name);
        if (r.Cost == null) return $"{name} hasn't counted anything for this month yet.";
        return r.Provider switch
        {
            BillProvider.OpenRouter when r.Note == "this key" => "What this one key spent. A management key can show the whole account.",
            BillProvider.OpenRouter => "Everything this management key can see, up to the end of yesterday.",
            BillProvider.Anthropic => "Anthropic's numbers can run several hours behind.",
            _ => $"Open {name}",
        };
    }

    private void LoadSample()
    {
        var now = DateTime.UtcNow;
        double[] spent = [3.1, 6.4, 5.2, 9.8, 4.1, 2.2, 7.7, 11.3, 8.4, 6.9, 5.1, 9.6, 12.8, 7.2, 8.8];
        // Counted up from the first of each month, like the real ones.
        var days = new Dictionary<string, double>();
        var sum = 0.0;
        for (var i = 0; i < spent.Length; i++)
        {
            var day = now.AddDays(i - spent.Length + 1);
            days[ModelsCalendar.Day(day)] = sum = (day.Day == 1 ? 0 : sum) + spent[i];
        }
        State = new BillsState(ModelsCalendar.Month(now),
            [new(BillProvider.Anthropic, 74.12, null, now), new(BillProvider.OpenAI, 38.6, null, now), new(BillProvider.OpenRouter, 11.94, "this key", now), new(BillProvider.Xai, 3.75, null, now)],
            new() { ["sample"] = days }, []);
        Budget = new BillBudget(200);
        Loaded = true;
    }
}
