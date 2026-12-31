namespace GlassWidgets.Features.Agents;

public enum AgentTool { Claude, Codex }

/// <summary>In the order sessions are listed.</summary>
public enum AgentState { Working, Waiting, Idle }

public enum AgentStepState { Done, Doing, Pending }
public sealed record AgentStep(string Title, AgentStepState State);

/// <summary>How a session's latest turn stands. A session that has only gone quiet looks idle too, so this is what tells a
/// finished turn from one that's still open.</summary>
public enum AgentTurnEnd { Unknown, Open, Finished, Stopped, Limit, Error }

/// <summary>One Claude Code or Codex session, read from the log it keeps on this PC. Held in memory only.</summary>
public sealed record AgentSession
{
    /// <summary>The id to resume it by. "pid-123" for a session that hasn't written anything yet.</summary>
    public required string Id { get; init; }
    public required AgentTool Tool { get; init; }
    /// <summary>The full path of the project folder, or "".</summary>
    public string Folder { get; init; } = "";
    /// <summary>The name the session was given, or null.</summary>
    public string? Title { get; init; }
    public AgentState State { get; init; } = AgentState.Idle;
    /// <summary>Subagents of this session that are working (counted as part of the session).</summary>
    public int Helpers { get; init; }
    /// <summary>UTC. MinValue when nothing was written yet.</summary>
    public DateTime LastActivity { get; init; }
    /// <summary>The session's own process. Null when one process runs several sessions (the Codex app, editors).</summary>
    public int? Pid { get; init; }
    /// <summary>A process to find the session's window from; may be shared with other sessions.</summary>
    public int? WindowPid { get; init; }
    /// <summary>The session's own log file.</summary>
    public string? Log { get; init; }

    // ---- What the log says about it

    /// <summary>"claude-opus-5-6"</summary>
    public string? Model { get; init; }
    /// <summary>Tokens the last request sent (input plus everything read from or written to the cache).</summary>
    public long? ContextTokens { get; init; }
    /// <summary>The model's context window, only when the log says so (Codex). See <see cref="AgentWindow"/>.</summary>
    public long? LoggedWindow { get; init; }
    public DateTime? LastRequest { get; init; }
    /// <summary>How long the prompt cache of the last request lives. Null when there's no cache to speak of.</summary>
    public TimeSpan? CacheLife { get; init; }
    /// <summary>"Editing Theme.cs", "Running a command": from the last tool call. Never its contents.</summary>
    public string? Action { get; init; }
    public IReadOnlyList<AgentStep> Steps { get; init; } = [];
    /// <summary>The first line of the agent's last message.</summary>
    public string? LastMessage { get; init; }
    /// <summary>When the person's latest prompt was sent.</summary>
    public DateTime? TurnStarted { get; init; }
    /// <summary>Output tokens since then, and how often the same tool call failed in a row.</summary>
    public long TurnOutput { get; init; }
    public int RepeatedFailures { get; init; }
    public AgentTurnEnd TurnEnd { get; init; }

    /// <summary>The project folder's name, or "".</summary>
    public string Project => AgentPaths.Project(Folder, AppPaths.Home);
    /// <summary>What to call it in a list: its title, else its folder.</summary>
    public string Name => Title ?? (Project.Length == 0 ? TitleOf(Tool) : Project);
    public static string TitleOf(AgentTool t) => t == AgentTool.Claude ? "Claude Code" : "Codex";
}

/// <summary>The sessions that were open at one moment: working ones first, then ones waiting for the person, then idle ones.</summary>
/// <param name="At">When this was read, UTC.</param>
/// <param name="Loaded">False until the first look is in, so "none" is never said too early.</param>
/// <param name="Failed">This PC's processes couldn't be listed the last time; Sessions is what was known before.</param>
public sealed record AgentSnapshot(IReadOnlyList<AgentSession> Sessions, DateTime At, bool Loaded, bool Failed)
{
    public static readonly AgentSnapshot None = new([], DateTime.MinValue, false, false);

    public int Working => Sessions.Count(s => s.State == AgentState.Working);
    public bool AnyWorking => Working > 0;
    /// <summary>Whether this says anything about now. Without it, no sessions means "don't know", not "none".</summary>
    public bool IsCurrent(DateTime now) => Loaded && now - At < TimeSpan.FromMinutes(1);
}

/// <summary>
/// The Claude Code and Codex sessions open on this PC, read once for every widget that wants them:
///
///   AgentSessions.Shared.Changed += Look;      // on the UI thread; subscribe in ActiveChanged(true)
///   AgentSessions.Shared.Snapshot.AnyWorking   // any thread
///   AgentSessions.Shared.Changed -= Look;      // in ActiveChanged(false)
///
/// It reads only while somebody is subscribed (every 3 seconds, or 10 while every widget is covered), and then only what
/// was added to the logs since the last time. A new subscriber is always called once soon after subscribing.
/// </summary>
public sealed class AgentSessions
{
    public static AgentSessions Shared { get; } = new(ReadThisPc);
    /// <summary>How to look at this PC's processes. The Windows app sets it before any widget starts.</summary>
    public static IAgentProcesses? Processes { get; set; }

