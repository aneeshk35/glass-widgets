using System.Globalization;

namespace GlassWidgets.Features.Agents;

/// <summary>Lines added and removed since the last commit, in each project an agent is open in.</summary>
public sealed class LiveDiffStore : WidgetStore
{
    /// <param name="Capped">At least this many: something was too big to read.</param>
    public sealed record Count(long Added = 0, long Removed = 0, int Files = 0, bool Capped = false)
    {
        public static Count operator +(Count a, Count b) => new(a.Added + b.Added, a.Removed + b.Removed, a.Files + b.Files, a.Capped || b.Capped);
    }
    public enum Trouble { None, NotGit, NotTrusted, Failed }
    /// <param name="Folder">The top folder of the repository, or the agent's own folder without one.</param>
    public sealed record Project(string Folder, int Agents, bool Working, Count? Lines, Trouble Trouble = Trouble.None)
    {
        public string Name => AgentPaths.Project(Folder, AppPaths.Home) is { Length: > 0 } name ? name : Folder;
        public string Detail => Trouble switch
        {
            Trouble.NotGit => "not a git project", Trouble.NotTrusted => "git doesn't trust this folder", Trouble.Failed => "couldn't read changes",
            _ => Lines!.Files == 0 ? "no changes" : Lines.Files == 1 ? "1 file" : $"{Lines.Files}{(Lines.Capped ? "+" : "")} files",
        };
    }

    /// <summary>Null until agents were looked for.</summary>
    public IReadOnlyList<Project>? Projects { get; private set; }
    public bool NoGit { get; private set; }
    public bool Failed { get; private set; }

    public LiveDiffStore(bool sample) : base(sample, "liveDiff")
    {
        if (sample) Projects = [new(@"C:\Code\storefront", 2, true, new(1284, 318, 24)), new(@"C:\Code\api-server", 1, true, new(212, 64, 9)), new(@"C:\Code\docs-site", 1, false, new())];
    }

    // Only touched inside Refresh, which never overlaps.
    private readonly Dictionary<string, (string? Root, Trouble Why, DateTime At)> _roots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (Count? Lines, DateTime At)> _last = new(StringComparer.OrdinalIgnoreCase);
    private string _folders = "";

    public override TimeSpan Interval => TimeSpan.FromSeconds(8);

    protected override void ActiveChanged(bool active)
    {
        _folders = "";
        if (active) AgentSessions.Shared.Changed += Look; else AgentSessions.Shared.Changed -= Look;
    }

    /// <summary>An agent opened or closed; what they change is looked at every few seconds anyway.</summary>
    private void Look()
    {
        var s = AgentSessions.Shared.Snapshot;
        var folders = string.Join('|', s.Sessions.Select(a => a.Folder).Distinct().Order(StringComparer.Ordinal)) + s.Loaded + s.Failed;
        if (folders == _folders) return;
        _folders = folders;
        RefreshNow();
    }

    public override async Task Refresh()
    {
        var s = AgentSessions.Shared.Snapshot;
        if (!s.IsCurrent(DateTime.UtcNow)) { if (s.Failed) Publish(() => (Projects, Failed) = (null, true)); return; }
        var sessions = s.Sessions.Where(a => a.Folder.Length > 0).ToList();
        var noGit = sessions.Count > 0 && Shell.Which("git") == null;
        var found = noGit ? [] : await Measure(sessions, DateTime.UtcNow);
        if (NoGit != noGit || Failed || Projects == null || !found.SequenceEqual(Projects)) Publish(() => (Projects, NoGit, Failed) = (found, noGit, false));
    }

