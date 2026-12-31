using System.Text.Json;

namespace GlassWidgets.Features.Ops;

public enum DeployPhase { Building, Failed, Blocked, Staged, Live, Canceled }

/// <summary>The latest production deployment of one project.</summary>
/// <param name="Id">The project's.</param>
/// <param name="BuildingSince">When building began.</param>
public sealed record Deploy(string Id, string Project, DeployPhase Phase, DateTime Created, string Url, bool Queued = false, string? Branch = null, string? Who = null,
    string? Message = null, DateTime? BuildingSince = null)
{
    public bool Alert => Phase is DeployPhase.Failed or DeployPhase.Blocked;
}

/// <param name="tiles">Draws one tile per project for the simple look.</param>
public sealed class DeployBoardStore : OpsStore
{
    public DeployBoardStore(bool sample, Func<IReadOnlyList<DeployPhase>, object>? tiles = null) : base(sample, "deployBoard", 90)
    {
        _tiles = tiles;
        FollowKeys();
        if (!sample) return;
        var now = DateTime.UtcNow;
        Deploy Make(string name, DeployPhase phase, string branch, string who, double ago) => new(name, name, phase, now.AddSeconds(-ago), "", Branch: branch, Who: who, BuildingSince: now.AddSeconds(-ago));
        Deploys =
        [
            Make("storefront", DeployPhase.Building, "main", "mira", 74),
            Make("docs", DeployPhase.Failed, "main", "jonas", 1_500),
            Make("dashboard", DeployPhase.Live, "main", "mira", 7_800),
            Make("api-gateway", DeployPhase.Live, "release", "sam", 90_000),
            Make("landing", DeployPhase.Live, "main", "jonas", 260_000),
        ];
    }

    private readonly Func<IReadOnlyList<DeployPhase>, object>? _tiles;
    public IReadOnlyList<Deploy> Deploys { get; private set; } = [];
    /// <summary>Teams this key can see but not read.</summary>
    public int ClosedTeams { get; private set; }

    // Only touched by Refresh, which never overlaps itself.
    private string? _key;
    private (List<string> Ids, int Closed, DateTime At)? _teams;
    private readonly Dictionary<string, (List<Deploy> List, Dictionary<string, string> Names, DateTime At)> _projects = [];
    private const int TeamLimit = 12;

    // ---- Reading

    public override async Task Refresh()
    {
        if (Secrets.Get(ServiceKey.Vercel)?.GetValueOrDefault("key") is not { } key)
        {
            Forget(null);
            Fail(new(OpsKind.NeedsKey, "Vercel", "Add a Vercel key to see the latest production deploy of each project."));
            return;
        }
        if (key != _key) Forget(key);

        // Teams rarely change. A key made for one team may not list them, but still works without naming one.
        if (_teams is not { } known || (DateTime.UtcNow - known.At).TotalHours > 1)
        {
            var r = await Get("v2/teams", "limit=50", key);
            if (r.Problem is not { } p)
            {
                var (ids, closed) = Teams(r.Value);
                _teams = known = (ids, closed, DateTime.UtcNow);
            }
            else if (p.Http is 403 or 404) _teams = known = ([], 0, DateTime.UtcNow);
            else { Fail(p); return; }
        }
        // "" is the account the key belongs to: a personal one, or its default team.
        var latest = new Dictionary<string, Deploy>();
        var answered = false;
        OpsProblem? refused = null;
        var hidden = known.Closed + Math.Max(0, known.Ids.Count - TeamLimit);
        foreach (var team in known.Ids.Take(TeamLimit).Append(""))
        {
            var r = await Read(team, key);
            if (r.Problem is not { } p)
            {
                answered = true;
                foreach (var d in r.Value) if (!latest.TryGetValue(d.Id, out var old) || old.Created < d.Created) latest[d.Id] = d;
            }
            else if (p.Http is 403 or 404) { refused = p; if (team.Length > 0) hidden++; }
            else { Fail(p); return; }
        }
        if (!answered)
        {
            Fail(new(OpsKind.BadKey, "Vercel", refused?.Reason is { } why ? $"Vercel turned the key down: {why}" : "This Vercel key can't read deployments. Add one with access to your team."));
            return;
        }
        var list = Ranked(latest.Values);
        Publish(() =>
        {
            (Deploys, ClosedTeams) = (list, hidden);
            Succeed(list.Any(d => d.Phase == DeployPhase.Building) ? 20 : null);
        });
    }

    /// <summary>Starts over for another key, so one account's projects never show under another.</summary>
    private void Forget(string? key)
    {
        _key = key;
        _teams = null;
        _projects.Clear();
        Publish(() => { Deploys = []; ClosedTeams = 0; ForgetAge(); });
    }

