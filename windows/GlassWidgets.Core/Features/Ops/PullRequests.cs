using System.Text.Json;

namespace GlassWidgets.Features.Ops;

/// <summary>Why a pull request is on the list, most pressing first.</summary>
public enum PullNeed { Review, Failing, Changes, Conflict, Behind, Ready, Unreviewed, Checking }

/// <param name="Unchecked">Nothing tests it, so "passed" would be wrong.</param>
/// <param name="Method">MERGE, SQUASH or REBASE when it can be merged from here, else null.</param>
public sealed record PullItem(string Id, long Number, string Title, string Repo, string Url, DateTime Updated, PullNeed Need, string Head = "", bool Unchecked = false, string? Method = null)
{
    public bool Alert => Need is PullNeed.Failing or PullNeed.Changes or PullNeed.Conflict;

    public string Reason => Need switch
    {
        PullNeed.Review => "Review", PullNeed.Failing => "Checks failed", PullNeed.Changes => "Changes asked", PullNeed.Conflict => "Conflict",
        PullNeed.Behind => "Behind", PullNeed.Ready => "Ready", PullNeed.Unreviewed => Unchecked ? "No checks" : "Passed", _ => "Checking",
    };

    public string Help => Need switch
    {
        PullNeed.Review => "Your review was requested",
        PullNeed.Failing => "Checks failed on your pull request",
        PullNeed.Changes => "A reviewer asked for changes",
        PullNeed.Conflict => "It conflicts with the branch it merges into",
        PullNeed.Behind => "Approved, but it needs the latest changes from the branch it merges into",
        PullNeed.Ready => Unchecked ? "Approved. It has no checks, so merge it on GitHub" : "Approved, and every check passed",
        PullNeed.Unreviewed => Unchecked ? "It has no checks, and nobody reviewed it yet" : "Every check passed, and nobody reviewed it yet",
        _ => "GitHub is still working out whether it can merge",
    };

    public string Icon => Need switch
    {
        PullNeed.Review => "eye", PullNeed.Failing => "x", PullNeed.Changes => "message", PullNeed.Conflict => "branch", PullNeed.Behind => "down",
        PullNeed.Ready or PullNeed.Unreviewed => "check", _ => "more",
    };
}

public sealed class PullRequestsStore : OpsStore
{
    public PullRequestsStore(bool sample) : base(sample, "pullRequests", 120)
    {
        TeamReviews = Load("teamReviews", true);
        if (!sample) return;
        var now = DateTime.UtcNow;
        Reviews = 2;
        Items =
        [
            new("1", 482, "Retry webhooks that time out", "acme/api", "", now.AddSeconds(-2_400), PullNeed.Review),
            new("2", 479, "Move billing to the new ledger", "acme/billing", "", now.AddSeconds(-9_000), PullNeed.Review),
            new("3", 311, "Faster search on the orders page", "acme/web", "", now.AddSeconds(-1_200), PullNeed.Failing),
            new("4", 476, "Drop the old session table", "acme/api", "", now.AddSeconds(-14_000), PullNeed.Ready, Method: "SQUASH"),
        ];
    }

    public IReadOnlyList<PullItem> Items { get; private set; } = [];
    /// <summary>Review requests on GitHub, which can be more than were fetched.</summary>
    public int Reviews { get; private set; }
    /// <summary>GitHub hid something from this account.</summary>
    public bool Partial { get; private set; }
    public bool TeamReviews { get; private set; }
    private readonly HashSet<string> _merging = [];
    private int _quickLooks;

    public bool IsMerging(PullItem item) => _merging.Contains(item.Id);

    public void SetTeamReviews(bool on)
    {
        Publish(() => TeamReviews = on);
        Save("teamReviews", on);
        RefreshNow();
    }

    // ---- Reading

