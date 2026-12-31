using System.Globalization;
using System.Text;
using System.Text.Json;

namespace GlassWidgets.Features.Ops;

/// <summary>The parsing, ranking and safety rules of the GitHub, ticket, deploy and error widgets, against made-up replies in the documented shapes.</summary>
internal sealed class OpsSelfTest : SelfTest
{
    private static readonly DateTime Now = DateTime.UtcNow;

    public override Task Run()
    {
        GitHub(); Pulls(); Builds(); Tickets(); Deploys(); Errors(); Shared();
        return Task.CompletedTask;
    }

    private static JsonElement El(object o) => JsonSerializer.SerializeToElement(o);
    private static string Iso(DateTime d) => d.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    private static Net.Reply Reply(int status, string body, params (string, string)[] headers) => new(status, Encoding.UTF8.GetBytes(body), headers.ToDictionary(h => h.Item1, h => h.Item2));
    private static string Unix(DateTime d) => ((long)(d - DateTime.UnixEpoch).TotalSeconds).ToString(CultureInfo.InvariantCulture);

    // ---- gh

    private void GitHub()
    {
        static OpsKind Kind(int status, string o, string err, bool timedOut = false) => GitHubOps.Classify(new(status, o, err, timedOut)).Kind;
        Equal(Kind(4, "", "To get started with GitHub CLI, please run:  gh auth login"), OpsKind.SignedOut, "gh: no account");
        Equal(Kind(1, """{"message":"Bad credentials","status":"401"}""", "gh: Bad credentials (HTTP 401)"), OpsKind.SignedOut, "gh: expired token");
        Equal(Kind(1, "", "gh: API rate limit exceeded for user ID 1."), OpsKind.Limited, "gh: primary limit");
        Equal(Kind(1, "", "gh: You have exceeded a secondary rate limit. (HTTP 403)"), OpsKind.Limited, "gh: secondary limit");
        Equal(Kind(1, """{"errors":[{"type":"RATE_LIMITED"}]}""", "gh: x"), OpsKind.Limited, "gh: limit in reply");
        Equal(Kind(1, "", "error connecting to api.github.com\ncheck your internet connection or https://githubstatus.com"), OpsKind.Offline, "gh: offline");
        Equal(Kind(1, "", "Post \"https://api.github.com/graphql\": dial tcp 140.82.1.1:443: connectex: No connection could be made because the target machine actively refused it."), OpsKind.Offline, "gh: refused connection");
        Equal(Kind(1, "", "Post \"https://api.github.com/graphql\": read tcp: wsarecv: An existing connection was forcibly closed by the remote host."), OpsKind.Offline, "gh: cut connection");
        Equal(Kind(-1, "", "", true), OpsKind.Offline, "gh: slow");
        var down = GitHubOps.Classify(new(1, "", "gh: HTTP 502"));
        Check(down is { Kind: OpsKind.Failed, Http: 502 } && down.Text.Contains("having trouble"), "gh: server error");
        Equal(GitHubOps.Classify(new(1, "", "gh: http ")).Http, null, "gh: cut off status");
        var sso = GitHubOps.Classify(new(1, """{"message":"Resource protected by organization SAML enforcement."}""", "gh: Resource protected (HTTP 403)"));
        Check(sso is { Http: 403, Reason: "Resource protected by organization SAML enforcement." }, "gh: status and reason");
        Equal(GitHubOps.Refusal(J.Parse("""{"data":{"mergePullRequest":null},"errors":[{"message":"Head branch was modified."}]}""")), "Head branch was modified.", "gh: merge refusal");
        Equal(GitHubOps.ReadReply(J.Parse("""{"data":{"viewer":{"login":"a"}}}"""))?.Partial, false, "graphql: whole");
        Equal(GitHubOps.ReadReply(J.Parse("""{"data":{"mine":{"nodes":[]}},"errors":[{"type":"FORBIDDEN"}]}"""))?.Partial, true, "graphql: partial");
        Check(GitHubOps.ReadReply(J.Parse("""{"data":{"mergePullRequest":null},"errors":[{"message":"x"}]}""")) == null, "graphql: empty is a failure");
        Check(GitHubOps.ReadReply(J.Parse("""{"data":{"mine":{}},"errors":[{"type":"RATE_LIMITED"}]}""")) == null, "graphql: limited is a failure");
        Check(GitHubOps.ReadReply(J.Parse("")) == null && GitHubOps.ReadReply(J.Parse("<html>")) == null && GitHubOps.ReadReply(J.Parse("""{"data":[]}""")) == null, "graphql: not a reply");
    }

    // ---- Pull requests

