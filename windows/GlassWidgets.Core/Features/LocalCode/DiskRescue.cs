namespace GlassWidgets.Features.LocalCode;

/// <summary>What the disk widget needs from Windows.</summary>
/// <param name="Programs">Everything running, or null when that can't be told.</param>
/// <param name="Recycle">Moves a folder to the Recycle Bin, never deleting it for good. Returns what went wrong. Blocks.</param>
/// <param name="Quietly">Runs work on a thread that's last in line for the processor and the disk.</param>
public sealed record DiskHost(Func<IReadOnlyList<RunningProgram>?> Programs, Func<string, string?> Recycle, Action<Action> Quietly);

public sealed record CleanupItem(CleanupTarget Target, long Bytes);

/// <summary>
/// Free space, and big folders that tools make again by themselves.
///
/// Sizes are only added up when asked, or once a day while the widget is on screen. A look that gets cut short goes on
/// later with the folders it hadn't done. Clearing works from a fixed list of folders (plus the node_modules of projects
/// the person added). It asks the tool to empty its own cache, or moves the folder to the Recycle Bin.
/// </summary>
public sealed class DiskRescueStore : WidgetStore
{
    private readonly DiskHost _host;
    /// <summary>What the last look at each folder found, and when. Folders that weren't there have a date only.</summary>
    private readonly Dictionary<string, long> _sizes;
    private readonly Dictionary<string, DateTime> _looked;
    /// <summary>No look starts by itself before this.</summary>
    private DateTime _pausedUntil;
    private CancellationTokenSource? _look;
    private bool _lookIsDaily;
    private static string Home => CodePath.Clean(AppPaths.Home);

    public long? Free { get; private set; }
    public long? Total { get; private set; }
    public IReadOnlyList<CleanupItem> Items { get; private set; } = [];
    public DateTime? ScannedAt { get; private set; }
    /// <summary>What's being looked at right now.</summary>
    public string? Scanning { get; private set; }
    /// <summary>The id of the folder that's being cleared.</summary>
    public string? Clearing { get; private set; }
    public PassingNote Note { get; }
    /// <summary>The note is about something that now lies in the Recycle Bin.</summary>
    public bool Recycled { get; private set; }
    /// <summary>Folders with a package.json and a node_modules.</summary>
    public IReadOnlyList<string> Projects { get; private set; }

    public DiskRescueStore(bool sample, DiskHost host) : base(sample, "diskRescue")
    {
        _host = host;
        Note = new(this);
        Projects = Load("projects", Array.Empty<string>());
        ScannedAt = Load<DateTime?>("scannedAt", null);
        _sizes = Load("sizes", new Dictionary<string, long>());
        _looked = Load("looked", new Dictionary<string, DateTime>());
        _pausedUntil = Load("pausedUntil", DateTime.MinValue);
        if (sample) LoadSample(); else Items = Found();
    }

    public override TimeSpan Interval => TimeSpan.FromSeconds(60);

    public override Task Refresh()
    {
        long? free = null, total = null;
        try { var d = new DriveInfo(Path.GetPathRoot(AppPaths.Home)!); (free, total) = (d.AvailableFreeSpace, d.TotalSize); }
        catch (Exception e) when (CodePath.IsFileTrouble(e)) { }
        Publish(() =>
        {
            (Free, Total) = (free, total);
            if (Active && !AppPaths.IsTemporary && DateTime.UtcNow >= _pausedUntil && Due().Count > 0) Look(byHand: false);
        });
        return Task.CompletedTask;
    }

    protected override void ActiveChanged(bool active)
    {
        // Covered or removed: stop reading the disk. The daily look goes on when it's back, but not at every glance at
        // the desktop, since the folder it was in the middle of has to be read from the start.
        if (active || Scanning == null) return;
        if (_lookIsDaily) Pause(TimeSpan.FromHours(1));
        StopLook();
    }

    private void Pause(TimeSpan time) { _pausedUntil = DateTime.UtcNow + time; Save("pausedUntil", _pausedUntil); }

    private List<CleanupTarget> Targets() => [.. CleanupTarget.Known(Home), .. Projects.Select(CleanupTarget.Of)];
    private List<CleanupTarget> Due() => [.. Targets().Where(t => !_looked.TryGetValue(t.Id, out var at) || (DateTime.UtcNow - at).TotalDays > 1)];

    // ---- Looking

