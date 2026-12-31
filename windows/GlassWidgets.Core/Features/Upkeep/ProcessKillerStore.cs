using System.Diagnostics;
using System.Globalization;

namespace GlassWidgets.Features.Upkeep;

/// <summary>What uses the most processor and memory, with a careful way to quit it. Looks only while visible.</summary>
public sealed class ProcessKillerStore : WidgetStore
{
    /// <summary>Rest is everything that can't be listed: Windows itself and other users.</summary>
    public enum Kind { App, Process, System, Rest }

    /// <param name="Cpu">1 is one full processor core.</param>
    /// <param name="Targets">What Quit closes: an app's processes that have windows, or the one process of the row.</param>
    public sealed record Row(string Id, Kind Kind, string Name, string Detail, double Cpu, long Memory, List<ProcId> Targets, string Path = "")
    {
        public bool CanQuit => Targets.Count > 0;
    }

    public sealed record Sample(Proc Process, double Cpu);

    public ProcessKillerStore(bool sample) : base(sample, "processKiller")
    {
        ByMemory = Load("memory", false);
        if (!sample) return;
        Looked = true;
        static Row Make(string name, Kind kind, string detail, double cpu, long mb) => new(name, kind, name, detail, cpu, mb << 20, kind == Kind.System ? [] : [new(1, 1)]);
        Rows = [Make("Google Chrome", Kind.App, "34 processes", 1.42, 6200), Make("vite", Kind.Process, "storefront", 0.88, 940), Make("explorer", Kind.System, "part of Windows", 0.31, 820),
            Make("Figma", Kind.App, "7 processes", 0.24, 2400), Make("Slack", Kind.App, "6 processes", 0.06, 1100)];
    }

    public List<Row> Rows { get; private set; } = [];
    public bool ByMemory { get; private set; }
    public bool Looked { get; private set; }
    public string? Note { get; private set; }
    private long _total;

    public List<Row> Sorted => [.. Rows.OrderByDescending(r => ByMemory ? r.Memory : r.Cpu).ThenBy(r => r.Id, StringComparer.Ordinal)];

    public override TimeSpan Interval => TimeSpan.FromSeconds(4);

    // Only touched inside Refresh, which never overlaps.
    private (Dictionary<ProcId, TimeSpan> Cpu, TimeSpan? Whole, long At)? _before;

    public override async Task Refresh()
    {
        if (_before is not { } b || Stopwatch.GetElapsedTime(b.At).TotalSeconds > 15)
        {
            // Processor use is a difference between two looks, so a fresh start needs a first one.
            Remember(Pc.Now.Processes(), Pc.Now.Whole()?.Cpu);
            await Task.Delay(1000);
        }
        var before = _before!.Value;
        var all = Pc.Now.Processes();
        var whole = Pc.Now.Whole();
        if (all.Count == 0) return;
        var past = Math.Max(Stopwatch.GetElapsedTime(before.At).TotalSeconds, 0.1);
        Remember(all, whole?.Cpu);
        List<Sample> list = [.. all.Where(p => p.Mine && p.Path.Length > 0).Select(p => new Sample(p, before.Cpu.TryGetValue(p.Id, out var old) ? Math.Max(0, (p.Cpu - old).TotalSeconds / past) : 0))];
        var groups = Group(list, new ProcTree(all), Pc.Now.WindowOwners().Visible, Pc.Now.AppName);
        // Enough for either order.
        var rows = groups.OrderByDescending(r => r.Cpu).Take(8).Union(groups.OrderByDescending(r => r.Memory).Take(8)).Select(r =>
        {
            if (r.Kind != Kind.Process || list.Find(s => s.Process.Id == r.Targets[0]) is not { } s) return r;
            var (name, project) = Procs.Label(s.Process, Pc.Now.CommandLine);
            return r with { Name = name, Detail = project };
        }).ToList();
        if (whole is { } w && before.Whole is { } earlier) rows.Add(Rest((w.Cpu - earlier).TotalSeconds / past, w.Memory, list));
        Publish(() => (Rows, Looked, _total) = (rows, true, whole?.Total ?? 0));
    }

    private void Remember(IReadOnlyList<Proc> all, TimeSpan? whole)
    {
        Dictionary<ProcId, TimeSpan> cpu = [];
        foreach (var p in all) cpu[p.Id] = p.Cpu;
        _before = (cpu, whole, Stopwatch.GetTimestamp());
    }

    /// <summary>What's left of the whole PC's use after everything this widget can look into.</summary>
    public static Row Rest(double cpu, long memory, IReadOnlyList<Sample> listed) =>
        new("rest", Kind.Rest, "Everything else", "Windows and other users", Math.Max(0, cpu - listed.Sum(s => s.Cpu)), Math.Max(0, memory - listed.Sum(s => s.Process.Memory)), []);

