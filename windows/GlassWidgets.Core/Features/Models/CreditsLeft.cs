using System.Text.Json;
using System.Text.Json.Serialization;

namespace GlassWidgets.Features.Models;

[JsonConverter(typeof(JsonStringEnumConverter<CreditProvider>))]
public enum CreditProvider { OpenRouter, Xai, Runpod, HuggingFace }

/// <summary>What one provider answered.</summary>
/// <param name="Spent">Everything ever spent, where the provider says. Makes the burn rate exact across top-ups.</param>
/// <param name="Hourly">Dollars per hour right now, where the provider says.</param>
/// <param name="Invoiced">The account is invoiced, so running out doesn't stop anything.</param>
public sealed record CreditBalance(double Dollars, double? Spent = null, double? Hourly = null, bool Invoiced = false);

/// <summary>A balance, or why there's none.</summary>
public sealed record CreditOutcome(CreditBalance? Balance, ModelsProblem? Problem = null)
{
    public static CreditOutcome Failed(ModelsProblem p) => new(null, p);
}

public sealed record CreditReading(DateTime At, double Dollars, double? Spent = null);

public sealed record CreditRow(CreditProvider Provider, double? Dollars = null, double? PerDay = null, bool Invoiced = false, DateTime? At = null, ModelsProblem? Problem = null)
{
    /// <summary>Null when nothing is being spent, or it isn't known yet.</summary>
    [JsonIgnore] public double? DaysLeft => Dollars is { } d && PerDay is > 0.0001 and var rate && !Invoiced ? Math.Max(0, d) / rate : null;

    public bool Low(double limit) => Dollars is { } d && !Invoiced && (d < limit || DaysLeft < 3);
}

/// <summary>Everything the widget remembers. Never changed in place.</summary>
public sealed record CreditsState(List<CreditRow> Rows, Dictionary<string, List<CreditReading>> Readings, Dictionary<string, string> Accounts)
{
    public static CreditsState Empty => new([], [], []);
}

/// <summary>Prepaid balance at each provider with a key, and how long it lasts at the current rate.</summary>
public sealed class CreditsLeftStore : KeyedStore
{
    public static readonly CreditProvider[] Everyone = Enum.GetValues<CreditProvider>();
    public static readonly double[] Limits = [1, 2, 5, 10, 20, 50, 100];

    public CreditsLeftStore(bool sample) : base(sample, "creditsLeft")
    {
        Limit = Load("limit", 5.0);
        if (sample)
        {
            var now = DateTime.UtcNow;
            State = CreditsState.Empty with { Rows = [new(CreditProvider.OpenRouter, 42.18, 4.4, At: now), new(CreditProvider.Xai, 18.5, 0.6, At: now), new(CreditProvider.Runpod, 96.02, 3.1, At: now)] };
            Loaded = true;
            return;
        }
        State = Load("state", CreditsState.Empty) is { Rows: not null, Readings: not null, Accounts: not null } saved ? saved : CreditsState.Empty;
        Loaded = State.Rows.Count > 0;
    }

    public CreditsState State { get; private set; } = CreditsState.Empty;
    public List<CreditRow> Rows => State.Rows;
    public bool Loaded { get; private set; }
    /// <summary>Lights up under this many dollars.</summary>
    public double Limit { get; private set; }

    public override TimeSpan Interval => TimeSpan.FromMinutes(Rows.Any(r => r.Problem == ModelsProblem.Offline) ? 5 : 15);

    public static string Title(CreditProvider p) => p switch { CreditProvider.Xai => "xAI", CreditProvider.HuggingFace => "Hugging Face", _ => p.ToString() };

    private static ServiceKey KeyOf(CreditProvider p) => p switch
    {
        CreditProvider.OpenRouter => ServiceKey.OpenRouter, CreditProvider.Xai => ServiceKey.XAI, CreditProvider.Runpod => ServiceKey.Runpod, _ => ServiceKey.HuggingFace,
    };

    public static string Page(CreditProvider p) => p switch
    {
        CreditProvider.OpenRouter => "https://openrouter.ai/settings/credits", CreditProvider.Xai => "https://console.x.ai",
        CreditProvider.Runpod => "https://console.runpod.io/user/billing", _ => "https://huggingface.co/settings/billing",
    };

    public void SetLimit(double v)
    {
        Publish(() => Limit = v);
        Save("limit", v);
    }

    public override async Task Refresh()
    {
        var keys = SavedKeys(Everyone, KeyOf);
        var found = await AskAll(keys, Fetch, CreditOutcome.Failed(ModelsProblem.Unexpected));
        var next = Merge(State, found, Accounts(keys), DateTime.UtcNow);
        Save("state", next);
        Publish(() => Show(next));
    }

    internal void Show(CreditsState next)
    {
        var pause = Interval;
        State = next;
        Loaded = true;
        if (Interval != pause) UpdateActive();
    }