    private readonly Func<DateTime, IReadOnlyList<AgentSession>?> _read;
    private readonly Lock _gate = new();
    private Action? _changed;
    private bool _running, _tell;
    /// <summary>What's known had become too old at the last look. Only touched by Look.</summary>
    private bool _stale;
    private CancellationTokenSource? _pause;
    private volatile AgentSnapshot _snapshot = AgentSnapshot.None;

    internal AgentSessions(Func<DateTime, IReadOnlyList<AgentSession>?> read) => _read = read;

    /// <summary>What the last look found. Any thread.</summary>
    public AgentSnapshot Snapshot => _snapshot;

    /// <summary>The sessions or something about them changed. Raised on the UI thread.</summary>
    public event Action? Changed
    {
        add
        {
            lock (_gate)
            {
                _changed += value;
                _tell = true;
                // Not Cancel, which could carry on with the reading right here, on the UI thread.
                _ = _pause?.CancelAsync();
                if (_running || _changed == null) return;
                _running = true;
            }
            _ = Task.Run(Follow);
        }
        remove
        {
            lock (_gate)
            {
                _changed -= value;
                if (_changed == null) _ = _pause?.CancelAsync();
            }
        }
    }

    private async Task Follow()
    {
        while (true)
        {
            CancellationToken pause;
            lock (_gate)
            {
                _pause?.Dispose();
                _pause = null;
                if (_changed == null) { _running = false; return; }
                // Made before reading, so whoever subscribes meanwhile gets another look right after this one.
                _pause = new CancellationTokenSource();
                pause = _pause.Token;
            }
            Look(DateTime.UtcNow);
            try { await Task.Delay(TimeSpan.FromSeconds(AppHost.AnyVisible ? 3 : 10), pause); }
            catch (OperationCanceledException) { }
        }
    }

    internal void Look(DateTime now)
    {
        IReadOnlyList<AgentSession>? found = null;
        try { found = _read(now); }
        catch (Exception e) { Log.Error(nameof(AgentSessions), e); }
        var old = _snapshot;
        var next = found == null ? old with { Failed = true } : new AgentSnapshot(found, now, true, false);
        // A few failed looks don't matter, but once what's known is too old everyone has to hear it.
        var stale = !next.IsCurrent(now);
        bool tell;
        lock (_gate)
        {
            tell = _tell || stale != _stale || old.Loaded != next.Loaded || old.Failed != next.Failed || !old.Sessions.SequenceEqual(next.Sessions);
            _tell = false;
        }
        _stale = stale;
        _snapshot = next;
        if (tell) AppHost.Post(() => { Action? all; lock (_gate) all = _changed; all?.Invoke(); });
    }

    private static readonly Lock ReaderGate = new();
    private static AgentReader? _reader;

    private static IReadOnlyList<AgentSession>? ReadThisPc(DateTime now)
    {
        if (Processes is not { } processes) return null;
        lock (ReaderGate) return (_reader ??= new AgentReader(AgentRoots.Claude, AgentRoots.Codex)).Read(processes, now);
    }

    /// <summary>
    /// Sessions used in the last `within`, open or not, newest first: to resume them or list them. State is what's known of
    /// the ones that are open now, else Idle. Reads files, so not for the UI thread.
    /// </summary>
    public static IReadOnlyList<AgentSession> Recent(int max, TimeSpan within)
    {
        lock (RecentGate) return Recents.Recent(max, within, DateTime.UtcNow, Shared.Snapshot);
    }

    private static readonly Lock RecentGate = new();
    /// <summary>Has its own memory of the logs, so a long list of old ones never holds up the open sessions.</summary>
    private static readonly AgentReader Recents = new(AgentRoots.Claude, AgentRoots.Codex, tail: 256 << 10);

    /// <summary>
    /// The session as the end of its log tells it now, for a last look at one that may have quit. Null when there's no log
    /// to go by. Reads a file, so not for the UI thread.
    /// </summary>
    public static AgentSession? Reread(AgentSession s)
    {
        if (s.Log == null) return null;
        SessionLog Tail(long bytes) { SessionLog l = s.Tool == AgentTool.Claude ? new ClaudeLog() : new CodexLog(); l.Read(s.Log, bytes); return l; }
        var log = Tail(4 << 20);
        // One long line (a picture) can take up all of the end of a log.
        if (log.End == AgentTurnEnd.Unknown) log = Tail(32 << 20);
        if (log.End == AgentTurnEnd.Unknown) return null;
        var now = log.Describe(s with { Steps = [] });
        // A long turn's title and beginning can be further back than what was read.
        return now with
        {
            Title = now.Title ?? s.Title, LastMessage = now.LastMessage ?? s.LastMessage,
            TurnOutput = log.TurnStarted == null ? Math.Max(log.TurnOutput, s.TurnOutput) : log.TurnOutput,
        };
    }
}