    private const string Fields = """
        id number title url isDraft state updatedAt headRefOid mergeable mergeStateStatus reviewDecision
        isInMergeQueue isMergeQueueEnabled autoMergeRequest { enabledAt }
        latestOpinionatedReviews(first: 20, writersOnly: true) { nodes { state } }
        commits(last: 1) { nodes { commit { statusCheckRollup { state } } } }
        repository { nameWithOwner viewerPermission viewerDefaultMergeMethod mergeCommitAllowed squashMergeAllowed rebaseMergeAllowed }
        """;

    private const string ListQuery = $$"""
        query($reviews: String!, $mine: String!) {
          reviews: search(type: ISSUE, query: $reviews, first: 20) {
            issueCount
            nodes { ... on PullRequest { id number title url updatedAt headRefOid repository { nameWithOwner } } }
          }
          mine: search(type: ISSUE, query: $mine, first: 40) { nodes { ... on PullRequest { {{Fields}} } } }
        }
        """;

    private const string OneQuery = $$"""query($id: ID!) { node(id: $id) { ... on PullRequest { {{Fields}} } } }""";

    public override async Task Refresh()
    {
        if ((await GitHubOps.Viewer()).Problem is { } who) { Fail(who); return; }
        var asked = TeamReviews ? "review-requested:@me" : "user-review-requested:@me";
        var r = await GitHubOps.GraphQL(ListQuery,
            ("reviews", $"is:pr is:open archived:false draft:false {asked} sort:updated-desc"),
            ("mine", "is:pr is:open archived:false draft:false author:@me sort:updated-desc"));
        if (r.Problem is { } p) { Fail(p); return; }
        if (Parse(r.Value.Data) is not var (items, reviews)) { Fail(new(OpsKind.Failed, "GitHub")); return; }
        Publish(() =>
        {
            (Items, Reviews, Partial) = (items, reviews, r.Value.Partial);
            // GitHub works out "can it merge" only once asked, and usually has it seconds later.
            var waiting = items.Any(i => i.Need == PullNeed.Checking);
            _quickLooks = waiting ? _quickLooks + 1 : 0;
            Succeed(waiting && _quickLooks <= 3 ? 15 : null);
        });
    }

    /// <summary>Null when either half of the answer is missing, so half an answer never looks like "all clear".</summary>
    internal static (List<PullItem> Items, int Reviews)? Parse(JsonElement data)
    {
        JsonElement asked = data.Get("reviews", "nodes"), own = data.Get("mine", "nodes");
        if (!asked.IsArray || !own.IsArray) return null;
        var items = asked.Items.Select(n => Item(n, PullNeed.Review))
            .Concat(own.Items.Select(n => Need(n) is { } need ? Item(n, need) : null))
            .OfType<PullItem>().OrderBy(i => i.Need).ThenByDescending(i => i.Updated).ToList();
        return (items, (int)Math.Max(OpsText.Whole(data.Get("reviews", "issueCount")) ?? 0, items.Count(i => i.Need == PullNeed.Review)));
    }

    private static PullItem? Item(JsonElement pr, PullNeed need)
    {
        if (pr.Get("id").Str is not { } id || pr.Get("number").Int is not { } number || pr.Get("title").Str is not { } title || pr.Get("url").Str is not { } url
            || pr.Get("repository", "nameWithOwner").Str is not { } repo) return null;
        return new(id, number, title, repo, url, pr.Get("updatedAt").Date ?? DateTime.MinValue, need, pr.Get("headRefOid").Str ?? "",
            need != PullNeed.Review && Checks(pr) == null, need == PullNeed.Ready ? Method(pr) : null);
    }

    /// <summary>The combined result of the last commit's checks, or null when it has none.</summary>
    private static string? Checks(JsonElement pr) => pr.Get("commits", "nodes").At(0).Get("commit", "statusCheckRollup", "state").Str;