    internal static CreditsState Merge(CreditsState old, IReadOnlyDictionary<CreditProvider, CreditOutcome> found, IReadOnlyDictionary<CreditProvider, string> accounts, DateTime now)
    {
        var previous = old.Rows;
        var readings = old.Readings.Where(r => found.Keys.Any(p => p.ToString() == r.Key)).ToDictionary();
        var known = new Dictionary<string, string>(old.Accounts);
        // Another account's balance says nothing about how fast this one is spent.
        foreach (var (p, account) in accounts)
        {
            var name = p.ToString();
            if (known.TryGetValue(name, out var before) && before != account)
            {
                previous = [.. previous.Where(r => r.Provider != p)];
                readings.Remove(name);
            }
            known[name] = account;
        }
        var rows = new List<CreditRow>();
        foreach (var p in Everyone)
        {
            if (!found.TryGetValue(p, out var outcome)) continue;
            if (outcome.Balance is not { } b) { rows.Add((previous.FirstOrDefault(r => r.Provider == p) ?? new CreditRow(p)) with { Problem = outcome.Problem }); continue; }
            var list = readings[p.ToString()] = Adding(new CreditReading(now, b.Dollars, b.Spent), readings.GetValueOrDefault(p.ToString()) ?? []);
            rows.Add(new CreditRow(p, b.Dollars, b.Hourly is > 0 and var live ? live * 24 : Burn(list, now), b.Invoiced, now));
        }
        return new CreditsState(rows, readings, known);
    }

    // ---- Burn rate

    /// <summary>Keeps two weeks of readings, a few hours apart, always with the newest one.</summary>
    internal static List<CreditReading> Adding(CreditReading r, List<CreditReading> list)
    {
        // What was ever spent can't shrink, so this is another account.
        if (r.Spent is { } spent && list.LastOrDefault()?.Spent is { } before && spent < before - 0.01) return [r];
        var kept = list.Where(x => r.At - x.At < TimeSpan.FromDays(14) && x.At < r.At).ToList();
        // The last one is only a placeholder until it's far enough from the one before it.
        if (kept.Count >= 2 && kept[^1].At - kept[^2].At < TimeSpan.FromHours(3)) kept.RemoveAt(kept.Count - 1);
        kept.Add(r);
        return kept;
    }

    /// <summary>Dollars a day over the last week. Null until there's half a day to go on.</summary>
    internal static double? Burn(List<CreditReading> list, DateTime now)
    {
        var recent = list.Where(r => now - r.At <= TimeSpan.FromDays(7)).ToList();
        if (recent.Count < 2 || recent[^1].At - recent[0].At < TimeSpan.FromHours(12)) return null;
        var days = (recent[^1].At - recent[0].At).TotalDays;
        if (recent[0].Spent is { } a && recent[^1].Spent is { } b) return Math.Max(0, b - a) / days;
        // Without a running total, add up the drops. Rises are top-ups.
        return recent.Zip(recent.Skip(1)).Sum(p => Math.Max(0, p.First.Dollars - p.Second.Dollars)) / days;
    }

    // ---- Asking each provider

    private static async Task<CreditOutcome> Fetch(CreditProvider provider, Dictionary<string, string>? values)
    {
        if (values?.GetValueOrDefault("key") is not { Length: > 0 } key) return CreditOutcome.Failed(ModelsProblem.Locked);
        Task<Net.Reply?> Get(string url) => Net.Send(url, headers: ModelsJson.Bearer(key));
        static CreditOutcome Failed(Net.Reply? r) => CreditOutcome.Failed(ModelsProblems.From(r));
        switch (provider)
        {
            case CreditProvider.OpenRouter:
            {
                var reply = await Get("https://openrouter.ai/api/v1/credits");
                if (reply?.Status == 403) return CreditOutcome.Failed(ModelsProblem.NeedsManagementKey);
                return reply is { Ok: true } ? OpenRouter(reply.Json) : Failed(reply);
            }
            case CreditProvider.Xai:
            {
                if (ProviderBillsStore.XaiTeam(values.GetValueOrDefault("team")) is not { } team) return CreditOutcome.Failed(ModelsProblem.NeedsTeam);
                var start = $"https://management-api.x.ai/v1/billing/teams/{team}";
                var reply = await Get(start + "/prepaid/balance");
                if (reply is { Status: 400 or 404 }) return CreditOutcome.Failed(ModelsProblem.NeedsTeam);
                if (reply is not { Ok: true }) return Failed(reply);
                // Without this month's use the balance looks fuller than it is. The last good one is better.
                var preview = await Get(start + "/postpaid/invoice/preview");
                return preview is { Ok: true } && preview.Json is { IsObject: true } month ? Xai(reply.Json, month) : Failed(preview);
            }
            case CreditProvider.Runpod:
            {
                var reply = await Get("https://api.runpod.io/v2/billing/balance");
                if (reply is not { Ok: true }) return Failed(reply);
                var limits = await Get("https://api.runpod.io/v2/account/limits");
                return Runpod(reply.Json, limits is { Ok: true } ? limits.Json : default);
            }
            default:
            {
                var reply = await Get("https://huggingface.co/api/settings/billing/credits");
                return reply is { Ok: true } ? HuggingFace(reply.Json) : Failed(reply);
            }
        }
    }

