using System.Globalization;
using System.Text;
using System.Text.Json;

namespace GlassWidgets.Features.Models;

/// <summary>One hour of a live AI app.</summary>
/// <param name="At">The end of the hour these numbers cover.</param>
public sealed record PulseHour(DateTime At)
{
    public long Requests { get; init; }
    public long Errors { get; init; }
    public double Cost { get; init; }
    /// <summary>Seconds.</summary>
    public double? P50 { get; init; }
    public double? P95 { get; init; }
    /// <summary>Requests in each five minutes, oldest first.</summary>
    public List<double> Line { get; init; } = [];

    public double ErrorRate => Requests > 0 ? (double)Errors / Requests : 0;
}

public sealed record PulseChoice(int Minutes = 15, double ErrorAlert = 0.05);

/// <summary>The last hour of a live AI app, from Langfuse: calls to models, failures, speed and cost.</summary>
public sealed class LlmPulseStore : KeyedStore
{
    public static readonly int[] Every = [5, 15, 30, 60];
    public static readonly double[] Alerts = [0.01, 0.02, 0.05, 0.1, 0.25];

    /// <summary>What's kept between launches: the numbers, and whose they are.</summary>
    private sealed record Kept(string Account, PulseHour Hour);

    public LlmPulseStore(bool sample) : base(sample, "llmPulse")
    {
        Choice = Load("choice", new PulseChoice());
        if (sample)
        {
            HasKey = true;
            Hour = new PulseHour(DateTime.UtcNow) { Requests = 1284, Errors = 10, Cost = 3.12, P50 = 1.24, P95 = 4.8, Line = [84, 91, 102, 96, 118, 125, 109, 98, 112, 121, 116, 112] };
        }
        else if (Load<Kept?>("hour", null) is { Account: not null, Hour: { Line: not null } hour } kept && DateTime.UtcNow - hour.At < TimeSpan.FromDays(1)) (Hour, _account, HasKey) = (hour, kept.Account, true);
    }

    public PulseHour? Hour { get; private set; }
    public ModelsProblem? Problem { get; private set; }
    /// <summary>Null until it's known.</summary>
    public bool? HasKey { get; private set; }
    public PulseChoice Choice { get; private set; }
    private string? _account;
    private DateTime? _waitUntil;

    public override TimeSpan Interval => TimeSpan.FromMinutes(Problem == ModelsProblem.Offline ? 5 : Choice.Minutes);

    protected override void KeysChanged() => _waitUntil = null;

    public void SetChoice(PulseChoice c)
    {
        if (c == Choice) return;
        var paced = c.Minutes != Choice.Minutes;
        Publish(() => Choice = c);
        Save("choice", c);
        if (paced) UpdateActive();
    }

