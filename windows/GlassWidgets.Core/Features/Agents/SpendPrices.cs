using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GlassWidgets.Features.Agents;

/// <summary>Tokens of one kind of request, as Claude Code and Codex log them.</summary>
/// <param name="Input">Sent fresh, not from the cache.</param>
/// <param name="Read">Read from the cache.</param>
/// <param name="Write5">Written to the five-minute cache (Codex: its only cache).</param>
/// <param name="Write60">Written to the one-hour cache.</param>
public readonly record struct SpendTokens(long Input = 0, long Read = 0, long Write5 = 0, long Write60 = 0, long Output = 0, long Searches = 0)
{
    public static SpendTokens operator +(SpendTokens a, SpendTokens b) =>
        new(a.Input + b.Input, a.Read + b.Read, a.Write5 + b.Write5, a.Write60 + b.Write60, a.Output + b.Output, a.Searches + b.Searches);
    public long Prompt() => Input + Read + Write5 + Write60;
}

/// <summary>Dollars per million tokens.</summary>
public sealed record SpendPrice(double Input, double Output, double Read, double Write5, double Write60)
{
    /// <summary>Claude's caching: writing costs 1.25x the input price for five minutes and 2x for an hour.</summary>
    public static SpendPrice Claude(double input, double output, double read) => new(input, output, read, input * 1.25, input * 2);

    public double Cost(SpendTokens t) => (t.Input * Input + t.Read * Read + t.Write5 * Write5 + t.Write60 * Write60 + t.Output * Output) / 1_000_000;
    public bool IsSane() => new[] { Input, Output, Read, Write5, Write60 }.All(p => double.IsFinite(p) && p >= 0 && p < 2000) && Output > 0;
}

/// <summary>A model's price, and another for requests whose prompt is longer than `Above` tokens.</summary>
public sealed record SpendRate(SpendPrice Base, long? Above = null, SpendPrice? Long = null);

/// <summary>Everything about a request that decides its price, apart from the token counts.</summary>
/// <param name="Band">How long the prompt was, in steps that match the places where prices change.</param>
public sealed record SpendUse(string Model, int Band, bool Fast = false, bool Us = false)
{
    private static readonly long[] Steps = [0, 100_000, 200_000, 272_000];

    public static SpendUse Of(string model, long prompt, bool fast = false, bool us = false) => new(model, prompt > 272_000 ? 3 : prompt > 200_000 ? 2 : prompt > 100_000 ? 1 : 0, fast, us);

    /// <summary>More than `limit` tokens. For a limit between two steps this errs on the cheaper side.</summary>
    public bool IsOver(long limit) => Steps[Band] >= limit;

    public string Key => $"{Model}|{Band}|{(Fast ? "f" : "")}{(Us ? "u" : "")}";

    public static SpendUse? Parse(string key)
    {
        var p = key.Split('|');
        return p.Length == 3 && int.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out var band) && band < Steps.Length ? new(p[0], band, p[2].Contains('f'), p[2].Contains('u')) : null;
    }

    /// <summary>"claude-opus-5-6" is "Opus 5.6", "gpt-6.2-sol" is "GPT-6.2 Sol".</summary>
    public static string TitleOf(string model)
    {
        static string Capital(string w) => w.Length == 0 ? w : char.ToUpperInvariant(w[0]) + w[1..];
        var m = SpendPrices.Plain(model);
        if (m.StartsWith("claude-", StringComparison.Ordinal))
        {
            var parts = m[7..].Split('-', StringSplitOptions.RemoveEmptyEntries).ToLookup(p => p.All(char.IsAsciiDigit));
            return string.Join(' ', parts[false].Select(Capital).Append(string.Join('.', parts[true])).Where(w => w.Length > 0));
        }
        if (m.StartsWith("gpt-", StringComparison.Ordinal)) return "GPT-" + string.Join(' ', m[4..].Split('-', StringSplitOptions.RemoveEmptyEntries).Select(Capital));
        return model;
    }
}

/// <summary>
/// What each model costs over the API. Built in from the official pricing pages on 27 December 2026
/// (platform.claude.com/docs/en/about-claude/pricing, developers.openai.com/api/docs/pricing), and refreshed at most once
/// a day from models.dev, which gets a plain request with nothing about you. Any thread.
/// </summary>
public sealed partial class SpendPrices
{
    public static SpendPrices Shared { get; } = new();
    private const string Address = "https://models.dev/api.json";
    /// <summary>Web searches Claude runs itself: $10 per 1,000.</summary>
    private const double Search = 0.01;