    private static JsonElement Pull(string id = "PR_1", string mergeable = "MERGEABLE", string state = "CLEAN", string? decision = "APPROVED", string? checks = "SUCCESS", string[]? votes = null,
        string permission = "WRITE", bool queue = false, bool inQueue = false, bool auto = false, bool squash = true, string head = "abc", bool draft = false, bool open = true) => El(new
        {
            id, number = 12, title = "Made up", url = "https://github.com/acme/api/pull/12", isDraft = draft, state = open ? "OPEN" : "MERGED", updatedAt = "2026-01-10T10:00:00Z",
            headRefOid = head, mergeable, mergeStateStatus = state, reviewDecision = decision, isInMergeQueue = inQueue, isMergeQueueEnabled = queue,
            autoMergeRequest = auto ? new { enabledAt = "2026-01-10T10:00:00Z" } : null, latestOpinionatedReviews = new { nodes = (votes ?? ["APPROVED"]).Select(v => new { state = v }) },
            commits = new { nodes = new[] { new { commit = new { statusCheckRollup = checks == null ? null : new { state = checks } } } } },
            repository = new { nameWithOwner = "acme/api", viewerPermission = permission, viewerDefaultMergeMethod = "SQUASH", mergeCommitAllowed = true, squashMergeAllowed = squash, rebaseMergeAllowed = false },
        });

    private void Pulls()
    {
        void Needs(JsonElement pr, PullNeed? want, string what) => Equal(PullRequestsStore.Need(pr), want, "pr: " + what);
        Needs(Pull(), PullNeed.Ready, "ready");
        Needs(Pull(state: "HAS_HOOKS"), PullNeed.Ready, "hooks still ready");
        Needs(Pull(mergeable: "UNKNOWN", state: "UNKNOWN"), PullNeed.Checking, "unknown is checking");
        Needs(Pull(state: "UNSTABLE", checks: "FAILURE"), PullNeed.Failing, "failing");
        Needs(Pull(state: "BLOCKED", checks: "PENDING"), null, "pending isn't ready");
        Needs(Pull(checks: null), PullNeed.Ready, "a repository without checks");
        Needs(Pull(decision: null, checks: null, votes: []), PullNeed.Unreviewed, "no checks, no review");
        Needs(Pull(state: "BLOCKED", checks: null), null, "checks still to come");
        Needs(Pull(state: "UNSTABLE", checks: "EXPECTED"), null, "checks expected");
        Needs(Pull(checks: "PENDING"), null, "checks running");
        Needs(Pull(state: "BLOCKED"), null, "blocked isn't ready");
        Needs(Pull(state: "BEHIND"), PullNeed.Behind, "behind");
        Needs(Pull(mergeable: "CONFLICTING", state: "DIRTY"), PullNeed.Conflict, "conflict");
        Needs(Pull(state: "BLOCKED", decision: "CHANGES_REQUESTED"), PullNeed.Changes, "changes");
        Needs(Pull(state: "BLOCKED", decision: "REVIEW_REQUIRED", votes: []), null, "waiting for review");
        Needs(Pull(decision: null), PullNeed.Ready, "approved without a rule");
        Needs(Pull(decision: null, votes: ["APPROVED", "CHANGES_REQUESTED"]), PullNeed.Changes, "refused without a rule");
        Needs(Pull(decision: null, votes: []), PullNeed.Unreviewed, "nobody reviewed");
        Needs(Pull(inQueue: true), null, "in queue");
        Needs(Pull(auto: true), null, "merges by itself");
        Needs(Pull(draft: true), null, "draft");
        Needs(Pull(open: false), null, "merged");
        Needs(default, null, "nothing");
        Equal(PullRequestsStore.Method(Pull()), "SQUASH", "method: usual");
        Equal(PullRequestsStore.Method(Pull(squash: false)), "MERGE", "method: allowed one");
        Equal(PullRequestsStore.Method(Pull(permission: "READ")), null, "method: read only");
        Equal(PullRequestsStore.Method(Pull(queue: true)), null, "method: queue");
        Equal(PullRequestsStore.Method(Pull(checks: null)), null, "method: no merging here without checks");

        var asked = new { issueCount = 31, nodes = new object?[] { new { id = "R1", number = 3, title = "Look", url = "https://github.com/acme/web/pull/3", updatedAt = "2026-01-09T10:00:00Z", headRefOid = "f", repository = new { nameWithOwner = "acme/web" } }, null } };
        var parsed = PullRequestsStore.Parse(El(new { reviews = asked, mine = new { nodes = new object[] { Pull("A"), Pull("B", state: "UNSTABLE", checks: "ERROR"), Pull("C", mergeable: "UNKNOWN", state: "UNKNOWN"), new { } } } }));
        Equal(parsed?.Items.Select(i => i.Id), ["R1", "B", "A", "C"], "list: order");
        Equal(parsed?.Reviews, 31, "list: review total");
        Equal(parsed?.Items.Where(i => i.Method != null).Select(i => i.Id), ["A"], "list: only ready can merge");
        Equal(PullRequestsStore.Parse(El(new { reviews = asked, mine = new { nodes = new[] { Pull("D", decision: null, checks: null, votes: []) } } }))?.Items[^1].Reason, "No checks", "list: never says passed without checks");
        Check(PullRequestsStore.Parse(El(new { reviews = asked, mine = (object?)null })) == null, "list: half an answer is none");

        var item = parsed!.Value.Items.First(i => i.Id == "A");
        Check(PullRequestsStore.StillSafe(Pull("A"), item), "merge: same");
        Check(!PullRequestsStore.StillSafe(Pull("A", head: "def"), item), "merge: new commit");
        Check(!PullRequestsStore.StillSafe(Pull("A", checks: "FAILURE"), item), "merge: new failure");
        Check(!PullRequestsStore.StillSafe(Pull("A", checks: null), item), "merge: checks gone");
        Check(!PullRequestsStore.StillSafe(Pull("A", decision: "REVIEW_REQUIRED"), item), "merge: approval gone");
        Check(!PullRequestsStore.StillSafe(Pull("A", mergeable: "UNKNOWN"), item), "merge: still unknown");
        Check(!PullRequestsStore.StillSafe(Pull("A", squash: false), item), "merge: other method");
        Check(!PullRequestsStore.StillSafe(default, item), "merge: gone");
        Check(!PullRequestsStore.StillSafe(Pull("A", head: ""), item with { Head = "" }), "merge: unknown commit");

        var s = new PullRequestsStore(false);
        Equal(s.Glance(Now).Caption, "checking", "pr glance: not known yet");
        s.Show(parsed.Value.Items, 31);
        Equal((s.Total, s.All), (33, 34), "pr: a merge being checked needs nobody");
        Equal(s.Summary, "31 to review  ·  1 failing  ·  1 ready to merge  ·  1 being checked", "pr: summary");
        Check(s.Glance(Now) is { Value: "33", Caption: "PRs, 1 to fix", Alert: true, Art: Art.Dots { On: 12, Of: 12 } }, "pr glance: many");
        List<PullItem> many = [.. Enumerable.Range(0, 6).Select(i => new PullItem($"R{i}", i, "x", "a/b", "", Now, PullNeed.Review)), new("F", 9, "x", "a/b", "", Now, PullNeed.Failing)];
        s.Show(many, 6);
        Equal(s.Top(4).Select(i => i.Id), ["R0", "R1", "R2", "F"], "pr: reviews can't hide a failed check");
        s.Show([], 0, partial: true);
        Equal(s.Glance(Now).Caption, "clear, some hidden", "pr glance: hidden repositories");
        s.Show([], 0);
        Equal(s.Glance(Now).Caption, "nothing needs you", "pr glance: clear");
    }

