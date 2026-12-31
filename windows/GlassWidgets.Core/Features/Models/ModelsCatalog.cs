using System.Globalization;
using System.Text.Json;

namespace GlassWidgets.Features.Models;

/// <summary>A price that starts once the prompt has `From` tokens.</summary>
public sealed record PriceTier(long From, double Input, double Output);

/// <summary>One model on OpenRouter's public list. Prices are dollars per million tokens.</summary>
public sealed record ModelsEntry(string Id, string Name, string Maker, DateTime Created, double Input, double Output, long Context)
{
    /// <summary>Some models cost more per token once the prompt is long.</summary>
    public List<PriceTier> Tiers { get; init; } = [];
    public double? PerRequest { get; init; }
    /// <summary>The day it may be removed, "2027-01-08".</summary>
    public string? Expires { get; init; }
    /// <summary>The price changes with the hour or the day. What's shown is the listed one.</summary>
    public bool Varies { get; init; }

    public string Page => "https://openrouter.ai/" + Id;

    public double InputCost(long tokens) => tokens / 1e6 * (Tiers.Where(t => tokens >= t.From).MaxBy(t => t.From)?.Input ?? Input);

    public string PriceText => Input == 0 && Output == 0
        ? PerRequest is { } each ? $"{ModelsPrice.Text(each)} each" : "free"
        : $"{ModelsPrice.Text(Input)} / {ModelsPrice.Text(Output)}";

    /// <summary>Whole days until it may be removed, counted from today in UTC. Negative once it's past.</summary>
    public int? DaysLeft(DateTime now) => ModelsCalendar.Date(Expires) is { } end ? (end - now.Date).Days : null;
}

public static class ModelsPrice
{
    private static string F(double v, string f) => v.ToString(f, CultureInfo.InvariantCulture);

    /// <summary>"$4", "$0.30", "$0.035"</summary>
    public static string Text(double v)
    {
        if (v == Math.Round(v)) return "$" + F(v, "F0");
        if (v < 0.0005) return "$" + F(v, "F4");
        if (v >= 0.0995) return "$" + F(v, "F2");
        var s = "$" + F(v, "F3");
        return s.EndsWith('0') ? s[..^1] : s;
    }

    /// <summary>What one prompt costs: "$1.24", "$0.050", "$0.0004"</summary>
    public static string Cost(double v) =>
        v == 0 ? "$0" : v < 0.0001 ? "<$0.0001" : v >= 100 ? Format.Money(v) : "$" + F(v, v >= 1 ? "F2" : v >= 0.01 ? "F3" : "F4");

    /// <summary>200k, 1M, 1.1M</summary>
    public static string Context(long n)
    {
        if (n < 1_000_000) return n >= 1000 ? $"{n / 1000}k" : n.ToString(CultureInfo.InvariantCulture);
        var tenths = n / 100_000;
        return tenths % 10 == 0 ? $"{tenths / 10}M" : $"{tenths / 10}.{tenths % 10}M";
    }
}

/// <summary>OpenRouter's public model list, kept on disk so prices are there at launch. Needs no key and sends
/// nothing about you. Call it off the UI thread.</summary>
public static class ModelsCatalog
{
    /// <summary>How old the list may be before it's fetched again, a little less than the 6 hours widgets wait.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromHours(5.5);
    /// <summary>Older than this, widgets say so.</summary>
    public static readonly TimeSpan Stale = TimeSpan.FromHours(7);

    public sealed record Snapshot(DateTime At, List<ModelsEntry> Models);

    private static readonly Lock Gate = new();
    private static Snapshot? _snapshot;
    private static Task<Snapshot?>? _loading;
    private static string FilePath => AppPaths.File("model-prices.json");