    /// <summary>One entry per project, busy ones first, then by how much changed.</summary>
    internal async Task<List<Project>> Measure(IReadOnlyList<AgentSession> sessions, DateTime now)
    {
        var groups = new Dictionary<string, (List<AgentSession> Sessions, Trouble Why)>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in sessions)
        {
            if (!_roots.TryGetValue(s.Folder, out var root) || now - root.At > TimeSpan.FromMinutes(5))
            {
                var (path, why) = await Root(s.Folder);
                _roots[s.Folder] = root = (path, why, now);
            }
            var key = root.Root ?? s.Folder;
            if (!groups.TryGetValue(key, out var g)) groups[key] = g = ([], root.Why);
            g.Sessions.Add(s);
        }
        var all = new List<Project>();
        foreach (var (folder, g) in groups)
        {
            Count? lines = null;
            var why = g.Why;
            if (why == Trouble.None)
            {
                // Nothing an agent did since the last count: a slow recount for the person's own edits is enough.
                if (_last.TryGetValue(folder, out var l) && g.Sessions.Max(s => s.LastActivity) < l.At.AddSeconds(-3) && now - l.At < TimeSpan.FromSeconds(45)) lines = l.Lines;
                else { lines = await CountIn(folder); _last[folder] = (lines, now); }
                if (lines == null) why = Trouble.Failed;
            }
            all.Add(new(folder, g.Sessions.Count, g.Sessions.Exists(s => s.State == AgentState.Working), lines, why));
        }
        foreach (var gone in _roots.Keys.Where(k => !sessions.Any(s => s.Folder.Equals(k, StringComparison.OrdinalIgnoreCase))).ToList()) _roots.Remove(gone);
        foreach (var gone in _last.Keys.Where(k => !groups.ContainsKey(k)).ToList()) _last.Remove(gone);
        return [.. all.OrderByDescending(p => p.Working).ThenByDescending(p => p.Lines is { } c ? c.Added + c.Removed : -1).ThenBy(p => p.Folder, StringComparer.OrdinalIgnoreCase)];
    }

    // ---- Asking git

    // In English, so its words can be told apart.
    private static readonly Dictionary<string, string> English = new() { ["LC_ALL"] = "C", ["LANGUAGE"] = "en" };

    private static async Task<(string? Root, Trouble Why)> Root(string folder)
    {
        // Gone, or on a drive that isn't there now.
        if (!Directory.Exists(folder)) return (null, Trouble.Failed);
        var reply = await Shell.Run("git", ["-C", folder, "rev-parse", "--show-toplevel"], env: English, timeout: 8);
        if (reply is not { TimedOut: false }) return (null, Trouble.Failed);
        if (!reply.Ok) return (null, RootTrouble(reply.Err));
        var path = reply.Out.TrimEnd('\r', '\n');
        return path.Length == 0 ? (null, Trouble.NotGit) : (Path.GetFullPath(path), Trouble.None);
    }

    /// <summary>Git refuses folders that belong to another Windows user, which isn't the same as having no repository.</summary>
    internal static Trouble RootTrouble(string error) => error.Contains("dubious ownership", StringComparison.OrdinalIgnoreCase) ? Trouble.NotTrusted
        : error.Contains("not a git repository", StringComparison.OrdinalIgnoreCase) || error.Contains("must be run in a work tree", StringComparison.OrdinalIgnoreCase) ? Trouble.NotGit : Trouble.Failed;

    internal const int FileLimit = 300;
    internal const long FileBytes = 512 << 10, TotalBytes = 8 << 20;

    internal static async Task<Count?> CountIn(string root)
    {
        // Without the external diff tools and file monitor a project can set up for itself.
        string[] start = ["-C", root, "-c", "core.fsmonitor=false", "-c", "core.quotepath=false", "-c", "core.longpaths=true"];
        Task<Shell.Output?> Git(double timeout, string? input, params string[] args) => Shell.Run("git", [.. start, .. args], env: English, input: input, timeout: timeout, limit: 16 << 20);
        Task<Shell.Output?> Diff(string against) => Git(15, null, "diff", "--numstat", "-z", "--no-ext-diff", "--no-textconv", "--ignore-submodules=dirty", against, "--");
        var tracked = await Diff("HEAD");
        if (tracked is not { Ok: true })
        {
            // Before the first commit there is no HEAD, so everything counts as new.
            if (await Git(5, null, "rev-parse", "--verify", "-q", "HEAD") is not { TimedOut: false, Status: 1 }) return null;
            if (await Git(5, "", "hash-object", "-t", "tree", "--stdin") is not { Ok: true } empty) return null;
            tracked = await Diff(empty.Out.Trim());
        }
        if (tracked is not { Ok: true } || await Git(15, null, "ls-files", "--others", "--exclude-standard", "-z") is not { Ok: true } others) return null;
        var c = Numstat(tracked.Out);
        var names = others.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var (added, capped, budget) = (0L, names.Length > FileLimit, TotalBytes);
        foreach (var name in names.Take(FileLimit))
        {
            var (lines, bytes) = NewLines(Path.Combine(root, name));
            if (lines == null) capped = true; else added += lines.Value;
            budget -= bytes;
            if (budget < 0) { capped = true; break; }
        }
        return c + new Count(added, 0, names.Length, capped);
    }

    /// <summary>`added TAB removed TAB path`, separated by NUL. A renamed file has an empty path followed by both names; "-" is a binary file.</summary>
    internal static Count Numstat(string text)
    {
        var c = new Count();
        var parts = text.Split('\0');
        for (var i = 0; i < parts.Length; i++)
        {
            var f = parts[i].Split('\t', 3);
            if (f.Length < 3) continue;
            if (f[2].Length == 0) i += 2;
            static long N(string s) => long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
            c += new Count(N(f[0]), N(f[1]), 1);
        }
        return c;
    }

    /// <summary>Lines in a new file; 0 for pictures and other binary files, null when it's too big to read.</summary>
    private static (long? Lines, long Bytes) NewLines(string path)
    {
        try
        {
            var info = new FileInfo(path);
            // Links and files that only exist in the cloud aren't followed.
            if (!info.Exists || (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0) return (0, 0);
            if (info.Length > FileBytes) return (null, 0);
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var data = new byte[info.Length];
            var got = data.Length == 0 ? 0 : RandomAccess.Read(file, data, 0);
            return (Lines(data.AsSpan(0, got)), got);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return (0, 0); }
    }

    internal static long Lines(ReadOnlySpan<byte> data) =>
        data.Length == 0 || data[..Math.Min(data.Length, 8000)].Contains((byte)0) ? 0 : data.Count((byte)'\n') + (data[^1] == '\n' ? 0 : 1);

    // ---- Saying it

    public Count Total => (Projects ?? []).Select(p => p.Lines).OfType<Count>().Aggregate(new Count(), (a, b) => a + b);

    public override Glance Glance(DateTime now)
    {
        var icon = new Art.Icon("code");
        if (NoGit) return new("", "needs git", Art: icon);
        if (Failed) return new("", "couldn't look", Art: icon);
        if (Projects == null) return new("", "looking for agents", Art: icon);
        if (Projects.Count == 0) return new("", "no agents running", Art: icon);
        var unread = Projects.Count(p => p.Trouble is Trouble.Failed or Trouble.NotTrusted);
        if (!Projects.Any(p => p.Lines != null)) return new("", unread == 0 ? "nothing to compare" : "couldn't check", Art: icon);
        var t = Total;
        if (t.Files == 0) return unread > 0 ? new("", unread == 1 ? "1 project not checked" : $"{unread} projects not checked", Art: icon) : new("", "no changes yet", Art: new Art.Icon("check"));
        return new($"+{Format.Compact(t.Added)}", $"−{Format.Compact(t.Removed)} in {(t.Files == 1 ? "1 file" : $"{Format.Compact(t.Files)} files")}", Art: new Art.Ring((double)t.Added / Math.Max(t.Added + t.Removed, 1)));
    }
}