    /// <summary>What one of your own pull requests needs from you, or null when it's waiting on someone else.</summary>
    internal static PullNeed? Need(JsonElement pr)
    {
        if (pr.Get("state").Str != "OPEN" || pr.Get("isDraft").Bool != false) return null;
        string? checks = Checks(pr), decision = pr.Get("reviewDecision").Str;
        var votes = pr.Get("latestOpinionatedReviews", "nodes").Items.Select(v => v.Get("state").Str).ToList();
        // Repositories that don't require reviews report no decision, so count the reviews there.
        var refused = decision == "CHANGES_REQUESTED" || (decision == null && votes.Contains("CHANGES_REQUESTED"));
        var approved = decision == "APPROVED" || (decision == null && votes.Contains("APPROVED") && !refused);

        if (checks is "FAILURE" or "ERROR") return PullNeed.Failing;
        if (refused) return PullNeed.Changes;
        string? mergeable = pr.Get("mergeable").Str, state = pr.Get("mergeStateStatus").Str;
        if (mergeable == "CONFLICTING") return PullNeed.Conflict;
        // Already on its way in without you.
        if (pr.Get("isInMergeQueue").Bool == true || pr.Get("autoMergeRequest").IsObject) return null;
        // Many repositories have no checks at all. One that requires some isn't CLEAN without them.
        if (checks is not ("SUCCESS" or null) || !(approved || decision == null)) return null;
        if (mergeable == "UNKNOWN" || state == "UNKNOWN") return PullNeed.Checking;
        if (mergeable != "MERGEABLE") return null;
        if (approved && state == "BEHIND") return PullNeed.Behind;
        if (state is not ("CLEAN" or "HAS_HOOKS")) return null;
        return approved ? PullNeed.Ready : PullNeed.Unreviewed;
    }

    private static readonly (string Name, string Setting)[] Methods = [("SQUASH", "squashMergeAllowed"), ("MERGE", "mergeCommitAllowed"), ("REBASE", "rebaseMergeAllowed")];

    /// <summary>
    /// The way this repository merges, or null when you can't merge it from here. Right after a push checks can be
    /// missing because they haven't begun, so without any there's no merging from here.
    /// </summary>
    internal static string? Method(JsonElement pr)
    {
        var repo = pr.Get("repository");
        if (Checks(pr) == null || pr.Get("isMergeQueueEnabled").Bool != false || repo.Get("viewerPermission").Str is not ("ADMIN" or "MAINTAIN" or "WRITE")) return null;
        var allowed = Methods.Where(m => repo.Get(m.Setting).Bool == true).Select(m => m.Name).ToList();
        return repo.Get("viewerDefaultMergeMethod").Str is { } usual && allowed.Contains(usual) ? usual : allowed.FirstOrDefault();
    }

    // ---- Merging

    /// <summary>Whether a fresh look at the pull request still shows exactly what the person agreed to merge.</summary>
    internal static bool StillSafe(JsonElement pr, PullItem item) =>
        item.Head.Length > 0 && pr.Get("headRefOid").Str == item.Head && item.Method is { } wanted && Need(pr) == PullNeed.Ready && Method(pr) == wanted;

    /// <summary>UI thread.</summary>
    public void Merge(PullItem item)
    {
        if (IsSample || item.Need != PullNeed.Ready || item.Method is not { } method || !_merging.Add(item.Id)) return;
        Publish(() => { });
        _ = Task.Run(async () =>
        {
            string outcome;
            try { outcome = await TryMerge(item, method); }
            catch (Exception e) { Log.Error("merge", e); outcome = $"Something went wrong. Open #{item.Number} before you try again."; }
            Say(outcome);
            Publish(() => _merging.Remove(item.Id));
            RefreshNow();
        });
    }