    public sealed record Saved(DateTime Checked, string? Tag, Dictionary<string, SpendRate> Rates);

    private volatile Saved? _saved;
    private DateTime _lastTry;
    private readonly SemaphoreSlim _one = new(1);
    private static string FilePath => AppPaths.File("ai-prices.json");

    private SpendPrices()
    {
        try { if (JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(FilePath)) is { Rates: not null } s && s.Rates.Values.All(r => r?.Base is { } b && b.IsSane())) _saved = s; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
    }

    public SpendRate? RateOf(string model)
    {
        var id = Plain(model);
        return _saved?.Rates.GetValueOrDefault(id) ?? BuiltIn.GetValueOrDefault(id);
    }

    /// <summary>Null when there's no price for the model.</summary>
    public double? Cost(SpendTokens t, SpendUse use) => RateOf(use.Model) is { } rate ? Cost(t, use, rate) : null;

    internal static double Cost(SpendTokens t, SpendUse use, SpendRate rate)
    {
        var price = rate is { Above: { } above, Long: { } longer } && use.IsOver(above) ? longer : rate.Base;
        // Fast mode doubles every price, and keeping requests in the US adds a tenth.
        return price.Cost(t) * (use.Fast ? 2 : 1) * (use.Us ? 1.1 : 1) + t.Searches * Search;
    }

    [GeneratedRegex(@"\[1m\]$")] private static partial Regex LongContext();
    [GeneratedRegex(@"-v\d+(:\d+)?$")] private static partial Regex Revision();
    [GeneratedRegex(@"[-@]20\d{6}$|-20\d\d-\d\d-\d\d$")] private static partial Regex Day();

    /// <summary>"us.anthropic.claude-opus-4-5-20251101-v1:0" and "claude-opus-4-5[1m]" are the same model.</summary>
    public static string Plain(string model)
    {
        var m = model.ToLowerInvariant();
        m = m[(m.LastIndexOf('/') + 1)..];
        if (m.IndexOf("anthropic.claude-", StringComparison.Ordinal) is >= 0 and var i) m = m[(i + 10)..];
        return Day().Replace(Revision().Replace(LongContext().Replace(m, ""), ""), "");
    }

    public async Task RefreshIfNeeded()
    {
        await _one.WaitAsync();
        try
        {
            var (old, now) = (_saved, DateTime.UtcNow);
            if (now - (old?.Checked ?? DateTime.MinValue) < TimeSpan.FromDays(1) && old?.Checked <= now || now - _lastTry < TimeSpan.FromHours(1)) return;
            _lastTry = now;
            if (await Net.Send(Address, headers: old?.Tag is { } tag ? new() { ["If-None-Match"] = tag } : null, timeout: 60) is not { } reply) return;
            Saved next;
            if (reply.Status == 304 && old != null) next = old with { Checked = now };
            else if (reply.Ok && Parse(reply.Json) is { Count: > 0 } rates) next = new(now, reply.Headers.GetValueOrDefault("etag"), rates);
            else return;
            _saved = next;
            AppPaths.WriteSafely(FilePath, JsonSerializer.SerializeToUtf8Bytes(next));
        }
        finally { _one.Release(); }
    }

    internal static Dictionary<string, SpendRate>? Parse(JsonElement all)
    {
        var rates = new Dictionary<string, SpendRate>();
        foreach (var provider in new[] { "anthropic", "openai" })
        {
            var models = all.Get(provider, "models");
            if (!models.IsObject) return null;
            // Dated versions first, so an old one's price never replaces what the plain name costs now.
            foreach (var model in models.Members.OrderBy(m => Plain(m.Name) == m.Name))
            {
                var cost = model.Value.Get("cost");
                if (PriceOf(cost, provider) is not { } price || !price.IsSane()) continue;
                var rate = new SpendRate(price);
                var tier = cost.Get("tiers").At(0);
                if (tier.Get("tier", "type").Str == "context" && tier.Get("tier", "size").Int is > 0 and var size)
                {
                    // A long price that can't be read would undercount, so the model is skipped instead.
                    if (PriceOf(tier, provider) is not { } longer || !longer.IsSane()) continue;
                    rate = new(price, size, longer);
                }
                rates[Plain(model.Name)] = rate;
            }
        }
        return rates;
    }

