namespace GlassWidgets.Features.Agents;

/// <summary>
/// Finds which log goes with which running process and says how each session stands. Keeps what it read, so a second look
/// only takes in what's new. Not thread-safe: one caller at a time.
/// </summary>
internal sealed class AgentReader(Func<IReadOnlyList<string>> claudeRoots, Func<IReadOnlyList<string>> codexRoots, long tail = 4 << 20)
{
    /// <summary>A turn with no new log line for this long is treated as finished. Tool calls time out after 10 minutes, so
    /// a longer silence means the session was stopped.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(11);
    /// <summary>A tool call that has written nothing for this long, with no command of its own running, is waiting for the
    /// person to allow it. These tools finish in a moment once allowed…</summary>
    private static readonly TimeSpan QuickSilence = TimeSpan.FromSeconds(5);
    private static readonly HashSet<string> QuickTools = ["Bash", "PowerShell", "Edit", "MultiEdit", "Write", "NotebookEdit", "Read", "Glob", "Grep", "LS"];
    /// <summary>…while web and MCP tools can work silently for a while, so they get longer.</summary>
    private static readonly TimeSpan SlowSilence = TimeSpan.FromMinutes(1);
    /// <summary>Tools that wait on other work by design (subagents, whose own logs show whether they work, workflows,
    /// background output): never taken for a permission question.</summary>
    private static readonly HashSet<string> WaitingTools = ["Task", "Agent", "Workflow", "TaskOutput", "BashOutput", "Monitor"];

    private sealed class Followed(string path, SessionLog log)
    {
        public string Path { get; } = path;
        public SessionLog Log { get; } = log;
        public long Size { get; set; } = -1;
        public DateTime Written { get; set; }
        public DateTime Made { get; set; }
        public DateTime Used { get; set; }
        /// <summary>The last sign of life: the file's own time, or a newer one in it.</summary>
        public DateTime Active(DateTime now) => Min(Max(Written, Log.Newest ?? Written), now);
    }

