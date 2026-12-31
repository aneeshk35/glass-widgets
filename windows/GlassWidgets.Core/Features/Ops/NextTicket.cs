using System.Globalization;
using System.Text;
using System.Text.Json;

namespace GlassWidgets.Features.Ops;

public enum TicketPriority { Low, None, Medium, High, Urgent }

/// <param name="Number">"#123" or "ENG-42".</param>
/// <param name="Place">The repository or Linear team.</param>
/// <param name="HasPull">A pull request that closes it is already open.</param>
public sealed record Ticket(string Id, string Number, string Title, string Place, string Url, string Branch, TicketPriority Priority, DateOnly? Due, DateTime Updated,
    bool Started = false, bool Blocked = false, bool Backlog = false, bool HasPull = false);

public sealed class NextTicketStore : OpsStore
{
    public NextTicketStore(bool sample) : base(sample, "nextTicket", 300)
    {
        FollowKeys();
        if (!sample) return;
        var now = DateTime.UtcNow;
        Total = 7;
        Ticket Make(string number, string title, string place, TicketPriority p, int? due = null, bool started = false) =>
            new(number, number, title, place, "", Slug(number + " " + title), p, due is { } d ? Today(now).AddDays(d) : null, now.AddHours(-2), started);
        Tickets =
        [
            Make("#318", "Checkout fails when the cart holds a gift card", "web", TicketPriority.High, 2),
            Make("ENG-42", "Rate limit the public search endpoint", "Platform", TicketPriority.Medium, 5, true),
            Make("#291", "Show the tax line on receipts", "billing", TicketPriority.None, 9),
            Make("#305", "Sort saved carts by date", "web", TicketPriority.None),
        ];
    }

    public IReadOnlyList<Ticket> Tickets { get; private set; } = [];
    /// <summary>How many are open in all, which can be more than were fetched.</summary>
    public int Total { get; private set; }
    /// <summary>Linear has more than it sent, and doesn't say how many.</summary>
    public bool More { get; private set; }
    /// <summary>One of the two sources that didn't answer while the other did.</summary>
    public OpsProblem? Missing { get; private set; }
    /// <summary>GitHub hid something from this account.</summary>
    public bool Partial { get; private set; }

    internal sealed record Found(List<Ticket> Tickets, int Total, bool More = false, bool Partial = false);
    // Only touched by Refresh: the last good answer of each source.
    private Found? _github, _linear;
    private string? _linearKey;

    // ---- Reading

    private const string GitHubQuery = """
        query($q: String!) {
          search(type: ISSUE, query: $q, first: 60) {
            issueCount
            nodes { ... on Issue {
              id number title url updatedAt
              repository { nameWithOwner }
              labels(first: 20) { nodes { name } }
              milestone { dueOn }
              closedByPullRequestsReferences(first: 1, includeClosedPrs: false) { totalCount }
            } }
          }
        }
        """;

    private const string LinearQuery = """
        query { viewer { assignedIssues(first: 60, orderBy: updatedAt,
          filter: { state: { type: { nin: ["completed", "canceled", "duplicate"] } } }) {
            pageInfo { hasNextPage }
            nodes { id identifier title url branchName priority dueDate updatedAt
              state { type } team { name } projectMilestone { targetDate } labels(first: 20) { nodes { name } } }
        } } }
        """;