    // ---- Builds

    private static JsonElement Run(long id, string status, string? conclusion, DateTime start, double seconds, long workflow = 7, string branch = "main", int attempt = 1, string @event = "push") => El(new
    {
        id, name = "Tests", status, conclusion, run_started_at = Iso(start), created_at = Iso(start), updated_at = Iso(start.AddSeconds(seconds)), run_attempt = attempt, workflow_id = workflow,
        head_branch = branch, @event, html_url = $"https://github.com/acme/api/actions/runs/{id}",
    });

    private void Builds()
    {
        DateTime Ago(double s) => Now.AddSeconds(-s);
        JsonElement[] list =
        [
            Run(9, "in_progress", null, Ago(60), 0), Run(8, "completed", "failure", Ago(4_000), 90), Run(7, "completed", "success", Ago(8_000), 100),
            Run(6, "completed", "success", Ago(9_000), 300), Run(5, "completed", "success", Ago(9_500), 200), Run(4, "completed", "success", Ago(9_900), 5, attempt: 2),
            Run(20, "completed", "cancelled", Ago(500), 10, branch: "fix"), Run(19, "completed", "timed_out", Ago(900), 50, branch: "fix"), Run(18, "completed", "failure", Ago(200_000), 50, branch: "old"),
        ];
        var runs = CiRadarStore.Parse(list, "acme/api");
        Equal(runs.Select(r => r.Id).Order().ToList(), [9L, 18, 19], "ci: newest per branch");
        Equal(runs.First(r => r.Id == 9).Typical, 200, "ci: usual time is the median of first tries");
        Equal(CiRadarStore.Ranked(runs, Now).Select(r => r.Id), [19L, 9], "ci: failed first, old dropped");
        var live = runs.First(r => r.Id == 9);
        Check(Math.Abs((live.Progress(Now) ?? 0) - 0.3) < 0.02, "ci: progress");
        Equal(live.Progress(Now.AddSeconds(9_999)), 0.96, "ci: never full");
        Check(CiRadarStore.PhaseOf("waiting", null) == BuildPhase.Approval && CiRadarStore.PhaseOf("completed", "action_required") == BuildPhase.Approval
            && CiRadarStore.PhaseOf("pending", null) == BuildPhase.Queued && CiRadarStore.PhaseOf("completed", "skipped") == null && CiRadarStore.PhaseOf(null, null) == null, "ci: phases");
        Check(CiRadarStore.Parse([Run(1, "completed", "startup_failure", Now, 1)], "a/b")[0].BrokenFile, "ci: broken file");
        Equal(CiRadarStore.Parse([Run(1, "completed", "failure", Ago(9), 1), Run(2, "completed", "success", Now, 1, @event: "pull_request")], "a/b").Count, 2, "ci: push and pull request kept apart");
        List<JsonElement> hour = [Run(2, "completed", "success", Ago(60), 5), Run(1, "completed", "success", Ago(3_600), 5)];
        Check(!CiRadarStore.Covers(hour, 2, Ago(86_400)) && CiRadarStore.Covers(hour, 3, Ago(86_400)) && CiRadarStore.Covers([hour[0], Run(1, "completed", "success", Ago(90_000), 5)], 2, Ago(86_400)),
            "ci: a full page of new builds isn't the whole day");
        Equal(CiRadarStore.Parse([list[4], list[5], list[4], list[0]], "a/b").First(r => r.Id == 9).Typical, null, "ci: overlapping pages");
        Equal(CiRadarStore.FailedStep(J.Parse("""[{"name":"e2e","steps":["Checkout flow","Upload"]},{"name":"lint","steps":[]}]""")), "e2e / Checkout flow +1", "ci: failed step");
        Equal(CiRadarStore.FailedStep(J.Parse("""[{"name":"lint","steps":[]}]""")), "lint", "ci: failed job without steps");
        Check(CiRadarStore.FailedStep(J.Parse("[]")) == null && CiRadarStore.FailedStep(default) == null, "ci: no failed job");
        var bad = runs.First(r => r.Id == 19);
        Check(CiRadarStore.StillFailed(Run(19, "completed", "failure", Now, 5, branch: "fix"), bad), "rerun: same");
        Check(!CiRadarStore.StillFailed(Run(19, "in_progress", null, Now, 5), bad), "rerun: already running");
        Check(!CiRadarStore.StillFailed(Run(19, "completed", "failure", Now, 5, attempt: 2), bad), "rerun: newer attempt");
        var events = El(new[] { new { name = "acme/api", at = Iso(Ago(100)) }, new { name = "acme/api", at = Iso(Ago(900)) }, new { name = "acme/old", at = Iso(Ago(20 * 86_400)) }, new { name = "acme/a b?x=1", at = Iso(Now) } });
        var own = El(new object?[] { new { nameWithOwner = "me/site", pushedAt = Iso(Ago(50)), isArchived = false }, new { nameWithOwner = "me/gone", pushedAt = Iso(Now), isArchived = true }, null });
        Equal(CiRadarStore.RepoList(events, own, Now), ["me/site", "acme/api"], "ci: repositories");

        var s = new CiRadarStore(false);
        s.Show([]);
        Equal(s.Glance(Now).Caption, "no builds today", "ci glance: none");
        s.Show([], hidden: 2);
        Check(s.Glance(Now).Caption == "2 repos hidden" && s.Quiet.Contains("2 repositories"), "ci: hidden isn't quiet");
        s.Show([bad, live]);
        Check(s.Glance(Now) is { Unit: "%", Caption: "api failed", Alert: true }, "ci glance: one failed while another runs");
        s.Show([bad, bad with { Id = 5 }, live]);
        Equal(s.Glance(Now).Caption, "2 builds failed", "ci glance: two failed");
        s.Show([bad with { Phase = BuildPhase.Passed }], cut: true);
        Equal(s.Glance(Now).Caption, "latest builds passed", "ci glance: not all were looked at");
        s.Show([live with { Repo = "acme/a-very-long-repository-name", Typical = null }]);
        Check(s.Glance(Now) is { Value: "1m", Caption.Length: <= 22 }, "ci glance: no usual time");
    }

