using System.Globalization;
using System.Text.Json;

namespace GlassWidgets.Features.Ops;

/// <summary>In the order they're listed.</summary>
public enum BuildPhase { Failed, Approval, Running, Queued, Passed }

/// <param name="BrokenFile">GitHub counts these as failed, but there are no failed jobs to run again.</param>
/// <param name="Typical">Seconds this workflow usually takes, from its recent passes.</param>
/// <param name="FailedAt">"test / Run unit tests": the job and step that failed.</param>
public sealed record BuildRun(long Id, long Attempt, long WorkflowId, string Workflow, string Repo, string Branch, string Event, BuildPhase Phase,
    DateTime Started, DateTime Updated, string Url, bool BrokenFile = false, double? Typical = null, string? FailedAt = null)
{
    public bool Live => Phase is BuildPhase.Running or BuildPhase.Queued;

    /// <summary>0 to 1 of the usual time. Never full: a run that takes longer than usual isn't done.</summary>
    public double? Progress(DateTime now) => Phase == BuildPhase.Running && Typical is > 0 and { } typical ? Math.Clamp((now - Started).TotalSeconds / typical, 0.02, 0.96) : null;

    public string Detail => Phase == BuildPhase.Failed ? BrokenFile ? "The workflow file has an error" : FailedAt ?? Workflow
        : Branch.Length == 0 ? Workflow : $"{Workflow} on {Branch}";

    public string Help
    {
        get
        {
            var lines = new List<string> { $"{Repo}: {Workflow}" + (Branch.Length == 0 ? "" : $" on {Branch}") };
            if (FailedAt != null) lines.Add($"Failed at {FailedAt}");
            if (Typical is { } t) lines.Add($"Usually takes {OpsText.Minutes(t)}");
            return string.Join("\n", lines);
        }
    }
}

public sealed class CiRadarStore : OpsStore
{
    private const double UsualPace = 180, LivePace = 30, Recent = 24 * 3600;

    public CiRadarStore(bool sample) : base(sample, "ciRadar", UsualPace)
    {
        if (!sample) return;
        var now = DateTime.UtcNow;
        Watched = 5;
        BuildRun Run(long id, string repo, string workflow, string branch, BuildPhase phase, double ago, double? typical = null, string? failedAt = null) =>
            new(id, 1, id, workflow, "acme/" + repo, branch, "push", phase, now.AddSeconds(-ago), now.AddSeconds(-ago), "", Typical: typical, FailedAt: failedAt);
        Runs =
        [
            Run(1, "web", "Tests", "orders-search", BuildPhase.Failed, 540, failedAt: "e2e / Checkout flow"),
            Run(2, "api", "Tests", "webhook-retry", BuildPhase.Running, 190, 305),
            Run(3, "api", "Docker image", "main", BuildPhase.Running, 65, 420),
            Run(4, "billing", "Deploy", "main", BuildPhase.Passed, 1_500),
        ];
    }

    public IReadOnlyList<BuildRun> Runs { get; private set; } = [];
    /// <summary>Repositories GitHub wouldn't show, so "all passed" is never claimed for them.</summary>
    public int Hidden { get; private set; }
    /// <summary>Some repository had more builds today than were fetched.</summary>
    public bool Cut { get; private set; }
    public int Watched { get; private set; }
    private readonly HashSet<long> _rerunning = [];
    public bool IsRerunning(BuildRun run) => _rerunning.Contains(run.Id);

    // Only touched by Refresh, which never overlaps itself.
    private List<string> _repos = [];
    private DateTime _reposAt, _fullAt;
    private string _owner = "";
    private readonly Dictionary<string, List<BuildRun>> _byRepo = [];
    private readonly HashSet<string> _refused = [], _overfull = [];
    private readonly Dictionary<string, (double? Seconds, DateTime At)> _usual = [];
    private readonly Dictionary<string, string> _failures = [];
    /// <summary>1 after a rerun, so the next refresh looks everywhere.</summary>
    private int _wantsFull;

    public override TimeSpan GlanceInterval => TimeSpan.FromSeconds(Runs.Any(r => r.Phase == BuildPhase.Running) ? 5 : 30);

    // ---- Reading

