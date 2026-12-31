namespace GlassWidgets.Features.Upkeep;

/// <summary>
/// Finds what closed agent sessions left running. It keeps track of the processes under each live agent, so one only
/// counts as left over when it was seen there and its agent has since quit.
/// </summary>
public sealed class JanitorStore : WidgetStore
{
    /// <param name="Agents">Every agent above it.</param>
    /// <param name="Alone">When it was first found without them, UTC.</param>
    public sealed record Seen(ProcId Id, List<ProcId> Agents, DateTime? Alone = null);

    /// <summary>Why "Clean up" leaves it alone: it may be running on purpose. It can still be ended by itself.</summary>
    public enum Kept { Service, Busy, Window }

    public sealed record Leftover(ProcId Id, string Name, string Project, string Path, long Memory, Kept? Kept = null)
    {
        public string? Why => Kept?.ToString().ToLowerInvariant();
    }

    public JanitorStore(bool sample) : base(sample, "agentJanitor")
    {
        if (!sample) return;
        Looked = true;
        var start = DateTime.UtcNow.AddHours(-3).ToFileTimeUtc();
        Leftovers = [new(new(501, start), "vite", "storefront", @"C:\Program Files\nodejs\node.exe", 412_000_000), new(new(502, start), "chrome-headless-shell", "", @"C:\Users\you\AppData\Local\ms-playwright\chrome-headless-shell.exe", 318_000_000),
            new(new(503, start), "mcp-server", "api-server", @"C:\Program Files\nodejs\node.exe", 96_000_000)];
    }

    public List<Leftover> Leftovers { get; private set; } = [];
    public bool Looked { get; private set; }
    public bool Cleaning { get; private set; }
    public string? Note { get; private set; }
    public long Memory => Leftovers.Sum(l => l.Memory);

    // Only touched inside Refresh, which never overlaps.
    private Dictionary<ProcId, Seen>? _seen;
    private HashSet<ProcId> _saved = [];
    private Dictionary<ProcId, (TimeSpan Cpu, DateTime At)> _used = [];
    /// <summary>The ones the note is about.</summary>
    private List<ProcId> _stuck = [];

    public override TimeSpan Interval => TimeSpan.FromSeconds(12);
    /// <summary>Has to watch while agents run, or it couldn't know later whose process was whose.</summary>
    public override bool RunsWhenCovered => true;

    public override Task Refresh()
    {
        if (_seen == null) { _seen = Load<List<Seen>>("seen", []).DistinctBy(s => s.Id).ToDictionary(s => s.Id); _saved = [.. _seen.Keys]; }
        var now = DateTime.UtcNow;
        var tree = new ProcTree(Pc.Now.Processes());
        // Nothing was readable: that isn't the same as nothing running.
        if (tree.All.Count == 0) return Task.CompletedTask;
        var agents = LiveAgents.All(tree, Pc.Now.CommandLine).Select(a => a.Process.Id).ToHashSet();
        _seen = Track(_seen, tree, agents, now);
        // Survives a restart of this app. Short-lived commands aren't worth writing down.
        var keep = _seen.Values.Where(s => s.Alone != null || now - s.Id.Started > TimeSpan.FromMinutes(1)).Take(400).ToList();
        if (!_saved.SetEquals(keep.Select(s => s.Id))) { _saved = [.. keep.Select(s => s.Id)]; Save("seen", keep); }

        List<Leftover> list = [];
        var alone = _seen.Values.Where(s => s.Alone is { } a && (now - a).TotalSeconds >= 10).ToList();
        if (alone.Count > 0)
        {
            var (visible, any) = Pc.Now.WindowOwners();
            foreach (var s in alone)
                // One with a window on screen is something the person can see and close.
                if (!visible.Contains(s.Id.Pid) && tree.Find(s.Id) is { } p && Describe(p, any.Contains(p.Id.Pid), now) is { } l) list.Add(l);
        }
        list = [.. list.OrderBy(l => l.Kept != null).ThenByDescending(l => l.Memory).ThenBy(l => l.Id.Pid)];
        _used = _used.Where(u => list.Any(l => l.Id == u.Key)).ToDictionary();
        Publish(() =>
        {
            if (Note != null && !Cleaning && !_stuck.Any(id => tree.Find(id) != null)) Note = null;
            (Leftovers, Looked) = (list, true);
        });
        return Task.CompletedTask;
    }