    // ---- Tickets

    private void Tickets()
    {
        static TicketPriority Priority(params string[] labels) => NextTicketStore.PriorityOf(labels);
        Check(Priority("P0") == TicketPriority.Urgent && Priority("priority: high") == TicketPriority.High && Priority("prio/2") == TicketPriority.Medium && Priority("low") == TicketPriority.Low, "priority: names");
        Check(Priority("high contrast", "bug", "area/low-level") == TicketPriority.None && Priority("v1", "node 1") == TicketPriority.None && Priority() == TicketPriority.None, "priority: not by accident");
        Equal(Priority("low", "critical"), TicketPriority.Urgent, "priority: best wins");
        Equal(NextTicketStore.Slug("123 Fix: the *Login* page, for José's team!"), "123-fix-the-login-page-for-jose-s-team", "branch");
        var longName = NextTicketStore.Slug("1 " + string.Concat(Enumerable.Repeat("word ", 40)));
        Check(longName.Length is > 40 and <= 60 && !longName.EndsWith('-'), "branch: length");
        Equal(NextTicketStore.Slug("日本語"), "", "branch: nothing usable");

        static string Day(int n) => NextTicketStore.Today(Now).AddDays(n).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        static string Due(string day) => NextTicketStore.DueText(NextTicketStore.Day(day)!.Value, Now);
        Check(Due(Day(0) + "T00:00:00Z") == "due today" && Due(Day(1)) == "due tomorrow" && Due(Day(-3)) == "3d overdue" && Due(Day(9)) == "due in 9d" && Due(Day(40)).StartsWith("due "), "due: words");
        Check(NextTicketStore.Day(null) == null && NextTicketStore.Day("soon") == null && NextTicketStore.Day("2026-13-45") == null, "due: not a day");

        object Node(int n, string title, string[] labels, string? due = null, int prs = 0) => new
        {
            id = $"I{n}", number = n, title, url = $"https://github.com/acme/web/issues/{n}", updatedAt = Iso(Now.AddSeconds(-999_999)), repository = new { nameWithOwner = "acme/web" },
            labels = new { nodes = labels.Select(l => new { name = l }) }, milestone = due == null ? null : new { dueOn = due + "T08:00:00Z" }, closedByPullRequestsReferences = new { totalCount = prs },
        };
        var gh = NextTicketStore.ParseGitHub(El(new { search = new { issueCount = 80, nodes = new[] {
            Node(1, "Plain", []), Node(2, "Urgent but blocked", ["urgent", "blocked"]), Node(3, "High", ["P1"]), Node(4, "Late", [], Day(-1)), Node(5, "Has a PR", ["P1"], prs: 1) } } }));
        Check(gh is { Tickets.Count: 5, Total: 80 }, "github: count");
        Equal(NextTicketStore.Ranked(gh!.Tickets, Now).Take(3).Select(t => t.Id), ["I4", "I3", "I5"], "github: rank");
        Check(NextTicketStore.ParseGitHub(El(new { search = (object?)null })) == null, "github: bad reply");
        var l = NextTicketStore.ParseLinear(J.Parse("""
            {"data":{"viewer":{"assignedIssues":{"pageInfo":{"hasNextPage":true},"nodes":[
              {"id":"L1","identifier":"ENG-42","title":"Limit search","url":"https://linear.app/acme/issue/ENG-42","branchName":"sam/eng-42-limit-search","priority":1,
               "dueDate":"DAY2","updatedAt":"2026-01-10T10:00:00.000Z","state":{"type":"started"},"team":{"name":"Platform"},"projectMilestone":null,"labels":{"nodes":[]}},
              {"id":"L2","identifier":"ENG-43","title":"Later","url":"https://linear.app/acme/issue/ENG-43","branchName":"","priority":0,
               "dueDate":null,"updatedAt":"2026-01-10T10:00:00.000Z","state":{"type":"backlog"},"team":{"name":"Platform"},"projectMilestone":{"targetDate":"DAY30"},"labels":{"nodes":[{"name":"Blocked"}]}}]}}}}
            """.Replace("DAY2", Day(2)).Replace("DAY30", Day(30))));
        Check(l is { More: true } && l.Tickets[0] is { Priority: TicketPriority.Urgent, Branch: "sam/eng-42-limit-search", Started: true }, "linear: fields");
        Check(NextTicketStore.DaysUntil(l!.Tickets[0].Due!.Value, Now) == 2 && NextTicketStore.DaysUntil(l.Tickets[1].Due!.Value, Now) == 30, "linear: day");
        Check(l.Tickets[1] is { Blocked: true, Backlog: true, Branch: "eng-43-later" }, "linear: blocked and backlog");
        Equal(NextTicketStore.LinearProblem(Reply(401, """{"errors":[{"extensions":{"code":"AUTHENTICATION_ERROR"}}]}"""), Now)?.Kind, OpsKind.BadKey, "linear: key refused");
        Equal(NextTicketStore.LinearProblem(Reply(429, """{"errors":[{"extensions":{"code":"RATELIMITED"}}]}""", ("retry-after", "60")), Now)?.Until, Now.AddSeconds(60), "linear: limited");
        Equal(NextTicketStore.LinearProblem(Reply(200, """{"errors":[{"message":"x"}],"data":null}"""), Now)?.Kind, OpsKind.Failed, "linear: an error without a code");
        Check(NextTicketStore.LinearProblem(Reply(200, """{"data":{}}"""), Now) == null, "linear: fine");

        var s = new NextTicketStore(false);
        s.Show([], 0);
        Equal(s.Glance(Now).Caption, "nothing assigned", "ticket glance: none");
        s.Show([], 0, partial: true);
        Equal(s.Glance(Now).Caption, "none seen, some hidden", "ticket glance: GitHub hid some");
        s.Show([], 0, new(OpsKind.Offline, "Linear"));
        Equal(s.Glance(Now).Caption, "Linear unchecked", "ticket glance: one source didn't answer");
        s.Show([l.Tickets[0]], 1);
        Check(s.Glance(Now) is { Value: "ENG-42", Caption: "urgent, due in 2d", Alert: true }, "ticket glance");
        s.DropLinear(null);
        Check(s.Tickets.Count == 0 && s.CheckedAt == null && s.Glance(Now).Caption == "checking", "ticket: another Linear key isn't \"nothing assigned\"");
        s.Show([gh.Tickets[0], l.Tickets[0]], 2);
        s.DropLinear(null);
        Check(s.Tickets.Count == 1 && s.Total == 1 && s.CheckedAt != null, "ticket: GitHub's issues stay under another Linear key");
        s.Show([gh.Tickets[0]], 80);
        Check(s.Glance(Now) is { Value: "#1", Caption: "first of 80", Alert: false }, "ticket glance: nothing special");
        Check(!NextTicketStore.Pressing(gh.Tickets[1], Now) && NextTicketStore.Pressing(gh.Tickets[3], Now), "ticket: a blocked one isn't pressing");
        Equal(NextTicketStore.Reasons(gh.Tickets[1], Now), ["urgent", "blocked"], "ticket: reasons");
    }

