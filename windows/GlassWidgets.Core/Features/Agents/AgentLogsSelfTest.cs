using System.Text;

namespace GlassWidgets.Features.Agents;

/// <summary>Checks which log goes with which process, and what a log says about its session, on made-up files.</summary>
internal sealed class AgentLogsSelfTest : SelfTest
{
    private sealed class Fake : IAgentProcesses
    {
        public List<AgentProcess>? All = [];
        public Dictionary<int, DateTime?> Children = [];
        public IReadOnlyList<AgentProcess>? List() => All;
        public DateTime? NewestChild(int pid) => Children.TryGetValue(pid, out var c) ? c : DateTime.MinValue;
    }

    // In step with the clock, since the reader compares with the files' own times, but without the parts of a second.
    private readonly DateTime _now = new(DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(AppPaths.Data, "agent-logs-" + Guid.NewGuid().ToString("N"));
    private string Claude => Path.Combine(_root, "claude");
    private string Codex => Path.Combine(_root, "codex");
    private const string One = "11111111-1111-4111-8111-111111111111", Two = "22222222-2222-4222-8222-222222222222", Three = "33333333-3333-4333-8333-333333333333";
    private const string Shop = @"C:\Users\Sam\code\shop";

    private string Iso(double ago) => _now.AddSeconds(-ago).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
    private AgentReader Reader() => new(() => [Claude], () => [Codex]);
    private AgentProcess P(int pid, string folder = Shop, string? session = null, bool fork = false, double started = 3600, AgentTool tool = AgentTool.Claude, bool shared = false) =>
        new(pid, _now.AddSeconds(-started), tool, folder, session, fork, shared);

    private string Write(string path, string text, double ago, double? made = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetCreationTimeUtc(path, _now.AddSeconds(-(made ?? ago)));
        File.SetLastWriteTimeUtc(path, _now.AddSeconds(-ago));
        return path;
    }
    private string Chat(string id, string text, double ago, string project = "C--Users-Sam-code-shop", double? made = null) => Write(Path.Combine(Claude, "projects", project, id + ".jsonl"), text, ago, made);

    private string Call(double ago, string tool = "Bash", string id = "t", string reply = "m") => $$$"""
        {"type":"assistant","timestamp":"{{{Iso(ago)}}}","cwd":"C:\\Users\\Sam\\code\\shop","message":{"id":"{{{reply}}}","model":"claude-opus-5-6","stop_reason":"tool_use","usage":{"input_tokens":1,"cache_read_input_tokens":940000,"cache_creation":{"ephemeral_1h_input_tokens":5},"output_tokens":9},"content":[{"type":"tool_use","id":"{{{id}}}","name":"{{{tool}}}","input":{"command":"x"}}]}}

        """;
    private string Result(double ago, string id = "t", bool error = false) => $$$"""
        {"type":"user","timestamp":"{{{Iso(ago)}}}","message":{"content":[{"type":"tool_result","tool_use_id":"{{{id}}}","is_error":{{{(error ? "true" : "false")}}}}]}}

        """;
    private string Prompt(double ago, string text = "go") => $$$"""
        {"type":"user","timestamp":"{{{Iso(ago)}}}","message":{"content":"{{{text}}}"}}

        """;
    private string Said(double ago, string text = "All set") => $$$"""
        {"type":"assistant","timestamp":"{{{Iso(ago)}}}","message":{"id":"s","stop_reason":"end_turn","usage":{"output_tokens":9},"content":[{"type":"text","text":"{{{text}}}"}]}}

        """;

    private static ClaudeLog Log(params string[] lines) { var l = new ClaudeLog(); foreach (var line in lines) l.Add(Encoding.UTF8.GetBytes(line.TrimEnd())); return l; }

    public override async Task Run()
    {
        try { Words(); Commands(); Cursor(); Matching(); ClaudeTurns(); Details(); Tasks(); CodexSessions(); Recent(); await Following(); }
        finally { try { Directory.Delete(_root, true); } catch (IOException) { } }
    }

    private void Words()
    {
        Equal(AgentPaths.Encode(Shop), "C--Users-Sam-code-shop", "a project's folder");
        Equal(AgentPaths.Encode(@"C:\x\Ünï (1)"), "C--x--n---1-", "one dash for each odd character");
        Equal(AgentPaths.Clean(@"\\?\C:\Code\shop\"), @"C:\Code\shop", "clean path");
        Equal(AgentPaths.Clean(@"C:\"), @"C:\", "a drive keeps its slash");
        Equal(AgentPaths.Clean(@"\\?\UNC\nas\code"), @"\\nas\code", "a network folder");
        Check(AgentPaths.Same("c:/code/Shop/", @"C:\Code\shop") && !AgentPaths.Same(@"C:\Code\shop", @"C:\Code\shop2"), "same folder");
        Equal(AgentPaths.Project(Shop, @"C:\Users\Sam"), "shop", "project name");
        Equal(AgentPaths.Project(@"C:\Users\sam\", @"C:\Users\Sam"), "Home", "home folder");
        Equal(AgentPaths.Project(@"C:\code\shop\.claude\worktrees\fix-1", @"C:\Users\Sam"), "shop", "a worktree shows its repository");
        Equal(AgentPaths.Project("", ""), "", "no folder");
        Equal(AgentPaths.FileName(@"C:\a\b/c.cs"), "c.cs", "file name");
        Equal(AgentWords.Cut("Checkout redesign", 9), "Checkout…", "cut");
        Equal(AgentWords.Take("ab\U0001F600", 3), "ab", "an emoji isn't split");
        Equal(new[] { 59, 60, 3599, 3600, 3659, 4800, -5 }.Select(s => AgentWords.Elapsed(TimeSpan.FromSeconds(s))).ToArray(), ["59s", "1m", "59m", "1h", "1h", "1h 20m", "0s"], "elapsed");
        Equal(AgentWords.FirstLine("\n\n## **Done**: `x`\nmore"), "Done: x", "first line");
        Equal(AgentWords.FirstLine("  \n"), null, "no words");
        Equal(AgentRoots.Usable([null, " ", _root + "/", _root, "relative"]).Count, 1, "one folder said twice, and a relative one");
    }

    private void Commands()
    {
        Equal(AgentCommand.Split(@"""C:\Program Files\x\claude.exe"" -p ""say \""hi\"""" C:\a\ ""b\\"" """" ""a""""b"""), [@"C:\Program Files\x\claude.exe", "-p", @"say ""hi""", @"C:\a\", @"b\", "", @"a""b"], "a command line");
        Equal(AgentCommand.Split("  ").Count, 0, "nothing");
        const string own = @"C:\Users\Sam\.local\bin\claude.exe";
        AgentCommand.Found? Is(string exe, string path, string args) => AgentCommand.Read(exe, path, $"\"{path}\" {args}");
        Equal(Is("claude.exe", own, ""), new(AgentTool.Claude, null, false, false, false), "Claude Code");
        Equal(Is("claude.exe", own, $"--resume {One} --fork-session"), new(AgentTool.Claude, One, true, false, false), "a resumed copy");
        Equal(Is("claude.exe", own, $"--session-id={Two} \"fix it\"")?.Session, Two, "a named session");
        Equal(Is("claude.exe", own, "-r shop-session")?.Session, null, "a name isn't an id");
        foreach (var other in new[] { "mcp serve", "daemon run", "agents --json", "stop abc", "--version" }) Check(Is("claude.exe", own, other) == null, "not a session: claude " + other);
        Check(Is("Claude.exe", @"C:\Users\Sam\AppData\Local\AnthropicClaude\app-1.2\claude.exe", "") == null, "the desktop app");
        Check(Is("claude.exe", @"C:\Program Files\WindowsApps\Claude_1.2.0.0_x64__abc\app\claude.exe", "") == null, "the desktop app from the store");
        Check(Is("claude.exe", own, "--type=renderer") == null, "a part of an app");
        Check(Is("claude.exe", @"C:\Users\Sam\AppData\Roaming\Claude\claude-code\2.1.9\claude.exe", "--output-format stream-json")?.Tool == AgentTool.Claude, "Claude Code inside the desktop app");
        const string node = @"C:\Program Files\nodejs\node.exe";
        Equal(Is("node.exe", node, @"C:\Users\Sam\AppData\Roaming\npm\node_modules\@anthropic-ai\claude-code\cli.js -r " + One), new(AgentTool.Claude, One, false, false, true), "Claude Code from npm");
        Equal(Is("node.exe", node, @"C:/x/node_modules/@openai/codex/bin/codex.js")?.Tool, AgentTool.Codex, "Codex from npm");
        Check(Is("node.exe", node, @"server.js C:\x\@anthropic-ai\claude-code\cli.js") == null && Is("node.exe", node, @"C:\x\claude-code-tools\index.js") == null, "other scripts");
        Check(Is("notes.exe", @"C:\claude-code\notes.exe", "") == null && !AgentCommand.MayBeAgent("notes.exe") && AgentCommand.MayBeAgent("CLAUDE.EXE"), "other programs");
        const string codex = @"C:\Users\Sam\AppData\Local\Programs\OpenAI\Codex\bin\codex.exe";
        Equal(Is("codex.exe", codex, "-c model=x app-server")?.Shared, true, "one Codex for many sessions");
        Check(Is("codex.exe", codex, "exec \"fix it\"") is { Shared: false } && Is("codex.exe", codex, "sandbox windows ls") == null && Is("codex.exe", codex, "--codex-run-as-apply-patch x") == null, "Codex commands");
        Check(Is("Codex.exe", @"C:\Program Files\WindowsApps\OpenAI.Codex_1.0_x64__a\app\Codex.exe", "") == null, "the Codex app itself");
        Check(AgentCommand.Read("claude.exe", own, null)?.Tool == AgentTool.Claude, "without its command line");
    }

    private void Cursor()
    {
        var log = Path.Combine(_root, "log");
        Directory.CreateDirectory(_root);
        var big = new string('y', 5 << 20);
        File.WriteAllText(log, $"one\n{big}\nhal");
        var (cursor, sizes) = (new LogCursor(), new List<int>());
        Check(cursor.Read(log, null, l => sizes.Add(l.Length)), "reads");
        Equal(sizes, [3, big.Length], "whole lines, even long ones");
        File.AppendAllText(log, "f\nlast\n");
        sizes.Clear();
        cursor.Read(log, null, l => sizes.Add(l.Length));
        Equal(sizes, [4, 4], "then only what's new");
        sizes.Clear();
        cursor.Read(log, null, l => sizes.Add(l.Length));
        Equal(sizes.Count, 0, "nothing new");
        new LogCursor().Read(log, 8, l => sizes.Add(l.Length));
        Equal(sizes, [4], "from the end, without the cut line");
        sizes.Clear();
        File.WriteAllText(log, "new\n");
        cursor.Read(log, null, l => sizes.Add(l.Length));
        Equal(sizes, [3], "a shorter file is a new one");
        using (var writer = new FileStream(log, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            sizes.Clear();
            writer.Write("more\n"u8);
            writer.Flush();
            Check(cursor.Read(log, null, l => sizes.Add(l.Length)) && sizes.SequenceEqual([4]), "while it's being written");
        }
        Check(!cursor.Read(log + "-gone", null, _ => { }), "a missing file");
    }

    private void Matching()
    {
        var pc = new Fake();
        AgentProcess a = P(101), b = P(102);
        pc.Children[102] = _now;            // a command of its own is running
        Chat(One, Call(10), 10, made: 1000);
        Chat(Two, Call(8), 8, made: 1000);

        // Nothing names them.
        var guess = Reader();
        pc.All = [a, b];
        var first = guess.Read(pc, _now)!;
        Check(first.Count == 2 && first.All(s => s.State == AgentState.Working), "two guesses never say an agent waits");
        Check(first.All(s => s.Folder == Shop && s.Project == "shop"), "folders");
        Chat(One, Call(6), 6, made: 1000);
        var again = guess.Read(pc, _now)!;
        Check(first.All(f => again.Any(s => s.Pid == f.Pid && s.Id == f.Id)), "a guess is kept");

        // Claude Code's own record.
        void Record(int pid, string session, double ago = 3600) => Write(Path.Combine(Claude, "sessions", pid + ".json"),
            $$"""{"pid":{{pid}},"sessionId":"{{session}}","cwd":"C:\\Users\\Sam\\code\\shop","startedAt":{{new DateTimeOffset(_now.AddSeconds(-ago)).ToUnixTimeMilliseconds()}}}""", 0);
        Record(101, One);
        Record(102, Two);
        foreach (var order in new[] { new[] { a, b }, [b, a] })
        {
            pc.All = [.. order];
            var found = Reader().Read(pc, _now)!;
            Check(found.Find(s => s.Pid == 101)?.Id == One && found.Find(s => s.Pid == 102)?.Id == Two, "each process gets its own log");
            Check(found.Find(s => s.Pid == 101)?.State == AgentState.Waiting && found.Find(s => s.Pid == 102)?.State == AgentState.Working, "only the quiet one waits");
        }
        pc.All = [a with { Folder = "" }];
        Equal(Reader().Read(pc, _now)![0].Folder, Shop, "the record has the folder when Windows doesn't say");
        pc.All = [a with { Folder = @"C:\elsewhere" }];
        Equal(Reader().Read(pc, _now)![0].Id, One, "a session that changed folders is found where it began");
        pc.Children[101] = null;
        Equal(Reader().Read(pc, _now)![0].State, AgentState.Working, "without knowing its programs, nothing is said about waiting");
        pc.Children.Remove(101);

        // A long silence.
        Chat(One, Call(15 * 60), 15 * 60);
        Chat(Two, Call(15 * 60), 15 * 60);
        pc.All = [b];
        Equal(Reader().Read(pc, _now)![0].State, AgentState.Working, "a command that's still running keeps the turn going");
        Chat(Two, Call(15 * 60, "Task"), 15 * 60);
        pc.Children.Remove(102);
        Equal(Reader().Read(pc, _now)![0].State, AgentState.Idle, "helpers that went quiet long ago");
        Chat(One, Call(7200), 7200);
        pc.All = [a];
        Equal(Reader().Read(pc, _now)![0].Id, One, "the record beats a newer file");
        Record(101, One, 9999);
        Equal(Reader().Read(pc, _now)![0].Id, Two, "an old record is somebody else's");

        // After /clear a process moves to a new file, though its arguments still name the old one.
        File.Delete(Path.Combine(Claude, "sessions", "101.json"));
        File.Delete(Path.Combine(Claude, "projects", "C--Users-Sam-code-shop", Two + ".jsonl"));
        pc.All = [P(101, session: One)];
        var moving = Reader();
        Equal(moving.Read(pc, _now)![0].Id, One, "the session in its arguments");
        Chat(Three, Prompt(20), 20, made: 25);
        Equal(moving.Read(pc, _now)![0].Id, Three, "where it went after /clear");
        Equal(moving.Read(pc, _now)![0].Id, Three, "and it stays there");
        pc.All = [P(101, session: One, fork: true)];
        Equal(Reader().Read(pc, _now)![0].Id, Three, "a copy writes a file of its own");

        // Helpers.
        pc.All = [P(101, session: One, started: 60)];
        File.Delete(Path.Combine(Claude, "projects", "C--Users-Sam-code-shop", Three + ".jsonl"));
        Chat(One, Said(300), 300);
        var side = Prompt(5).Replace("\"type\":\"user\"", "\"isSidechain\":true,\"type\":\"user\"");
        Write(Path.Combine(Claude, "projects", "C--Users-Sam-code-shop", One, "subagents", "agent-1.jsonl"), side, 5);
        var busy = Reader().Read(pc, _now)![0];
        Check(busy is { State: AgentState.Working, Helpers: 1 }, "a working helper keeps the session working");

        // Nothing to go by.
        pc.All = [P(103, @"C:\new", started: 5)];
        var empty = Reader().Read(pc, _now)!.Single();
        Check(empty is { Id: "pid-103", State: AgentState.Idle, Log: null, Project: "new" } && empty.LastActivity == DateTime.MinValue, "a session without a log is still a session");
        pc.All = null;
        Check(Reader().Read(pc, _now) == null, "processes that can't be listed aren't none");
        pc.All = [];
        Equal(Reader().Read(pc, _now)!.Count, 0, "none");
    }

    private void ClaudeTurns()
    {
        const string limit = """{"type":"assistant","isApiErrorMessage":true,"error":"rate_limit","message":{"content":[]}}""", retry = """{"type":"system","subtype":"api_error"}""";
        const string stop = """{"type":"user","message":{"content":[{"type":"text","text":"[Request interrupted by user]"}]}}""";
        (string, string[], AgentState?, AgentTurnEnd)[] all =
        [
            ("finished", [Prompt(9), Said(8), """{"type":"system","subtype":"stop_hook_summary"}"""], AgentState.Idle, AgentTurnEnd.Finished),
            ("gone quiet", [Prompt(9), Call(8)], AgentState.Working, AgentTurnEnd.Open),
            ("limit", [Prompt(9), Call(8), limit], AgentState.Idle, AgentTurnEnd.Limit),
            ("server error", [Prompt(9), Call(8), limit.Replace("rate_limit", "server_error")], AgentState.Idle, AgentTurnEnd.Error),
            ("went on after an error", [Prompt(9), limit, Call(8)], AgentState.Working, AgentTurnEnd.Open),
            ("trying again", [Prompt(9), Call(8), retry], AgentState.Working, AgentTurnEnd.Open),
            ("interrupted", [Prompt(9), Call(8), stop], AgentState.Idle, AgentTurnEnd.Stopped),
            ("a question", [Prompt(9), Call(8, "AskUserQuestion")], AgentState.Waiting, AgentTurnEnd.Open),
            ("an answered question", [Prompt(9), Call(8, "AskUserQuestion"), Result(7)], AgentState.Working, AgentTurnEnd.Open),
            ("a question beside a tool", [Prompt(9), Call(8, "ExitPlanMode", "q"), Call(8), Result(7)], AgentState.Waiting, AgentTurnEnd.Open),
            ("a slash command", [Prompt(9), Said(8), Prompt(7, "<command-name>/clear</command-name>")], AgentState.Idle, AgentTurnEnd.Finished),
            ("compacted by hand", [Prompt(9), Said(8), Prompt(7).Replace("\"type\":\"user\"", "\"type\":\"user\",\"isCompactSummary\":true")], AgentState.Idle, AgentTurnEnd.Finished),
            ("a helper's line", [Prompt(9), Said(8), Prompt(7).Replace("\"type\":\"user\"", "\"type\":\"user\",\"isSidechain\":true")], AgentState.Idle, AgentTurnEnd.Finished),
            ("broken lines", [Prompt(9), Said(8), "{\"type\":\"user\",\"mess", "[]", """{"type":"user"}""", """{"type":"user","message":{"content":"\ud83d"}}"""], AgentState.Idle, AgentTurnEnd.Finished),
            ("nothing", ["""{"type":"file-history-snapshot"}"""], null, AgentTurnEnd.Unknown),
        ];
        foreach (var (name, lines, state, end) in all)
        {
            var l = Log(lines);
            Check(l.State == state && l.End == end, $"{name}: {l.State} {l.End}");
        }
        // Two tools asked for at once: one has answered, so the other is what it's about.
        var two = Log(Prompt(20), Call(10, "Bash", "a"), Call(9, "Edit", "b"), Result(5, "a"));
        Check(two.Pending.Tools.SequenceEqual(["Edit"]) && two.Pending.Since == _now.AddSeconds(-9), "still open");
        AgentState Of(double quiet, DateTime? child, params string[] lines) => AgentReader.StateOf(Log(lines), _now.AddSeconds(-quiet), 0, true, () => child, _now);
        Equal(Of(6, DateTime.MinValue, Call(6)), AgentState.Waiting, "quiet without a command");
        Equal(Of(4, DateTime.MinValue, Call(4)), AgentState.Working, "too soon to say");
        Equal(Of(6, _now.AddSeconds(-5), Call(6)), AgentState.Working, "its command is running");
        Equal(Of(30, DateTime.MinValue, Call(30, "mcp__github__search")), AgentState.Working, "slow tools get longer");
        Equal(Of(90, DateTime.MinValue, Call(90, "mcp__github__search")), AgentState.Waiting, "but not forever");
        Equal(Of(90, DateTime.MinValue, Call(90, "Agent")), AgentState.Working, "helpers aren't a question");
    }

    private void Details()
    {
        var full = Log(Prompt(100), Call(60));
        Check(full.ContextTokens == 940_001 && full.CacheLife == TimeSpan.FromHours(1) && full.TurnOutput == 9 && full.Model == "claude-opus-5-6", "a big chat");
        var squeeze = $$$"""{"type":"system","subtype":"compact_boundary","timestamp":"{{{Iso(30)}}}","compactMetadata":{"preTokens":940000,"postTokens":21000}}""";
        var small = Log(Prompt(100), Call(60), squeeze);
        Check(small.ContextTokens == 21_000 && small.LastRequest == null && small.CacheLife == null, "compacting empties it and ends the cache");
        Equal(Log(Call(60), squeeze, Call(5, reply: "n")).CacheLife, TimeSpan.FromHours(1), "the next reply starts a new cache");
        Equal(Log(Prompt(9), Call(8), Call(8, id: "u")).TurnOutput, 9, "a reply's lines count once");
        Equal(Log(Prompt(9), Call(8), Call(8).Replace("\"output_tokens\":9", "\"output_tokens\":12")).TurnOutput, 12, "a later line can say more");
        var failing = Log(Prompt(99), Call(9, reply: "1"), Result(8, error: true), Call(7, reply: "2"), Result(6, error: true), Call(5, reply: "3"), Result(4, error: true));
        Equal(failing.Failures, 3, "the same step failed three times");
        Equal(Log(Prompt(99), Call(9, reply: "1"), Result(8, error: true), Call(7, "Read", reply: "2"), Result(6, error: true)).Failures, 1, "another step starts over");
        Equal(Log(Prompt(99), Call(9), Result(8, error: true), Prompt(7)).Failures, 0, "so does another prompt");
        var named = Log("""{"type":"ai-title","aiTitle":"Fix the cart"}""", """{"type":"custom-title","customTitle":"Cart"}""", """{"type":"ai-title","aiTitle":"Fix the cart again"}""");
        Equal(named.Title, "Cart", "the name you gave it stays");
        Equal(Log(Said(5, "**Done.**\\nMore")).LastMessage, "Done.", "last message");
        string Doing(string tool, string input) => SessionLog.ActionOf(tool, J.Parse(input));
        Equal(Doing("Edit", """{"file_path":"C:\\code\\shop\\Cart.tsx"}"""), "Editing Cart.tsx", "action with a file");
        Equal(Doing("PowerShell", """{"command":"secret"}"""), "Running a command", "commands aren't shown");
        Equal(Doing("mcp__github__search", "{}"), "Using github", "an MCP tool");
        // What was known stays, even when one long line fills the end of the log.
        var path = Chat(One, Prompt(100) + Call(60), 60);
        var pc = new Fake { All = [P(101, session: One)] };
        var reader = Reader();
        Equal(reader.Read(pc, _now)![0].ContextTokens, 940_001, "read once");
        File.AppendAllText(path, Result(50).TrimEnd()[..^1] + ",\"x\":\"" + new string('x', 5_000_000) + "\"}\n");
        var after = reader.Read(pc, _now)![0];
        Check(after is { ContextTokens: 940_001, TurnOutput: 9 } && after.TurnStarted == _now.AddSeconds(-100), "what was known is kept");
        Equal(Reader().Read(pc, _now)![0].ContextTokens, 940_001, "a first look goes further back when it has to");
        var last = AgentSessions.Reread(after with { TurnOutput = 0, Title = "Cart" });
        Check(last is { Title: "Cart", TurnEnd: AgentTurnEnd.Open }, "a last look");
        Check(AgentSessions.Reread(after with { Log = null }) == null && AgentSessions.Reread(after with { Log = path + "x" }) == null, "nothing to look at");
    }

    private void Tasks()
    {
        var log = new ClaudeLog();
        void Add(string s) => log.Add(Encoding.UTF8.GetBytes(s));
        void Create(string call, string id, string title)
        {
            Add($$$$"""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"{{{{call}}}}","name":"TaskCreate","input":{"subject":"{{{{title}}}}","description":""}}]}}""");
            Add($$$$"""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"{{{{call}}}}"}]},"toolUseResult":{"task":{"id":"{{{{id}}}}","subject":"{{{{title}}}}"}}}""");
        }
        void Update(string id, string status) => Add($$$$"""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"u","name":"TaskUpdate","input":{"taskId":"{{{{id}}}}","status":"{{{{status}}}}"}}]}}""");
        Create("c1", "1", "Read"); Create("c2", "2", "Write"); Create("c3", "3", "Extra");
        Update("1", "completed"); Update("2", "in_progress"); Update("3", "deleted"); Update("9", "completed");
        Equal(log.Steps, [new("Read", AgentStepState.Done), new("Write", AgentStepState.Doing)], "tasks become steps");
        Update("2", "completed"); Create("c4", "4", "Next plan");
        Equal(log.Steps.Select(s => s.Title).ToArray(), ["Next plan"], "a finished plan gives way to the next");
        Add("""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"w","name":"TodoWrite","input":{"todos":[{"content":"A","status":"completed"},{"content":"B","status":"in_progress"},{"x":1}]}}]}}""");
        Equal(log.Steps, [new("A", AgentStepState.Done), new("B", AgentStepState.Doing)], "a list written in one go");
    }

    private void CodexSessions()
    {
        string Rollout(string id, string text, double ago, double made, string by = "codex_cli_rs", string folder = Shop, string source = "\"cli\"")
        {
            var day = _now.AddSeconds(-made).ToLocalTime();
            var name = $"rollout-{day:yyyy-MM-dd}T{day:HH-mm-ss}-{id}.jsonl";
            var head = $$$"""{"type":"session_meta","payload":{"id":"{{{id}}}","cwd":"{{{folder.Replace(@"\", @"\\")}}}","originator":"{{{by}}}","source":{{{source}}}}}""";
            return Write(Path.Combine(Codex, "sessions", $"{day:yyyy}", $"{day:MM}", $"{day:dd}", name), head + "\n" + text, ago, made);
        }
        string Event(double ago, string kind, string more = "") => $$$"""{"timestamp":"{{{Iso(ago)}}}","type":"event_msg","payload":{"type":"{{{kind}}}"{{{more}}}}}""" + "\n";
        var pc = new Fake();
        AgentProcess X(int pid, double started, string folder = Shop, bool shared = false) => P(pid, folder, started: started, tool: AgentTool.Codex, shared: shared);

        var busy = Event(20, "task_started", ",\"model_context_window\":272000") + """{"type":"turn_context","payload":{"model":"gpt-6.2-sol"}}""" + "\n"
            + """{"type":"response_item","payload":{"type":"function_call","name":"update_plan","arguments":"{\"plan\":[{\"step\":\"Look\",\"status\":\"completed\"},{\"step\":\"Fix\",\"status\":\"in_progress\"}]}"}}""" + "\n"
            + """{"type":"response_item","payload":{"type":"function_call","name":"shell_command","arguments":"{\"command\":\"x\"}"}}""" + "\n"
            + Event(10, "token_count", ",\"info\":{\"last_token_usage\":{\"input_tokens\":96000,\"output_tokens\":50},\"total_token_usage\":{\"output_tokens\":50}}")
            + Event(9, "token_count", ",\"info\":{\"last_token_usage\":{\"input_tokens\":96000,\"output_tokens\":50},\"total_token_usage\":{\"output_tokens\":50}}");
        // Windows can leave the file's own time behind while Codex has it open.
        var one = Rollout(One, busy, 1000, 1000);
        Rollout(Two, Event(300, "task_started") + Event(200, "task_complete", ",\"last_agent_message\":\"Fixed it\""), 200, 500);
        Rollout(Three, Event(30, "task_started"), 30, 100, "Codex Desktop", source: "\"vscode\"");
        pc.All = [X(201, 1100)];
        var reader = Reader();
        var first = reader.Read(pc, _now)!.Single();
        Check(first.Tool == AgentTool.Codex && first.Pid == 201 && first.Folder == Shop, "a terminal's Codex");
        pc.All = [X(201, 1100), X(202, 510)];
        var both = reader.Read(pc, _now)!;
        Check(both.Find(s => s.Pid == 202)?.Id is One or Two or Three && both.Count == 2, "two in one folder");
        pc.All = [X(201, 1100), X(202, 510)];
        File.Delete(Directory.GetFiles(Codex, $"*{Three}.jsonl", SearchOption.AllDirectories)[0]);
        both = Reader().Read(pc, _now)!;
        var (a, b) = (both.Find(s => s.Pid == 201)!, both.Find(s => s.Pid == 202)!);
        Check(a.Id == One && b.Id == Two, "each its own: the later one began the later log");
        Check(a is { State: AgentState.Working, Model: "gpt-6.2-sol", ContextTokens: 96_000, LoggedWindow: 272_000, TurnOutput: 50, Action: "Running a command" } && a.LastActivity == _now.AddSeconds(-9), "what the log says");
        Equal(a.Steps, [new("Look", AgentStepState.Done), new("Fix", AgentStepState.Doing)], "a plan");
        Check(b is { State: AgentState.Idle, TurnEnd: AgentTurnEnd.Finished, LastMessage: "Fixed it" }, "a finished turn");
        File.AppendAllText(one, Event(1, "turn_aborted"));
        Equal(reader.Read(pc, _now)!.Find(s => s.Id == One)?.TurnEnd, AgentTurnEnd.Stopped, "a stopped turn");

        // One Codex for an app's threads.
        Rollout(Three, Event(30, "task_started"), 30, 100, "Codex Desktop", source: "\"vscode\"");
        Rollout("44444444-4444-4444-8444-444444444444", Event(30, "task_started"), 30, 100, "Codex Desktop", source: "{\"subagent\":\"review\"}");
        pc.All = [X(301, 5000, "", shared: true)];
        var app = Reader().Read(pc, _now)!;
        Check(app.Count == 1 && app[0] is { Id: Three, Pid: null, WindowPid: 301, State: AgentState.Working }, "the app's own threads only");
        pc.All = [X(203, 5, @"C:\other")];
        Equal(Reader().Read(pc, _now)!.Single().Id, "pid-203", "nothing written yet");
        Equal(AgentReader.IdOf($"rollout-2026-12-27T10-00-00-{One}.jsonl"), One, "id");
        Equal(AgentReader.IdOf("rollout-x.jsonl"), "rollout-x", "odd name");
    }

    private void Recent()
    {
        foreach (var used in new[] { Claude, Codex }) Directory.Delete(used, true);
        Chat(One, Prompt(100).Replace("\"message\"", "\"cwd\":\"C:\\\\Users\\\\Sam\\\\code\\\\shop\",\"message\"") + Said(90), 90);
        Chat(Two, """{"type":"summary"}""", 10);
        var open = new AgentSnapshot([new() { Id = Three, Tool = AgentTool.Codex, State = AgentState.Working }], _now, true, false);
        var all = Reader().Recent(10, TimeSpan.FromDays(7), _now, open);
        Check(all.Find(s => s.Id == One) is { Folder: Shop, State: AgentState.Idle, LastMessage: "All set" }, "a Claude session to go back to");
        Check(all.All(s => s.Id != Two), "one without a turn isn't");
        Chat(Three, Prompt(5), 5);
        Check(Reader().Recent(10, TimeSpan.FromDays(7), _now, open).Find(s => s.Id == Three)?.Tool == AgentTool.Codex, "one that's open is shown as it is now");
        Equal(Reader().Recent(1, TimeSpan.FromDays(7), _now, open).Count, 1, "at most");
        Equal(Reader().Recent(9, TimeSpan.FromSeconds(1), _now, open).Count, 0, "not that long ago");
    }

    private async Task Following()
    {
        IReadOnlyList<AgentSession>? found = [];
        var (looks, calls) = (0, 0);
        var shared = new AgentSessions(_ => { Interlocked.Increment(ref looks); return found; });
        void Count() => Interlocked.Increment(ref calls);
        async Task<bool> Until(Func<bool> done) { for (var i = 0; i < 200 && !done(); i++) await Task.Delay(10); return done(); }
        Check(!shared.Snapshot.Loaded && !shared.Snapshot.IsCurrent(DateTime.UtcNow), "nothing is known at first");
        shared.Changed += Count;
        Check(await Until(() => calls == 1) && shared.Snapshot.IsCurrent(DateTime.UtcNow), "a subscriber is told once, even that there are none");
        shared.Look(DateTime.UtcNow);
        Equal(calls, 1, "nothing changed");
        found = [new() { Id = "a", Tool = AgentTool.Claude, State = AgentState.Working }];
        shared.Look(DateTime.UtcNow);
        Check(calls == 2 && shared.Snapshot.AnyWorking, "a change");
        found = null;
        shared.Look(DateTime.UtcNow);
        Check(calls == 3 && shared.Snapshot is { Failed: true, Sessions.Count: 1 }, "a failed look keeps what was known");
        var late = DateTime.UtcNow.AddSeconds(61);
        shared.Look(late);
        shared.Look(late.AddSeconds(3));
        Equal(calls, 4, "everyone hears once that it's too old to count");
        var plan = new AgentPlanStore(false);
        plan.Take(shared.Snapshot, late);
        Check(plan is { Failed: true, Sessions.Count: 0 }, "and shows no agent as working any more");
        void Second() { }
        var before = looks;
        shared.Changed += Second;
        Check(await Until(() => looks > before), "another subscriber gets a look of its own");
        shared.Changed -= Second;
        shared.Changed -= Count;
        await Task.Delay(50);
        before = looks;
        shared.Changed += Count;
        Check(await Until(() => looks > before), "it starts again after everyone left");
        shared.Changed -= Count;
    }
}