    /// <summary>Updates what's known from one look at the processes.</summary>
    public static Dictionary<ProcId, Seen> Track(Dictionary<ProcId, Seen> seen, ProcTree tree, HashSet<ProcId> agents, DateTime now)
    {
        Dictionary<ProcId, Seen> next = [];
        foreach (var p in tree.All)
        {
            if (!p.Mine || agents.Contains(p.Id)) continue;
            List<ProcId> above = [.. tree.Above(p).Select(a => a.Id).Where(agents.Contains)];
            if (above.Count > 0) next[p.Id] = new(p.Id, above);
            else if (seen.TryGetValue(p.Id, out var old))
                next[p.Id] = old with { Alone = tree.Parent(p) == null && old.Agents.All(a => tree.Find(a) == null) ? old.Alone ?? now : null };
        }
        return next;
    }

    /// <summary>Tools that detach on purpose and are shared with other work, so an agent only happened to start them.</summary>
    private static readonly string[] SharedTools = ["ssh", "ssh-agent", "gpg-agent", "dirmngr", "scdaemon", "keyboxd", "watchman", "docker", "dockerd", "com.docker", "Docker Desktop", "wsl", "wslhost", "wslrelay", "vmmem", "adb", "git-credential-manager", "conhost", "OpenConsole"];

    public static bool IsShared(string name) => SharedTools.Any(s => name.Equals(s, StringComparison.OrdinalIgnoreCase)) || name.StartsWith("com.docker", StringComparison.OrdinalIgnoreCase);

    /// <summary>Databases and the like are usually meant to go on after the agent that started them.</summary>
    private static readonly string[] Services = ["postgres", "redis-server", "valkey-server", "memurai", "mongod", "mysqld", "mariadbd", "memcached", "ollama", "gradle", "elasticsearch", "rabbitmq", "erl", "caddy", "nginx", "httpd"];

    public static bool IsService(string name) => Services.Any(s => name.StartsWith(s, StringComparison.OrdinalIgnoreCase));

    /// <summary>Working hard: more than a quarter of a core since the last look, or over its whole life when there wasn't one.</summary>
    public static bool IsBusy(TimeSpan cpu, DateTime started, (TimeSpan Cpu, DateTime At)? before, DateTime now) =>
        (cpu - (before?.Cpu ?? TimeSpan.Zero)).TotalSeconds / Math.Max((now - (before?.At ?? started)).TotalSeconds, 1) > 0.25;

    private Leftover? Describe(Proc p, bool hasWindow, DateTime now)
    {
        if (Procs.IsProtected(p) || IsShared(p.Name)) return null;
        var (label, project) = Procs.Label(p, Pc.Now.CommandLine);
        var busy = IsBusy(p.Cpu, p.Id.Started, _used.TryGetValue(p.Id, out var before) ? before : null, now);
        _used[p.Id] = (p.Cpu, now);
        return new(p.Id, label, project, p.Path, p.Memory, IsService(p.Name) || IsService(label) ? Kept.Service : busy ? Kept.Busy : hasWindow ? Kept.Window : null);
    }

    /// <summary>Only from the confirmed button. Each one is checked again right before it's ended.</summary>
    public void CleanUp(IReadOnlyList<Leftover> list)
    {
        if (IsSample || Cleaning || list.Count == 0) return;
        Publish(() => { Cleaning = true; Note = null; });
        Task.Run(async () =>
        {
            try
            {
                var tree = new ProcTree(Pc.Now.Processes());
                foreach (var l in list)
                    // Still the same one, and still without a parent.
                    if (tree.Find(l.Id) is { } p && tree.Parent(p) == null && !Procs.IsProtected(p) && Folders.Same(p.Path, l.Path)) Pc.Now.End(l.Id, l.Path);
                for (var i = 0; i < 6 && list.Any(l => Pc.Now.IsAlive(l.Id)); i++) await Task.Delay(500);
            }
            catch (Exception e) { Log.Error("janitor", e); }
            var left = list.Select(l => l.Id).Where(Pc.Now.IsAlive).ToList();
            Publish(() =>
            {
                Cleaning = false;
                _stuck = left;
                Leftovers = [.. Leftovers.Where(l => left.Contains(l.Id) || !list.Any(x => x.Id == l.Id))];
                Note = left.Count == 0 ? null : $"{left.Count} didn't end";
            });
            RefreshNow();
        });
    }

    public override Glance Glance(DateTime now)
    {
        if (!Looked) return new("", "looking", Art: new Art.Icon("trash"));
        if (Leftovers.Count == 0) return new("", "nothing left over", Art: new Art.Icon("check"));
        return new($"{Leftovers.Count}", $"left over, {Format.Size(Memory)}", Art: new Art.Dots(Math.Min(Leftovers.Count, 12), Math.Min(Leftovers.Count, 12)));
    }
}
