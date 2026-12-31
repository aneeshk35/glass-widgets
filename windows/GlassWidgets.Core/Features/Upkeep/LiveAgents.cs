using System.Text.Json;

namespace GlassWidgets.Features.Upkeep;

public enum AgentKind { Claude, Codex, Gemini }
public enum AgentState { Working, Waiting, Idle }

/// <summary>A running command-line agent.</summary>
/// <param name="NewestChild">When its youngest child process started, UTC.</param>
/// <param name="Session">The chat its command line names.</param>
/// <param name="Shared">The one Codex behind the Codex app, which runs all of the app's chats.</param>
public sealed record AgentProcess(ProcId Id, AgentKind Kind, DateTime? NewestChild = null, string? Session = null, bool Shared = false);

/// <summary>A Claude Code or Codex chat that's open now.</summary>
/// <param name="Title">The name it was given, or null.</param>
/// <param name="Action">"Editing Cart.tsx": from its last tool call, never its contents.</param>
/// <param name="Updated">UTC; the smallest date when nothing was written yet.</param>
public sealed record LiveSession(string Id, bool Codex, string Folder, AgentState State, DateTime Updated, ProcId? Process, string? Log = null, string? Title = null, string? Action = null)
{
    public string Project => Folders.Name(Folder);
    public string Name => Title ?? (Project.Length > 0 ? Project : Codex ? "Codex" : "Claude Code");
}

/// <summary>
/// Which agents are open and whether they work, from the process list and the end of each chat's log.
/// Of the logs only entry types, tool names, titles and times are looked at. Any thread but the UI's.
/// </summary>
public sealed class LiveAgents(Func<string>? claude = null, Func<string>? codex = null)
{
    public static readonly LiveAgents Shared = new();

    /// <summary>A turn with no new log line for this long is over: tool calls time out after 10 minutes.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(11);
    private const int TailBytes = 64 << 10, WideTailBytes = 1 << 20;

    /// <summary>These finish in a moment once they're allowed, so silence soon means a question…</summary>
    private static readonly HashSet<string> Quick = ["Bash", "PowerShell", "Edit", "MultiEdit", "Write", "NotebookEdit", "Read", "Glob", "Grep", "LS"];
    /// <summary>…and these wait on other work by design, so it never does.</summary>
    private static readonly HashSet<string> Patient = ["Task", "Agent", "Workflow", "TaskOutput", "BashOutput", "Monitor"];

    /// <param name="Pending">Tools it asked to run that haven't answered: they're running, or waiting to be allowed.</param>
    public sealed record Tail(AgentState? State = null, DateTime? At = null, IReadOnlyList<string>? Pending = null, string? Title = null, string? Action = null, string? Folder = null);

    private readonly Func<string> _claude = claude ?? (() => Folders.Claude), _codex = codex ?? (() => Folders.Codex);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (DateTime Written, long Size, Tail Tail)> _tails = [];
    private readonly Dictionary<string, (string? Path, DateTime Looked)> _logs = [];
    private (long At, List<LiveSession> Sessions)? _last;

    /// <summary>Working ones first. A look younger than `maxAge` seconds is reused, so several widgets share one.</summary>
    public List<LiveSession> Sessions(double maxAge = 2)
    {
        lock (_gate)
        {
            if (_last is { } l && Environment.TickCount64 - l.At < maxAge * 1000) return l.Sessions;
            var found = Read(Find(new ProcTree(Pc.Now.Processes()), Pc.Now.CommandLine), DateTime.UtcNow);
            _last = (Environment.TickCount64, found);
            return found;
        }
    }

    // ---- Processes

    /// <summary>The agents among the processes. A wrapper that only started the real one isn't counted.</summary>
    public static List<AgentProcess> Find(ProcTree tree, Func<ProcId, string> commandLine)
    {
        var agents = All(tree, commandLine);
        return [.. agents.Where(a => !tree.Children(a.Process).Any(c => c.Name is not ("node" or "bun" or "deno") && agents.Any(b => b.Process == c && b.Agent.Kind == a.Agent.Kind)) || a.Process.Name is not ("node" or "bun" or "deno"))
            .Select(a => a.Agent with { NewestChild = tree.Children(a.Process).Select(c => (DateTime?)c.Id.Started).Max() })];
    }