    private static async Task<string> TryMerge(PullItem item, string method)
    {
        JsonElement node = default;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) await Task.Delay(2000);
            var look = await GitHubOps.GraphQL(OneQuery, ("id", item.Id));
            if (look.Problem != null) return $"Couldn't check #{item.Number} again, so it wasn't merged.";
            node = look.Value.Data.Get("node");
            if (Need(node) != PullNeed.Checking) break;
        }
        if (!StillSafe(node, item)) return $"#{item.Number} changed since you looked, so it wasn't merged.";
        // GitHub itself refuses when the branch moved on after that look.
        var r = await GitHubOps.GraphQL("""
            mutation($id: ID!, $head: GitObjectID!, $method: PullRequestMergeMethod!) {
              mergePullRequest(input: { pullRequestId: $id, expectedHeadOid: $head, mergeMethod: $method }) { pullRequest { merged } }
            }
            """, ("id", item.Id), ("head", item.Head), ("method", method));
        if (r.Problem is { } p)
            return p.Kind == OpsKind.Offline ? $"Lost touch with GitHub. Open #{item.Number} before you try again." : "Not merged. " + (p.Reason ?? p.Text);
        return r.Value.Data.Get("mergePullRequest", "pullRequest", "merged").Bool == true
            ? $"Merged #{item.Number} in {OpsText.Repo(item.Repo)}." : $"GitHub didn't confirm the merge. Open #{item.Number} to check.";
    }

    // ---- Showing

    public int Count(PullNeed need) => need == PullNeed.Review ? Reviews : Items.Count(i => i.Need == need);
    /// <summary>Everything on the list, also what isn't shown.</summary>
    public int All => Reviews + Items.Count(i => i.Need != PullNeed.Review);
    /// <summary>What needs the person now. A merge GitHub is still working out doesn't.</summary>
    public int Total => All - Count(PullNeed.Checking);

    /// <summary>Up to `n` rows: the newest of each kind first, so ten review requests can't hide a failed check.</summary>
    public List<PullItem> Top(int n)
    {
        var first = Items.DistinctBy(i => i.Need);
        var picked = first.Concat(Items).Distinct().Take(n).ToHashSet();
        return [.. Items.Where(picked.Contains)];
    }

    public string Summary
    {
        get
        {
            var parts = new List<string>();
            void Add(int n, string words) { if (n > 0) parts.Add($"{n} {words}"); }
            Add(Count(PullNeed.Review), "to review");
            Add(Count(PullNeed.Failing), "failing");
            Add(Count(PullNeed.Changes) + Count(PullNeed.Conflict) + Count(PullNeed.Behind), "to fix");
            Add(Count(PullNeed.Ready), "ready to merge");
            if (parts.Count < 4) Add(Count(PullNeed.Unreviewed), "not reviewed");
            if (parts.Count < 4) Add(Count(PullNeed.Checking), "being checked");
            return string.Join("  ·  ", parts);
        }
    }

    /// <summary>For tests: what a refresh would have published.</summary>
    internal void Show(List<PullItem> items, int reviews, bool partial = false) => Publish(() => { (Items, Reviews, Partial) = (items, reviews, partial); Succeed(); });

    public override Glance Glance(DateTime now)
    {
        if (Placeholder() is { } g) return g;
        var total = Total;
        if (total == 0)
            return Aged(Count(PullNeed.Checking) > 0 ? new("", "checking a merge", Art: new Art.Icon("more"))
                : new("", Partial ? "clear, some hidden" : "nothing needs you", Art: new Art.Icon("check")), now);
        var fixes = Count(PullNeed.Failing) + Count(PullNeed.Changes) + Count(PullNeed.Conflict);
        var one = total == 1;
        var caption = fixes > 0 ? fixes == total ? one ? "PR to fix" : "PRs to fix" : $"PRs, {fixes} to fix"
            : Count(PullNeed.Review) == total ? one ? "PR to review" : "PRs to review"
            : Count(PullNeed.Ready) == total ? one ? "PR to merge" : "PRs to merge"
            : one ? "PR needs you" : "PRs need you";
        return Aged(new($"{total}", caption, Art: new Art.Dots(Math.Min(total, 12), Math.Clamp(total, 5, 12)), Alert: fixes > 0), now);
    }
}