    // ---- Deploys

    private void Deploys()
    {
        const long t = 1_767_000_000_000;
        static string One(string project, string state, long created, string extra = "") =>
            """{"uid":"dpl_CREATED","projectId":"PROJECT","name":"PROJECT-app","url":"x-CREATED.vercel.app","inspectorUrl":"https://vercel.com/acme/x/CREATED","created":CREATED,"createdAt":CREATED,"readyState":"STATE","state":"STATE","target":"production","creator":{"uid":"u","username":"mira"},"meta":{"githubCommitRef":"main","githubCommitMessage":"Made up"}EXTRA}"""
                .Replace("CREATED", created.ToString(CultureInfo.InvariantCulture)).Replace("PROJECT", project).Replace("STATE", state).Replace("EXTRA", extra);
        static List<Deploy>? Parse(string[] list, Dictionary<string, string>? names = null) => DeployBoardStore.Deployments(J.Parse("{\"deployments\":[" + string.Join(",", list) + "],\"pagination\":{\"count\":8}}"), names ?? []);
        var ranked = DeployBoardStore.Ranked(Parse(
        [
            One("a", "READY", t), One("a", "ERROR", t + 5_000), One("b", "CANCELED", t + 9_000), One("b", "READY", t + 1_000), One("c", "BUILDING", t + 100, $",\"buildingAt\":{t + 200}"),
            One("d", "BLOCKED", t + 200), One("e", "DELETED", t), One("f", "READY", t + 1, ",\"readySubstate\":\"STAGED\""),
        ], new() { ["a"] = "storefront" })!);
        Equal(ranked.Select(d => d.Id), ["c", "a", "d", "b", "f"], "deploy: order");
        Equal(ranked.First(d => d.Id == "a").Phase, DeployPhase.Failed, "deploy: newest wins");
        Equal(ranked.First(d => d.Id == "b").Phase, DeployPhase.Live, "deploy: cancelled doesn't hide the one before");
        Equal(ranked[^1].Phase, DeployPhase.Staged, "deploy: staged");
        Check(ranked.First(d => d.Id == "a").Project == "storefront" && ranked[0].Project == "c-app", "deploy: names");
        Check(ranked[0] is { Branch: "main", Who: "mira" } && ranked[0].Url == $"https://vercel.com/acme/x/{t + 100}", "deploy: branch, who, link");
        Equal(ranked[0].BuildingSince, DateTime.UnixEpoch.AddMilliseconds(t + 200), "deploy: milliseconds");
        Check(DeployBoardStore.Deployments(J.Parse("""{"error":{}}"""), []) == null, "deploy: bad reply");
        var project = """{"id":"z","name":"landing","targets":{"production":{"id":"dpl_z","createdAt":TIME,"readyState":"READY","url":"landing.vercel.app","creator":{"username":"sam"},"meta":{}}}}""".Replace("TIME", t.ToString(CultureInfo.InvariantCulture));
        var bare = DeployBoardStore.Projects(J.Parse("[" + project + """,{"id":"y","name":"empty","targets":{}}]"""));
        var paged = DeployBoardStore.Projects(J.Parse("""{"projects":[""" + project + """],"pagination":{"count":1,"next":null}}"""));
        Check(bare?.Names["y"] == "empty" && bare?.List.Count == 1 && bare.Value.List.SequenceEqual(paged!.Value.List), "projects: both shapes");
        Equal(bare?.List[0].Url, "https://landing.vercel.app", "projects: link");
        Check(DeployBoardStore.Projects(J.Parse("{}")) == null, "projects: bad reply");
        var joined = DeployBoardStore.Joined(Parse([One("z", "CANCELED", t + 9), One("q", "CANCELED", t + 8), One("r", "ERROR", t + 7)])!, [bare!.Value.List[0], bare.Value.List[0] with { Id = "r" }]);
        Equal(joined.Select(d => $"{d.Id} {d.Phase}").Order().ToArray(), ["q Canceled", "r Failed", "z Live"], "deploy: cancelled ones don't hide what's live");
        static string Settled(int hidden, params string[] states) => DeployBoardStore.Settled(Parse([.. states.Select((s, i) => One($"p{i}", s, t))])!, hidden);
        Equal((string[])[Settled(0, "READY", "READY"), Settled(0, "READY"), Settled(1, "READY", "READY"), Settled(0, "READY", "CANCELED"), Settled(0, "CANCELED")],
            ["all deployed", "deployed", "deployed, 1 hidden", "1 live, 1 canceled", "deploy canceled"], "deploy: all deployed only when they are");
        var (ids, closed) = DeployBoardStore.Teams(J.Parse("""{"teams":[{"id":"team_1","limited":false},{"id":"team_2","limited":true}]}"""));
        Check(ids is ["team_1"] && closed == 1, "teams");
        Equal(DeployBoardStore.ProblemIn(Reply(403, """{"error":{"code":"forbidden","message":"Not authorized","invalidToken":true}}"""), Now)?.Kind, OpsKind.BadKey, "vercel: key refused");
        Check(DeployBoardStore.ProblemIn(Reply(403, """{"error":{"code":"forbidden","message":"Not authorized"}}"""), Now) is { Http: 403, Reason: "Not authorized" }, "vercel: no access");
        Check(DeployBoardStore.ProblemIn(Reply(429, "{}", ("x-ratelimit-reset", Unix(Now.AddSeconds(60)))), Now)?.Until > Now, "vercel: limited");
        Check(DeployBoardStore.ProblemIn(Reply(429, "{}", ("x-ratelimit-reset", Unix(Now.AddSeconds(-60)))), Now) is { Kind: OpsKind.Limited, Until: null }, "vercel: a limit that's over by its own clock");

        var s = new DeployBoardStore(false);
        s.Show([]);
        Equal(s.Glance(Now).Caption, "no projects yet", "deploy glance: none");
        s.Show(ranked);
        Check(s.Glance(Now) is { Caption: "2 deploys need you", Alert: true }, "deploy glance: trouble");
        Equal(s.State(new("x", "x", DeployPhase.Building, Now.AddMinutes(-9), "", BuildingSince: Now.AddSeconds(-74)), Now), "Building 1m", "deploy: building since it began");
    }