    public override async Task Refresh()
    {
        var key = Secrets.Get(ServiceKey.Linear)?.GetValueOrDefault("key");
        if (key != _linearKey)
        {
            (_linear, _linearKey) = (null, key);
            var open = _github?.Total;
            Publish(() => DropLinear(open));
        }

        OpsProblem? githubProblem = null, linearProblem = null;
        var g = await ReadGitHub();
        if (g.Problem == null) _github = g.Value;
        else
        {
            githubProblem = g.Problem;
            // Someone who only uses Linear shouldn't be told about gh forever, but signed-out issues are out of reach.
            if (githubProblem.Kind == OpsKind.NoTool) _github = null;
        }
        if (key != null)
        {
            var l = await ReadLinear(key);
            if (l.Problem == null) _linear = l.Value; else linearProblem = l.Problem;
        }
        // Both down, or the only one: keep what's on screen, with its age.
        if (githubProblem != null && (key == null || linearProblem != null))
        {
            Fail(githubProblem.Kind == OpsKind.NoTool ? linearProblem ?? githubProblem : githubProblem);
            return;
        }
        var all = Ranked([.. _github?.Tickets ?? [], .. _linear?.Tickets ?? []], DateTime.UtcNow);
        var count = (_github?.Total ?? 0) + (_linear?.Total ?? 0);
        var (more, partial) = (_linear?.More == true, _github?.Partial == true);
        var left = githubProblem?.Kind == OpsKind.NoTool ? linearProblem : githubProblem ?? linearProblem;
        Publish(() =>
        {
            (Tickets, Total, More, Missing, Partial) = (all, count, more, left, partial);
            Succeed(left == null ? null : 120);
        });
    }

    /// <summary>Never keeps one account's issues on screen under another key. An empty rest isn't "nothing assigned"
    /// until someone answers again. Inside Publish.</summary>
    internal void DropLinear(int? open)
    {
        List<Ticket> left = [.. Tickets.Where(t => t.Number.StartsWith('#'))];
        (Tickets, Total, More, Missing) = (left, open ?? left.Count, false, null);
        if (left.Count == 0) ForgetAge();
    }

    private static async Task<Got<Found>> ReadGitHub()
    {
        if ((await GitHubOps.Viewer()).Problem is { } who) return who;
        var r = await GitHubOps.GraphQL(GitHubQuery, ("q", "is:issue is:open archived:false assignee:@me sort:updated-desc"));
        if (r.Problem is { } p) return p;
        return ParseGitHub(r.Value.Data) is { } found ? found with { Partial = r.Value.Partial } : new OpsProblem(OpsKind.Failed, "GitHub");
    }

    internal static Found? ParseGitHub(JsonElement data)
    {
        var nodes = data.Get("search", "nodes");
        if (!nodes.IsArray) return null;
        var found = new List<Ticket>();
        foreach (var n in nodes.Items)
        {
            if (n.Get("id").Str is not { } id || n.Get("number").Int is not { } number || n.Get("title").Str is not { } title || n.Get("url").Str is not { } url) continue;
            var labels = Labels(n);
            // The name GitHub itself suggests: "123-fix-the-login-page".
            found.Add(new(id, $"#{number}", title, OpsText.Repo(n.Get("repository", "nameWithOwner").Str ?? ""), url, Slug($"{number} {title}"), PriorityOf(labels),
                Day(n.Get("milestone", "dueOn").Str), n.Get("updatedAt").Date ?? DateTime.MinValue, Blocked: IsBlocked(labels),
                HasPull: n.Get("closedByPullRequestsReferences", "totalCount").Int > 0));
        }
        return new(found, (int)Math.Max(data.Get("search", "issueCount").Int ?? 0, found.Count));
    }

    private static async Task<Got<Found>> ReadLinear(string key)
    {
        // A personal key goes in as it is, without "Bearer".
        if (await Net.Send("https://api.linear.app/graphql", "POST", new() { ["Authorization"] = key }, new { query = LinearQuery }) is not { } r)
            return new OpsProblem(OpsKind.Offline, "Linear");
        if (LinearProblem(r, DateTime.UtcNow) is { } p) return p;
        return ParseLinear(r.Json) is { } found ? found : new OpsProblem(OpsKind.Failed, "Linear");
    }