    private static readonly CreditOutcome Unreadable = CreditOutcome.Failed(ModelsProblem.Unexpected);

    /// <summary>Dollars bought and dollars used, since the account began.</summary>
    internal static CreditOutcome OpenRouter(JsonElement json) =>
        ModelsJson.Amount(json.Get("data", "total_credits")) is { } bought && ModelsJson.Amount(json.Get("data", "total_usage")) is { } used
            ? new(new CreditBalance(bought - used, used)) : Unreadable;

    /// <summary>Cents, kept the bookkeeper's way: credit you hold is negative. This month's use may only be booked when the
    /// month closes, so take it off unless the list already has it.</summary>
    internal static CreditOutcome Xai(JsonElement json, JsonElement preview)
    {
        if (ModelsJson.Amount(json.Get("total", "val")) is not { } total) return Unreadable;
        var left = -total / 100;
        if (ModelsJson.Amount(preview.Get("billingCycle", "year")) is { } year && ModelsJson.Amount(preview.Get("billingCycle", "month")) is { } month
            && ModelsJson.Amount(preview.Get("coreInvoice", "prepaidCreditsUsed", "val")) is { } used)
        {
            var booked = json.Get("changes").Items.Any(c => c.Get("changeOrigin").Str == "SPEND" && ModelsJson.Amount(c.Get("spendBpKeyYear")) == year && ModelsJson.Amount(c.Get("spendBpKeyMonth")) == month);
            if (!booked) left -= Math.Abs(used) / 100;
        }
        return new(new CreditBalance(left));
    }

    internal static CreditOutcome Runpod(JsonElement json, JsonElement limits) =>
        ModelsJson.Amount(json.Get("balanceAmount")) is { } left
            ? new(new CreditBalance(left, Hourly: ModelsJson.Amount(limits.Get("spendRate", "current")), Invoiced: json.Get("billingMode").Str == "POSTPAID")) : Unreadable;

    internal static CreditOutcome HuggingFace(JsonElement json) =>
        ModelsJson.Amount(json.Get("balanceUsd")) is { } left ? new(new CreditBalance(left, Invoiced: json.Get("billingMode").Str == "postpaid")) : Unreadable;

    // ---- What to say

    /// <summary>The balance that runs out first, then the smallest one.</summary>
    public CreditRow? Tightest =>
        Rows.Where(r => r is { Dollars: not null, Invoiced: false }).OrderBy(r => r.DaysLeft ?? double.PositiveInfinity).ThenBy(r => r.Dollars).FirstOrDefault() ?? Rows.FirstOrDefault(r => r.Dollars != null);

    /// <summary>"about 9 days left", or why that can't be said.</summary>
    public static string Outlook(CreditRow r)
    {
        if (r.Invoiced) return "billed monthly";
        if (r.Dollars <= 0) return "used up";
        if (r.DaysLeft is { } days) return days < 1 ? "less than a day left" : days > 365 ? "over a year left" : days < 2 ? "about a day left" : $"about {(int)days} days left";
        return r.PerDay == null ? "learning your pace" : "not being spent";
    }

    /// <summary>A balance of a hair under zero isn't worth a minus sign.</summary>
    public static string Money(double v) => Format.Money(Math.Abs(v) < 0.005 ? 0 : v);

    public override Glance Glance(DateTime now)
    {
        if (Rows.Count == 0) return new("", Loaded ? "add an API key" : "checking", Art: new Art.Icon("bank"));
        if (Tightest is not { Dollars: { } dollars } r) return new("", "couldn't check", Art: new Art.Icon("bank"));
        var low = r.Low(Limit);
        var stale = r is { Problem: not null, At: { } at } ? ModelsWords.Old(at, now) : null;
        return new(Money(dollars), stale ?? (Rows.Count > 1 ? Title(r.Provider) + (low ? " is low" : "") : Outlook(r)), Alert: low);
    }

    /// <summary>Under the only provider.</summary>
    public static string Line(CreditRow r, DateTime now) =>
        r.Problem is not { } problem ? Outlook(r) : r is { Dollars: not null, At: { } at } ? $"From {ModelsWords.Ago(at, now)}, {problem.Short()}" : problem.Sentence(Title(r.Provider));

    /// <summary>Under the list.</summary>
    public string Footer(DateTime now)
    {
        if (Rows.FirstOrDefault(r => r is { Problem: not null, Dollars: not null, At: not null }) is { } old) return $"{Title(old.Provider)} is from {ModelsWords.Ago(old.At!.Value, now)}";
        return Tightest is { } r ? $"{Title(r.Provider)}: {Outlook(r)}" : "Couldn't check any balance";
    }
}