    public void Look(bool byHand)
    {
        if (IsSample || Scanning != null || Clearing != null) return;
        var targets = byHand ? Targets() : Due();
        var look = _look = new CancellationTokenSource();
        _lookIsDaily = !byHand;
        Publish(() => Scanning = "folders");
        _host.Quietly(() =>
        {
            foreach (var t in targets)
            {
                if (look.IsCancellationRequested) return;
                Publish(() => { if (_look == look) Scanning = t.Title; });
                long? found = null;
                try { found = Measure(t, look.Token); } catch (Exception e) { Log.Error("DiskRescue.Measure", e); }
                if (look.IsCancellationRequested) return;
                Publish(() => { if (_look == look) Measured(t, found); });
            }
            Publish(() =>
            {
                if (_look != look) return;
                ScannedAt = DateTime.UtcNow;
                Save("scannedAt", ScannedAt);
                StopLook();
            });
        });
    }

    private static long? Measure(CleanupTarget t, CancellationToken stop) => t.Kind == CleanupKind.Docker ? DockerCache().GetAwaiter().GetResult() : DiskFiles.Size(t.Root, t.Below, stop);

    /// <summary>The build cache of the Docker on this PC; null for none, or for one on another computer.</summary>
    private static async Task<long?> DockerCache() =>
        await LocalDocker() is var (docker, on) && await Shell.Run(docker, [.. on, "system", "df", "--format", "{{json .}}"], timeout: 60) is { Ok: true } o ? DiskFiles.BuildCache(o.Out) : null;

    private static async Task<(string Tool, string[] On)?> LocalDocker()
    {
        if (Docker.Tool() is not { } docker || await Shell.Run(docker, ["context", "inspect"], timeout: 10) is not { Ok: true } c) return null;
        return Docker.Context(c.Out) is { Host: null, Name: var name } ? (docker, Docker.On(name)) : null;
    }

    /// <summary>Kept folder by folder, so a look that's cut short isn't lost.</summary>
    private void Measured(CleanupTarget t, long? found)
    {
        // They took this project off the list in the meantime.
        if (!Targets().Contains(t, ById)) return;
        if (found is { } bytes) _sizes[t.Id] = bytes; else _sizes.Remove(t.Id);
        _looked[t.Id] = DateTime.UtcNow;
        SaveLook();
    }

    private static readonly IEqualityComparer<CleanupTarget> ById = EqualityComparer<CleanupTarget>.Create((a, b) => a?.Id == b?.Id, t => t.Id.GetHashCode());

    /// <summary>Ends a look and shows what it found so far.</summary>
    private void StopLook()
    {
        _look?.Cancel();
        _look = null;
        Publish(() => { Scanning = null; Items = Found(); });
    }

    /// <summary>The person doesn't want it now, so it won't start again by itself today.</summary>
    public void StopLooking() { Pause(TimeSpan.FromDays(1)); StopLook(); }

    private List<CleanupItem> Found() => Sorted(Targets().Where(t => _sizes.ContainsKey(t.Id)).Select(t => new CleanupItem(t, _sizes[t.Id])));

    public static List<CleanupItem> Sorted(IEnumerable<CleanupItem> items) =>
        // Small ones aren't worth a decision.
        [.. items.Where(i => i.Bytes >= 50 << 20).OrderByDescending(i => i.Target.IsClearable).ThenByDescending(i => i.Bytes)];

    private void SaveLook() { Save("sizes", _sizes); Save("looked", _looked); }

    /// <summary>"9 GB", "31.2 GB", "1.9 TB"</summary>
    public static string Size(long bytes) => Format.Size(bytes).Replace(".0 ", " ");

    // ---- Clearing

    /// <summary>What clearing came to: removed for good, in the Recycle Bin, or refused.</summary>
    public sealed record Outcome(long Removed, long Left, bool Recycled, string? Refused = null)
    {
        public static Outcome No(string why) => new(0, 0, false, why);
    }

    /// <summary>The second click on Clear lands here.</summary>
    public void Clear(CleanupItem item)
    {
        if (IsSample || Clearing != null || !item.Target.IsClearable) return;
        StopLook();
        Publish(() => Clearing = item.Target.Id);
        _ = Task.Run(async () =>
        {
            Outcome result;
            try { result = await Clear(item.Target, _host, Home); }
            catch (Exception e) { Log.Error("DiskRescue.Clear", e); result = Outcome.No("Something went wrong. Look again to see what's left"); }
            Publish(() => Cleared(item, result));
        });
    }

