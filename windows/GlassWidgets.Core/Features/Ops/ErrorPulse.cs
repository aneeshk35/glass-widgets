using System.Globalization;
using System.Text.Json;

namespace GlassWidgets.Features.Ops;

/// <summary>In the order they're listed.</summary>
public enum ErrorTrend { Rising, New, Back, Steady }

/// <param name="Events">In the last 24 hours, like Users.</param>
/// <param name="Hours">Events per hour, oldest first.</param>
public sealed record ErrorIssue(string Id, string Title, string Project, string Url, ErrorTrend Trend, long Events, long Users, IReadOnlyList<double> Hours, DateTime? LastSeen)
{
    private string Word => Trend switch
    {
        ErrorTrend.Rising => "Rising", ErrorTrend.New => "New in the last 24 hours", ErrorTrend.Back => "Came back after being resolved", _ => "Steady",
    };

    public string Help(DateTime now)
    {
        var seen = LastSeen is not { } at ? "" : DateText.Short(at, now) is var s && s == "now" ? ", last seen just now" : $", last seen {s} ago";
        return $"{(Project.Length == 0 ? "" : Project + ": ")}{Title}\n{Word}. {Count(Events, "event")} and {Count(Users, "user")} in 24 hours{seen}";
        static string Count(long n, string word) => $"{n.ToString("N0", CultureInfo.CurrentCulture)} {word}{(n == 1 ? "" : "s")}";
    }
}

public sealed class ErrorPulseStore : OpsStore
{
    public ErrorPulseStore(bool sample) : base(sample, "errorPulse", 300)
    {
        FollowKeys();
        if (!sample) return;
        var seen = DateTime.UtcNow.AddMinutes(-4);
        ErrorIssue Make(string id, string title, string project, ErrorTrend trend, int users, double[] hours) => new(id, title, project, "", trend, (long)hours.Sum(), users, hours, seen);
        Issues =
        [
            Make("1", "TimeoutError: payment provider took too long", "api", ErrorTrend.Rising, 214, [4, 6, 5, 3, 2, 2, 1, 2, 4, 5, 6, 8, 7, 9, 8, 10, 9, 12, 14, 19, 31, 52, 78, 96]),
            Make("2", "TypeError: undefined is not a function", "web", ErrorTrend.New, 38, [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 3, 9, 12, 8, 6, 7, 5, 4, 6, 5]),
            Make("3", "KeyError: 'shipping_address'", "worker", ErrorTrend.Back, 9, [0, 1, 0, 0, 2, 0, 0, 0, 1, 0, 0, 3, 1, 0, 0, 2, 0, 1, 0, 4, 2, 1, 0, 2]),
            Make("4", "ConnectionResetError in image resizer", "worker", ErrorTrend.Steady, 61, [6, 5, 7, 6, 4, 3, 3, 2, 4, 6, 8, 7, 9, 8, 7, 6, 8, 9, 7, 6, 5, 6, 7, 6]),
        ];
    }

    public IReadOnlyList<ErrorIssue> Issues { get; private set; } = [];
    /// <summary>There were more than Sentry sends at once.</summary>
    public bool Capped { get; private set; }
    /// <summary>Sentry has no issue of any age for this token, so "no errors" may only mean it can't see the projects.</summary>
    public bool Blank { get; private set; }
    // Only touched by Refresh.
    private (string Key, string Org, string? Host)? _account;
    private const int Page = 100;

    // ---- Reading