    internal static OpsProblem? LinearProblem(Net.Reply r, DateTime now)
    {
        var codes = r.Json.Get("errors").Items.Select(e => e.Get("extensions", "code").Str).ToList();
        if (r.Status == 429 || codes.Contains("RATELIMITED"))
            return new(OpsKind.Limited, "Linear", Until: double.TryParse(r.Headers.GetValueOrDefault("retry-after"), NumberStyles.Float, CultureInfo.InvariantCulture, out var wait)
                && wait is > 0 and < 86_400 ? now.AddSeconds(wait) : null);
        if (r.Status is 401 or 403 || codes.Contains("AUTHENTICATION_ERROR")) return new(OpsKind.BadKey, "Linear");
        return r.Ok && codes.Count == 0 ? null : new(OpsKind.Failed, "Linear");
    }

    internal static Found? ParseLinear(JsonElement root)
    {
        var list = root.Get("data", "viewer", "assignedIssues");
        if (!list.Get("nodes").IsArray) return null;
        var found = new List<Ticket>();
        foreach (var n in list.Get("nodes").Items)
        {
            if (n.Get("id").Str is not { } id || n.Get("identifier").Str is not { } number || n.Get("title").Str is not { } title || n.Get("url").Str is not { } url) continue;
            // Linear counts 1 as urgent and 4 as low, with 0 for "no priority".
            var priority = n.Get("priority").Int switch { 1 => TicketPriority.Urgent, 2 => TicketPriority.High, 3 => TicketPriority.Medium, 4 => TicketPriority.Low, _ => TicketPriority.None };
            var state = n.Get("state", "type").Str;
            found.Add(new(id, number, title, n.Get("team", "name").Str ?? "Linear", url, OpsText.Filled(n.Get("branchName")) ?? Slug(number + " " + title), priority,
                Day(n.Get("dueDate").Str) ?? Day(n.Get("projectMilestone", "targetDate").Str), n.Get("updatedAt").Date ?? DateTime.MinValue,
                state == "started", IsBlocked(Labels(n)), state is "backlog" or "triage"));
        }
        return new(found, found.Count, list.Get("pageInfo", "hasNextPage").Bool == true);
    }

    private static List<string> Labels(JsonElement node) => [.. node.Get("labels", "nodes").Items.Select(l => l.Get("name").Str).OfType<string>()];

    // ---- Ranking