    // ---- Errors

    private void Errors()
    {
        string old = Iso(Now.AddDays(-100)), today = Iso(Now.AddHours(-2));
        // The outer firstSeen is always today: with a time range it's the first event in the range.
        JsonElement Issue(string id, string first, string substatus, int[] counts) => El(new Dictionary<string, object?>
        {
            ["id"] = id, ["title"] = "Error " + id, ["culprit"] = "", ["permalink"] = "https://sentry.io/issues/" + id, ["substatus"] = substatus, ["count"] = counts.Sum().ToString(CultureInfo.InvariantCulture),
            ["userCount"] = 3, ["firstSeen"] = today, ["lastSeen"] = today, ["lifetime"] = new { count = "9", firstSeen = first }, ["project"] = new { slug = "web" },
            ["stats"] = new Dictionary<string, object> { ["24h"] = counts.Select((c, i) => new[] { 1_767_000_000 + i * 3600, c }) },
        });
        int[] flat = [.. Enumerable.Repeat(2, 24)], burst = [.. Enumerable.Repeat(1, 21), 9, 12, 20], tiny = [.. Enumerable.Repeat(0, 20), 1, 1, 2, 3];
        var list = ErrorPulseStore.Parse(El(new[] { Issue("1", old, "ongoing", flat), Issue("2", today, "new", tiny), Issue("3", old, "ongoing", burst), Issue("4", old, "escalating", flat), Issue("5", old, "regressed", tiny) }), Now)!;
        Equal(list.Select(i => i.Trend), [ErrorTrend.Steady, ErrorTrend.New, ErrorTrend.Rising, ErrorTrend.Rising, ErrorTrend.Back], "sentry: trends");
        Equal(ErrorPulseStore.Ranked(list).Select(i => i.Id), ["3", "4", "2", "5", "1"], "sentry: order");
        Check(list[0] is { Events: 48, Users: 3, Hours.Count: 24, Project: "web" }, "sentry: numbers");
        Check(ErrorPulseStore.Parse(J.Parse("""{"detail":"x"}"""), Now) == null, "sentry: bad reply");
        Equal(ErrorPulseStore.Parse(J.Parse("""[{"id":"7"},{"id":"8","title":"Bare"},null]"""), Now)?.Select(i => i.Id), ["8"], "sentry: missing fields");
        Check(ErrorPulseStore.Address("https://sentry.io", "My-Team", "is:unresolved", "freq")?.StartsWith("https://sentry.io/api/0/organizations/my-team/issues/?query=is%3Aunresolved&project=-1&statsPeriod=24h") == true, "sentry: address");
        Check(ErrorPulseStore.Address("https://sentry.example.com:9000", "a", "", "date", "90d", 1)?.StartsWith("https://sentry.example.com:9000/api/0/organizations/a/issues/?query=&project=-1&statsPeriod=90d") == true, "sentry: own server keeps its port");
        Check(ErrorPulseStore.Address("https://sentry.io", "a/../b", "", "freq") == null && ErrorPulseStore.Address("https://sentry.io", "", "", "freq") == null, "sentry: odd organization");
        OpsProblem? Problem(int status, string host = "sentry.io", params (string, string)[] headers) => ErrorPulseStore.ProblemIn(Reply(status, "{}", headers), host, Now);
        Check(Problem(200) == null && Problem(401)?.Kind == OpsKind.BadKey && Problem(403)?.Kind == OpsKind.BadKey && Problem(404)?.Text.Contains("sentry.io") == true && Problem(502)?.Kind == OpsKind.Failed, "sentry: refused");
        Check(Problem(302, headers: ("location", "https://de.sentry.io/api/0/"))?.Text.Contains("de.sentry.io") == true, "sentry: moved");
        Check(Problem(302, "s.example.com", ("location", "https://s.example.com:9000/"))?.Text.Contains("s.example.com:9000") == true, "sentry: moved to another port");
        Equal(Problem(302, headers: ("location", "/login"))?.Kind, OpsKind.Failed, "sentry: moved nowhere");
        Check(Problem(429, headers: ("x-sentry-rate-limit-reset", Unix(Now.AddSeconds(30))))?.Until > Now, "sentry: limited");

        var s = new ErrorPulseStore(false);
        s.Show(ErrorPulseStore.Ranked(list), capped: true);
        Check(s.Glance(Now) is { Caption: "errors, 2 rising", Alert: true } && s.Trends == "2 rising, 1 new, 1 back" && s.Glance(Now).Value.EndsWith('+'), "sentry glance");
        s.Show([list[1] with { Hours = [1, 2] }, list[0] with { Hours = [5] }]);
        Equal(s.Pulse(), [1.0, 7], "sentry: lists of different lengths end together");
        s.Show([], blank: true);
        Equal(s.Glance(Now).Caption, "no issues found", "sentry glance: maybe it can't see the projects");
        s.Show([]);
        Equal(s.Glance(Now).Caption, "no errors today", "sentry glance: none");
        Check((list[0] with { Events = 1, Users = 1, LastSeen = Now }).Help(Now).EndsWith("Steady. 1 event and 1 user in 24 hours, last seen just now"), "sentry: help");
    }