    /// <summary>Every agent process, wrappers too.</summary>
    public static List<(Proc Process, AgentProcess Agent)> All(ProcTree tree, Func<ProcId, string> commandLine)
    {
        List<(Proc, AgentProcess)> found = [];
        foreach (var p in tree.All)
        {
            var name = p.Name.ToLowerInvariant();
            if (!p.Mine || name is not ("claude" or "codex" or "gemini" or "node" or "bun" or "deno")) continue;
            var args = Procs.SplitCommandLine(commandLine(p.Id));
            if (KindOf(name, p.Path, args) is { } kind) found.Add((p, new AgentProcess(p.Id, kind, Session: SessionIn(args), Shared: kind == AgentKind.Codex && args.Contains("app-server"))));
        }
        return found;
    }

    public static AgentKind? KindOf(string name, string path, IReadOnlyList<string> args)
    {
        if (name is "node" or "bun" or "deno")
        {
            var script = args.Skip(1).FirstOrDefault(a => !a.StartsWith('-'))?.Replace('\\', '/') ?? "";
            return script.Contains("/claude-code/") ? AgentKind.Claude : script.Contains("/@openai/codex/") ? AgentKind.Codex : script.Contains("/gemini-cli/") ? AgentKind.Gemini : null;
        }
        if (name == "codex" && args.Contains("app-server")) return AgentKind.Codex;
        // The Claude and Codex desktop apps have the same file name as the command-line tools.
        if (args.Any(a => a.StartsWith("--type=")) || path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) || path.Contains(@"\AnthropicClaude\", StringComparison.OrdinalIgnoreCase)) return null;
        if (path.LastIndexOf('\\') is > 0 and var i && File.Exists(path[..i] + @"\resources\app.asar")) return null;
        return name switch { "claude" => AgentKind.Claude, "codex" => AgentKind.Codex, "gemini" => AgentKind.Gemini, _ => null };
    }

    /// <summary>The chat a command line continues. With --fork-session the id is that of the chat it copied.</summary>
    public static string? SessionIn(IReadOnlyList<string> args)
    {
        if (args.Contains("--fork-session")) return null;
        for (var i = 1; i < args.Count - 1; i++)
            if (args[i] is "--resume" or "-r" or "--session-id" or "resume" && Guid.TryParseExact(args[i + 1], "D", out _)) return args[i + 1];
        return null;
    }

    // ---- Sessions

    public List<LiveSession> Read(IReadOnlyList<AgentProcess> agents, DateTime now)
    {
        List<LiveSession> found = [.. ReadClaude([.. agents.Where(a => a.Kind == AgentKind.Claude)], now), .. ReadCodex([.. agents.Where(a => a.Kind == AgentKind.Codex)], now)];
        foreach (var old in _tails.Where(t => now - t.Value.Written > TimeSpan.FromDays(1)).Select(t => t.Key).ToList()) _tails.Remove(old);
        return [.. found.OrderBy(s => s.State).ThenByDescending(s => s.Updated)];
    }

    private List<LiveSession> ReadClaude(List<AgentProcess> agents, DateTime now)
    {
        List<(AgentProcess Agent, string? Log, string Folder)> assigned = [];
        List<AgentProcess> unnamed = [];
        foreach (var a in agents)
        {
            // Claude Code's own record of the process is right even after /clear.
            var (id, folder) = Recorded(a);
            id ??= a.Session;
            if (id != null) assigned.Add((a, LogOf(id, folder, now), folder ?? "")); else unnamed.Add(a);
        }
        // Older versions keep no records. Then the newest log written since the process started has to do.
        var guess = unnamed.Count > 0 && !Directory.Exists(Path.Combine(_claude(), "sessions"))
            ? new Queue<FileInfo>(ClaudeLogs().Where(f => !assigned.Any(x => x.Log == f.FullName)).OrderByDescending(f => f.LastWriteTimeUtc).Take(unnamed.Count)) : [];
        foreach (var a in unnamed.OrderByDescending(a => a.Id.Start))
            assigned.Add((a, guess.TryPeek(out var f) && f.LastWriteTimeUtc >= a.Id.Started.AddSeconds(-5) ? guess.Dequeue().FullName : null, ""));

        List<LiveSession> found = [];
        foreach (var (a, log, folder) in assigned)
        {
            if (log == null || Stamp(log) is not { } stamp)
            {
                found.Add(new($"pid-{a.Id.Pid}", false, folder, AgentState.Idle, DateTime.MinValue, a.Id));
                continue;
            }
            var tail = TailOf(log, stamp, codex: false);
            var silent = now - stamp.Written;
            var (helping, latest) = Helpers(log[..^".jsonl".Length], now);
            var state = tail.State ?? (silent < TimeSpan.FromMinutes(1) ? AgentState.Working : AgentState.Idle);
            if (state == AgentState.Working && !helping && AwaitsPermission(tail, a, stamp.Written, now)) state = AgentState.Waiting;
            if (state == AgentState.Working && silent > StaleAfter && !RunsCommand(tail, a, stamp.Written)) state = AgentState.Idle;
            if (state == AgentState.Idle && helping) state = AgentState.Working;
            found.Add(new(Path.GetFileNameWithoutExtension(log), false, tail.Folder ?? folder, state, latest > stamp.Written ? latest : stamp.Written, a.Id, log, tail.Title, tail.Action));
        }
        return found;
    }

    private static bool RunsCommand(Tail t, AgentProcess a, DateTime written) => t.Pending is { Count: > 0 } && a.NewestChild >= (t.At ?? written).AddSeconds(-2);

    /// <summary>
    /// Claude Code writes nothing while it asks for permission. Tools that take a while start a process, so a call
    /// that went quiet with none started since is waiting for the person.
    /// </summary>
    public static bool AwaitsPermission(Tail t, AgentProcess a, DateTime written, DateTime now)
    {
        if (t.Pending is not { Count: > 0 } pending || pending.Any(Patient.Contains)) return false;
        // Web and MCP tools can work silently for a while.
        if ((now - written).TotalSeconds <= (pending.All(Quick.Contains) ? 5 : 60)) return false;
        return !RunsCommand(t, a, written);
    }

    /// <summary>What Claude Code notes about itself while it runs. One older than the process was left by another.</summary>
    private (string? Session, string? Folder) Recorded(AgentProcess a)
    {
        if (Folders.Read(Path.Combine(_claude(), "sessions", $"{a.Id.Pid}.json"), 1 << 20) is not { } data) return default;
        var e = J.Parse(data);
        if (e.Get("pid").Int != a.Id.Pid || e.Get("sessionId").Words is not { } id || !Guid.TryParseExact(id, "D", out _)) return default;
        return e.Get("startedAt").Date is { } at && at >= a.Id.Started.AddSeconds(-2) ? (id, e.Get("cwd").Words) : default;
    }

    private static List<string> Projects(string root)
    {
        try { return [.. Directory.EnumerateDirectories(root)]; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    private IEnumerable<FileInfo> ClaudeLogs() => Projects(Path.Combine(_claude(), "projects")).SelectMany(d =>
    {
        try { return new DirectoryInfo(d).GetFiles("*.jsonl"); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    });

    private string? LogOf(string id, string? folder, DateTime now)
    {
        var root = Path.Combine(_claude(), "projects");
        if (folder is { Length: > 0 } && Path.Combine(root, Folders.Filed(folder), id + ".jsonl") is var direct && File.Exists(direct)) return direct;
        if (_logs.TryGetValue(id, out var known) && (known.Path != null ? File.Exists(known.Path) : (now - known.Looked).Duration() < TimeSpan.FromSeconds(15))) return known.Path;
        var found = Projects(root).Select(d => Path.Combine(d, id + ".jsonl")).FirstOrDefault(File.Exists);
        if (_logs.Count > 200) _logs.Clear();
        _logs[id] = (found, now);
        return found;
    }

    /// <summary>Subagents write logs of their own, and one that works keeps the chat working.</summary>
    private (bool Working, DateTime Latest) Helpers(string session, DateTime now)
    {
        var (working, latest) = (false, DateTime.MinValue);
        try
        {
            var dir = new DirectoryInfo(Path.Combine(session, "subagents"));
            if (!dir.Exists) return (false, latest);
            foreach (var f in dir.EnumerateFiles("agent-*.jsonl", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4 }).Take(2000))
            {
                if (now - f.LastWriteTimeUtc > StaleAfter) continue;
                if ((TailOf(f.FullName, (f.LastWriteTimeUtc, f.Length), codex: false, helper: true).State ?? AgentState.Working) != AgentState.Working) continue;
                working = true;
                if (f.LastWriteTimeUtc > latest) latest = f.LastWriteTimeUtc;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return (working, latest);
    }

    private List<LiveSession> ReadCodex(List<AgentProcess> agents, DateTime now)
    {
        List<LiveSession> found = [];
        if (agents.Count == 0) return found;
        if (_helpers.Count > 500) _helpers.Clear();
        var oldest = agents.Min(a => a.Id.Started).AddSeconds(-5);
        var logs = SessionIndex.CodexLogs(_codex(), 250).Where(l => l.Path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) && l.Written >= oldest).OrderByDescending(l => l.Written).Take(60)
            .Select(l => (Log: l, Tail: TailOf(l.Path, (l.Written, l.Size), codex: true), Id: SessionIndex.CodexId(l.Path))).Where(x => !IsHelper(x.Log.Path)).ToList();
        LiveSession Make((SessionIndex.LogFile Log, Tail Tail, string? Id) x, ProcId? process)
        {
            var working = (x.Tail.State ?? (now - x.Log.Written < TimeSpan.FromMinutes(1) ? AgentState.Working : AgentState.Idle)) == AgentState.Working && now - x.Log.Written <= StaleAfter;
            return new(x.Id ?? x.Log.Path, true, _helpers.GetValueOrDefault(x.Log.Path)?.Folder ?? "", working ? AgentState.Working : AgentState.Idle, x.Log.Written, process, x.Log.Path, null, x.Tail.Action);
        }
        // Newest process first, each with the newest log nobody else has.
        foreach (var a in agents.Where(a => !a.Shared).OrderByDescending(a => a.Id.Start))
        {
            var i = logs.FindIndex(x => a.Session != null ? x.Id == a.Session : x.Log.Written >= a.Id.Started.AddSeconds(-5));
            if (i < 0) { found.Add(new($"pid-{a.Id.Pid}", true, "", AgentState.Idle, DateTime.MinValue, a.Id)); continue; }
            found.Add(Make(logs[i], a.Id));
            logs.RemoveAt(i);
        }
        if (agents.Any(a => a.Shared)) found.AddRange(logs.Where(x => now - x.Log.Written < StaleAfter).Select(x => Make(x, null)));
        return found;
    }

    private readonly Dictionary<string, SessionIndex.Head> _helpers = [];

    /// <summary>A chat another chat started. The start of a log never changes, so it's read once.</summary>
    private bool IsHelper(string path)
    {
        if (_helpers.TryGetValue(path, out var head)) return head.Helper;
        head = SessionIndex.CodexHead(SessionIndex.Lines(path, 0, 512 << 10));
        // Not written yet: looked at again next time.
        if (head.Id != null) _helpers[path] = head;
        return head.Helper;
    }

    // ---- Logs

    private static (DateTime Written, long Size)? Stamp(string path)
    {
        try { var f = new FileInfo(path); return f.Exists ? (f.LastWriteTimeUtc, f.Length) : null; } catch (IOException) { return null; }
    }

    private Tail TailOf(string path, (DateTime Written, long Size) stamp, bool codex, bool helper = false)
    {
        if (_tails.TryGetValue(path, out var known) && (known.Written, known.Size) == stamp) return known.Tail;
        var tail = new Tail();
        // One line can be bigger than the usual window (a long tool result), so widen once if nothing was found.
        foreach (var bytes in new[] { TailBytes, WideTailBytes })
        {
            var lines = SessionIndex.Lines(path, Math.Max(0, stamp.Size - bytes), bytes);
            tail = codex ? ParseCodex(lines) : ParseClaude(lines, helper);
            if (tail.State != null || bytes >= stamp.Size) break;
        }
        // Only the end is read, so what it no longer says is kept from the last time.
        tail = tail with { Title = tail.Title ?? known.Tail?.Title, Action = tail.Action ?? known.Tail?.Action, Folder = tail.Folder ?? known.Tail?.Folder };
        _tails[path] = (stamp.Written, stamp.Size, tail);
        return tail;
    }

    /// <summary>The state comes from the last entry that's part of a turn; bookkeeping is skipped. A subagent's own log is all side chain.</summary>
    public static Tail ParseClaude(IEnumerable<ReadOnlyMemory<byte>> lines, bool helper = false)
    {
        var all = lines.ToList();
        var titles = SessionIndex.ClaudeTail(all);
        var tail = new Tail(Title: titles.Title ?? titles.Generated, Folder: titles.Folder);
        foreach (var line in Enumerable.Reverse(all))
        {
            if (tail.State != null && tail.Action != null) break;
            if (line.Span.IndexOf("\"type\":\"assistant\""u8) < 0 && line.Span.IndexOf("\"type\":\"user\""u8) < 0 && line.Span.IndexOf("\"type\":\"system\""u8) < 0) continue;
            var e = J.Parse(line.Span);
            if (!helper && e.Get("isSidechain").Bool == true) continue;
            if (e.Get("type").Words == "assistant" && tail.Action == null && e.Get("message", "content").Items.LastOrDefault(b => b.Get("type").Words == "tool_use") is var call && call.Get("name").Words is { } name)
                tail = tail with { Action = ActionOf(name, call.Get("input")) };
            if (tail.State == null && Turn(e) is { } t) tail = tail with { State = t.State, At = e.Get("timestamp").Date, Pending = t.Pending };
        }
        return tail;
    }

    private static (AgentState State, IReadOnlyList<string> Pending)? Turn(JsonElement e)
    {
        var message = e.Get("message");
        switch (e.Get("type").Words)
        {
            case "assistant":
                if (e.Get("isApiErrorMessage").Bool == true) return (AgentState.Idle, []);
                if (!message.IsObject) return null;
                if (message.Get("stop_reason").Words is "end_turn" or "stop_sequence" or "max_tokens" or "refusal") return (AgentState.Idle, []);
                if (message.Get("stop_reason").Words != "tool_use") return (AgentState.Working, []);
                var tools = message.Get("content").Items.Where(b => b.Get("type").Words == "tool_use").Select(b => b.Get("name").Words).OfType<string>().ToList();
                // A question for the person, or a plan to approve.
                return tools.Any(t => t is "AskUserQuestion" or "ExitPlanMode") ? (AgentState.Waiting, []) : (AgentState.Working, tools);
            case "user":
                if (e.Get("isMeta").Bool == true || e.Get("isCompactSummary").Bool == true || e.Get("isVisibleInTranscriptOnly").Bool == true || !message.IsObject) return null;
                if (message.Get("content").Words is { } text)
                {
                    // Slash commands and ! shell commands don't start a turn by themselves.
                    if (text.StartsWith("<command-") || text.StartsWith("<local-command") || text.StartsWith("<bash-")) return null;
                    return (text.StartsWith("[Request interrupted") ? AgentState.Idle : AgentState.Working, []);
                }
                return (message.Get("content").Items.Any(b => b.Get("text").Words?.StartsWith("[Request interrupted") == true) ? AgentState.Idle : AgentState.Working, []);
            // Trying again after an error from the API.
            case "system": return e.Get("subtype").Words == "api_error" ? (AgentState.Working, []) : null;
            default: return null;
        }
    }

    public static Tail ParseCodex(IEnumerable<ReadOnlyMemory<byte>> lines)
    {
        var tail = new Tail();
        foreach (var line in lines.Reverse())
        {
            if (tail.State != null && tail.Action != null) break;
            var isEvent = line.Span.IndexOf("\"event_msg\""u8) >= 0;
            if (!isEvent && (tail.Action != null || line.Span.IndexOf("_call\""u8) < 0)) continue;
            var e = J.Parse(line.Span);
            var p = e.Get("payload");
            if (isEvent && tail.State == null && p.Get("type").Words is "task_started" or "task_complete" or "turn_started" or "turn_complete" or "turn_aborted")
                tail = tail with { State = p.Get("type").Words is "task_started" or "turn_started" ? AgentState.Working : AgentState.Idle, At = e.Get("timestamp").Date };
            else if (tail.Action == null && e.Get("type").Words == "response_item" && p.Get("type").Words is "function_call" or "custom_tool_call" or "local_shell_call")
                tail = tail with { Action = ActionOf(p.Get("name").Words ?? "shell", J.Parse(p.Get("arguments").Words ?? "")) };
        }
        return tail;
    }

    /// <summary>A few words for a tool call. File names are shown; commands, searches and contents aren't.</summary>
    public static string ActionOf(string tool, JsonElement input)
    {
        var path = input.Get("file_path").Words ?? input.Get("path").Words ?? input.Get("notebook_path").Words;
        var file = path?[(path.LastIndexOfAny(['/', '\\']) + 1)..];
        switch (tool)
        {
            case "Edit" or "MultiEdit" or "Write" or "NotebookEdit": return "Editing " + (file ?? "a file");
            case "apply_patch": return "Editing files";
            case "Read": return "Reading " + (file ?? "a file");
            case "Bash" or "PowerShell" or "shell" or "exec_command" or "local_shell": return "Running a command";
            case "Grep" or "Glob" or "LS": return "Searching the code";
            case "WebFetch" or "WebSearch" or "web_search": return "Searching the web";
            case "Task" or "Agent" or "Workflow": return "Waiting on helpers";
            case "AskUserQuestion": return "Asking you a question";
            case "ExitPlanMode": return "Waiting for you to approve a plan";
            default: return "Using " + (tool.StartsWith("mcp__") ? tool.Split("__") is { Length: > 1 } parts && parts[1].Length > 0 ? parts[1] : "a tool" : tool);
        }
    }
}