    public static async Task<Outcome> Clear(CleanupTarget t, DiskHost host, string home)
    {
        if (DiskFiles.Problem(t, home, host.Programs()) is { } problem) return Outcome.No(problem);
        if (t.Kind == CleanupKind.Docker)
        {
            if (await LocalDocker() is not var (docker, on) || await DockerCache() is not { } was) return Outcome.No("Docker isn't running");
            var o = await Shell.Run(docker, [.. on, "builder", "prune", "--all", "--force"], timeout: 600);
            if (o is not { Ok: true }) return Outcome.No(o is { TimedOut: true } ? "Docker is taking long. Look again later" : "Docker couldn't clear it");
            var left = await DockerCache() ?? 0;
            return new(Math.Max(0, was - left), left, false);
        }
        var before = DiskFiles.Size(t.Root, t.Below) ?? 0;
        if (t.Command is { } c)
        {
            var asked = await Shell.Run(c.Program, c.Ask, timeout: 30);
            if (DiskFiles.IsSameCache(asked is { Ok: true } ? DiskFiles.Answer(asked.Out) : null, t))
            {
                var o = await Shell.Run(c.Program, c.Do, timeout: 900);
                var left = DiskFiles.Size(t.Root, t.Below) ?? 0;
                if (o is { Ok: true } || left < before) return new(Math.Max(0, before - left), left, false);
                return Outcome.No(o is { TimedOut: true } ? $"{c.Program} is taking long. Look again later" : $"{c.Program} couldn't clear it");
            }
            if (t.Kind == CleanupKind.CommandOnly) return Outcome.No(Shell.Which(c.Program) == null ? $"{c.Program} isn't installed, so it was left alone" : $"{c.Program} uses another folder now, so it was left alone");
        }
        // Asking the tool took a moment, so look once more at what's there and running.
        if (DiskFiles.Problem(t, home, host.Programs()) is { } late) return Outcome.No(late);
        if (host.Recycle(t.Path) is { } why) return Outcome.No(why);
        return new(before, 0, true);
    }

    private void Cleared(CleanupItem item, Outcome r)
    {
        Clearing = null;
        Recycled = r is { Recycled: true, Refused: null };
        if (r.Refused is { } why) { Note.Say(why, true, 20); return; }
        // Not "freed": files that share their space with a package store give little or nothing back.
        var removed = Size(r.Removed);
        if (r.Recycled) Note.Say($"{removed} is in the Recycle Bin", false, 60);
        else if (r.Removed < 1 << 20 && r.Left > 0) Note.Say(item.Target.Id == "pnpm" ? "Your projects use all of it" : "There was nothing it could remove", false, 20);
        else Note.Say($"Removed {removed}", false, 60);
        if (r.Left > 0) _sizes[item.Target.Id] = r.Left; else _sizes.Remove(item.Target.Id);
        SaveLook();
        Items = Found();
        RefreshNow();
    }

    // ---- Projects

    /// <summary>Returns why a folder can't be added, or null once it is.</summary>
    public string? AddProject(string folder)
    {
        var (path, problem) = DiskFiles.Project(folder, FolderAccess.Here(LocalFolders.Saved));
        if (path == null) return problem;
        if (Projects.Any(p => CodePath.Same(p, path))) return null;
        Publish(() => Projects = [.. Projects, path]);
        Save("projects", Projects.ToArray());
        StopLook();
        Look(byHand: true);
        return null;
    }

    public void RemoveProject(string project)
    {
        Publish(() =>
        {
            Projects = [.. Projects.Where(p => p != project)];
            var id = CleanupTarget.Of(project).Id;
            _sizes.Remove(id);
            _looked.Remove(id);
            Items = Found();
        });
        Save("projects", Projects.ToArray());
        SaveLook();
    }

    // ---- Looks

    public double? Used => Free is { } f && Total is > 0 and var t ? 1 - (double)f / t : null;
    public bool IsLow => Free is { } f && (f < 20L << 30 || Used > 0.95);
    public long Clearable => Items.Where(i => i.Target is { IsClearable: true, FreesDisk: true }).Sum(i => i.Bytes);

    private void LoadSample()
    {
        const double gb = 1 << 30;
        (Free, Total, ScannedAt) = ((long)(86.4 * gb), (long)(475.7 * gb), DateTime.UtcNow.AddHours(-3));
        var sizes = new Dictionary<string, double> { ["nuget"] = 12.6, ["docker"] = 9.3, ["gradle"] = 6.4, ["npm"] = 3.9, ["pnpm"] = 2.8, ["temp"] = 4.7, ["ollama"] = 42.1 };
        Items = Sorted(CleanupTarget.Known(@"C:\Users\me").Where(t => sizes.ContainsKey(t.Id)).Select(t => new CleanupItem(t, (long)(sizes[t.Id] * gb))));
    }

    public override Glance Glance(DateTime now)
    {
        if (Free is not { } free || Used is not { } used) return new("", "Looking…", Art: new Art.Icon("disk"));
        var big = free >= 1L << 40;
        var value = big ? (free / (double)(1L << 40)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : $"{free >> 30}";
        return new(value, Clearable >= 5L << 30 ? $"free, {Size(Clearable)} to clear" : "free", big ? "TB" : "GB", new Art.Ring(used), IsLow);
    }
}