    public override async Task Refresh()
    {
        var saved = Secrets.Get(ServiceKey.Sentry);
        if (saved?.GetValueOrDefault("key") is not { } key || saved.GetValueOrDefault("org") is not { } org)
        {
            Forget(null);
            Fail(new(OpsKind.NeedsKey, "Sentry", "Add a Sentry token and your organization to see new and rising errors."));
            return;
        }
        var host = saved.GetValueOrDefault("host");
        if (_account != (key, org, host)) Forget((key, org, host));
        if (Secrets.Server(host, "sentry.io") is not { } server)
        {
            Fail(new(OpsKind.BadKey, "Sentry", "The Sentry server in Accounts can't be used. Enter its address, like sentry.example.com."));
            return;
        }

        // The busiest and the newest, so a new error with few events isn't lost behind loud old ones.
        var found = new Dictionary<string, ErrorIssue>();
        var full = false;
        foreach (var (query, sort) in new[] { ("is:unresolved", "freq"), ("is:unresolved firstSeen:-24h", "new") })
        {
            var r = await Get(server, org, key, query, sort);
            if (r.Problem is { } p) { Fail(p); return; }
            if (Parse(r.Value, DateTime.UtcNow) is not { } list) { Fail(new(OpsKind.Failed, "Sentry")); return; }
            foreach (var i in list) found[i.Id] = i;
            full |= list.Count >= Page;
        }
        var blank = false;
        if (found.Count == 0)
        {
            // Sentry sends the same empty list when the token sees no projects, so look for any issue at all.
            var r = await Get(server, org, key, "", "date", "90d", 1);
            if (r.Problem is { } p) { Fail(p); return; }
            blank = !r.Value.Items.Any();
        }
        var ranked = Ranked(found.Values);
        Publish(() =>
        {
            (Issues, Capped, Blank) = (ranked, full, blank);
            Succeed();
        });
    }

    private void Forget((string, string, string?)? account)
    {
        _account = account;
        Publish(() => { Issues = []; Capped = Blank = false; ForgetAge(); });
    }

