using System.Text.Json;

namespace GlassWidgets.Features.Agents;

internal delegate void LogLine(ReadOnlySpan<byte> line);

/// <summary>Reads what was added to a log since last time, whole lines only. Saved with the spending totals.</summary>
internal sealed class LogCursor
{
    public long Offset { get; set; }
    /// <summary>When the file was made, to notice another one in its place.</summary>
    public long Born { get; set; }

    /// <summary>Starts at most `tail` bytes from the end the first time. False if the file can't be read.</summary>
    public bool Read(string path, long? tail, LogLine each)
    {
        try
        {
            // The agent has it open for writing, may move it away, and must never have to wait for this.
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
            var size = RandomAccess.GetLength(file);
            var born = File.GetCreationTimeUtc(file).Ticks;
            var cut = false;
            if (born != Born || size < Offset)
            {
                (Born, Offset) = (born, 0);
                if (tail is { } t && size > t) { Offset = size - t; cut = true; }
            }
            var buffer = new byte[(int)Math.Min(size - Offset, 1 << 20)];
            var have = 0;
            // Never past the size seen above, so a busy writer can't keep this going forever.
            while (Offset + have < size)
            {
                if (have == buffer.Length) Array.Resize(ref buffer, (int)Math.Min(buffer.Length * 2L, 1 << 30));
                var got = RandomAccess.Read(file, buffer.AsSpan(have, (int)Math.Min(buffer.Length - have, size - Offset - have)), Offset + have);
                if (got <= 0) break;
                // What was there before has no line end, or it would have been used.
                var (used, look) = (0, have);
                have += got;
                for (int n; (n = buffer.AsSpan(look, have - look).IndexOf((byte)'\n')) >= 0; look = used)
                {
                    var line = buffer.AsSpan(used, look + n - used);
                    if (cut) cut = false; else if (line.Length > 0) each(line);
                    used = look + n + 1;
                }
                Offset += used;
                have -= used;
                buffer.AsSpan(used, have).CopyTo(buffer);
                // Nothing worth reading is that long, so it's skipped rather than held in memory.
                if (have > LongestLine) { Offset += have; have = 0; cut = true; }
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    public static int LongestLine => 32 << 20;
}

/// <summary>What one session's log says, kept up to date by adding the lines that are new. Message text isn't kept, apart
/// from the first line of the agent's own last message.</summary>
internal abstract class SessionLog
{
    private readonly LogCursor _cursor = new();

    /// <summary>What the last turn is doing; null when the log doesn't say.</summary>
    public AgentState? State { get; private set; }
    public AgentTurnEnd End { get; private set; }
    /// <summary>The newest time in the log. Windows can be late with a file's own time while a program keeps it open.</summary>
    public DateTime? Newest { get; private set; }
    /// <summary>Tools that were asked for and haven't answered: either they're running, or the agent is asking for permission to run them.</summary>
    public virtual (IReadOnlyCollection<string> Tools, DateTime? Since) Pending => ([], null);

    public string? Folder { get; protected set; }
    public string? Title { get; protected set; }
    public string? Model { get; protected set; }
    public long? ContextTokens { get; protected set; }
    public long? Window { get; protected set; }
    public DateTime? LastRequest { get; protected set; }
    public TimeSpan? CacheLife { get; protected set; }
    public string? Action { get; protected set; }
    public virtual IReadOnlyList<AgentStep> Steps { get; protected set; } = [];
    public string? LastMessage { get; protected set; }
    public DateTime? TurnStarted { get; protected set; }
    public long TurnOutput { get; protected set; }
    public int Failures { get; protected set; }

    /// <summary>Takes in what's new. False if the file can't be read.</summary>
    public bool Read(string path, long tail) => _cursor.Read(path, tail, Add);

    public void Add(ReadOnlySpan<byte> line)
    {
        if (!Wanted(line)) return;
        var e = J.Parse(line);
        if (!e.IsObject) return;
        // Text cut in the middle of an emoji can't be read as text; such a line is skipped.
        try { Add(e, Note(e.Get("timestamp").Date)); } catch (InvalidOperationException) { }
    }

    /// <summary>Most of a log is bookkeeping and tool output, so only lines that can matter are parsed.</summary>
    protected abstract bool Wanted(ReadOnlySpan<byte> line);
    protected abstract void Add(JsonElement e, DateTime? at);

    private DateTime? Note(DateTime? at) { if (at > (Newest ?? DateTime.MinValue)) Newest = at; return at; }
    protected void Set(AgentState state, AgentTurnEnd end) => (State, End) = (state, end);

    public AgentSession Describe(AgentSession s) => s with
    {
        Folder = s.Folder.Length > 0 ? s.Folder : Folder ?? "", Title = Title, Model = Model, ContextTokens = ContextTokens, LoggedWindow = Window, LastRequest = LastRequest,
        CacheLife = CacheLife, Action = Action, Steps = Steps, LastMessage = LastMessage, TurnStarted = TurnStarted, TurnOutput = TurnOutput, RepeatedFailures = Failures, TurnEnd = End,
    };

    protected static bool Has(ReadOnlySpan<byte> line, ReadOnlySpan<byte> text) => line.IndexOf(text) >= 0;

    /// <summary>A plan or to-do list the agent wrote with this tool call.</summary>
    protected static IReadOnlyList<AgentStep>? StepsOf(string tool, JsonElement input)
    {
        if (tool != "TodoWrite" && !tool.EndsWith("update_plan", StringComparison.Ordinal)) return null;
        var list = new[] { "todos", "items", "plan" }.Select(k => input.Get(k)).FirstOrDefault(l => l.IsArray);
        var steps = list.Items.Take(200).Select(i => (Title: i.Get("content").Str ?? i.Get("step").Str, Status: i.Get("status").Str)).Where(i => i.Title != null)
            .Select(i => new AgentStep(AgentWords.Take(i.Title!, 80), i.Status switch { "completed" => AgentStepState.Done, "in_progress" => AgentStepState.Doing, _ => AgentStepState.Pending })).ToList();
        return steps.Count > 0 ? steps : null;
    }

    /// <summary>A few words for a tool call. File names are shown; commands, searches and contents aren't.</summary>
    internal static string ActionOf(string tool, JsonElement input)
    {
        var path = input.Get("file_path").Str ?? input.Get("path").Str ?? input.Get("notebook_path").Str;
        var file = path == null ? null : AgentWords.Take(AgentPaths.FileName(path), 60);
        if (file == "") file = null;
        switch (tool)
        {
            case "Edit" or "MultiEdit" or "Write" or "NotebookEdit": return file == null ? "Editing a file" : "Editing " + file;
            case "apply_patch": return "Editing files";
            case "Read": return file == null ? "Reading a file" : "Reading " + file;
            case "Bash" or "PowerShell" or "shell" or "shell_command" or "exec_command" or "local_shell": return "Running a command";
            case "Grep" or "Glob" or "LS": return "Searching the code";
            case "WebFetch" or "WebSearch" or "web_search": return "Searching the web";
            case "Task" or "Agent" or "Workflow": return "Waiting on helpers";
            case "AskUserQuestion": return "Asking you a question";
            case "ExitPlanMode": return "Waiting for you to approve a plan";
        }
        var parts = tool.Split('_', StringSplitOptions.RemoveEmptyEntries);
        return "Using " + AgentWords.Take(tool.StartsWith("mcp__", StringComparison.Ordinal) ? parts.Length > 1 ? parts[1] : "a tool" : tool, 40);
    }
}

/// <summary>`~\.claude\projects\{project}\{session}.jsonl`</summary>
/// <param name="helper">A subagent's own log, where every entry is marked as a side chain. Elsewhere those are skipped.</param>
internal sealed class ClaudeLog(bool helper = false) : SessionLog
{
    private readonly record struct Call(string Id, string Tool, DateTime? At, int What);

    private readonly List<Call> _open = [];
    private readonly Dictionary<string, long> _counted = [];
    private readonly ClaudeTaskList _tasks = new();
    private string? _reply;
    private int? _lastFailure;
    private bool _named;

    /// <summary>A question for the person, or a plan waiting for approval.</summary>
    private bool Asking => _open.Exists(c => c.Tool is "AskUserQuestion" or "ExitPlanMode");

    public override (IReadOnlyCollection<string> Tools, DateTime? Since) Pending =>
        State != AgentState.Working ? ([], null) : ([.. _open.Select(c => c.Tool)], _open.Min(c => c.At));

    /// <summary>The list written in one go, or else the one kept with the task tools.</summary>
    public override IReadOnlyList<AgentStep> Steps { get => base.Steps.Count > 0 ? base.Steps : _tasks.Steps; protected set => base.Steps = value; }

    protected override bool Wanted(ReadOnlySpan<byte> line) =>
        Has(line, "\"type\":\"assistant\""u8) || Has(line, "\"type\":\"user\""u8) || Has(line, "\"type\":\"system\""u8) || Has(line, "-title\""u8);

    protected override void Add(JsonElement e, DateTime? at)
    {
        if (!helper && e.Get("isSidechain").Bool == true) return;
        Folder ??= e.Get("cwd").Str is { Length: > 0 } cwd ? AgentPaths.Clean(cwd) : null;
        switch (e.Get("type").Str)
        {
            case "custom-title": Name(e, true); break;
            case "ai-title": Name(e, false); break;
            case "system": System(e); break;
            case "user": User(e, at); break;
            case "assistant": Assistant(e, at); break;
        }
    }

    private void Name(JsonElement e, bool chosen)
    {
        // The name the person gave it stays, whatever Claude calls it later.
        if (_named && !chosen) return;
        if (AgentWords.FirstLine(e.Get("customTitle").Str ?? e.Get("title").Str ?? e.Get("aiTitle").Str, 60) is not { } name) return;
        (Title, _named) = (name, chosen);
    }

    private void System(JsonElement e)
    {
        switch (e.Get("subtype").Str)
        {
            // Being tried again after an error.
            case "api_error": Set(AgentState.Working, AgentTurnEnd.Open); break;
            // Compacting leaves a much smaller conversation, and no cache until the next reply.
            case "compact_boundary": (ContextTokens, LastRequest, CacheLife) = (e.Get("compactMetadata", "postTokens").Int, null, null); break;
        }
    }

    private void User(JsonElement e, DateTime? at)
    {
        // The summary /compact leaves (shown in the transcript only) isn't a prompt. Before it comes the turn it
        // summarised: finished for a manual /compact, mid-turn for an automatic one.
        if (e.Get("isMeta").Bool == true || e.Get("isCompactSummary").Bool == true || e.Get("isVisibleInTranscriptOnly").Bool == true) return;
        var content = e.Get("message", "content");
        if (!e.Get("message").IsObject) return;
        const string stopped = "[Request interrupted";
        if (content.Str is { } text)
        {
            // Slash commands and ! shell commands don't start a turn by themselves.
            if (text.StartsWith("<command-", StringComparison.Ordinal) || text.StartsWith("<local-command", StringComparison.Ordinal) || text.StartsWith("<bash-", StringComparison.Ordinal)) return;
            if (!text.StartsWith('<')) NewTurn(at);
            if (text.StartsWith(stopped, StringComparison.Ordinal)) Set(AgentState.Idle, AgentTurnEnd.Stopped); else Set(AgentState.Working, AgentTurnEnd.Open);
            return;
        }
        _tasks.Add(e);
        var results = content.Items.Where(b => b.Get("type").Str == "tool_result").ToList();
        if (results.Count == 0) NewTurn(at);
        foreach (var r in results)
        {
            var i = _open.FindIndex(c => c.Id == r.Get("tool_use_id").Str);
            if (i >= 0 && r.Get("is_error").Bool == true)
            {
                Failures = _open[i].What == _lastFailure ? Failures + 1 : 1;
                _lastFailure = _open[i].What;
            }
            else (Failures, _lastFailure) = (0, null);
            if (i >= 0) _open.RemoveAt(i);
        }
        if (content.Items.Any(b => b.Get("text").Str?.StartsWith(stopped, StringComparison.Ordinal) == true)) { _open.Clear(); Set(AgentState.Idle, AgentTurnEnd.Stopped); }
        else Set(Asking ? AgentState.Waiting : AgentState.Working, AgentTurnEnd.Open);
    }

    private void NewTurn(DateTime? at)
    {
        (TurnStarted, TurnOutput, Failures, _lastFailure) = (at, 0, 0, null);
        _open.Clear();
        _counted.Clear();
    }

    private void Assistant(JsonElement e, DateTime? at)
    {
        if (e.Get("isApiErrorMessage").Bool == true) { Set(AgentState.Idle, e.Get("error").Str == "rate_limit" ? AgentTurnEnd.Limit : AgentTurnEnd.Error); return; }
        var m = e.Get("message");
        if (!m.IsObject) return;
        if (m.Get("model").Str is { } model && !model.StartsWith('<')) Model = model;
        var id = m.Get("id").Str;
        // One reply is several lines, one for each thing in it. The next reply only comes once every tool has answered.
        if (id != _reply) { _open.Clear(); _reply = id; }
        Usage(m.Get("usage"), id, at);
        foreach (var b in m.Get("content").Items)
        {
            if (b.Get("type").Str == "text") LastMessage = AgentWords.FirstLine(b.Get("text").Str) ?? LastMessage;
            if (b.Get("type").Str != "tool_use" || b.Get("name").Str is not { } name) continue;
            var input = b.Get("input");
            if (_open.Count < 100) _open.Add(new(b.Get("id").Str ?? "", name, at, HashCode.Combine(name, input.Exists ? input.GetRawText() : "")));
            if (StepsOf(name, input) is { } steps) Steps = steps; else Action = ActionOf(name, input);
        }
        _tasks.Add(e);
        if (m.Get("stop_reason").Str is "end_turn" or "stop_sequence" or "max_tokens" or "refusal") Set(AgentState.Idle, AgentTurnEnd.Finished);
        else Set(Asking ? AgentState.Waiting : AgentState.Working, AgentTurnEnd.Open);
    }

    private void Usage(JsonElement u, string? id, DateTime? at)
    {
        if (!u.IsObject) return;
        long N(params ReadOnlySpan<string> k) => u.Get(k).Int ?? 0;
        var sent = N("input_tokens") + N("cache_read_input_tokens") + N("cache_creation_input_tokens");
        if (sent > 0) (ContextTokens, LastRequest) = (sent, at);
        if (N("cache_creation", "ephemeral_1h_input_tokens") > 0) CacheLife = TimeSpan.FromHours(1);
        else if (N("cache_creation", "ephemeral_5m_input_tokens") > 0) CacheLife = TimeSpan.FromMinutes(5);
        else if (CacheLife == null && N("cache_read_input_tokens") > 0) CacheLife = TimeSpan.FromMinutes(5);
        if (id == null) return;
        // Every line of a reply repeats its count; a later one can say more.
        var made = N("output_tokens");
        var before = _counted.GetValueOrDefault(id);
        if (made <= before) return;
        _counted[id] = made;
        TurnOutput += made - before;
    }
}

/// <summary>The to-do list behind Claude Code's TaskCreate and TaskUpdate.</summary>
internal sealed class ClaudeTaskList
{
    private sealed record Entry(string Call, string? Id, AgentStep Step);
    private readonly List<Entry> _all = [];

    public IReadOnlyList<AgentStep> Steps { get; private set; } = [];

    public void Add(JsonElement e)
    {
        var changed = false;
        foreach (var b in e.Get("message", "content").Items)
        {
            var input = b.Get("input");
            switch (b.Get("type").Str, b.Get("name").Str)
            {
                case ("tool_use", "TaskCreate") when input.Get("subject").Str is { } title && b.Get("id").Str is { } call:
                    // Everything before is done, so this is the start of another plan.
                    if (_all.TrueForAll(t => t.Step.State == AgentStepState.Done)) _all.Clear();
                    if (_all.Count < 200) _all.Add(new(call, null, new(AgentWords.Take(title, 80), AgentStepState.Pending)));
                    changed = true;
                    break;
                case ("tool_use", "TaskUpdate") when input.Get("taskId").Str is { } id && _all.FindIndex(t => t.Id == id) is >= 0 and var i:
                    changed = true;
                    if (input.Get("status").Str == "deleted") { _all.RemoveAt(i); break; }
                    var step = _all[i].Step;
                    if (input.Get("subject").Str is { } renamed) step = step with { Title = AgentWords.Take(renamed, 80) };
                    step = input.Get("status").Str switch
                    {
                        "completed" => step with { State = AgentStepState.Done }, "in_progress" => step with { State = AgentStepState.Doing },
                        "pending" => step with { State = AgentStepState.Pending }, _ => step,
                    };
                    _all[i] = _all[i] with { Step = step };
                    break;
                case ("tool_result", _) when _all.FindIndex(t => t.Call == b.Get("tool_use_id").Str) is >= 0 and var i:
                    // The task's number comes back with the result.
                    changed = true;
                    if (e.Get("toolUseResult", "task", "id").Str is { } number) _all[i] = _all[i] with { Id = number }; else _all.RemoveAt(i);
                    break;
            }
        }
        if (changed) Steps = [.. _all.Select(t => t.Step)];
    }
}

/// <summary>`~\.codex\sessions\YYYY\MM\DD\rollout-*.jsonl`. A turn runs from task_started to task_complete (or turn_aborted).</summary>
internal sealed class CodexLog : SessionLog
{
    private string? _sum;

    protected override bool Wanted(ReadOnlySpan<byte> line) =>
        Has(line, "\"event_msg\""u8) || Has(line, "\"turn_context\""u8) || Has(line, "_call\""u8);

    protected override void Add(JsonElement e, DateTime? at)
    {
        var p = e.Get("payload");
        switch (e.Get("type").Str)
        {
            case "turn_context":
                Model = p.Get("model").Str ?? Model;
                if (p.Get("cwd").Str is { Length: > 0 } cwd) Folder = AgentPaths.Clean(cwd);
                break;
            case "event_msg": Event(p, at); break;
            case "response_item" when p.Get("type").Str is "function_call" or "custom_tool_call" or "local_shell_call":
                var name = p.Get("name").Str ?? "shell";
                var input = p.Get("arguments").Str is { } text ? J.Parse(text) : default;
                if (StepsOf(name, input) is { } steps) Steps = steps; else Action = ActionOf(name, input);
                break;
        }
    }

    private void Event(JsonElement p, DateTime? at)
    {
        switch (p.Get("type").Str)
        {
            case "task_started":
                (TurnStarted, TurnOutput) = (at, 0);
                Window = p.Get("model_context_window").Int ?? Window;
                Set(AgentState.Working, AgentTurnEnd.Open);
                break;
            case "task_complete":
                LastMessage = AgentWords.FirstLine(p.Get("last_agent_message").Str) ?? LastMessage;
                Set(AgentState.Idle, AgentTurnEnd.Finished);
                break;
            case "turn_aborted": Set(AgentState.Idle, AgentTurnEnd.Stopped); break;
            case "agent_message": LastMessage = AgentWords.FirstLine(p.Get("message").Str) ?? LastMessage; break;
            case "token_count":
                var last = p.Get("info", "last_token_usage");
                if (last.IsObject)
                {
                    ContextTokens = last.Get("input_tokens").Int ?? ContextTokens;
                    // The same numbers are logged again whenever only the rate limits changed.
                    var sum = p.Get("info", "total_token_usage") is { IsObject: true } total ? total.GetRawText() : null;
                    if (sum == null || sum != _sum) TurnOutput += last.Get("output_tokens").Int ?? 0;
                    _sum = sum;
                    LastRequest = at;
                }
                Window = p.Get("info", "model_context_window").Int ?? Window;
                break;
        }
    }
}