    /// <summary>Reads the usual ways teams write a priority: "P1", "priority: high", "prio/2", "critical", "urgent".</summary>
    internal static TicketPriority PriorityOf(IEnumerable<string> labels)
    {
        TicketPriority? best = null;
        foreach (var label in labels)
        {
            var words = new string([.. label.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : ' ')]).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var named = words.Any(w => w is "priority" or "prio" or "severity" or "sev");
            // Too common in other labels ("high contrast") to count by themselves unless they're the whole label.
            var alone = named || words.Length == 1;
            foreach (var w in words)
            {
                TicketPriority? found = w switch
                {
                    "p0" or "sev0" or "urgent" or "critical" or "blocker" or "asap" => TicketPriority.Urgent,
                    "p1" or "sev1" => TicketPriority.High,
                    "p2" or "sev2" => TicketPriority.Medium,
                    "p3" or "p4" or "sev3" or "sev4" => TicketPriority.Low,
                    "high" or "major" or "important" when alone => TicketPriority.High,
                    "medium" or "normal" or "moderate" when alone => TicketPriority.Medium,
                    "low" or "minor" or "trivial" when alone => TicketPriority.Low,
                    "0" when named => TicketPriority.Urgent,
                    "1" when named => TicketPriority.High,
                    "2" when named => TicketPriority.Medium,
                    "3" or "4" when named => TicketPriority.Low,
                    _ => null,
                };
                if (found != null && (best == null || found > best)) best = found;
            }
        }
        return best ?? TicketPriority.None;
    }

    internal static bool IsBlocked(IEnumerable<string> labels) =>
        labels.Any(l => l.ToLowerInvariant() is "blocked" or "on hold" or "on-hold" or "waiting" or "status: blocked" or "status/blocked");

    internal static int Score(Ticket t, DateTime now)
    {
        var s = t.Priority switch { TicketPriority.Urgent => 100, TicketPriority.High => 60, TicketPriority.Medium => 30, TicketPriority.None => 20, _ => 0 };
        if (t.Due is { } due) s += DaysUntil(due, now) switch { < 0 => 60, <= 2 => 45, <= 7 => 25, <= 14 => 10, _ => 0 };
        s += (now - t.Updated).TotalDays switch { < 3 => 8, < 14 => 4, _ => 0 };
        if (t.Started) s += 15;
        if (t.Backlog) s -= 15;
        if (t.HasPull) s -= 25;
        if (t.Blocked) s -= 80;
        return s;
    }

    internal static List<Ticket> Ranked(IEnumerable<Ticket> tickets, DateTime now) =>
        [.. tickets.OrderByDescending(t => Score(t, now)).ThenByDescending(t => t.Updated).ThenBy(t => t.Id, StringComparer.Ordinal)];

    /// <summary>The calendar day a due date names. Both services send a day, not a moment, so it isn't moved to this time zone.</summary>
    internal static DateOnly? Day(string? s) =>
        s?.Length >= 10 && DateOnly.TryParseExact(s.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    /// <summary>The day it is here.</summary>
    internal static DateOnly Today(DateTime utc) => DateOnly.FromDateTime(utc.ToLocalTime());
    internal static int DaysUntil(DateOnly due, DateTime now) => due.DayNumber - Today(now).DayNumber;

    internal static string DueText(DateOnly due, DateTime now) => DaysUntil(due, now) switch
    {
        < 0 and var n => $"{-n}d overdue", 0 => "due today", 1 => "due tomorrow", <= 14 and var n => $"due in {n}d", _ => $"due {OpsText.Day(due)}",
    };

    internal static string Slug(string s)
    {
        var plain = new StringBuilder();
        foreach (var c in s.Normalize(NormalizationForm.FormD).ToLowerInvariant())
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) plain.Append(char.IsAsciiLetterOrDigit(c) ? c : ' ');
        var name = "";
        foreach (var word in plain.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (name.Length > 0 && name.Length + word.Length + 1 > 60) break;
            name += (name.Length == 0 ? "" : "-") + word[..Math.Min(word.Length, 60)];
        }
        return name;
    }

    // ---- Showing

    /// <summary>Why it ranks where it does, in a few words.</summary>
    public static List<string> Reasons(Ticket t, DateTime now)
    {
        var r = new List<string>();
        if (t.Priority == TicketPriority.Urgent) r.Add("urgent");
        if (t.Priority == TicketPriority.High) r.Add("high priority");
        if (t.Due is { } due) r.Add(DueText(due, now));
        if (t.Blocked) r.Add("blocked");
        else if (t.HasPull) r.Add("PR open");
        else if (t.Started) r.Add("in progress");
        return r;
    }

    public static bool Pressing(Ticket t, DateTime now) => !t.Blocked && (t.Priority == TicketPriority.Urgent || (t.Due is { } due && DaysUntil(due, now) <= 0));

    /// <summary>For tests: what a refresh would have published.</summary>
    internal void Show(List<Ticket> tickets, int total, OpsProblem? missing = null, bool partial = false) => Publish(() => { (Tickets, Total, Missing, Partial) = (tickets, total, missing, partial); Succeed(); });

    public override Glance Glance(DateTime now)
    {
        if (Placeholder() is { } g) return g;
        if (Tickets.Count == 0)
            return Aged(Missing == null ? new("", Partial ? "none seen, some hidden" : "nothing assigned", Art: new Art.Icon("check")) : new("", $"{Missing.Service} unchecked", Art: new Art.Icon("question")), now);
        var t = Tickets[0];
        var why = Reasons(t, now);
        // Two reasons when they fit under the number.
        var caption = why.Count == 0 ? Total <= 1 ? "your only issue" : $"first of {Total}{(More ? "+" : "")}"
            : why.Count > 1 && why[0].Length + why[1].Length + 2 <= 26 ? $"{why[0]}, {why[1]}" : why[0];
        return Aged(new(t.Number, caption, Alert: Pressing(t, now)), now);
    }
}