    /// <summary>What was saved last time, without going online.</summary>
    public static Snapshot? Saved()
    {
        lock (Gate)
        {
            if (_snapshot != null) return _snapshot;
            try { if (File.Exists(FilePath)) _snapshot = Read(File.ReadAllBytes(FilePath)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return _snapshot;
        }
    }

    internal static byte[] Write(Snapshot s) => JsonSerializer.SerializeToUtf8Bytes(s);

    internal static Snapshot? Read(byte[] data)
    {
        try { return JsonSerializer.Deserialize<Snapshot>(data) is { Models.Count: > 0 } s && s.Models.All(m => m is { Id: not null, Name: not null, Maker: not null, Tiers: not null }) ? s : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>The list, refreshed when it's older than `maxAge`. An old list beats none when offline. Several
    /// widgets asking at once share one download.</summary>
    public static async Task<Snapshot?> Latest(TimeSpan maxAge)
    {
        Task<Snapshot?> loading;
        var now = DateTime.UtcNow;
        if (Saved() is { } s && now >= s.At && now - s.At < maxAge) return s;
        lock (Gate) loading = _loading ??= Task.Run(Download);
        return await loading ?? Saved();
    }

    private static async Task<Snapshot?> Download()
    {
        try
        {
            var reply = await Net.Send("https://openrouter.ai/api/v1/models", timeout: 40);
            if (reply is not { Ok: true } || Parse(reply.Json) is not { Count: > 0 } models) return null;
            var fresh = new Snapshot(DateTime.UtcNow, models);
            lock (Gate) _snapshot = fresh;
            AppPaths.WriteSafely(FilePath, Write(fresh));
            return fresh;
        }
        finally { lock (Gate) _loading = null; }
    }

    /// <summary>Newest first. Leaves out routers, "latest" aliases, and the batch, free and private-hardware variants of
    /// a model, which would list the same model several times.</summary>
    public static List<ModelsEntry> Parse(JsonElement json)
    {
        var rows = json.Get("data").Items.ToList();
        var makers = new Dictionary<string, string>();
        foreach (var row in rows)
            if (row.Get("id").Str is { } id && row.Get("name").Str is { } name && name.IndexOf(": ", StringComparison.Ordinal) is > 0 and var cut) makers.TryAdd(id.Split('/')[0], name[..cut]);
        return [.. rows.Select(r => Entry(r, makers)).OfType<ModelsEntry>().OrderByDescending(m => m.Created).ThenBy(m => m.Id, StringComparer.Ordinal)];
    }

    private static ModelsEntry? Entry(JsonElement row, Dictionary<string, string> makers)
    {
        if (row.Get("id").Str is not { Length: > 0 } id || id[0] == '~' || id.StartsWith("openrouter/", StringComparison.Ordinal) || id.Contains(':')) return null;
        var pricing = row.Get("pricing");
        if (row.Get("name").Str is not { } full || ModelsJson.Amount(row.Get("created")) is not { } created || DateText.FromUnix(created) is not { } born
            || ModelsJson.Amount(pricing.Get("prompt")) is not (>= 0 and var input) || ModelsJson.Amount(pricing.Get("completion")) is not (>= 0 and var output)) return null;
        var cut = full.IndexOf(": ", StringComparison.Ordinal);
        var slug = id.Split('/')[0];
        var overrides = pricing.Get("overrides").Items.ToList();
        static bool Timed(JsonElement o) => o.Get("utc_start").Exists || o.Get("utc_days").Exists;
        return new ModelsEntry(id, cut >= 0 ? full[(cut + 2)..] : full,
            cut > 0 ? full[..cut] : makers.GetValueOrDefault(slug) ?? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(slug),
            born, PerMillion(input), PerMillion(output), (long)(ModelsJson.Amount(row.Get("context_length")) ?? 0))
        {
            Tiers = [.. overrides.Where(o => !Timed(o)).Select(Tier).OfType<PriceTier>()],
            PerRequest = ModelsJson.Amount(pricing.Get("request")) is > 0 and var each ? each : null,
            Expires = row.Get("expiration_date").Str,
            Varies = overrides.Any(Timed),
        };
    }

    private static PriceTier? Tier(JsonElement o) =>
        ModelsJson.Amount(o.Get("min_prompt_tokens")) is { } from && ModelsJson.Amount(o.Get("prompt")) is { } input && ModelsJson.Amount(o.Get("completion")) is { } output
            ? new PriceTier((long)from, PerMillion(input), PerMillion(output)) : null;

    /// <summary>0.0000003 times a million isn't quite 0.3.</summary>
    private static double PerMillion(double v) => Math.Round(v * 1e12, MidpointRounding.AwayFromZero) / 1e6;
}