    private static SpendPrice? PriceOf(JsonElement c, string provider)
    {
        if (c.Get("input").Num is not { } input || c.Get("output").Num is not { } output) return null;
        // OpenAI models before 5.6 don't charge extra for cache writes.
        var write = c.Get("cache_write").Num ?? (provider == "anthropic" ? input * 1.25 : input);
        return new(input, output, c.Get("cache_read").Num ?? input, write, provider == "anthropic" ? input * 2 : write);
    }

    internal static readonly Dictionary<string, SpendRate> BuiltIn = MakeBuiltIn();

    private static Dictionary<string, SpendRate> MakeBuiltIn()
    {
        static SpendRate Claude(double i, double o, double read) => new(SpendPrice.Claude(i, o, read));
        static SpendRate Gpt(double i, double o, double read, bool write = true, bool longer = true)
        {
            var w = write ? i * 1.25 : i;
            // Over 272k tokens a request costs twice the input price and 1.5 times the output price.
            return new(new(i, o, read, w, w), longer ? 272_000 : null, longer ? new(i * 2, o * 1.5, read * 2, w * 2, w * 2) : null);
        }
        return new()
        {
            ["claude-fable-5-2"] = Claude(8, 40, 0.20), ["claude-mythos-5-2"] = Claude(8, 40, 0.20),
            ["claude-fable-5-1"] = Claude(10, 50, 0.25), ["claude-mythos-5-1"] = Claude(10, 50, 0.25),
            ["claude-fable-5"] = Claude(10, 50, 1), ["claude-mythos-5"] = Claude(10, 50, 1),
            ["claude-opus-5-6"] = Claude(4, 20, 0.20), ["claude-opus-5-5"] = Claude(4, 20, 0.20),
            ["claude-opus-5"] = Claude(5, 25, 0.50), ["claude-opus-4-8"] = Claude(5, 25, 0.50), ["claude-opus-4-7"] = Claude(5, 25, 0.50),
            ["claude-opus-4-6"] = Claude(5, 25, 0.50), ["claude-opus-4-5"] = Claude(5, 25, 0.50),
            ["claude-opus-4-1"] = Claude(15, 75, 1.50), ["claude-opus-4"] = Claude(15, 75, 1.50),
            ["claude-sonnet-5-6"] = Claude(2, 10, 0.10), ["claude-sonnet-5-5"] = Claude(2, 10, 0.10), ["claude-sonnet-5"] = Claude(2, 10, 0.20),
            ["claude-sonnet-4-6"] = Claude(3, 15, 0.30), ["claude-sonnet-4-5"] = Claude(3, 15, 0.30), ["claude-sonnet-4"] = Claude(3, 15, 0.30),
            ["claude-haiku-5-5"] = new(SpendPrice.Claude(0.10, 0.50, 0.01), 100_000, SpendPrice.Claude(0.50, 2.50, 0.05)),
            ["claude-haiku-4-5"] = Claude(1, 5, 0.10),
            ["gpt-6.3-astra"] = Gpt(8, 40, 0.40), ["gpt-6.2-astra"] = Gpt(8, 40, 0.40), ["gpt-6-astra"] = Gpt(10, 50, 1),
            ["gpt-6.2-sol"] = Gpt(2, 10, 0.10), ["gpt-6.1-sol"] = Gpt(2, 10, 0.10), ["gpt-6-sol"] = Gpt(2, 10, 0.20),
            ["gpt-6.1-terra"] = Gpt(1, 5, 0.05), ["gpt-6-luna"] = Gpt(0.10, 0.50, 0.01),
            ["gpt-5.6-sol"] = Gpt(5, 30, 0.50), ["gpt-5.6-terra"] = Gpt(2, 12, 0.20), ["gpt-5.6-luna"] = Gpt(0.20, 1.20, 0.02),
            ["gpt-5.5"] = Gpt(5, 30, 0.50, write: false), ["gpt-5.4"] = Gpt(2.5, 15, 0.25, write: false),
            ["gpt-5.4-mini"] = Gpt(0.75, 4.5, 0.075, false, false), ["gpt-5.4-nano"] = Gpt(0.20, 1.25, 0.02, false, false),
            ["gpt-5.3-codex"] = Gpt(1.75, 14, 0.175, false, false), ["gpt-5.2"] = Gpt(1.75, 14, 0.175, false, false),
            ["gpt-5.1"] = Gpt(1.25, 10, 0.125, false, false),
        };
    }
}