    public override async Task Refresh()
    {
        var who = await GitHubOps.Viewer();
        if (who.Problem is { } signIn) { Fail(signIn); return; }
        var login = who.Value;
        if (login != _owner)
        {
            _owner = login;
            _reposAt = _fullAt = default;
            _byRepo.Clear(); _refused.Clear(); _overfull.Clear();
        }
        var now = DateTime.UtcNow;
        var full = Interlocked.Exchange(ref _wantsFull, 0) == 1 || (now - _fullAt).TotalSeconds >= UsualPace - 5;
        // Until it's finished, a full look is still owed.
        if (full) _fullAt = default;
        if ((now - _reposAt).TotalSeconds > 900)
        {
            var found = await PushedRepos(login);
            if (found.Problem is { } p) { Fail(p); return; }
            _repos = found.Value;
            _reposAt = now;
            foreach (var gone in _byRepo.Keys.Except(_repos).ToList()) _byRepo.Remove(gone);
            _refused.IntersectWith(_repos);
            _overfull.IntersectWith(_repos);
        }
        // Between full looks, only ask about repositories where something is still going.
        var waiting = new Queue<string>(full ? _repos : _repos.Where(r => _byRepo.TryGetValue(r, out var known) && known.Any(b => b.Live)));
        OpsProblem? trouble = null;
        var gate = new Lock();
        await Task.WhenAll(Enumerable.Range(0, 3).Select(async _ =>
        {
            while (true)
            {
                string? repo;
                lock (gate) if (trouble != null || !waiting.TryDequeue(out repo)) return;
                var r = await RunsIn(repo, login);
                lock (gate)
                {
                    if (r.Problem is not { } p)
                    {
                        _byRepo[repo] = r.Value.Runs;
                        _refused.Remove(repo);
                        if (r.Value.Whole) _overfull.Remove(repo); else _overfull.Add(repo);
                    }
                    // Actions turned off, or an organization that wants single sign-on again.
                    else if (p.Http is 403 or 404) { _byRepo.Remove(repo); _overfull.Remove(repo); _refused.Add(repo); }
                    else trouble = p;
                }
            }
        }));
        if (trouble != null) { Fail(trouble); return; }
        if (full) _fullAt = now;

        var shown = await WithDetails(Ranked(_byRepo.Values.SelectMany(r => r), now));
        int hidden = _refused.Count, watched = _repos.Count;
        var cut = _overfull.Count > 0;
        Publish(() =>
        {
            (Runs, Hidden, Cut, Watched) = (shown, hidden, cut, watched);
            Succeed(shown.Any(r => r.Live) ? LivePace : null);
        });
    }

    /// <summary>Repositories you pushed to in the last two weeks, newest first, eight at most.</summary>
    private static async Task<Got<List<string>>> PushedRepos(string login)
    {
        // Your pushes anywhere. GitHub can add these minutes late, so your own repositories come from the second list.
        var events = await GitHubOps.Rest($"users/{login}/events?per_page=100", """[.[] | select(.type == "PushEvent") | {name: .repo.name, at: .created_at}]""");
        if (events.Problem is { } p) return p;
        var own = await GitHubOps.GraphQL("""
            query { viewer { repositories(first: 10, ownerAffiliations: OWNER, orderBy: { field: PUSHED_AT, direction: DESC }) {
              nodes { nameWithOwner pushedAt isArchived } } } }
            """);
        if (own.Problem is { } q) return q;
        return RepoList(events.Value, own.Value.Data.Get("viewer", "repositories", "nodes"), DateTime.UtcNow);
    }