    private readonly Dictionary<string, Followed> _logs = new(StringComparer.OrdinalIgnoreCase);

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    private Followed? Follow(string path, Func<SessionLog> make, long bytes, DateTime now)
    {
        // A fresh question for each file: what a folder's listing says is out of date while a program has the file open.
        var file = new FileInfo(path);
        try
        {
            if (!file.Exists) { _logs.Remove(path); return null; }
            var f = _logs.GetValueOrDefault(path);
            if (f == null || file.Length < f.Size || file.CreationTimeUtc != f.Made) f = null;
            if (f == null || f.Size != file.Length || f.Written != file.LastWriteTimeUtc)
            {
                var first = f == null;
                f ??= new Followed(path, make()) { Made = file.CreationTimeUtc };
                if (!f.Log.Read(path, bytes)) return f.Size < 0 ? null : f;
                // One long line (a picture) can take up all of the end of a log, so look further back once.
                if (first && f.Log.State == null && file.Length > bytes && bytes < 32 << 20)
                {
                    f = new Followed(path, make()) { Made = file.CreationTimeUtc };
                    if (!f.Log.Read(path, 32 << 20)) return null;
                }
                (f.Size, f.Written) = (file.Length, file.LastWriteTimeUtc);
                _logs[path] = f;
            }
            f.Used = now;
            return f;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static readonly EnumerationOptions Flat = new() { IgnoreInaccessible = true }, Deep = new() { IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 6 };

    private static List<FileInfo> Files(string folder, string pattern, EnumerationOptions how, int most)
    {
        try { return Directory.Exists(folder) ? [.. new DirectoryInfo(folder).EnumerateFiles(pattern, how).Take(most)] : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    private static List<string> Folders(string folder)
    {
        try { return Directory.Exists(folder) ? [.. Directory.EnumerateDirectories(folder, "*", Flat).Take(4000)] : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    // ---- The sessions that are open

    /// <summary>Null when this PC's processes couldn't be listed.</summary>
    public List<AgentSession>? Read(IAgentProcesses processes, DateTime now)
    {
        if (processes.List() is not { } all) return null;
        var sessions = new List<AgentSession>();
        ReadClaude([.. all.Where(p => p.Tool == AgentTool.Claude)], processes, now, sessions);
        ReadCodex([.. all.Where(p => p.Tool == AgentTool.Codex)], now, sessions);
        foreach (var old in _logs.Values.Where(f => now - f.Used > TimeSpan.FromMinutes(30)).ToList()) _logs.Remove(old.Path);
        // A resumed session can be open twice; it's one conversation.
        return [.. sessions.OrderBy(s => s.State).ThenByDescending(s => s.LastActivity).ThenBy(s => s.Id, StringComparer.Ordinal).DistinctBy(s => s.Id)];
    }

    private static AgentSession Unwritten(AgentProcess p, string folder) =>
        new() { Id = $"pid-{p.Pid}", Tool = p.Tool, Folder = folder, Pid = p.Pid, WindowPid = p.Pid };

    // ---- Claude Code

    private readonly record struct Who(int Pid, DateTime Started) { public static Who Of(AgentProcess p) => new(p.Pid, p.Started); }

    /// <summary>Processes that moved from the session named in their arguments to a newer file (after /clear).</summary>
    private readonly Dictionary<Who, string> _moved = [];
    /// <summary>The file picked for a process that nothing names, kept so two of them can't trade files.</summary>
    private readonly Dictionary<Who, string> _guessed = [];
    private readonly Dictionary<string, (string? Path, DateTime At)> _found = [];
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(5);

    private void ReadClaude(List<AgentProcess> all, IAgentProcesses processes, DateTime now, List<AgentSession> sessions)
    {
        // Each process gets its session's file: the one Claude Code recorded, the one named in its arguments, or else the
        // most recently written file in its project folder that nobody else claimed.
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var assigned = new List<(AgentProcess Process, string Folder, string? File)>();
        var named = new List<(AgentProcess Process, string Folder, string File)>();
        var unnamed = new List<(AgentProcess Process, string Folder)>();
        var nameless = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in all)
        {
            // Claude Code's own record of the process is right even after /clear.
            if (Record(p) is { } record)
            {
                var folder = p.Folder.Length > 0 ? p.Folder : record.Folder;
                var file = LogOf(record.Session, folder, now);
                if (file != null) claimed.Add(file);
                assigned.Add((p, folder, file));
                continue;
            }
            // With --fork-session the id names the session it copied, and it writes a new file.
            var known = !p.Fork && p.Session != null ? LogOf(p.Session, p.Folder, now) : null;
            if (known == null)
            {
                var place = ProjectFolder(p.Folder) ?? "";
                nameless[place] = nameless.GetValueOrDefault(place) + 1;
                known = _guessed.GetValueOrDefault(Who.Of(p)) is { } guess && File.Exists(guess) ? guess : null;
            }
            if (known == null) { unnamed.Add((p, p.Folder)); continue; }
            claimed.Add(known);
            if (_moved.GetValueOrDefault(Who.Of(p)) is { } moved && File.Exists(moved)) claimed.Add(moved);
            named.Add((p, p.Folder, known));
        }
        foreach (var (p, folder) in unnamed)
        {
            // A file last written before this process started belongs to an earlier session.
            var file = Newest(folder).FirstOrDefault(f => !claimed.Contains(f.FullName));
            if (file == null || file.LastWriteTimeUtc < p.Started - Slack) { assigned.Add((p, folder, null)); continue; }
            claimed.Add(file.FullName);
            _guessed[Who.Of(p)] = file.FullName;
            assigned.Add((p, folder, file.FullName));
        }
        // A process keeps the id it was started with in its arguments after /clear or /resume moves it to another file. A
        // file nobody claimed that was created after this process started and after its current file was last written is
        // where it went.
        foreach (var (p, folder, file) in named)
        {
            var current = _moved.GetValueOrDefault(Who.Of(p)) is { } moved && File.Exists(moved) ? moved : file;
            var written = File.GetLastWriteTimeUtc(current);
            if (Newest(folder).FirstOrDefault(f => !claimed.Contains(f.FullName)) is { } newer && newer.LastWriteTimeUtc > written
                && newer.CreationTimeUtc >= p.Started - Slack && newer.CreationTimeUtc >= written - Slack)
            {
                current = newer.FullName;
                claimed.Add(current);
            }
            if (current != file) _moved[Who.Of(p)] = current; else _moved.Remove(Who.Of(p));
            assigned.Add((p, folder, current));
        }
        var alive = all.Select(Who.Of).ToHashSet();
        foreach (var list in new[] { _moved, _guessed }) foreach (var gone in list.Keys.Where(k => !alive.Contains(k)).ToList()) list.Remove(gone);

        foreach (var (p, folder, file) in assigned)
        {
            if (file == null || Follow(file, () => new ClaudeLog(), tail, now) is not { } f)
            {
                // Started, nothing sent yet (or its log isn't where it can be found).
                sessions.Add(Unwritten(p, folder));
                continue;
            }
            var (helpers, latest) = Helpers(Path.ChangeExtension(file, null), now);
            // With two guessed files in one folder, the process looked at may be the other one's.
            var sure = !_guessed.ContainsKey(Who.Of(p)) || nameless.GetValueOrDefault(ProjectFolder(p.Folder) ?? "") < 2;
            var state = StateOf(f.Log, f.Active(now), helpers, sure, () => processes.NewestChild(p.Pid), now);
            sessions.Add(f.Log.Describe(new AgentSession
            {
                Id = Path.GetFileNameWithoutExtension(file), Tool = AgentTool.Claude, Folder = folder, State = state, Helpers = helpers,
                LastActivity = Max(f.Active(now), latest), Pid = p.Pid, WindowPid = p.Pid, Log = file,
            }));
        }
    }

    internal static AgentState StateOf(SessionLog log, DateTime active, int helpers, bool sure, Func<DateTime?> newestChild, DateTime now)
    {
        var quiet = now - active;
        var state = log.State ?? (quiet < TimeSpan.FromMinutes(1) ? AgentState.Working : AgentState.Idle);
        if (state == AgentState.Working && helpers == 0)
        {
            var (tools, since) = log.Pending;
            var asked = (since ?? active) - TimeSpan.FromSeconds(2);
            var silence = tools.All(QuickTools.Contains) ? QuickSilence : SlowSilence;
            var stale = quiet > StaleAfter;
            if (tools.Count > 0 && quiet > silence)
            {
                // Claude Code writes nothing while it asks for permission to run a tool, so a tool call that has gone quiet is
                // either running or waiting for the person. Running tools that take a while start a command (Bash, hooks), so a
                // call with no program started since it was logged is waiting.
                var child = newestChild();
                if (child >= asked) stale = false;      // still going, however long it's been silent
                else if (child != null && sure && !tools.Any(WaitingTools.Contains)) return AgentState.Waiting;
            }
            if (stale) return AgentState.Idle;
        }
        return state == AgentState.Idle && helpers > 0 ? AgentState.Working : state;
    }

    /// <summary>The session a process is in now, from `sessions\{pid}.json`, which newer versions of Claude Code keep while they
    /// run. A record older than the process was left by another one.</summary>
    private (string Session, string Folder)? Record(AgentProcess p)
    {
        foreach (var root in claudeRoots())
        {
            try
            {
                var file = new FileInfo(Path.Combine(root, "sessions", $"{p.Pid}.json"));
                if (!file.Exists || file.Length > 64 << 10) continue;
                using var s = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var all = new MemoryStream();
                s.CopyTo(all);
                var e = J.Parse(all.ToArray());
                if (e.Get("pid").Int != p.Pid || !Guid.TryParseExact(e.Get("sessionId").Str, "D", out _) || !(e.Get("startedAt").Date >= p.Started - TimeSpan.FromSeconds(2))) continue;
                return (e.Get("sessionId").Str!, AgentPaths.Clean(e.Get("cwd").Str ?? ""));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        }
        return null;
    }

    private string? ProjectFolder(string folder)
    {
        if (folder.Length == 0) return null;
        var name = AgentPaths.Encode(AgentPaths.Clean(folder));
        foreach (var root in claudeRoots())
        {
            var projects = Path.Combine(root, "projects");
            if (name.Length > 200) { if (Folders(projects).Find(d => Path.GetFileName(d).StartsWith(name[..200], StringComparison.OrdinalIgnoreCase)) is { } longer) return longer; }
            else if (Path.Combine(projects, name) is var exact && Directory.Exists(exact)) return exact;
        }
        return null;
    }

    /// <summary>A session's log: in its project's folder, or wherever it began when the agent has changed folders since.</summary>
    private string? LogOf(string session, string folder, DateTime now)
    {
        if (ProjectFolder(folder) is { } here && Path.Combine(here, session + ".jsonl") is var usual && File.Exists(usual)) return usual;
        if (_found.TryGetValue(session, out var known) && (known.Path != null ? File.Exists(known.Path) : now - known.At < TimeSpan.FromSeconds(20))) return known.Path;
        var path = claudeRoots().SelectMany(r => Folders(Path.Combine(r, "projects"))).Select(d => Path.Combine(d, session + ".jsonl")).FirstOrDefault(File.Exists);
        if (_found.Count > 500) _found.Clear();
        _found[session] = (path, now);
        return path;
    }

    /// <summary>A project's session logs, newest first; every project's when the folder isn't known.</summary>
    private List<FileInfo> Newest(string folder)
    {
        var places = folder.Length == 0 ? claudeRoots().SelectMany(r => Folders(Path.Combine(r, "projects"))) : ProjectFolder(folder) is { } one ? [one] : [];
        return [.. places.SelectMany(d => Files(d, "*.jsonl", Flat, 5000)).Where(f => Guid.TryParseExact(Path.GetFileNameWithoutExtension(f.Name), "D", out _)).OrderByDescending(f => f.LastWriteTimeUtc)];
    }

    /// <summary>Subagents keep their logs in `{session}\subagents`. Ones still working keep the session working.</summary>
    private (int Count, DateTime Latest) Helpers(string session, DateTime now)
    {
        var (count, latest) = (0, DateTime.MinValue);
        foreach (var file in Files(Path.Combine(session, "subagents"), "agent-*.jsonl", Deep, 2000))
        {
            if (now - file.LastWriteTimeUtc > StaleAfter || Follow(file.FullName, () => new ClaudeLog(helper: true), 1 << 20, now) is not { } f) continue;
            if ((f.Log.State ?? (now - f.Active(now) < TimeSpan.FromMinutes(1) ? AgentState.Working : AgentState.Idle)) != AgentState.Working) continue;
            count++;
            latest = Max(latest, f.Active(now));
        }
        return (count, latest);
    }

    // ---- Codex

    /// <summary>How a rollout began: where, by what, and whether it's a subagent's.</summary>
    private sealed record Start(string Folder, bool Terminal, bool Helper);

    private sealed record Rollout(string Path, long Size, DateTime Made, DateTime Active);

    private readonly Dictionary<string, Start> _starts = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Rollouts whose first line couldn't be read, with their size then, so they're retried only once they grow.</summary>
    private readonly Dictionary<string, long> _unread = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _sizes = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _olderDays = [];
    private DateTime _lookedForOlder;

    private void ReadCodex(List<AgentProcess> all, DateTime now, List<AgentSession> sessions)
    {
        if (all.Count == 0) return;
        var rollouts = Rollouts(now, 7);
        AgentSession? Session(string path, string folder, int? pid, int? window)
        {
            if (Follow(path, () => new CodexLog(), tail, now) is not { } f) return null;
            var state = f.Log.State ?? (now - f.Active(now) < TimeSpan.FromMinutes(1) ? AgentState.Working : AgentState.Idle);
            if (now - f.Active(now) > StaleAfter) state = AgentState.Idle;
            return f.Log.Describe(new AgentSession { Id = IdOf(path), Tool = AgentTool.Codex, Folder = folder, State = state, LastActivity = f.Active(now), Pid = pid, WindowPid = window, Log = path });
        }
        // A terminal's codex (or codex exec) writes one rollout: the newest one in its folder written since it started. It's
        // shown for as long as the process lives, working or not.
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in all.Where(p => !p.Shared).OrderByDescending(p => p.Started))
        {
            var mine = rollouts.Where(r => r.Active >= p.Started - Slack && !claimed.Contains(r.Path) && StartOf(r.Path, r.Size) is { Helper: false } start
                && (p.Folder.Length > 0 ? AgentPaths.Same(start.Folder, p.Folder) : start.Terminal)).ToList();
            // One it began itself, or else one from before that it went on with.
            var match = mine.Find(r => r.Made >= p.Started - Slack) ?? mine.FirstOrDefault();
            if (match != null) claimed.Add(match.Path);
            sessions.Add((match == null ? null : Session(match.Path, StartOf(match.Path, match.Size)!.Folder, p.Pid, p.Pid)) ?? Unwritten(p, p.Folder));
        }
        // The Codex app and editors run one Codex for all their threads, so while it's running, the rollouts written
        // recently are its sessions. Ones a terminal started are left out: their process has ended, or claimed them above.
        var shared = all.Where(p => p.Shared).ToList();
        if (shared.Count == 0) return;
        foreach (var r in rollouts.Where(r => now - r.Active < StaleAfter && !claimed.Contains(r.Path)))
        {
            if (StartOf(r.Path, r.Size) is not { Helper: false, Terminal: false } start) continue;
            if (Session(r.Path, start.Folder, null, shared.Count == 1 ? shared[0].Pid : null) is { } s) sessions.Add(s);
        }
    }

    /// <summary>"rollout-2026-12-27T10-00-00-{id}.jsonl"</summary>
    internal static string IdOf(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return name.Length > 36 && Guid.TryParseExact(name[^36..], "D", out _) ? name[^36..] : name;
    }

    /// <summary>Rollouts from the last days, newest first. A resumed session keeps writing to its original file, which is in
    /// the folder of the day it started, so older days with fresh files count too.</summary>
    private List<Rollout> Rollouts(DateTime now, int daysBack)
    {
        var roots = codexRoots().Select(r => Path.Combine(r, "sessions")).ToList();
        var today = now.ToLocalTime().Date;
        var days = roots.SelectMany(r => Enumerable.Range(0, daysBack).Select(back => today.AddDays(-back)).Select(d => Path.Combine(r, $"{d.Year:0000}", $"{d.Month:00}", $"{d.Day:00}"))).ToList();
        if (now - _lookedForOlder > TimeSpan.FromMinutes(1))
        {
            _lookedForOlder = now;
            _olderDays = [.. roots.SelectMany(Folders).SelectMany(Folders).SelectMany(Folders).Except(days, StringComparer.OrdinalIgnoreCase).Take(2000)
                .Where(d => Files(d, "rollout-*.jsonl", Flat, 1000).Exists(f => now - f.LastWriteTimeUtc < StaleAfter))];
        }
        // The names start with the time, so these are the newest even when there are too many.
        var files = days.Concat(_olderDays).SelectMany(d => Files(d, "rollout-*.jsonl", Flat, 1000)).OrderByDescending(f => f.Name, StringComparer.Ordinal).Take(400);
        var all = new List<Rollout>();
        foreach (var f in files)
        {
            try
            {
                f.Refresh();
                var active = f.LastWriteTimeUtc;
                // Codex keeps its log open, and Windows may only update the file's time when it's closed. Growing is a sign of
                // life all the same, and the log itself has the time.
                var grew = _sizes.TryGetValue(f.FullName, out var before) && before != f.Length;
                _sizes[f.FullName] = f.Length;
                if ((grew || _logs.ContainsKey(f.FullName)) && Follow(f.FullName, () => new CodexLog(), tail, now) is { } followed) active = followed.Active(now);
                all.Add(new(f.FullName, f.Length, f.CreationTimeUtc, active));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        if (_sizes.Count > 4000) _sizes.Clear();
        return [.. all.OrderByDescending(r => r.Active)];
    }

    /// <summary>The first line (session_meta) says where the session runs and what started it. It can be long (it holds the
    /// system instructions), so up to 1 MB is read, once per file.</summary>
    private Start? StartOf(string path, long size)
    {
        if (_starts.TryGetValue(path, out var known)) return known;
        const int most = 1 << 20;
        // It may have been half written, so it's tried again once the file has grown.
        if (_unread.TryGetValue(path, out var missed) && (missed == size || missed >= most)) return null;
        _unread[path] = size;
        try
        {
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var head = new byte[(int)Math.Min(most, RandomAccess.GetLength(file))];
            var got = RandomAccess.Read(file, head, 0);
            var end = head.AsSpan(0, got).IndexOf((byte)'\n');
            if (end < 0) return null;
            var p = J.Parse(head.AsSpan(0, end)).Get("payload");
            if (!p.IsObject) return null;
            var by = (p.Get("originator").Str ?? "").ToLowerInvariant();
            var start = new Start(AgentPaths.Clean(p.Get("cwd").Str ?? ""), by.Contains("cli") || by.Contains("tui") || by.Contains("exec") || p.Get("source").Str is "cli" or "exec", p.Get("source").IsObject);
            _unread.Remove(path);
            if (_starts.Count > 4000) _starts.Clear();
            return _starts[path] = start;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }

    // ---- Sessions that may have ended

    public List<AgentSession> Recent(int max, TimeSpan within, DateTime now, AgentSnapshot open)
    {
        var live = open.IsCurrent(now) ? open.Sessions.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase) : [];
        var files = Newest("").Select(f => (Path: f.FullName, At: f.LastWriteTimeUtc, Codex: false))
            .Concat(Rollouts(now, Math.Clamp((int)within.TotalDays + 1, 1, 60)).Where(r => StartOf(r.Path, r.Size) is { Helper: false }).Select(r => (r.Path, At: r.Active, Codex: true)));
        var all = new List<AgentSession>();
        foreach (var (path, at, codex) in files.Where(f => now - f.At < within).OrderByDescending(f => f.At))
        {
            if (all.Count >= max) break;
            var id = codex ? IdOf(path) : Path.GetFileNameWithoutExtension(path);
            if (live.TryGetValue(id, out var s)) { all.Add(s); continue; }
            // Without a turn in it there's nothing to go back to.
            if (Follow(path, () => codex ? new CodexLog() : new ClaudeLog(), tail, now) is not { Log.State: not null } f) continue;
            all.Add(f.Log.Describe(new AgentSession { Id = id, Tool = codex ? AgentTool.Codex : AgentTool.Claude, Folder = codex ? StartOf(path, long.MaxValue)?.Folder ?? "" : "", LastActivity = f.Active(now), Log = path }));
        }
        return all;
    }
}