/// <summary>The folders Claude Code and Codex keep their files in: the usual one, and one set with CLAUDE_CONFIG_DIR or CODEX_HOME.</summary>
public static class AgentRoots
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, (List<string> Dirs, DateTime At)> Known = [];

    public static IReadOnlyList<string> Claude() => Dirs("CLAUDE_CONFIG_DIR", ".claude");
    public static IReadOnlyList<string> Codex() => Dirs("CODEX_HOME", ".codex");

    private static List<string> Dirs(string variable, string usual)
    {
        lock (Gate)
        {
            if (Known.TryGetValue(variable, out var k) && DateTime.UtcNow - k.At < TimeSpan.FromMinutes(1)) return k.Dirs;
            // Tests and drawings never look in the person's own folders.
            var all = AppPaths.IsTemporary ? new List<string?> { Path.Combine(AppPaths.Data, usual) } :
            [
                Environment.GetEnvironmentVariable(variable),
                // Set since this app started.
                OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable(variable, EnvironmentVariableTarget.User) : null,
                Path.Combine(AppPaths.Home, usual),
            ];
            var dirs = Usable(all);
            Known[variable] = (dirs, DateTime.UtcNow);
            return dirs;
        }
    }

    internal static List<string> Usable(IEnumerable<string?> dirs) =>
        [.. dirs.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => Environment.ExpandEnvironmentVariables(d!.Trim().Trim('"')))
            .Where(Path.IsPathFullyQualified).Select(AgentPaths.Clean).Distinct(StringComparer.OrdinalIgnoreCase)];
}

/// <summary>Folders as text. Windows paths, read the same way on any computer so this can be tested anywhere.</summary>
public static class AgentPaths
{
    /// <summary>Without the "\\?\" some programs put in front, or a slash at the end.</summary>
    public static string Clean(string path)
    {
        var p = path.Trim();
        if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) p = @"\\" + p[8..];
        else if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) p = p[4..];
        while (p.Length > 1 && p[^1] is '\\' or '/' && p[^2] != ':') p = p[..^1];
        return p;
    }

    public static bool Same(string a, string b) =>
        string.Equals(Clean(a).Replace('/', '\\'), Clean(b).Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);

    public static string FileName(string path)
    {
        var p = Clean(path);
        return p[(p.LastIndexOfAny(['\\', '/']) + 1)..];
    }

    /// <summary>"widgets" for C:\Code\widgets. Claude Code worktrees (repo\.claude\worktrees\name) show the repo.</summary>
    public static string Project(string folder, string home)
    {
        if (folder.Length == 0) return "";
        if (Same(folder, home)) return "Home";
        var parts = Clean(folder).Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        var i = Array.IndexOf(parts, ".claude");
        if (i > 0 && parts.Length > i + 1 && parts[i + 1] == "worktrees") return parts[i - 1];
        return parts.Length == 0 ? "" : parts[^1];
    }

    /// <summary>Claude Code names a project's folder after its path, with everything but letters and digits replaced by "-".
    /// Longer ones are cut to 200 characters plus a hash.</summary>
    public static string Encode(string folder) => string.Create(folder.Length, folder, (to, from) =>
    {
        for (var i = 0; i < to.Length; i++) to[i] = char.IsAsciiLetterOrDigit(from[i]) ? from[i] : '-';
    });
}

public static class AgentWords
{
    /// <summary>At most `max` characters, without splitting an emoji in half.</summary>
    public static string Take(string s, int max) => s.Length <= max ? s : s[..(char.IsHighSurrogate(s[max - 1]) ? max - 1 : max)];

    /// <summary>Leaves room beside a long name.</summary>
    public static string Cut(string s, int max) => s.Length > max ? Take(s, max - 1).TrimEnd() + "…" : s;

    public static string Count(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";

    /// <summary>"9m", "1h 20m": how long something has been going on.</summary>
    public static string Elapsed(TimeSpan t)
    {
        var s = (long)Math.Max(0, t.TotalSeconds);
        if (s < 60) return $"{s}s";
        if (s < 3600) return $"{s / 60}m";
        return s % 3600 < 60 ? $"{s / 3600}h" : $"{s / 3600}h {s % 3600 / 60}m";
    }

    /// <summary>The first line of some text without its Markdown, cut to a length that fits a widget.</summary>
    public static string? FirstLine(string? text, int max = 140)
    {
        if (text == null) return null;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            if (line.IsWhiteSpace()) continue;
            var clean = line.ToString().Replace("**", "").Replace("`", "").Trim('#', '-', '*', ' ', '\t');
            return clean.Length == 0 ? null : Take(clean, max);
        }
        return null;
    }
}