    internal static List<string> RepoList(JsonElement events, JsonElement own, DateTime now)
    {
        var latest = new Dictionary<string, DateTime>();
        void Add(string? name, DateTime? at)
        {
            if (name == null || at is not { } date || (now - date).TotalDays >= 14) return;
            // The name becomes part of a web address.
            if (name.Split('/') is not [{ Length: > 0 }, { Length: > 0 }] || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/')) return;
            if (!latest.TryGetValue(name, out var old) || date > old) latest[name] = date;
        }
        foreach (var e in events.Items) Add(e.Get("name").Str, e.Get("at").Date);
        foreach (var r in own.Items) if (r.Get("isArchived").Bool != true) Add(r.Get("nameWithOwner").Str, r.Get("pushedAt").Date);
        return [.. latest.OrderByDescending(r => r.Value).ThenBy(r => r.Key, StringComparer.Ordinal).Take(8).Select(r => r.Key)];
    }

    private const string RunFields = "{id, name, status, conclusion, run_started_at, created_at, updated_at, run_attempt, workflow_id, head_branch, event, html_url}";
    private const int FirstPage = 30, DayPage = 100, DayPages = 3;

    /// <summary>The latest builds. `Whole` is false when there were too many in the last day to look at them all.</summary>
    private static async Task<Got<(List<BuildRun> Runs, bool Whole)>> RunsIn(string repo, string login)
    {
        // In a shared repository, only what your own pushes started.
        var filter = repo.StartsWith(login + "/", StringComparison.OrdinalIgnoreCase) ? "" : $"&actor={login}";
        async Task<Got<List<JsonElement>>> Page(string query)
        {
            var r = await GitHubOps.Rest($"repos/{repo}/actions/runs?{query}{filter}", $"[.workflow_runs[] | {RunFields}]");
            if (r.Problem is { } p) return p;
            return r.Value.IsArray ? r.Value.Items.ToList() : new OpsProblem(OpsKind.Failed, "GitHub");
        }
        var since = DateTime.UtcNow.AddSeconds(-Recent);
        var first = await Page($"per_page={FirstPage}");
        if (first.Problem is { } bad) return bad;
        var all = first.Value;
        var whole = Covers(all, FirstPage, since);
        // A busy repository goes through that many in an hour, and an older failure still counts.
        for (var n = 1; !whole && n <= DayPages; n++)
        {
            var next = await Page($"per_page={DayPage}&page={n}&created=%3E%3D{since.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)}");
            if (next.Problem is { } p) return p;
            all.AddRange(next.Value);
            whole = next.Value.Count < DayPage;
        }
        return (Parse(all, repo), whole);
    }

    /// <summary>Whether a page of builds, newest first, goes back to `since` or is all there is.</summary>
    internal static bool Covers(List<JsonElement> list, int size, DateTime since) => list.Count < size || list[^1].Get("created_at").Date < since;

    /// <summary>The latest run of each workflow on each branch, with usual durations from the passes in the same list.</summary>
    internal static List<BuildRun> Parse(IEnumerable<JsonElement> list, string repo)
    {
        var latest = new Dictionary<(long, string, string), BuildRun>();
        var passes = new Dictionary<long, List<double>>();
        var seen = new HashSet<long>();
        foreach (var r in list)
        {
            // Pages can overlap.
            if (r.Get("id").Int is not { } id || !seen.Add(id) || r.Get("workflow_id").Int is not { } workflow
                || (r.Get("run_started_at").Date ?? r.Get("created_at").Date) is not { } started) continue;
            var updated = r.Get("updated_at").Date ?? started;
            var conclusion = r.Get("conclusion").Str;
            var attempt = r.Get("run_attempt").Int ?? 1;
            // Later attempts often run only a few jobs, so they say little about a whole run.
            if (conclusion == "success" && attempt == 1 && updated > started)
            {
                if (!passes.TryGetValue(workflow, out var times)) passes[workflow] = times = [];
                times.Add((updated - started).TotalSeconds);
            }
            // A cancelled or skipped run says nothing, so the one before it still counts.
            if (PhaseOf(r.Get("status").Str, conclusion) is not { } phase) continue;
            var run = new BuildRun(id, attempt, workflow, OpsText.Filled(r.Get("name")) ?? "Workflow", repo, r.Get("head_branch").Str ?? "", r.Get("event").Str ?? "",
                phase, started, updated, r.Get("html_url").Str ?? "", conclusion == "startup_failure");
            var key = (workflow, run.Event, run.Branch);
            if (!latest.TryGetValue(key, out var old) || old.Started < run.Started) latest[key] = run;
        }
        return [.. latest.Values.Select(r => passes.TryGetValue(r.WorkflowId, out var times) && times.Count >= 2 ? r with { Typical = Median(times) } : r)];
    }

    internal static BuildPhase? PhaseOf(string? status, string? conclusion) => (status, conclusion) switch
    {
        ("completed", "failure" or "timed_out" or "startup_failure") => BuildPhase.Failed,
        ("completed", "action_required") => BuildPhase.Approval,
        ("completed", "success") => BuildPhase.Passed,
        ("in_progress", _) => BuildPhase.Running,
        ("waiting", _) => BuildPhase.Approval,
        ("queued" or "requested" or "pending", _) => BuildPhase.Queued,
        _ => null,
    };

    internal static double? Median(IEnumerable<double> values)
    {
        var s = values.Order().ToList();
        return s.Count == 0 ? null : s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
    }

    /// <summary>Failed first, then what waits for you, what runs, and what passed in the last day.</summary>
    internal static List<BuildRun> Ranked(IEnumerable<BuildRun> runs, DateTime now) =>
        [.. runs.Where(r => r.Live || (now - r.Updated).TotalSeconds < Recent).OrderBy(r => r.Phase).ThenByDescending(r => r.Updated).ThenByDescending(r => r.Id)];

    /// <summary>
    /// Fills in what the list doesn't say, for the few runs on screen: the failed step, and a usual duration when the
    /// list had too few passes. Both are remembered, so each is asked for once.
    /// </summary>
    private async Task<List<BuildRun>> WithDetails(List<BuildRun> shown)
    {
        for (var i = 0; i < Math.Min(6, shown.Count); i++)
        {
            var run = shown[i];
            if (run is { Phase: BuildPhase.Failed, BrokenFile: false })
            {
                var key = $"{run.Id} {run.Attempt}";
                if (!_failures.ContainsKey(key))
                {
                    var r = await GitHubOps.Rest($"repos/{run.Repo}/actions/runs/{run.Id}/jobs?filter=latest&per_page=100",
                        """[.jobs[] | select(.conclusion == "failure" or .conclusion == "timed_out") | {name, steps: [.steps[]? | select(.conclusion == "failure" or .conclusion == "timed_out") | .name]}]""");
                    if (r.Problem == null)
                    {
                        if (_failures.Count > 200) _failures.Clear();
                        _failures[key] = FailedStep(r.Value) ?? "";
                    }
                }
                if (_failures.GetValueOrDefault(key) is { Length: > 0 } step) shown[i] = run with { FailedAt = step };
            }
            else if (run is { Phase: BuildPhase.Running, Typical: null })
            {
                var key = $"{run.Repo} {run.WorkflowId}";
                if (!_usual.TryGetValue(key, out var known) || (DateTime.UtcNow - known.At).TotalHours > 6)
                {
                    var r = await GitHubOps.Rest($"repos/{run.Repo}/actions/workflows/{run.WorkflowId}/runs?status=success&per_page=10", $"[.workflow_runs[] | {RunFields}]");
                    if (r.Problem == null)
                    {
                        if (_usual.Count > 200) _usual.Clear();
                        _usual[key] = known = (Median(r.Value.Items.Where(b => (b.Get("run_attempt").Int ?? 1) == 1)
                            .Select(b => (b.Get("updated_at").Date - b.Get("run_started_at").Date)?.TotalSeconds ?? 0).Where(s => s > 0)), DateTime.UtcNow);
                    }
                }
                if (known.Seconds != null) shown[i] = run with { Typical = known.Seconds };
            }
        }
        return shown;
    }

    internal static string? FailedStep(JsonElement jobs)
    {
        if (jobs.At(0).Get("name").Str is not { } name) return null;
        var n = jobs.GetArrayLength();
        return (jobs[0].Get("steps").At(0).Str is { } step ? $"{name} / {step}" : name) + (n > 1 ? $" +{n - 1}" : "");
    }

    // ---- Running again

    /// <summary>UI thread.</summary>
    public void Rerun(BuildRun run)
    {
        if (IsSample || run is not { Phase: BuildPhase.Failed, BrokenFile: false } || !_rerunning.Add(run.Id)) return;
        Publish(() => { });
        _ = Task.Run(async () =>
        {
            (string Text, bool Started) outcome;
            try { outcome = await TryRerun(run); }
            catch (Exception e) { Log.Error("rerun", e); outcome = ("Something went wrong. Open the run before you try again.", true); }
            Say(outcome.Text);
            // GitHub takes a moment to show the new attempt.
            if (outcome.Started) await Task.Delay(3000);
            Interlocked.Exchange(ref _wantsFull, 1);
            Publish(() => _rerunning.Remove(run.Id));
            RefreshNow();
        });
    }

    private static async Task<(string, bool)> TryRerun(BuildRun run)
    {
        var path = $"repos/{run.Repo}/actions/runs/{run.Id}";
        var look = await GitHubOps.Rest(path, RunFields);
        if (look.Problem != null) return ($"Couldn't check {run.Workflow} again, so it wasn't started.", false);
        if (!StillFailed(look.Value, run)) return ($"{run.Workflow} changed since you looked, so it wasn't started.", false);
        if ((await GitHubOps.Rest(path + "/rerun-failed-jobs", method: "POST")).Problem is not { } p) return ($"Started the failed jobs of {run.Workflow} again.", true);
        if (p.Kind == OpsKind.Offline) return ("Lost touch with GitHub. Open the run before you try again.", true);
        return (p.Http == 403 ? p.Reason ?? "You don't have permission to run that again." : "Not started. " + (p.Reason ?? p.Text), false);
    }

    internal static bool StillFailed(JsonElement r, BuildRun run) =>
        r.Get("id").Int == run.Id && r.Get("run_attempt").Int == run.Attempt && PhaseOf(r.Get("status").Str, r.Get("conclusion").Str) == BuildPhase.Failed;

    // ---- Showing

    public string Quiet => Hidden > 0 ? $"GitHub wouldn't show builds for {(Hidden == 1 ? "one repository" : $"{Hidden} repositories")}."
        : Watched == 0 ? "You haven't pushed anything in two weeks." : $"Watching {(Watched == 1 ? "the repository" : $"{Watched} repositories")} you pushed to lately.";

    /// <summary>For tests: what a refresh would have published.</summary>
    internal void Show(List<BuildRun> runs, int hidden = 0, bool cut = false) => Publish(() => { (Runs, Hidden, Cut) = (runs, hidden, cut); Succeed(); });

    public override Glance Glance(DateTime now)
    {
        if (Placeholder() is { } g) return g;
        List<BuildRun> failed = [.. Runs.Where(r => r.Phase == BuildPhase.Failed)], running = [.. Runs.Where(r => r.Phase == BuildPhase.Running)];
        var clock = Clock(now);
        var bad = failed.Count > 0;
        if (bad && (running.Count == 0 || failed.Count > 1))
            g = new("", failed.Count == 1 ? $"{OpsText.Clip(OpsText.Repo(failed[0].Repo), 14)} failed" : $"{failed.Count} builds failed", Art: new Art.Icon("x"), Alert: true);
        else if (running.MaxBy(r => r.Progress(clock) ?? 0) is { } run)
        {
            // One failed while another runs: the ring keeps moving, and the caption lights up.
            var caption = OpsText.Clip(bad ? $"{OpsText.Clip(OpsText.Repo(failed[0].Repo), 14)} failed" : $"{OpsText.Clip(OpsText.Repo(run.Repo), 12)} {run.Workflow.ToLowerInvariant()}", 22);
            g = run.Progress(clock) is { } p ? new($"{Math.Round(p * 100)}", caption, "%", new Art.Ring(p), bad)
                : new(OpsText.Minutes((clock - run.Started).TotalSeconds), caption, Alert: bad);
        }
        else if (Runs.Any(r => r.Phase == BuildPhase.Approval)) g = new("", "waiting for approval", Art: new Art.Icon("shield"), Alert: true);
        else if (Runs.Any(r => r.Phase == BuildPhase.Queued)) g = new("", "build queued", Art: new Art.Icon("clock"));
        else if (Runs.Count == 0) g = new("", Hidden == 1 ? "1 repo hidden" : Hidden > 0 ? $"{Hidden} repos hidden" : "no builds today", Art: new Art.Icon("moon"));
        else g = new("", Hidden > 0 ? $"passed, {Hidden} hidden" : Cut ? "latest builds passed" : "builds passed", Art: new Art.Icon("check"));
        return Aged(g, now);
    }
}