    // ---- What they share

    private void Shared()
    {
        var s = new PullRequestsStore(false);
        s.Fail(new(OpsKind.SignedOut, "GitHub"));
        Check(s.Glance(Now) is { Caption: "gh is signed out", Alert: true } && s.Interval.TotalSeconds == 30, "shared: signed out looks again soon");
        s.Show([new("F", 9, "x", "a/b", "", Now, PullNeed.Failing)], 0);
        Check(s.Interval.TotalSeconds == 120 && s.Problem == null, "shared: back to the usual pace");
        s.Fail(new(OpsKind.Offline, "GitHub"));
        Check(s.Glance(DateTime.UtcNow) is { Value: "1", Alert: true }, "shared: recent numbers stay");
        Check(s.Glance(DateTime.UtcNow.AddMinutes(20)) is { Caption: "as of 20m ago", Alert: false }, "shared: old numbers say so");
        Check(s.Clock(Now.AddHours(1)) == s.CheckedAt, "shared: running things stand still while offline");
        Check(OpsStore.PaceAfter(new(OpsKind.Limited, "x", Until: Now.AddSeconds(900)), Now) == 905 && OpsStore.PaceAfter(new(OpsKind.Limited, "x", Until: Now.AddDays(2)), Now) == 3600
            && OpsStore.PaceAfter(new(OpsKind.Limited, "x", Until: Now.AddSeconds(1)), Now) == 60, "shared: waits out a limit");
        Check(new OpsProblem(OpsKind.Limited, "Linear").Text == "Linear is limiting requests from your account for a while." && new OpsProblem(OpsKind.BadKey, "Vercel").NeedsYou && !new OpsProblem(OpsKind.Offline, "Vercel").NeedsYou, "shared: words");
        Check(OpsText.Repo("acme/api") == "api" && OpsText.Repo("api") == "api", "text: repository");
        Check(OpsText.Clip("abcdef", 6) == "abcdef" && OpsText.Clip("abcdefg", 6) == "abcde…" && OpsText.Clip("abcd😀fg", 6) == "abcd…", "text: clip");
        Check(OpsText.Minutes(-5) == "0s" && OpsText.Minutes(59.9) == "59s" && OpsText.Minutes(60) == "1m" && OpsText.Minutes(3_660) == "1h 1m" && OpsText.Minutes(double.NaN) == "0s", "text: minutes");
        foreach (WidgetStore sample in new WidgetStore[] { new PullRequestsStore(true), new CiRadarStore(true), new NextTicketStore(true), new DeployBoardStore(true), new ErrorPulseStore(true) })
            Check(sample.Glance(DateTime.UtcNow) is { Caption.Length: > 0 and <= 26, Value.Length: <= 6 }, "sample glance: " + sample.Kinds[0]);
    }
}