    /// <summary>`server` is "https://host:port". Null when the organization can't be one.</summary>
    internal static string? Address(string server, string org, string query, string sort, string period = "24h", int limit = Page)
    {
        // An organization slug is letters, numbers and dashes; anything else would change the address.
        var slug = org.ToLowerInvariant();
        if (slug.Length == 0 || !slug.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return null;
        // -1 is every project the token can open. Without it Sentry only looks at teams the person is on.
        return $"{server}/api/0/organizations/{slug}/issues/?query={Uri.EscapeDataString(query)}&project=-1&statsPeriod={period}&groupStatsPeriod=24h&sort={sort}&limit={limit}&collapse=filtered";
    }

    /// <summary>"sentry.example.com:9000"</summary>
    private static string Place(Uri u) => u.IsDefaultPort ? u.Host : $"{u.Host}:{u.Port}";

    private static async Task<Got<JsonElement>> Get(string server, string org, string key, string query, string sort, string period = "24h", int limit = Page)
    {
        if (Address(server, org, query, sort, period, limit) is not { } url)
            return new OpsProblem(OpsKind.BadKey, "Sentry", "The Sentry organization should be its short name from the web address, like my-team.");
        var host = Place(new Uri(url));
        if (await Net.Send(url, headers: new() { ["Authorization"] = "Bearer " + key }, timeout: 30) is not { } r)
            return new OpsProblem(OpsKind.Offline, "Sentry", $"Can't reach {host}. It will try again by itself.");
        return ProblemIn(r, host, DateTime.UtcNow) is { } p ? p : r.Json;
    }

    internal static OpsProblem? ProblemIn(Net.Reply r, string host, DateTime now) => r.Status switch
    {
        >= 200 and < 300 => null,
        // Keys aren't sent along to another address, so say which one it wants.
        >= 300 and < 400 => Uri.TryCreate(r.Headers.GetValueOrDefault("location"), UriKind.Absolute, out var u) && u.Host.Length > 0 && Place(u) != host
            ? new(OpsKind.BadKey, "Sentry", $"Your Sentry lives at {Place(u)}. Enter that as the server in Accounts.") : new(OpsKind.Failed, "Sentry"),
        401 => new(OpsKind.BadKey, "Sentry"),
        403 => new(OpsKind.BadKey, "Sentry", "This Sentry token can't read issues there. It needs the event:read scope."),
        404 => new(OpsKind.BadKey, "Sentry", $"{host} has no organization by that name for this token. Check it in Accounts."),
        429 => new(OpsKind.Limited, "Sentry", Until: OpsText.Ahead(r.Headers.GetValueOrDefault("x-sentry-rate-limit-reset"), now)),
        >= 500 => new(OpsKind.Failed, "Sentry", "Sentry is having trouble. It will try again by itself."),
        _ => new(OpsKind.Failed, "Sentry"),
    };

    // ---- Parsing

    internal static List<ErrorIssue>? Parse(JsonElement json, DateTime now)
    {
        if (!json.IsArray) return null;
        var found = new List<ErrorIssue>();
        foreach (var i in json.Items)
        {
            if (i.Get("id").Str is not { } id || OpsText.Filled(i.Get("title")) is not { } title) continue;
            var stats = i.Get("stats");
            var points = stats.Get("24h") is { IsArray: true } day ? day : stats.Members.Select(m => m.Value).FirstOrDefault();
            double[] hours = [.. points.Items.Select(p => p.At(1).Num).OfType<double>()];
            // With a time range, "firstSeen" itself means the first event in that range, which would make every issue
            // look new. Only the lifetime one is the real first time.
            found.Add(new(id, title, OpsText.Filled(i.Get("project", "slug")) ?? OpsText.Filled(i.Get("project", "name")) ?? "", i.Get("permalink").Str ?? "",
                TrendOf(i.Get("substatus").Str, i.Get("lifetime", "firstSeen").Date, hours, now),
                OpsText.Whole(i.Get("count")) ?? (long)hours.Sum(), OpsText.Whole(i.Get("userCount")) ?? 0, hours, i.Get("lastSeen").Date));
        }
        return found;
    }

    internal static ErrorTrend TrendOf(string? substatus, DateTime? firstSeen, double[] hours, DateTime now)
    {
        if (substatus == "escalating") return ErrorTrend.Rising;
        // Twice the day's usual rate over the last three hours, with enough events to mean something.
        if (hours.Length >= 12)
        {
            double recent = hours[^3..].Sum() / 3, before = hours[..^3].Sum() / (hours.Length - 3);
            // A first burst is "new", not "rising".
            if (recent * 3 >= 10 && before > 0 && recent >= before * 2) return ErrorTrend.Rising;
        }
        if (firstSeen is { } first && (now - first).TotalDays < 1) return ErrorTrend.New;
        return substatus == "regressed" ? ErrorTrend.Back : ErrorTrend.Steady;
    }

    internal static List<ErrorIssue> Ranked(IEnumerable<ErrorIssue> list) =>
        [.. list.OrderBy(i => i.Trend).ThenByDescending(i => i.Events).ThenByDescending(i => i.Users).ThenBy(i => i.Id, StringComparer.Ordinal)];

    // ---- Showing

    public int Count(ErrorTrend t) => Issues.Count(i => i.Trend == t);
    public long Events => Issues.Sum(i => i.Events);

    /// <summary>Events per hour across every issue. Lists of different lengths end at the same hour.</summary>
    internal List<double> Pulse()
    {
        var all = new double[Issues.Count == 0 ? 0 : Issues.Max(i => i.Hours.Count)];
        foreach (var i in Issues) for (var h = 0; h < i.Hours.Count; h++) all[all.Length - i.Hours.Count + h] += i.Hours[h];
        return [.. all];
    }

    /// <summary>"1 rising, 2 new"</summary>
    public string Trends => string.Join(", ", new[] { (ErrorTrend.Rising, "rising"), (ErrorTrend.New, "new"), (ErrorTrend.Back, "back") }
        .Select(t => (N: Count(t.Item1), Word: t.Item2)).Where(t => t.N > 0).Select(t => $"{t.N} {t.Word}"));

    public string Range => Capped ? $"Last 24 hours, over {Issues.Count - 1} issues" : Issues.Count > 4 ? $"Last 24 hours, +{Issues.Count - 4} more" : "Last 24 hours";

    /// <summary>For tests: what a refresh would have published.</summary>
    internal void Show(List<ErrorIssue> issues, bool capped = false, bool blank = false) => Publish(() => { (Issues, Capped, Blank) = (issues, capped, blank); Succeed(); });

    public override Glance Glance(DateTime now)
    {
        if (Placeholder() is { } g) return g;
        if (Issues.Count == 0) return Aged(Blank ? new("", "no issues found", Art: new Art.Icon("question")) : new("", "no errors today", Art: new Art.Icon("check")), now);
        int rising = Count(ErrorTrend.Rising), fresh = Count(ErrorTrend.New), back = Count(ErrorTrend.Back);
        var caption = rising > 0 ? $"errors, {rising} rising" : fresh > 0 ? $"errors, {fresh} new" : back > 0 ? $"errors, {back} back" : "errors in a day";
        return Aged(new(Format.Compact(Events) + (Capped ? "+" : ""), caption, Art: new Art.Line(Pulse()), Alert: rising > 0 || fresh > 0), now);
    }
}