    private async Task<Got<List<Deploy>>> Read(string team, string key)
    {
        var scope = team.Length == 0 ? "" : $"&teamId={Uri.EscapeDataString(team)}";
        // The project list names each project and what serves production, which covers the ones whose last deploy is
        // older than the newest hundred. It's a large reply that changes slowly.
        if (!_projects.TryGetValue(team, out var known) || (DateTime.UtcNow - known.At).TotalMinutes > 30)
        {
            var p = await Get("v10/projects", "limit=100" + scope, key);
            if (p.Problem is { } bad) return bad;
            if (Projects(p.Value) is not var (list, names)) return new OpsProblem(OpsKind.Failed, "Vercel");
            _projects[team] = known = (list, names, DateTime.UtcNow);
        }
        var r = await Get("v7/deployments", "target=production&limit=100" + scope, key);
        if (r.Problem is { } q) return q;
        if (Deployments(r.Value, known.Names) is not { } found) return new OpsProblem(OpsKind.Failed, "Vercel");
        return Joined(found, known.List);
    }

    /// <summary>The newest deployments, and what serves production for projects that have none among them, or only cancelled ones.</summary>
    internal static List<Deploy> Joined(List<Deploy> newest, List<Deploy> serving)
    {
        var seen = newest.Where(d => d.Phase != DeployPhase.Canceled).Select(d => d.Id).ToHashSet();
        List<Deploy> older = [.. serving.Where(d => !seen.Contains(d.Id))];
        return [.. newest.Where(d => !older.Any(o => o.Id == d.Id)), .. older];
    }

    private static async Task<Got<JsonElement>> Get(string path, string query, string key)
    {
        if (await Net.Send($"https://api.vercel.com/{path}?{query}", headers: new() { ["Authorization"] = "Bearer " + key }) is not { } r) return new OpsProblem(OpsKind.Offline, "Vercel");
        return ProblemIn(r, DateTime.UtcNow) is { } p ? p : r.Json;
    }

    internal static OpsProblem? ProblemIn(Net.Reply r, DateTime now)
    {
        if (r.Ok) return null;
        var error = r.Json.Get("error");
        if (r.Status == 401 || error.Get("invalidToken").Bool == true) return new(OpsKind.BadKey, "Vercel");
        if (r.Status == 429) return new(OpsKind.Limited, "Vercel", Until: OpsText.Ahead(r.Headers.GetValueOrDefault("x-ratelimit-reset"), now));
        return new(OpsKind.Failed, "Vercel", r.Status >= 500 ? "Vercel is having trouble. It will try again by itself." : null, Reason: OpsText.Filled(error.Get("message")), Http: r.Status);
    }

    // ---- Parsing

    internal static (List<string> Ids, int Closed) Teams(JsonElement root)
    {
        var list = root.Get("teams").Items.ToList();
        // "limited" means the team wants the person to sign in again before it shows anything.
        List<string> open = [.. list.Where(t => t.Get("limited").Bool != true).Select(t => t.Get("id").Str).OfType<string>()];
        return (open, list.Count - open.Count);
    }

    /// <summary>The reply is either a plain list or a page with a list in it.</summary>
    internal static (List<Deploy> List, Dictionary<string, string> Names)? Projects(JsonElement root)
    {
        var list = root.IsArray ? root : root.Get("projects");
        if (!list.IsArray) return null;
        var names = new Dictionary<string, string>();
        var deploys = new List<Deploy>();
        foreach (var p in list.Items)
        {
            if (p.Get("id").Str is not { } id || p.Get("name").Str is not { } name) continue;
            names[id] = name;
            if (Read(p.Get("targets", "production"), id, name) is { } live) deploys.Add(live);
        }
        return (deploys, names);
    }

    /// <summary>The latest production deployment of each project in the list.</summary>
    internal static List<Deploy>? Deployments(JsonElement root, Dictionary<string, string> names)
    {
        var list = root.Get("deployments");
        if (!list.IsArray) return null;
        var latest = new Dictionary<string, Deploy>();
        foreach (var d in list.Items)
        {
            if ((d.Get("projectId").Str ?? d.Get("name").Str) is not { } id || Read(d, id, names.GetValueOrDefault(id) ?? d.Get("name").Str ?? "Project") is not { } found) continue;
            // Projects that skip builds for untouched folders cancel most deployments, so a cancelled one never hides
            // the one before it.
            if (!latest.TryGetValue(id, out var old)
                || (old.Phase == DeployPhase.Canceled == (found.Phase == DeployPhase.Canceled) ? found.Created > old.Created : old.Phase == DeployPhase.Canceled)) latest[id] = found;
        }
        return [.. latest.Values];
    }