    public override async Task Refresh()
    {
        if (!ModelsKeys.IsSaved(ServiceKey.Langfuse))
        {
            Save<Kept?>("hour", null);
            Publish(() => (HasKey, Hour, Problem, _account) = (false, null, null, null));
            return;
        }
        var values = Secrets.Get(ServiceKey.Langfuse);
        if (values?.GetValueOrDefault("key") is not { } secret || values.GetValueOrDefault("public") is not { } open) { Land(null, _account, ModelsProblem.Locked, null); return; }
        if (Secrets.Server(values.GetValueOrDefault("host"), "cloud.langfuse.com") is not { } server) { Land(null, _account, ModelsProblem.Server, null); return; }
        var headers = new Dictionary<string, string> { ["Authorization"] = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{open}:{secret}")) };
        var account = ModelsKeys.Account(new() { ["key"] = $"{server} {open}" });
        // Asked to slow down. That was about these keys, not about new ones.
        if (account == _account && DateTime.UtcNow < _waitUntil) return;
        Answer answer;
        try { answer = await Fetch(server, headers, DateTime.UtcNow); }
        catch (InvalidOperationException) { answer = new(null, ModelsProblem.Unexpected); }
        if (answer.Hour != null) Save<Kept?>("hour", new Kept(account!, answer.Hour));
        Land(answer.Hour, account, answer.Problem, answer.Retry is { } wait ? DateTime.UtcNow.AddSeconds(wait) : null);
    }

    private void Land(PulseHour? hour, string? account, ModelsProblem? problem, DateTime? waitUntil) => Publish(() => Show(hour, account, problem, waitUntil));

    internal void Show(PulseHour? hour, string? account, ModelsProblem? problem, DateTime? waitUntil)
    {
        var pause = Interval;
        HasKey = true;
        // Another project's numbers say nothing about this one.
        if (hour != null || account != _account) Hour = hour;
        (_account, Problem, _waitUntil) = (account, problem, waitUntil);
        if (Interval != pause) UpdateActive();
    }

    /// <summary>The numbers, or why there are none and how many seconds to wait before asking again.</summary>
    private sealed record Answer(PulseHour? Hour, ModelsProblem? Problem, double? Retry = null);

    // ---- Asking Langfuse

    private static async Task<Answer> Fetch(string server, Dictionary<string, string> headers, DateTime now)
    {
        // Two questions: Langfuse can't give percentiles for the whole hour and counts per minute in one.
        var (totals, failed) = await Ask(server, headers, Query(now, false, ("count", "count"), ("totalCost", "sum"), ("latency", "p50"), ("latency", "p95")));
        if (totals == null) return failed!;
        (var minutes, failed) = await Ask(server, headers, Query(now, true, ("count", "count")));
        if (minutes == null) return failed!;
        return ReadHour(totals, minutes, now) is { } hour ? new(hour, null) : new(null, ModelsProblem.Unexpected);
    }

    /// <summary>Generations are the calls to a model. Everything else in a trace is your own code around them.</summary>
    internal static string Query(DateTime now, bool byLevel, params (string Measure, string Aggregation)[] metrics)
    {
        var q = new Dictionary<string, object>
        {
            ["view"] = "observations",
            ["metrics"] = metrics.Select(m => new { measure = m.Measure, aggregation = m.Aggregation }).ToArray(),
            ["dimensions"] = byLevel ? new object[] { new { field = "level" } } : [],
            ["filters"] = new object[] { new { column = "type", @operator = "any of", value = new[] { "GENERATION" }, type = "stringOptions" } },
            ["fromTimestamp"] = ModelsCalendar.Iso(now.AddHours(-1)),
            ["toTimestamp"] = ModelsCalendar.Iso(now),
        };
        if (byLevel)
        {
            q["timeDimension"] = new { granularity = "minute" };
            q["config"] = new { row_limit = 1000 };
        }
        return JsonSerializer.Serialize(q);
    }

    private static async Task<(List<JsonElement>? Rows, Answer? Failed)> Ask(string server, Dictionary<string, string> headers, string query)
    {
        Net.Reply? reply = null;
        // Version 2 is the current one. Servers people run themselves may still be on Langfuse 3, which only has the first.
        foreach (var path in server.EndsWith("cloud.langfuse.com", StringComparison.Ordinal) ? (string[])["v2/metrics"] : ["v2/metrics", "metrics"])
        {
            reply = await Net.Send(ModelsJson.Url($"{server}/api/public/{path}", ("query", query)), headers: headers, timeout: 30);
            if (reply?.Status != 404) break;
        }
        if (reply is { Ok: true } && reply.Json.Get("data") is { IsArray: true } data) return ([.. data.Items], null);
        return (null, new(null, ModelsProblems.From(reply), reply?.Status == 429 ? RetryAfter(reply.Headers.GetValueOrDefault("retry-after")) : null));
    }

    /// <summary>Seconds, when that's what it says and it makes sense. Never more than a day.</summary>
    internal static double RetryAfter(string? header) =>
        double.TryParse(header, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && s is >= 0 and < double.PositiveInfinity ? Math.Min(s, 86_400) : 900;

    // ---- Reading the answer

    /// <summary>Counts can arrive as strings. Latencies are milliseconds, cost is dollars.</summary>
    internal static PulseHour? ReadHour(IReadOnlyList<JsonElement> totals, IReadOnlyList<JsonElement> minutes, DateTime now)
    {
        var line = new double[12];
        double seen = 0, errors = 0;
        foreach (var row in minutes)
        {
            if (ModelsJson.Amount(row.Get("count_count")) is not { } n) return null;
            seen += n;
            if (string.Equals(row.Get("level").Str, "ERROR", StringComparison.OrdinalIgnoreCase)) errors += n;
            // Some versions leave out the "T" and the time zone, and mean UTC, as the date reader does.
            if (row.Get("time_dimension").Date is { } at) line[11 - (int)Math.Clamp((now - at).TotalMinutes / 5, 0, 11)] += n;
        }
        if (totals.Count == 0) return seen == 0 ? new PulseHour(now) : null;
        var first = totals[0];
        if (ModelsJson.Amount(first.Get("count_count")) is not (>= 0 and var count)) return null;
        if (count == 0) return new PulseHour(now);
        return new PulseHour(now)
        {
            Requests = (long)count, Errors = (long)Math.Min(errors, count), Cost = ModelsJson.Amount(first.Get("sum_totalCost")) ?? 0,
            P50 = ModelsJson.Amount(first.Get("p50_latency")) / 1000, P95 = ModelsJson.Amount(first.Get("p95_latency")) / 1000, Line = [.. line],
        };
    }

    // ---- What to say

    public bool ErrorsHigh => Hour is { Errors: > 0 } h && h.ErrorRate >= Choice.ErrorAlert;

    private static string F(double v, string f) => v.ToString(f, CultureInfo.InvariantCulture);

    public static string Seconds(double? v) => v switch
    {
        null => "none", < 0.995 => F(v.Value * 1000, "F0") + "ms", < 9.95 => F(v.Value, "F1") + "s", < 99.5 => F(v.Value, "F0") + "s", _ => Format.Duration(v.Value),
    };

    public static string Rate(double v) => v == 0 ? "0%" : v < 0.001 ? "<0.1%" : F(v * 100, v < 0.0995 ? "F1" : "F0") + "%";

    public static string Count(long n) => n < 10_000 ? n.ToString("N0", CultureInfo.InvariantCulture) : Format.Compact(n);

    /// <summary>How long ago the numbers were read, and what's wrong since. Null when there are none.</summary>
    public string? Age(DateTime now)
    {
        if (Hour is not { } h) return null;
        var at = IsSample ? now : h.At;
        return Problem is { } p ? $"{p.Short()}, {(DateText.Short(at, now) is var s && s == "now" ? "just now" : s + " old")}" : ModelsWords.Ago(at, now);
    }

    public override Glance Glance(DateTime now)
    {
        if (HasKey == false) return new("", "connect Langfuse", Art: new Art.Icon("pulse"));
        if (Hour is not { } hour) return new("", Problem == null ? "checking" : "couldn't check", Art: new Art.Icon("pulse"));
        var gone = IsSample ? TimeSpan.Zero : now - hour.At;
        var old = gone > TimeSpan.FromMinutes(Choice.Minutes * 1.5) || (Problem != null && gone >= TimeSpan.FromMinutes(1));
        var age = DateText.Short(hour.At, now) + " old";
        var refused = Problem is { } p && p.NeedsYou() ? p.Short() : null;
        if (hour.Requests == 0) return new("", refused ?? (old ? age : "quiet this hour"), Art: new Art.Icon("pulse"), Alert: refused != null);
        var line = new Art.Line(hour.Line);
        if (refused != null) return new(Format.Compact(hour.Requests), old ? $"{refused}, {age}" : refused, Art: line, Alert: true);
        if (ErrorsHigh) return new(Rate(hour.ErrorRate).TrimEnd('%'), old ? $"failing, {age}" : "requests failing", "%", line, true);
        return new(Format.Compact(hour.Requests), old ? $"requests, {age}" : "requests this hour", Art: line);
    }
}