    /// <summary>
    /// An app and its helpers are one row. Other programs get a row each, since ending "all of node" would hit unrelated
    /// work. Parts of Windows are added up by name and can't be quit.
    /// </summary>
    public static List<Row> Group(IReadOnlyList<Sample> samples, ProcTree tree, HashSet<int> windows, Func<string, string?> appName)
    {
        // The folder an app is installed in, for each program that has a window.
        var apps = samples.Where(s => windows.Contains(s.Process.Id.Pid) && !Procs.IsProtected(s.Process)).Select(s => s.Process).DistinctBy(p => p.Path.ToLowerInvariant()).ToList();
        string? AppOf(Proc p)
        {
            if (apps.Find(a => Folders.Same(a.Path, p.Path)) is { } same) return same.Path;
            // The web pages inside an app run in Edge's own program, started by the app.
            if (p.Name.Equals("msedgewebview2", StringComparison.OrdinalIgnoreCase))
                return tree.Above(p).FirstOrDefault(a => !a.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase)) is { } host ? apps.Find(a => Folders.Same(a.Path, host.Path))?.Path : null;
            // A helper sits in the app's own folder and was started by it. Tools in a shared folder weren't.
            return tree.Above(p).Select(a => apps.Find(x => Folders.Same(x.Path, a.Path))).FirstOrDefault(a => a != null) is { } app && Folders.Inside(p.Path, Path(app.Path)) ? app.Path : null;
        }
        static string Path(string file) => Folders.Normal(file) is var n && n.LastIndexOf('/') is > 0 and var i ? n[..i] : n;

        Dictionary<string, Row> rows = [];
        Dictionary<string, int> parts = [];
        foreach (var (p, cpu) in samples)
        {
            Row row;
            if (Procs.IsProtected(p)) row = Procs.IsSelf(p) ? new("self", Kind.System, "Glass Widgets", "this app", 0, 0, [], p.Path) : new("system " + p.Name.ToLowerInvariant(), Kind.System, p.Name, "part of Windows", 0, 0, [], p.Path);
            else if (AppOf(p) is { } app) row = new("app " + app.ToLowerInvariant(), Kind.App, appName(app) ?? NameOf(app), "", 0, 0, [], app);
            else row = new($"pid {p.Id.Pid} {p.Id.Start}", Kind.Process, p.Name, "", 0, 0, [p.Id], p.Path);
            row = rows.GetValueOrDefault(row.Id) ?? row;
            if (row.Kind == Kind.App && windows.Contains(p.Id.Pid) && Folders.Same(p.Path, row.Path)) row = row with { Targets = [.. row.Targets, p.Id] };
            rows[row.Id] = row with { Cpu = row.Cpu + cpu, Memory = row.Memory + p.Memory };
            parts[row.Id] = parts.GetValueOrDefault(row.Id) + 1;
        }
        return [.. rows.Values.Select(r => r.Kind == Kind.App && parts[r.Id] > 1 ? r with { Detail = $"{parts[r.Id]} processes" } : r)];
    }

    private static string NameOf(string path) { var file = path[(path.LastIndexOfAny(['/', '\\']) + 1)..]; return file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file; }

    public void Show(bool memory) => Publish(() => { ByMemory = memory; Save("memory", memory); });

    /// <summary>Only from the confirmed button. Windows is asked again right before: same process, same program.</summary>
    public void Quit(Row row)
    {
        if (IsSample || !row.CanQuit) return;
        Task.Run(async () =>
        {
            var tree = new ProcTree(Pc.Now.Processes());
            var still = row.Targets.Where(t => tree.Find(t) is { } p && Folders.Same(p.Path, row.Path) && !Procs.IsProtected(p)).ToList();
            if (still.Count == 0) { Say($"{row.Name} already changed"); return; }
            var done = still.Count(t => row.Kind == Kind.App ? Pc.Now.AskToClose(t, row.Path) : Pc.Now.End(t, row.Path));
            if (done == 0) { Say($"Couldn't quit {row.Name}"); return; }
            Say(row.Kind == Kind.App ? $"Asked {row.Name} to close" : $"Ended {row.Name}", 4);
            await Task.Delay(4000);
            if (still.Any(Pc.Now.IsAlive)) Say(row.Kind == Kind.App ? $"{row.Name} is still open. It may be asking to save." : $"{row.Name} is still running");
            RefreshNow();
        });
    }

    private void Say(string text, double seconds = 6)
    {
        Publish(() => Note = text);
        Task.Delay(TimeSpan.FromSeconds(seconds)).ContinueWith(_ => Publish(() => { if (Note == text) Note = null; }), TaskScheduler.Default);
    }

    public string Value(Row r) => ByMemory ? Format.Size(r.Memory) : Format.Percent(r.Cpu);

    public override Glance Glance(DateTime now)
    {
        // The rest is many things added up, so it only leads when it alone keeps a whole core busy.
        if (!Looked || Sorted.Find(r => r.Kind != Kind.Rest || (!ByMemory && r.Cpu >= 1)) is not { } first) return new("", "measuring", Art: new Art.Icon("bolt"));
        var name = Words.Cut(first.Name, 21);
        // The ring is its share of the whole PC.
        if (!ByMemory) return new(Math.Round(first.Cpu * 100).ToString("0", CultureInfo.InvariantCulture), name, "%", new Art.Ring(first.Cpu / Math.Max(Environment.ProcessorCount, 1)));
        var parts = Format.Size(first.Memory).Split(' ');
        return new(parts[0], name, parts[1], new Art.Ring(_total > 0 ? (double)first.Memory / _total : 0.4));
    }
}