    private static Deploy? Read(JsonElement d, string id, string name)
    {
        var state = d.Get("readyState").Str ?? d.Get("state").Str;
        if ((d.Get("createdAt").Date ?? d.Get("created").Date) is not { } created) return null;
        DeployPhase? phase = state switch
        {
            "BUILDING" or "INITIALIZING" or "QUEUED" => DeployPhase.Building,
            "ERROR" => DeployPhase.Failed,
            "BLOCKED" => DeployPhase.Blocked,
            "READY" => d.Get("readySubstate").Str == "STAGED" ? DeployPhase.Staged : DeployPhase.Live,
            "CANCELED" => DeployPhase.Canceled,
            _ => null,
        };
        if (phase is not { } known) return null;
        string? First(params string[] keys) => keys.Select(k => OpsText.Filled(d.Get("meta", k))).FirstOrDefault(v => v != null);
        var url = OpsText.Filled(d.Get("inspectorUrl")) ?? OpsText.Filled(d.Get("url")) ?? "";
        return new(id, name, known, created, url.Length == 0 || url.StartsWith("http", StringComparison.Ordinal) ? url : "https://" + url, state == "QUEUED",
            First("githubCommitRef", "gitlabCommitRef", "bitbucketCommitRef", "gitCommitRef") ?? OpsText.Filled(d.Get("gitSource", "ref")),
            OpsText.Filled(d.Get("creator", "username")) ?? OpsText.Filled(d.Get("creator", "githubLogin")) ?? OpsText.Filled(d.Get("creator", "name"))
                ?? First("githubCommitAuthorLogin", "gitlabCommitAuthorLogin", "githubCommitAuthorName", "gitCommitAuthorName"),
            First("githubCommitMessage", "gitlabCommitMessage", "bitbucketCommitMessage", "gitCommitMessage"), d.Get("buildingAt").Date);
    }

    /// <summary>Building first, then failed, then the newest.</summary>
    internal static List<Deploy> Ranked(IEnumerable<Deploy> list) =>
        [.. list.OrderBy(d => d.Phase == DeployPhase.Building ? 0 : d.Alert ? 1 : 2).ThenByDescending(d => d.Created).ThenBy(d => d.Project, StringComparer.Ordinal)];

    // ---- Showing

    public static string HiddenText(int teams) => teams == 1 ? "1 team hidden" : $"{teams} teams hidden";

    public string State(Deploy d, DateTime now)
    {
        var age = DateText.Short(d.Created, now);
        return d.Phase switch
        {
            DeployPhase.Building => d.Queued ? "Queued" : $"Building {OpsText.Minutes((Clock(now) - (d.BuildingSince ?? d.Created)).TotalSeconds)}",
            DeployPhase.Failed => $"Failed {age}",
            DeployPhase.Blocked => $"Blocked {age}",
            DeployPhase.Staged => $"Not live {age}",
            DeployPhase.Canceled => $"Canceled {age}",
            _ => age,
        };
    }

    /// <summary>What to say when nothing builds, waits or failed. "All" only when that's known.</summary>
    internal static string Settled(IReadOnlyList<Deploy> deploys, int hidden)
    {
        int canceled = deploys.Count(d => d.Phase == DeployPhase.Canceled), live = deploys.Count - canceled;
        if (live == 0) return canceled == 1 ? "deploy canceled" : $"{canceled} deploys canceled";
        if (canceled > 0) return $"{live} live, {canceled} canceled";
        if (hidden > 0) return $"deployed, {hidden} hidden";
        return live == 1 ? "deployed" : "all deployed";
    }

    /// <summary>For tests: what a refresh would have published.</summary>
    internal void Show(List<Deploy> deploys, int closedTeams = 0) => Publish(() => { (Deploys, ClosedTeams) = (deploys, closedTeams); Succeed(); });

    public override Glance Glance(DateTime now)
    {
        if (Placeholder() is { } g) return g;
        if (Deploys.Count == 0) return Aged(new("", ClosedTeams > 0 ? HiddenText(ClosedTeams) : "no projects yet", Art: new Art.Icon("package")), now);
        List<Deploy> building = [.. Deploys.Where(d => d.Phase == DeployPhase.Building)], bad = [.. Deploys.Where(d => d.Alert)];
        var caption = bad.Count == 1 ? $"{OpsText.Clip(bad[0].Project, 13)} {(bad[0].Phase == DeployPhase.Blocked ? "blocked" : "failed")}"
            : bad.Count > 1 ? bad.Any(d => d.Phase == DeployPhase.Blocked) ? $"{bad.Count} deploys need you" : $"{bad.Count} deploys failed"
            : building.Count == 1 ? $"{OpsText.Clip(building[0].Project, 13)} building"
            : building.Count > 1 ? $"{building.Count} building"
            : Deploys.Any(d => d.Phase == DeployPhase.Staged) ? "one waits to go live"
            : Settled(Deploys, ClosedTeams);
        List<DeployPhase> phases = [.. Deploys.Select(d => d.Phase)];
        return Aged(new("", caption, Art: _tiles == null ? new Art.Icon("package") : new Art.Drawing(() => _tiles(phases)), Alert: bad.Count > 0), now);
    }
}
