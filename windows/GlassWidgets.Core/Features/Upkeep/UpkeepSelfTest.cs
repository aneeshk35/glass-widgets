using System.Text;

namespace GlassWidgets.Features.Upkeep;

/// <summary>Parsing, decisions and safety rules of these widgets, on made-up data and throwaway files. Never starts an agent.</summary>
public sealed class UpkeepSelfTest : SelfTest
{
    private readonly string _dir = Directory.CreateDirectory(AppPaths.File("upkeep-" + Guid.NewGuid().ToString("N"))).FullName;
    private static readonly DateTime Now = new(2026, 12, 27, 15, 0, 0, DateTimeKind.Utc);

    public override async Task Run()
    {
        try
        {
            FolderNames(); Launching(); Settings(); Heads(); Reading(); Live(); Processes(); Killing(); Janitor(); Awake(); Servers(); Shelf();
            Editing(); Installing(); Asking(); Box();
            await Inbox();
            await Queue();
            await Touching();
            await Script();
        }
        finally { try { Directory.Delete(_dir, true); } catch (IOException) { } }
    }

    private static List<ReadOnlyMemory<byte>> Lines(params string[] lines) => [.. lines.Select(l => (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(l))];

    private string Put(string name, string text)
    {
        var path = Path.Combine(_dir, name.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static async Task<bool> Until(double seconds, Func<bool> done)
    {
        for (var end = Environment.TickCount64 + seconds * 1000; Environment.TickCount64 < end; await Task.Delay(20)) if (done()) return true;
        return done();
    }

    // ---- Folders, starting agents

    private void FolderNames()
    {
        Check(Folders.Same(@"C:\Code\Shop\", "c:/code/shop"), "slashes and capitals don't matter");
        Check(Folders.Inside(@"C:\code\shop\src", "c:/code/shop") && !Folders.Inside(@"C:\code\shopping", @"C:\code\shop"), "inside means inside");
        Equal(Folders.Name(@"C:\code\shop\.claude\worktrees\fix-1"), "shop", "a worktree belongs to its project");
        Equal(Folders.Name(@"C:\Users\you", @"c:\users\you"), "Home", "the home folder");
        Equal(Folders.Filed(@"C:\Users\you\a.b_c"), "C--Users-you-a-b-c", "how Claude Code files a folder");
        bool Project(string p) => Folders.IsProject(p, @"C:\Users\you", @"C:\Users\you\AppData\Local\Temp");
        Check(Project(@"D:\shop") && !Project(@"D:\") && !Project(@"C:\Users\You") && !Project(@"C:\Users\you\AppData\Local\Temp\x") && !Project("shop") && !Project(""), "real projects only");
        Equal(Words.FirstLine("\n\n## **Fix** the `login`\nmore"), "Fix the login", "first line");
        Equal(Words.Start("ab\U0001F600", 3), "ab", "never half an emoji");
        Equal(Words.Cut("a very long project name", 12), "a very long…", "cut to fit");
        Check(Words.Elapsed(Now.AddSeconds(-40), Now) == "40s" && Words.Elapsed(Now.AddMinutes(-9), Now) == "9m" && Words.Elapsed(Now.AddMinutes(-80), Now) == "1h 20m" && Words.Elapsed(Now.AddSeconds(5), Now) == "0s", "elapsed");
    }

    private void Launching()
    {
        Equal(Cli.Argument("purge"), " purge", "one word can't be a command");
        Equal(Cli.Argument("--dangerously-skip-permissions now"), " --dangerously-skip-permissions now", "a dash can't be an option");
        Equal(Cli.Argument(" fix it now\n"), "fix it now", "a normal prompt is unchanged");
        Equal(Cli.TerminalArgument("say \"hi there\" (\"ok\")"), "say \u201Chi there\u201D (\u201Cok\u201D)", "straight quotes can't end the argument");
        Equal(Cli.TerminalArgument(@"look in C:\code\"), @"look in C:\code\ ", "a backslash at the end can't either");
        Equal(Shell.Quote(Cli.TerminalArgument("wrap \u201Aa\u2018 and \u201Bb")), "'wrap \u201A\u201Aa\u2018\u2018 and \u201B\u201Bb'", "nor the low and reversed quotes that PowerShell also ends a text with, and they stay as typed");
        Check(!Cli.TerminalArgument("a\" --dangerously-skip-permissions \"b").Contains('"'), "no quotes are left");
        Equal(Cli.PermissionArguments("bypassPermissions"), ["--permission-mode", "default"], "skipping checks is turned back");
        Check(Cli.PermissionArguments("acceptEdits").Length == 0 && Cli.PermissionArguments(null).Length == 0, "other modes add nothing");
        Equal(Cli.BackgroundId("Starting background service…\nbackgrounded · 7c5dcf5d · flaky\n  claude agents"), "7c5dcf5d", "background id");
        Check(Cli.BackgroundId("done") == null && Cli.BackgroundId("backgrounded · --help · x") == null, "no background id");

        const string shim = "@ECHO off\r\nSETLOCAL\r\nCALL :find_dp0\r\nIF EXIST \"%dp0%\\node.exe\" (\r\n  SET \"_prog=%dp0%\\node.exe\"\r\n) ELSE (\r\n  SET \"_prog=node\"\r\n)\r\nendLocal & goto #_undefined_# 2>NUL || title %COMSPEC% & \"%_prog%\"  \"%dp0%\\node_modules\\@anthropic-ai\\claude-code\\cli.js\" %*\r\n";
        Equal(Cli.Target(shim, "x"), Path.Combine("x", "node_modules", "@anthropic-ai", "claude-code", "cli.js"), "what an npm shim runs");
        Check(Cli.Target("@\"%dp0%\\..\\evil.exe\" %*", "x") == null && Cli.Target("echo hi", "x") == null, "a shim that isn't clear");
        var tool = Put("npm/claude.cmd", "\"%dp0%\\node_modules\\pkg\\claude.exe\"   %*");
        Check(Cli.Direct(tool) == null, "its target has to exist");
        var exe = Put("npm/node_modules/pkg/claude.exe", "");
        Equal(Cli.Direct(tool), [exe], "the program behind a shim");
        Equal(Cli.Direct(exe), [exe], "a real program is run as it is");

        string? Mode(string? folder, string? managed = null) => Cli.ClaudeMode(folder, Path.Combine(_dir, "me"), () => managed == null ? [] : [J.Parse(managed)]);
        string Text(string mode) => $$$"""{"permissions":{"defaultMode":"{{{mode}}}"}}""";
        var project = Path.Combine(_dir, "project");
        Equal(Mode(project), null, "mode: none set");
        Put("me/settings.json", "\uFEFF" + Text("default"));
        Check(Mode(project) == "default" && Mode(null) == "default", "mode: your own");
        var shared = Put("project/.claude/settings.json", Text("acceptEdits"));
        Check(Mode(project) == "acceptEdits" && Mode(null) == "default", "mode: the project's wins");
        Put("project/.claude/settings.local.json", Text("bypassPermissions"));
        Equal(Mode(project), "acceptEdits", "mode: a project can't skip checks");
        File.Delete(shared);
        Equal(Mode(project), "default", "mode: ignored ones fall back to yours");
        Equal(Mode(project, Text("plan")), "plan", "mode: the organization's wins");
        Equal(Cli.PermissionText(null, unattended: true), "Skips what needs your OK", "unattended words");

        var trust = Cli.TrustedFolders(Put("trust.json", """{"projects":{"C:/Code/Shop":{"hasTrustDialogAccepted":true},"C:/b":{"hasTrustDialogAccepted":false},"C:/c":{}}}"""));
        Check(Cli.IsTrusted(@"c:\code\shop\src", trust) && Cli.IsTrusted(@"C:\Code\Shop\", trust), "trust covers what's inside");
        Check(!Cli.IsTrusted(@"C:\code", trust) && !Cli.IsTrusted(@"C:\code\shops", trust) && !Cli.IsTrusted(@"C:\b", trust) && !Cli.IsTrusted(@"C:\c", trust), "trust is read, not assumed");
        Equal(Cli.TrustedFolders(Path.Combine(_dir, "none")).Count, 0, "no list, no trust");
    }

    private void Settings()
    {
        var launch = new QuickLaunchStore(false);
        var other = Directory.CreateDirectory(Path.Combine(_dir, "other")).FullName;
        launch.Settle([_dir, other]);
        launch.Settle([other, _dir]);
        Equal(launch.Folder, _dir, "the folder stays once it's shown");
        Check(!launch.CanStart, "nothing starts before an agent was looked for");
        var sample = new QuickLaunchStore(true);
        Check(sample.CanStart && sample.Glance(Now).Caption == "start in storefront", "quick launch sample");
    }

    // ---- Logs

    private void Heads()
    {
        // JavaScript cuts text in the middle of an emoji. The rest of the log still counts.
        const string half = """{"type":"user","cwd":"C:\\x\\a.b","timestamp":"2026-12-27T14:59:00Z","message":{"content":"half \ud83d"}}""";
        Equal(SessionIndex.ClaudeHead(Lines(half, """{"type":"user","cwd":"C:\\x\\a.b","message":{"content":"Fix the cart"}}""")).Prompt, "Fix the cart", "a line with half an emoji is passed over");
        Equal(SessionIndex.ClaudeTail(Lines("""{"type":"custom-title","customTitle":"Cart"}""", """{"type":"ai-title","aiTitle":"x \ud83d"}""")).Title, "Cart", "nor does it hide the title");
        Check(LiveAgents.ParseClaude(Lines(half)).State != null, "nor the session's state");
        var head = SessionIndex.ClaudeHead(Lines("""{"type":"mode","mode":"default"}""", """{"type":"user","isMeta":true,"cwd":"C:\\x\\a.b","message":{"content":"meta"}}""",
            """{"type":"user","cwd":"C:\\x\\a.b","message":{"content":"<command-name>/clear</command-name>"}}""",
            """{"type":"user","cwd":"C:\\x\\a.b","message":{"content":[{"type":"text","text":"<system-reminder>x</system-reminder>"},{"type":"text","text":"\nFix the **login**\nplease"}]}}"""));
        Check(head is { Folder: @"C:\x\a.b", Prompt: "Fix the login" }, "the start of a Claude log");
        var tail = SessionIndex.ClaudeTail(Lines("""{"type":"custom-title","customTitle":"Old"}""", """{"type":"ai-title","aiTitle":"Auto"}""", """{"type":"custom-title","customTitle":"New"}""", """{"type":"user","cwd":"C:\\x\\b"}"""));
        Check(tail is { Title: "New", Folder: @"C:\x\b" }, "the latest title wins");
        Equal(SessionIndex.ResumeFolder(@"C:\x\a.b", @"C:\x\b", "C--x-a-b"), @"C:\x\a.b", "the folder that matches the log");
        Equal(SessionIndex.ResumeFolder(@"C:\x\a.b", @"C:\x\b", "C--x-b"), @"C:\x\b", "the folder after a move");
        var codex = SessionIndex.CodexHead(Lines("""{"type":"session_meta","payload":{"id":"i1","cwd":"C:\\c","source":"cli"}}""", """{"type":"event_msg","payload":{"type":"user_message","message":"<environment_context>"}}""",
            """{"type":"event_msg","payload":{"type":"item_completed","item":{"type":"UserMessage","content":[{"type":"text","text":"Add dark mode"}]}}}"""));
        Check(codex is { Id: "i1", Folder: @"C:\c", Prompt: "Add dark mode", Helper: false }, "the start of a Codex log");
        Check(SessionIndex.CodexHead(Lines("""{"type":"session_meta","payload":{"id":"i","cwd":"c","source":{"subagent":{}}}}""")).Helper, "chats started by another chat are marked");
        Equal(SessionIndex.CodexId(@"C:\s\rollout-2026-12-27T17-33-26-01a2ba11-01b2-73b1-ba10-d6e2049f3950.jsonl.zst"), "01a2ba11-01b2-73b1-ba10-d6e2049f3950", "Codex id");
        var log = Put("log.jsonl", "aaaa\nbbbb\ncccc\ndd");
        Equal(SessionIndex.Lines(log, 2, 9).Select(l => Encoding.UTF8.GetString(l.Span)), ["bbbb"], "cut lines are dropped");
        Equal(SessionIndex.Lines(log, 0, 1000).Count, 4, "a whole file");
        Equal(SessionIndex.Lines(Path.Combine(_dir, "nothing"), 0, 10).Count, 0, "a missing file");
    }

    private void Reading()
    {
        var (a, b) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
        var project = Directory.CreateDirectory(Path.Combine(_dir, "shop")).FullName;
        var json = System.Text.Json.JsonSerializer.Serialize(project);
        Put($"c/projects/{Folders.Filed(project)}/{a}.jsonl", $$$"""{"type":"user","cwd":{{{json}}},"message":{"content":"Fix the cart"}}""" + "\n");
        Put($"c/projects/{Folders.Filed(project)}/{b}.jsonl", $$$"""{"type":"user","cwd":{{{json}}},"message":{"content":"<command-name>/clear</command-name>"}}""" + "\n");
        var id = "01a2ba11-01b2-73b1-ba10-d6e2049f3950";
        Put($"x/sessions/2026/12/27/rollout-2026-12-27T17-33-26-{id}.jsonl", $$$"""{"type":"session_meta","payload":{"id":"{{{id}}}","cwd":{{{json}}},"source":"cli"}}""" + "\n");
        Put("x/session_index.jsonl", $$$"""{"id":"{{{id}}}","thread_name":"Dark mode"}""" + "\n");
        var index = new SessionIndex(() => Path.Combine(_dir, "c"), () => Path.Combine(_dir, "x"));
        var chats = index.Chats(0);
        Equal(chats.Select(c => c.Title).Order().AsEnumerable(), ["Dark mode", "Fix the cart"], "past chats, without empty ones");
        Check(chats.All(c => c.Project == "shop"), "their project");
        Equal(SessionIndex.FoldersOf(chats, isProject: _ => true), [project], "each folder once");
        File.AppendAllText(Path.Combine(_dir, "c", "projects", Folders.Filed(project), a + ".jsonl"), """{"type":"custom-title","customTitle":"Cart totals"}""" + "\n");
        Check(index.Chats(0).Any(c => c.Title == "Cart totals"), "a new name shows");
        Equal(SessionFinderStore.Matches(chats, "shop CART").Select(c => c.Title), ["Fix the cart"], "search needs every word");
        Equal(SessionFinderStore.Matches(chats, "codex").Count, 1, "search by agent");
        Equal(new SessionIndex(() => Path.Combine(_dir, "no"), () => Path.Combine(_dir, "no")).Chats(0).Count, 0, "nothing installed");
        Equal(SessionFinderStore.Place(chats.First(c => c.Codex)), "shop · Codex", "place");
        Check(new SessionFinderStore(false).Glance(Now).Caption == "looking", "never says none before looking");
    }

    private void Live()
    {
        const string ask = """{"type":"assistant","timestamp":"2026-12-27T14:59:00Z","message":{"stop_reason":"tool_use","content":[{"type":"tool_use","name":"Edit","input":{"file_path":"C:\\shop\\Cart.tsx"}}]}}""";
        var t = LiveAgents.ParseClaude(Lines(ask, """{"type":"file-history-snapshot"}"""));
        Check(t is { State: AgentState.Working, Action: "Editing Cart.tsx" } && t.Pending!.SequenceEqual(["Edit"]), "a tool call is work");
        Equal(LiveAgents.ParseClaude(Lines("""{"type":"user","message":{"content":"hi"}}""", """{"type":"assistant","message":{"stop_reason":"end_turn","content":[]}}""")).State, AgentState.Idle, "a finished turn");
        Equal(LiveAgents.ParseClaude(Lines("""{"type":"assistant","message":{"stop_reason":"tool_use","content":[{"type":"tool_use","name":"AskUserQuestion","input":{}}]}}""")).State, AgentState.Waiting, "a question");
        Equal(LiveAgents.ParseClaude(Lines("""{"type":"assistant","message":{"stop_reason":"end_turn"}}""", """{"type":"user","message":{"content":"<command-name>/cost</command-name>"}}""")).State, AgentState.Idle, "a slash command isn't a turn");
        Equal(LiveAgents.ParseClaude(Lines("""{"type":"user","message":{"content":[{"type":"text","text":"[Request interrupted by user]"}]}}""")).State, AgentState.Idle, "stopped by the person");
        Equal(LiveAgents.ParseClaude(Lines("""{"type":"assistant","isSidechain":true,"message":{"stop_reason":"tool_use","content":[]}}""", "not json")).State, null, "nothing known");
        Equal(LiveAgents.ParseCodex(Lines("""{"type":"event_msg","payload":{"type":"task_started"}}""", """{"type":"response_item","payload":{"type":"function_call","name":"shell","arguments":"{}"}}""")).State, AgentState.Working, "Codex works");
        Equal(LiveAgents.ParseCodex(Lines("""{"type":"event_msg","payload":{"type":"task_started"}}""", """{"type":"event_msg","payload":{"type":"turn_aborted"}}""")).State, AgentState.Idle, "Codex was stopped");

        var started = Now.AddHours(-1);
        var process = new AgentProcess(new(10, started.ToFileTimeUtc()), AgentKind.Claude, NewestChild: started);
        Check(!LiveAgents.AwaitsPermission(t, process, Now.AddSeconds(-3), Now) && LiveAgents.AwaitsPermission(t, process, Now.AddSeconds(-20), Now), "a quick tool that stays silent is a question");
        Check(!LiveAgents.AwaitsPermission(t, process with { NewestChild = Now.AddSeconds(-59) }, Now.AddSeconds(-20), Now), "unless something runs");
        Check(!LiveAgents.AwaitsPermission(t with { Pending = ["Task"] }, process, Now.AddMinutes(-5), Now), "helpers are never a question");
        Check(!LiveAgents.AwaitsPermission(t with { Pending = ["WebFetch"] }, process, Now.AddSeconds(-20), Now), "web tools get longer");

        // One session named by Claude Code's own note, one that only just started.
        var id = Guid.NewGuid().ToString();
        var log = Put($"live/projects/C--shop/{id}.jsonl", ask + "\n");
        File.SetLastWriteTimeUtc(log, Now.AddSeconds(-20));
        Put("live/sessions/10.json", $$$"""{"pid":10,"sessionId":"{{{id}}}","cwd":"C:\\shop","startedAt":{{{new DateTimeOffset(started).ToUnixTimeMilliseconds()}}}}""");
        Put("live/sessions/11.json", $$$"""{"pid":11,"sessionId":"{{{id}}}","cwd":"C:\\shop","startedAt":5}""");
        var live = new LiveAgents(() => Path.Combine(_dir, "live"), () => Path.Combine(_dir, "live"));
        var found = live.Read([process, process with { Id = new(11, started.ToFileTimeUtc()) }], Now);
        Check(found.Count == 2 && found[0] is { State: AgentState.Waiting, Project: "shop" } && found[0].Id == id, "a waiting agent");
        Check(found[1] is { State: AgentState.Idle, Log: null }, "a note from an earlier process doesn't count");
        Equal(ApprovalInboxStore.Wants(found[0]), "Wants to edit Cart.tsx", "what it wants");
        Equal(live.Read([process], Now.AddMinutes(12))[0].State, AgentState.Waiting, "a question waits as long as it takes");
        Equal(live.Read([process with { NewestChild = Now.AddSeconds(-50) }], Now.AddMinutes(12))[0].State, AgentState.Working, "a long command is still work");
    }

    // ---- Processes

    private static Proc P(int pid, int parent, string name = "node", string path = @"C:\Program Files\nodejs\node.exe", long start = 1000, bool mine = true, double cpu = 0, long memory = 10) =>
        new(new(pid, start), parent, name, mine, path, TimeSpan.FromSeconds(cpu), memory);

    private void Processes()
    {
        Equal(Procs.SplitCommandLine(@"""C:\Program Files\nodejs\node.exe"" C:\a\vite.js  --name ""a b"" ""c\""d"" e\\f ""g\\"""), [@"C:\Program Files\nodejs\node.exe", @"C:\a\vite.js", "--name", "a b", "c\"d", @"e\\f", @"g\"], "command lines");
        Equal(Procs.SplitCommandLine("").Count, 0, "no command line");
        Equal(Procs.Script(["node", @"C:\shop\node_modules\.bin\vite", "--port", "3000"]), "vite", "script: a tool");
        Equal(Procs.Script(["python", "-m", "http.server"]), "http.server", "script: a module");
        Equal(Procs.Script(["node", @"C:\a\some-mcp\dist\index.js"]), "some-mcp", "script: its package");
        Equal(Procs.Script(["node", "--key", "secret"]), null, "script: never other arguments");
        Equal(Procs.Script(["node", @"C:\index.js"]), "index.js", "script: a drive isn't a name");
        Equal(Procs.Project(["node", @"C:\code\shop\node_modules\vite\bin\vite.js"]), "shop", "project of a script");
        Equal(Procs.Project(["node", @"C:\Users\you\AppData\Roaming\npm\node_modules\x\cli.js"]), "", "a global tool has no project");

        bool Protected(Proc p) => Procs.IsProtected(p, 77, @"C:\Apps\GlassWidgets.exe", @"C:\Windows");
        Check(Protected(P(4, 0, "System", "")) && Protected(P(400, 1, "explorer", @"C:\x\explorer.exe")) && Protected(P(400, 1, "x", @"c:\windows\System32\x.exe")) && Protected(P(77, 1)), "Windows is protected");
        Check(Protected(P(400, 1, mine: false)) && Protected(P(400, 1, path: "")) && Protected(P(400, 1, "GlassWidgets", @"C:\Apps\GlassWidgets.exe")), "so are other people's programs, unreadable ones and this app");
        Check(!Protected(P(400, 1)) && !Protected(P(400, 1, "x", @"C:\WindowsTools\x.exe")), "normal programs aren't");

        // Children never outlive a reused id: 20's parent is younger than itself.
        var tree = new ProcTree([P(10, 1), P(11, 10, start: 2000), P(12, 11, start: 3000), P(20, 12, start: 500)]);
        Check(tree.Parent(tree.All[1]) == tree.All[0] && tree.Parent(tree.All[3]) == null && tree.Parent(tree.All[0]) == null, "parents");
        Equal(tree.Family(tree.All[0]).Select(p => p.Id.Pid), [10, 11, 12], "a family");
        Check(new ProcTree([P(1, 2), P(2, 1)]) is var loop && loop.Family(loop.All[0]).Count == 2, "a circle ends");

        string Line(ProcId id) => id.Pid switch { 1 => @"node C:\npm\node_modules\@openai\codex\bin\codex.js", 2 => "codex resume 01a2ba11-01b2-73b1-ba10-d6e2049f3950", 3 => "claude.exe --type=renderer", 5 => "codex app-server", 6 => @"node C:\code\claude-code-notes\server.js", _ => "claude" };
        var scan = new ProcTree([P(1, 90), P(2, 1, "codex", @"C:\npm\codex.exe", 2000), P(3, 90, "Claude", @"C:\x\claude.exe"), P(4, 90, "claude", @"C:\Users\you\.local\bin\claude.exe"), P(5, 90, "codex", @"C:\Program Files\WindowsApps\OpenAI\codex.exe"),
            P(6, 90), P(7, 90, "claude", @"C:\Program Files\WindowsApps\Claude_1\app\Claude.exe"), P(8, 90, "claude", mine: false), P(9, 4, start: 9000)]);
        var agents = LiveAgents.Find(scan, Line);
        Equal(agents.Select(a => a.Id.Pid), [2, 4, 5], "agents, without wrappers, desktop apps and look-alikes");
        Check(agents[0].Session != null && agents[1].NewestChild == new ProcId(9, 9000).Started && agents[2].Shared, "what's known about them");
        Equal(LiveAgents.SessionIn(["claude", "--resume", Guid.Empty.ToString(), "--fork-session"]), null, "a copied chat has another id");
    }

    private void Killing()
    {
        const string chrome = @"C:\Program Files\Google\Chrome\Application\chrome.exe";
        Proc[] all = [P(400, 1, "chrome", chrome), P(401, 400, "chrome", chrome, 2000), P(402, 400, "helper", @"C:\Program Files\Google\Chrome\Application\9\helper.exe", 2000), P(403, 1), P(404, 1),
            P(405, 1, "svchost", @"C:\Windows\System32\svchost.exe"), P(406, 1, "svchost", @"C:\Windows\System32\svchost.exe"), P(407, 400, start: 2000), P(408, 400, "msedgewebview2", @"C:\Edge\msedgewebview2.exe", 2000), P(409, 408, "msedgewebview2", @"C:\Edge\msedgewebview2.exe", 3000)];
        var samples = all.Select(p => new ProcessKillerStore.Sample(p, 0.1)).ToList();
        var rows = ProcessKillerStore.Group(samples, new ProcTree(all), [400, 405], _ => "Google Chrome");
        var app = rows.First(r => r.Kind == ProcessKillerStore.Kind.App);
        Check(app is { Name: "Google Chrome", Detail: "5 processes", Memory: 50 } && Math.Abs(app.Cpu - 0.5) < 0.001 && app.Targets.SequenceEqual([new ProcId(400, 1000)]), "an app and its helpers are one row");
        Equal(rows.Count(r => r.Name == "node"), 3, "programs get a row each, even ones an app started");
        Check(rows.Single(r => r.Name == "svchost") is { Kind: ProcessKillerStore.Kind.System, CanQuit: false, Memory: 20 }, "Windows can't be quit");
        var rest = ProcessKillerStore.Rest(3, 200, samples);
        Check(Math.Abs(rest.Cpu - 2) < 0.001 && rest.Memory == 100 && !rest.CanQuit && ProcessKillerStore.Rest(0, 0, samples) is { Cpu: 0, Memory: 0 }, "the rest is what isn't listed");
        var store = new ProcessKillerStore(true);
        Check(store.Glance(Now) is { Value: "142", Unit: "%", Caption: "Google Chrome" } && store.Value(store.Sorted[0]) == "142%", "process killer glance");
        Equal(new ProcessKillerStore(false).Glance(Now).Caption, "measuring", "no number before measuring");
    }

    private void Janitor()
    {
        ProcTree Tree(params Proc[] all) => new(all);
        HashSet<ProcId> Agents(params int[] pids) => [.. pids.Select(p => new ProcId(p, 1000))];
        var seen = JanitorStore.Track([], Tree(P(10, 5), P(11, 10), P(12, 11), P(20, 1)), Agents(10), Now);
        Check(seen.Keys.Select(k => k.Pid).Order().SequenceEqual([11, 12]) && seen.Values.All(s => s.Alone == null), "notes the children of agents");
        Check(JanitorStore.Track(seen, Tree(P(10, 5), P(12, 11)), Agents(10), Now).Values.All(s => s.Alone == null), "its agent still lives");
        var after = JanitorStore.Track(seen, Tree(P(11, 10), P(12, 11), P(20, 1)), [], Now);
        Equal(after.Values.Where(s => s.Alone != null).Select(s => s.Id.Pid), [11], "only what's alone, never strangers");
        Equal(JanitorStore.Track(after, Tree(P(11, 10)), [], Now.AddMinutes(1)).Values.Single().Alone, Now, "remembers since when");
        Equal(JanitorStore.Track(seen, Tree(P(12, 1, start: 99)), [], Now).Count, 0, "a reused id is a stranger");
        Check(JanitorStore.Track(seen, Tree(P(10, 1, start: 5000), P(11, 10)), [], Now)[new(11, 1000)].Alone != null, "an agent's id taken by a stranger counts as gone");
        var nested = JanitorStore.Track([], Tree(P(10, 5), P(30, 10), P(31, 30)), Agents(10, 30), Now);
        Equal(JanitorStore.Track(nested, Tree(P(10, 5), P(31, 30)), Agents(10), Now)[new(31, 1000)].Alone, null, "the outer agent still lives");
        Check(JanitorStore.IsShared("ssh-agent") && JanitorStore.IsShared("com.docker.backend") && !JanitorStore.IsShared("node"), "shared tools");
        Check(JanitorStore.IsService("postgres") && JanitorStore.IsService("Redis-Server") && !JanitorStore.IsService("vite"), "services are left alone");
        var s = TimeSpan.FromSeconds(1);
        Check(JanitorStore.IsBusy(9 * s, Now.AddSeconds(-100), (5 * s, Now.AddSeconds(-10)), Now) && !JanitorStore.IsBusy(9 * s, Now.AddSeconds(-100), (8.9 * s, Now.AddSeconds(-10)), Now) && !JanitorStore.IsBusy(9 * s, Now.AddSeconds(-100), null, Now), "busy ones too");
        Check(new JanitorStore(true).Glance(Now) is { Value: "3" } && new JanitorStore(false).Glance(Now).Caption == "looking", "janitor glance");
    }

    private void Awake()
    {
        KeepAwakeStore.Why D(KeepAwakeStore.Mode m, int working = 0, double? minutes = null, double? battery = null) => KeepAwakeStore.Decide(m, working, minutes is { } x ? Now.AddMinutes(x) : null, Now, battery);
        Equal(D(KeepAwakeStore.Mode.Agents, 2), KeepAwakeStore.Why.Working, "awake while working");
        Equal(D(KeepAwakeStore.Mode.Agents), KeepAwakeStore.Why.NoAgents, "lets go when they're done");
        Check(D(KeepAwakeStore.Mode.Agents, 1, battery: 0.14) == KeepAwakeStore.Why.LowBattery && D(KeepAwakeStore.Mode.OneHour, minutes: 5, battery: 0.1) == KeepAwakeStore.Why.LowBattery, "lets go on a low battery");
        Check(D(KeepAwakeStore.Mode.OneHour, minutes: 5, battery: 0.5) == KeepAwakeStore.Why.Timed && D(KeepAwakeStore.Mode.OneHour, minutes: -1) == KeepAwakeStore.Why.Off && D(KeepAwakeStore.Mode.TwoHours) == KeepAwakeStore.Why.Off, "the timer");
        var store = new KeepAwakeStore(true);
        Check(store is { Awake: true, Headline: "Awake", Detail: "2 agents are working" } && !new KeepAwakeStore(false).Awake, "keep-awake words");
    }

    private void Servers()
    {
        var list = McpHealthStore.Parse("""
            Checking MCP server health…

            github: https://x.example/mcp (HTTP) - ✔ Connected
            claude.ai Mail: https://y.example - ! Needs authentication
            plugin:docs:search: npx -y tool - with - dashes - ✘ Failed to connect - HTTP 500: gone
            team: npx thing - ⏸ Pending approval (run `claude` here and approve when asked)
            local: ./run - - Not checked (folder not trusted; run `claude` here)
            empty: - Not configured
            old: x - ⊘ Disabled for this project (re-enable via /mcp)
            """);
        Equal(list?.Select(s => s.Name), ["empty", "search", "Mail", "team", "local", "old", "github"], "servers in order");
        Equal(list?.Select(s => s.State), [McpHealthStore.ServerState.Failed, McpHealthStore.ServerState.Failed, McpHealthStore.ServerState.SignIn, McpHealthStore.ServerState.Pending, McpHealthStore.ServerState.Unknown, McpHealthStore.ServerState.Off, McpHealthStore.ServerState.Connected], "their states");
        Equal(McpHealthStore.Parse("No MCP servers configured. Use `claude mcp add` to add a server.")?.Count, 0, "no servers");
        Check(McpHealthStore.Parse("Error: something broke") == null && McpHealthStore.Parse("") == null, "nonsense isn't healthy");
        var store = new McpHealthStore(true);
        Check(store.Glance(DateTime.UtcNow) is { Value: "5/7", Caption: "2 need a look", Alert: true } && store.Footer(DateTime.UtcNow) == "5 connected, 4m ago", "server words");
        string Said(double ago, string? problem = null) { store.Pose([new("docs", McpHealthStore.ServerState.Connected)], Now.AddSeconds(-ago), problem); return store.Glance(Now).Caption; }
        Equal((Said(60), Said(7300), Said(7300, "Couldn't check")), ("tools connected", "connected 2h ago", "couldn't check, 2h old"), "old answers say so");
        Equal(new McpHealthStore(false).Glance(Now).Caption, "not checked yet", "never says fine before checking");
    }

    private void Shelf()
    {
        Equal(PromptShelfStore.Front("---\r\nname: \"my-skill\"\r\ndescription: >-\r\n  Two\r\n  lines\r\nuser-invocable: False\r\n---\r\ndescription: body"), new("my-skill", "Two lines", true), "the top of a skill file");
        Equal(PromptShelfStore.Front("Just text\nname: x"), new(), "a file without one");
        Equal(PromptShelfStore.Front("---\n\nname: x"), new("x"), "an open one");
        var (commands, skills) = (Path.Combine(_dir, "commands"), Path.Combine(_dir, "skills"));
        Put("commands/deploy.md", "\uFEFF---\ndescription: Ship: now\n---\n");
        Put("commands/web/check.md", "Check");
        Put("skills/folder-name/SKILL.md", "---\ndescription: d\n---\n");
        Put("skills/hidden/SKILL.md", "---\nuser-invocable: no\n---\n");
        Equal(PromptShelfStore.Commands(commands).Select(e => $"{e.Name}|{e.Detail}"), ["/deploy|Ship: now", "/web:check|"], "commands");
        Equal(PromptShelfStore.Skills(skills, PromptShelfStore.Kind.Skill).Select(e => e.Text), ["/folder-name "], "Claude skills");
        Equal(PromptShelfStore.Skills(skills, PromptShelfStore.Kind.CodexSkill).Select(e => e.Text), ["$folder-name "], "Codex skills");
        Equal(PromptShelfStore.Commands(Path.Combine(_dir, "none")).Count, 0, "no commands");

        var store = new PromptShelfStore(false);
        store.Put(null, "", "  Explain this\nfile ");
        store.Put(null, "Review", "Bugs only");
        store.Put(null, "Blank", " \n");
        Equal(store.Entries.Select(e => $"{e.Name}|{e.Detail}|{e.Text}"), ["Explain this||Explain this\nfile", "Review|Bugs only|Bugs only"], "own prompts");
        store.TogglePin(store.Entries[1]);
        store.Put(store.Own[0].Id, "Explain", store.Own[0].Text);
        Equal(new PromptShelfStore(false).Entries.Select(e => e.Name), ["Review", "Explain"], "pinned first, and kept");
        store.Query = "bugs yours";
        Equal(store.Shown.Select(e => e.Name), ["Review"], "searches the text of own prompts");
        store.Delete(store.Own[1]);
        Check(store.Pinned.Count == 0 && store.Entries.Count == 1, "deleting takes the pin along");
    }

    // ---- The hook

    private void Editing()
    {
        const string command = "powershell -File \"C:/x y/a.ps1\"";
        static byte[] B(string s) => Encoding.UTF8.GetBytes(s);
        var other = """{"hooks": [{"type": "command", "command": "mine"}]}""";
        foreach (var (what, text) in new[]
        {
            ("empty object", "{}"), ("empty with space", "{ \n }\n"), ("other settings", "{\n  \"model\": \"opus\",\n  \"n\": 1.50e2\n}\n"), ("tabs", "{\n\t\"a\": {\"b\": [1, 2]}\n}"), ("other events", "{\"hooks\": {\"Stop\": [" + other + "]}, \"z\": 1}"),
            ("other handlers", "{\"hooks\": {\"PermissionRequest\": [" + other + "]}}"), ("empty hooks", "{\"hooks\": {}}"), ("empty event", "{\"hooks\": {\"PermissionRequest\": [ ]}}"), ("Windows line ends", "{\r\n  \"model\": \"opus\"\r\n}\r\n"),
            ("empty with Windows line ends", "{\r\n}\r\n"), ("a mark in front", "\uFEFF{\n  \"a\": \"\\u00e9 \\\" ]}\"\n}"), ("one line", "{\"a\":[]}"),
        })
        {
            var r = HookEdit.Install(B(text), command);
            Check(r is { } x && HookEdit.Contains(x.Text, command) && !HookEdit.Contains(B(text), command), "adds the hook: " + what);
            if (r is not { } ok) continue;
            Check(HookEdit.Uninstall(ok.Text, command, ok.Added)!.AsSpan().SequenceEqual(B(text)), "taking it out restores every byte: " + what);
            Check(HookEdit.Install(ok.Text, command) is { } again && again.Text.AsSpan().SequenceEqual(ok.Text), "adding twice changes nothing: " + what);
            var e = J.Parse(Cli.WithoutMark(ok.Text)).Get("hooks", "PermissionRequest").Items.Last().Get("hooks").At(0);
            Check(e.Get("command").Str == command && e.Get("type").Str == "command" && e.Get("onFailure").Str == "continue" && e.Get("timeout").Int == HookEdit.HookTimeout, "the entry reads right: " + what);
            Check(!text.Contains("\r\n") || !Encoding.UTF8.GetString(ok.Text).Replace("\r\n", "").Contains('\n'), "keeps the line ends: " + what);
        }
        Check(HookEdit.Install(B(" \n"), command) is { Added: HookEdit.Added.Hooks }, "a blank file");
        foreach (var bad in new[] { "[]", "{", "{\"a\": 1,}", "{ // note\n}", "{\"hooks\": []}", "{\"hooks\": {\"PermissionRequest\": {}}}", "{\"hooks\": {}, \"hooks\": {}}", "{\"hooks\": {\"PermissionRequest\": [], \"PermissionRequest\": []}}", "nonsense", "{} {}", "null" })
            Check(HookEdit.Install(B(bad), command) == null, "leaves alone: " + bad);

        // Something added beside it later stays.
        var both = Encoding.UTF8.GetString(HookEdit.Install(B("{}"), command)!.Value.Text);
        var at = both.IndexOf("\"PermissionRequest\": [", StringComparison.Ordinal) + "\"PermissionRequest\": [".Length;
        var kept = Encoding.UTF8.GetString(HookEdit.Uninstall(B(both[..at] + other + "," + both[at..]), command, HookEdit.Added.Hooks)!);
        Check(!kept.Contains("a.ps1") && J.Parse(kept).Get("hooks", "PermissionRequest").Items.Count() == 1, "a neighbour stays");
        var twice = J.Parse(HookEdit.Uninstall(B("{\"hooks\":{\"PermissionRequest\":[{\"hooks\":[{\"command\":" + System.Text.Json.JsonSerializer.Serialize(command) + "},{\"command\":\"b\"}]}]}}"), command, HookEdit.Added.Hooks)!);
        Equal(twice.Get("hooks", "PermissionRequest").At(0).Get("hooks").Items.Select(h => h.Get("command").Str), ["b"], "a neighbour in the same group stays");
        Check(HookEdit.Preview(command).StartsWith("{\n  \"hooks\": {\n    \"PermissionRequest\": [") && HookEdit.Uninstall(B("{"), command, HookEdit.Added.Entry) == null, "preview, and broken text on the way out");
    }

    private void Installing()
    {
        Equal(AgentHook.CommandFor(@"C:\Users\Zoë B\AppData\Local\GlassWidgets\agent-permission.ps1"), "powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"C:/Users/Zoë B/AppData/Local/GlassWidgets/agent-permission.ps1\"", "the hook's command");
        Equal(AgentHook.CommandFor(@"C:\Users\a$b\x.ps1")?[^21..], " 'C:/Users/a$b/x.ps1'", "a dollar sign isn't a variable");
        Check(AgentHook.CommandFor(@"C:\Users\a$b'c\x.ps1") == null && AgentHook.CommandFor("C:\\a\u201Db\\x.ps1") == null && AgentHook.CommandFor(@"\\server\x.ps1") == null, "a path that can't be quoted safely");
        Check(AgentHook.Source.All(c => c < 128) && AgentHook.Allow.IndexOf('\'') < 0 && AgentHook.Deny.IndexOf('\'') < 0, "the script is plain ASCII");
        Check(J.Parse(AgentHook.Allow).Get("hookSpecificOutput", "decision", "behavior").Str == "allow" && J.Parse(AgentHook.Deny).Get("hookSpecificOutput", "decision", "behavior").Str == "deny", "what it prints");
        Equal(AgentHook.Source.Split('\n').Count(l => l.Contains("[Console]::Out.Write")), 2, "nothing else is printed");

        var (file, script) = (Put("cfg/settings.json", "{\n  \"a\": 1\n}\n"), Path.Combine(_dir, "s", "agent-permission.ps1"));
        var command = AgentHook.CommandFor(script)!;
        var r = AgentHook.Install(file, script);
        Check(r is { Failed: null, Backup: not null, Added: HookEdit.Added.Hooks } && AgentHook.IsInstalled(file, command) && File.Exists(script), "installs");
        Equal(File.ReadAllText(Path.Combine(_dir, "cfg", r.Backup ?? "none")), "{\n  \"a\": 1\n}\n", "with a backup");
        Check(AgentHook.Install(file, script) is { Failed: null, Backup: null }, "a second time changes nothing");
        Check(AgentHook.Uninstall(r.Added, file, script).Failed == null && File.ReadAllText(file) == "{\n  \"a\": 1\n}\n" && !File.Exists(script), "uninstalls");
        Put("cfg/settings.json", "{ // mine\n}");
        Check(AgentHook.Install(file, script).Failed == AgentHook.Failure.NotValid && File.ReadAllText(file) == "{ // mine\n}", "leaves a file it can't read well alone");
        var fresh = Path.Combine(_dir, "new", "settings.json");
        Check(AgentHook.Install(fresh, script) is { Failed: null, Backup: null } && AgentHook.IsInstalled(fresh, command), "makes the file when there's none");
        File.Delete(fresh);
        Check(AgentHook.Install(fresh, script) is { Failed: null, Backup: null } && AgentHook.IsInstalled(fresh, command), "also in a folder that's already there");
        var link = Path.Combine(_dir, "cfg", "linked.json");
        try { File.CreateSymbolicLink(link, fresh); } catch (IOException) { link = null; }   // Windows needs a setting for links
        if (link != null) Check(AgentHook.Uninstall(HookEdit.Added.Hooks, link, script).Failed == null && new FileInfo(link).LinkTarget != null && !AgentHook.IsInstalled(fresh, command), "writes through a link");
        Equal(Directory.GetFiles(_dir, "*.tmp", SearchOption.AllDirectories).Length, 0, "leaves nothing behind");
    }

    private static byte[] Request(string tool = "Bash", string input = """{"command":"npm test","description":"Run the tests"}""", string more = "") =>
        Encoding.UTF8.GetBytes($$$"""{"hook_event_name":"PermissionRequest","session_id":"s1","cwd":"C:\\code\\shop","tool_name":"{{{tool}}}","tool_input":{{{input}}}{{{more}}}}""");

    private void Asking()
    {
        var ask = AgentAsk.From("i", Request(more: """,  "transcript_path":"C:\\l\\s1.jsonl" """), Now)!;
        Check(ask is { Title: "Run a command", Folder: "shop", Session: "s1", Brief: "npm test", Full: "npm test\ndescription: Run the tests", Log: @"C:\l\s1.jsonl" }, "a command");
        Check(AgentAsk.From("i", Request("PowerShell"), Now) is { Title: "Run a command", Brief: "npm test" }, "a PowerShell command");
        Check(AgentAsk.From("i", Request("mcp__github__create_issue", """{"title":"x","n":[1]}"""), Now) is { Title: "Use github: create_issue" } mcp && mcp.Full == "n:\n[\n  1\n]\ntitle: x", "a tool server");
        Equal(AgentAsk.From("i", Request("Edit", """{"new_string":"b\r\nc","old_string":"a","file_path":"C:\\x.ts"}"""), Now)?.Full, "file_path: C:\\x.ts\nold_string: a\nnew_string:\nb\nc", "a fixed order");
        Check(AgentAsk.From("i", Request("Read", "{}"), Now)?.Full == "No details were given.", "no details");
        Check(AgentAsk.From("i", Request("AskUserQuestion", "{}"), Now) == null && AgentAsk.From("i", Request("ExitPlanMode", "{}"), Now) == null && AgentAsk.From("i", "{}"u8, Now) == null && AgentAsk.From("i", "junk"u8, Now) == null, "what isn't a yes or no");
        Check(AgentAsk.From("i", Request(input: """{"command":"a\ud800b"}"""), Now) == null, "broken text is left to Claude Code");
        Check(AgentAsk.From("i", Request(more: ""","transcript_path":"/l/s1.jsonl","agent_id":"../x" """), Now)?.Log == null, "an odd agent id names no file");

        Equal(AgentAsk.Visible("rm\u202E\u200B x\u00A0y\tz\u0007"), "rm‹U+202E›‹U+200B› x‹U+A0›y\tz‹U+7›", "hidden characters show");
        Equal(AgentAsk.Visible("a\rb\r\nc\r"), "a‹U+D›b\nc‹U+D›", "a lone return shows");
        Equal(AgentAsk.Visible("❤️ ok x\uFE0F \U0001F600"), "❤️ ok x‹U+FE0F› \U0001F600", "emoji stay, other joiners show");
        Equal(AgentAsk.Visible("\uE000\u3164\U000E0041é漢"), "‹U+E000›‹U+3164›‹U+E0041›é漢", "invisible letters show");

        string Call(string command) => $$$"""{"message":{"content":[{"type":"tool_use","id":"t1","name":"Bash","input":{"description":"Run the tests","command":"{{{command}}}"}}]}}""";
        string Result(string at, string id = "t1") => $$$"""{"timestamp":"{{{at}}}","message":{"content":[{"type":"tool_result","tool_use_id":"{{{id}}}"}]}}""";
        Check(ask.AnsweredIn(Lines(Call("npm test"), Result("2026-12-27T15:00:05Z"))), "answered in Claude Code");
        Check(!ask.AnsweredIn(Lines(Call("npm test"), Result("2026-12-27T14:59:00Z"))), "an earlier run of the same command doesn't count");
        Check(!ask.AnsweredIn(Lines(Call("npm run x"), Result("2026-12-27T15:00:05Z"))) && !ask.AnsweredIn(Lines(Call("npm test"), "junk")), "another command, or no answer yet");
    }

    /// <summary>What the hook script does, without PowerShell: puts a question in the folder.</summary>
    private static string Knock(string folder, byte[] request, string? word = null)
    {
        var id = Guid.NewGuid().ToString("N");
        word ??= File.ReadAllText(Path.Combine(folder, "alive")).Split(' ')[3].Trim();
        File.WriteAllText(Path.Combine(folder, id + ".wait"), "");
        File.WriteAllBytes(Path.Combine(folder, id + ".tmp"), [.. Encoding.ASCII.GetBytes($"1 {id} {word}\n"), .. request]);
        File.Move(Path.Combine(folder, id + ".tmp"), Path.Combine(folder, id + ".ask"));
        return id;
    }

    private void Box()
    {
        var folder = Path.Combine(_dir, "box");
        var box = new ApprovalBox(folder);
        Equal(box.Take().Count, 0, "closed boxes take nothing");
        Check(box.Open(), "opens");
        var note = File.ReadAllText(Path.Combine(folder, "alive"));
        Check(System.Text.RegularExpressions.Regex.IsMatch(note, @"\A1 [0-9]{1,10} [0-9]{1,20} [0-9a-f]{32}\n\z") && note.Split(' ')[1] == $"{Environment.ProcessId}", "says which app is there");
        var id = Knock(folder, Request());
        Check(box.Take() is [var one] && one.Id == id && one.Request.AsSpan().SequenceEqual(Request()) && File.Exists(Path.Combine(folder, id + ".seen")), "takes a question");
        Equal(box.Take().Count, 0, "only once");
        Check(!box.Answer(Guid.NewGuid().ToString("N"), ApprovalBox.Reply.Allow), "no answer to a question nobody asked");
        Check(box.Answer(id, ApprovalBox.Reply.Allow), "answers");
        Equal(File.ReadAllText(Path.Combine(folder, id + ".answer")), $"1 {id} {note.Split(' ')[3].Trim()} allow\n", "the answer names its question");
        Check(!box.Answer(id, ApprovalBox.Reply.Deny), "one answer each");
        var stranger = Knock(folder, Request(), new string('0', 32));
        Check(box.Take().Count == 0 && !File.Exists(Path.Combine(folder, stranger + ".ask")), "a question for another run is dropped");
        var left = Knock(folder, Request());
        box.Take();
        File.Delete(Path.Combine(folder, left + ".wait"));
        Check(!box.Answer(left, ApprovalBox.Reply.Allow) && !File.Exists(Path.Combine(folder, left + ".answer")), "nobody waits, nothing is written");
        box.Close();
        Check(!File.Exists(Path.Combine(folder, "alive")), "closing takes the note away");
        Check(box.Open() && File.ReadAllText(Path.Combine(folder, "alive")) != note && Directory.GetFiles(folder).Length == 1, "opening again clears the folder and picks a new word");
        box.Sweep();
        Check(File.Exists(Path.Combine(folder, "alive")), "sweeping keeps the note");
        box.Close();
    }

    private async Task Inbox()
    {
        Equal(new ApprovalInboxStore(false).Glance(Now).Caption, "looking for agents", "never says nothing before looking");
        var sample = new ApprovalInboxStore(true);
        Check(sample.Glance(Now) is { Value: "1", Caption: "storefront needs you", Alert: true } && sample.Current?.Brief == "npm run build && npx vercel deploy --prebuilt", "inbox sample");

        // The whole way, in this test's own data folder: installed, a question, an answer.
        var isOn = AppHost.IsOn;
        AppHost.IsOn = k => k == "approvalInbox" || isOn(k);
        var folder = AppPaths.File("approvals");
        try
        {
            var store = new ApprovalInboxStore(false);
            store.Install();
            Check(await Until(5, () => store.Installed && !store.Changing), "turns on");
            store.Start();
            Check(await Until(5, () => File.Exists(Path.Combine(folder, "alive"))), "takes questions");
            var (first, second, none) = (Knock(folder, Request()), "", Knock(folder, Request("ExitPlanMode", "{}")));
            Check(await Until(5, () => store.Asks.Count == 1) && store.Shown == first, "a question arrives");
            Check(await Until(5, () => File.Exists(Path.Combine(folder, none + ".answer"))) && File.ReadAllText(Path.Combine(folder, none + ".answer")).EndsWith(" none\n"), "one it can't ask goes back at once");
            second = Knock(folder, Request("Read", """{"file_path":"C:\\a"}"""));
            Check(await Until(5, () => store.Asks.Count == 2) && store.Shown == first, "the one on show stays");
            store.ShowNext();
            Equal(store.Shown, second, "next");
            store.Answer(second, ApprovalBox.Reply.Deny);
            Check(await Until(5, () => File.Exists(Path.Combine(folder, second + ".answer"))) && File.ReadAllText(Path.Combine(folder, second + ".answer")).EndsWith(" deny\n") && store.Asks.Count == 1, "no");
            File.Delete(Path.Combine(folder, first + ".wait"));
            Check(await Until(5, () => store.Asks.Count == 0) && !File.Exists(Path.Combine(folder, first + ".answer")), "a question nobody waits for goes away");
            var last = Knock(folder, Request());
            Check(await Until(5, () => store.Asks.Count == 1), "another one");
            AppHost.IsOn = isOn;
            store.UpdateActive();
            Check(await Until(5, () => !File.Exists(Path.Combine(folder, "alive"))) && store.Asks.Count == 0 && File.ReadAllText(Path.Combine(folder, last + ".answer")).EndsWith(" none\n"), "turned off, Claude Code asks itself");
            store.Uninstall();
            Check(await Until(5, () => !store.Installed && !store.Changing) && store.Problem == null, "turns off");
        }
        finally { AppHost.IsOn = isOn; }
    }

    // ---- The queue

    private async Task Queue()
    {
        static PromptQueueStore.Outcome Out(int status, string output, string error = "") => PromptQueueStore.OutcomeOf(status, output, error);
        Equal(Out(0, """{"type":"result","subtype":"success","is_error":false,"result":"All good.\nMore","session_id":"s1","permission_denials":[{}]}"""), new(true, "All good.", 1, "s1"), "an answer");
        Check(!Out(0, """{"type":"result","subtype":"success","is_error":true,"result":"Limit reached"}""").Ok && !Out(0, """{"type":"result","subtype":"error_max_turns","is_error":false}""").Ok, "errors that look like answers");
        Equal(Out(0, """[{"type":"system"},{"type":"result","subtype":"success","result":"Hi"}]""").Line, "Hi", "a list");
        Equal(Out(0, """{"type":"result","subtype":"success","result":"cut \ud83d","session_id":"s1"}"""), new(true, "Done", 0, "s1"), "half an emoji doesn't lose the answer");
        Equal(Out(0, ""), new(false, "No answer came back"), "no answer");
        Equal(Out(1, "", "Error: bad\n").Line, "Error: bad", "an error");
        Equal(PromptQueueStore.Arguments(null), ["-p", "--output-format", "json"], "arguments");

        var a = PromptQueueStore.Item.New("a", _dir);
        var b = PromptQueueStore.Item.New("b", _dir) with { State = PromptQueueStore.ItemState.Running, Child = new(5, 1) };
        var c = PromptQueueStore.Item.New("\n c\nd", _dir);
        Equal(PromptQueueStore.Moved([a, b, c], c.Id, -1).Select(i => i.Line), ["c", "b", "a"], "moving skips the running one");
        Equal(PromptQueueStore.Moved([a, b, c], c.Id, 1), [a, b, c], "the end is the end");
        Check(PromptQueueStore.AfterRelaunch([a, b], _ => false)[1] is { State: PromptQueueStore.ItemState.Failed, Child: null } && PromptQueueStore.AfterRelaunch([b], p => p.Pid == 5)[0] == b, "after a relaunch");

        // The whole queue, with a stand-in for Claude Code.
        var trust = Path.Combine(_dir, "queue-trust.json");
        List<string> ran = [];
        TaskCompletionSource<Shell.Output?>? slow = null;
        Task<Shell.Output?> Run(string tool, string[] arguments, string folder, string prompt)
        {
            lock (ran) ran.Add(prompt);
            if (prompt == "slow") return (slow = new()).Task;
            return Task.FromResult<Shell.Output?>(prompt == "bad" ? new(1, "", "Error: no luck") : new(0, $$$"""{"type":"result","subtype":"success","result":"{{{prompt}}}!","session_id":"s","permission_denials":[{{{(prompt == "skips" ? "{}" : "")}}}]}""", ""));
        }
        var q = new PromptQueueStore(false, Run, "claude", trust);
        q.PickFolder(_dir);
        Check(await Until(5, () => q.Untrusted == _dir), "says so when a folder isn't trusted");
        foreach (var p in new[] { "one", "--two", "bad", "slow" }) q.Add(p);
        await Task.Delay(100);
        Check(q.Items.Count == 4 && q.Items.All(i => i.State == PromptQueueStore.ItemState.Waiting) && ran.Count == 0, "waits for Start");
        q.Begin();
        Check(await Until(5, () => !q.Going && q.Running == null) && q.Untrusted == _dir && ran.Count == 0, "doesn't start there");
        File.WriteAllText(trust, System.Text.Json.JsonSerializer.Serialize(new { projects = new Dictionary<string, object> { [new DirectoryInfo(_dir).FullName] = new { hasTrustDialogAccepted = true } } }));
        q.Begin();
        Check(await Until(5, () => !q.Going && q.Running == null && q.Finished.Count == 3) && q.Items.Select(i => i.State).SequenceEqual([PromptQueueStore.ItemState.Done, PromptQueueStore.ItemState.Done, PromptQueueStore.ItemState.Failed, PromptQueueStore.ItemState.Waiting]), "one at a time, and stops at a failure");
        Check(q.Items[1].Result == "two!" && q.Items[2].Result == "Error: no luck" && ran.SequenceEqual(["one", "--two", "bad"]) && q.Problem == "Stopped: a prompt failed" && q.Glance(Now).Caption == "a prompt failed", "says what happened");
        Equal(q.Listed.Select(i => i.Line).First(), "bad", "what needs the person comes first");
        q.Begin();
        Check(await Until(5, () => slow != null) && q.Running?.Line == "slow", "goes on after a failure");
        q.Pause();
        Check(q.Running != null && !q.Going, "a pause lets the running one go on");
        q.Resume();
        Check(q.Going, "a pause can be taken back");
        q.StopNow();
        slow!.SetResult(new(-1, "", ""));
        Check(await Until(5, () => q.Running == null) && q.Items[^1].Result == "You stopped it" && !q.Going, "stopped");
        foreach (var p in new[] { "skips", "after" }) q.Add(p);
        q.Begin();
        Check(await Until(5, () => !q.Going && q.Running == null) && q.Items[^2].State == PromptQueueStore.ItemState.NeedsOk && q.Items[^1].State == PromptQueueStore.ItemState.Waiting && q.Problem == "A step needs your OK", "stops when a step was skipped");
        q.Retry(q.Items.First(i => i.Line == "bad"));
        Equal(q.Waiting.Select(i => i.Line), ["bad", "after"], "a second try goes to the front");
        Equal(new PromptQueueStore(false, Run, "claude", trust).Items.Count, q.Items.Count, "the queue is kept");
        q.ClearFinished();
        Equal(q.Items.Count, 2, "finished ones can be cleared");
        q.Begin();
        q.StopNow();
        Check(await Until(5, () => q.Running == null) && !q.Stopping, "stopping one that hasn't started yet doesn't wait for the next");
    }

    /// <summary>A PC of made-up processes, which notes what was done to it.</summary>
    private sealed class FakePc : IPc
    {
        public List<Proc> All = [];
        public Dictionary<int, string> Lines = [];
        public HashSet<int> Visible = [];
        public List<string> Done = [];
        public double? Power;
        public bool Refuses;

        private bool Take(ProcId id, string what) { lock (All) { Done.Add($"{what} {id.Pid}"); return All.RemoveAll(p => p.Id == id) > 0; } }
        public IReadOnlyList<Proc> Processes() { lock (All) return [.. All]; }
        public string CommandLine(ProcId id) => Lines.GetValueOrDefault(id.Pid, "");
        public bool IsAlive(ProcId id) { lock (All) return All.Any(p => p.Id == id); }
        public (HashSet<int> Visible, HashSet<int> Any) WindowOwners() => (Visible, Visible);
        public bool AskToClose(ProcId id, string path) => Take(id, "ask");
        public bool End(ProcId id, string path) => Take(id, "end");
        public bool EndTree(ProcId id) => Take(id, "tree");
        public bool Focus(ProcId id) => true;
        public string? AppName(string path) => null;
        public (TimeSpan, long, long)? Whole() => (TimeSpan.FromSeconds(1), 1000, 4000);
        public double? Battery() => Power;
        public bool StayAwake(bool on) { Done.Add(on ? "awake" : "sleep"); return !Refuses; }
        public bool Terminal(string folder, params string[] command) => true;
    }

    /// <summary>What the widgets do to processes and to sleep, on a made-up PC.</summary>
    private async Task Touching()
    {
        var (real, isOn) = (Pc.Now, AppHost.IsOn);
        var pc = new FakePc();
        Pc.Now = pc;
        AppHost.IsOn = k => k is "agentKeepAwake" || isOn(k);
        try
        {
            var awake = new KeepAwakeStore(false);
            awake.Start();
            awake.Set(KeepAwakeStore.Mode.OneHour);
            Check(await Until(5, () => awake.Reason == KeepAwakeStore.Why.Timed) && pc.Done.SequenceEqual(["awake"]), "holds the PC awake once");
            Equal(new KeepAwakeStore(false).Chosen, KeepAwakeStore.Mode.OneHour, "and still does after a restart");
            pc.Power = 0.1;
            awake.RefreshNow();
            Check(await Until(5, () => awake.Reason == KeepAwakeStore.Why.LowBattery) && pc.Done[^1] == "sleep", "lets go on a low battery");
            pc.Power = null;
            awake.RefreshNow();
            Check(await Until(5, () => awake.Awake), "holds again on power");
            AppHost.IsOn = isOn;
            awake.UpdateActive();
            Check(await Until(5, () => pc.Done[^1] == "sleep"), "lets go when the widget is turned off");
            pc.Refuses = true;
            AppHost.IsOn = k => k is "agentKeepAwake" || isOn(k);
            awake.UpdateActive();
            awake.RefreshNow();
            Check(await Until(5, () => awake.Headline == "Didn't work"), "says so when Windows refuses");
            awake.Set(KeepAwakeStore.Mode.Off);

            // An agent, its dev server, and somebody else's program.
            var long_ago = DateTime.UtcNow.AddMinutes(-5).ToFileTimeUtc();
            Proc agent = P(500, 1, "claude", @"C:\a\claude.exe", long_ago), server = P(501, 500, start: long_ago + 9), database = P(502, 500, "postgres", @"C:\pg\postgres.exe", long_ago + 9), other = P(503, 1, start: long_ago);
            (pc.All, pc.Done) = ([agent, server, database, other], []);
            pc.Lines[500] = "claude";
            var janitor = new JanitorStore(false);
            await janitor.Refresh();
            Check(janitor.Looked && janitor.Leftovers.Count == 0, "nothing is left over while the agent runs");
            pc.All = [server, database, other];
            await janitor.Refresh();
            Equal(janitor.Leftovers.Count, 0, "not at once, it may be closing");
            // Found alone a while ago, and this app was restarted since.
            Prefs.Set("feature.agentJanitor.seen", new List<JanitorStore.Seen> { new(server.Id, [agent.Id], DateTime.UtcNow.AddMinutes(-1)), new(database.Id, [agent.Id], DateTime.UtcNow.AddMinutes(-1)) });
            janitor = new JanitorStore(false);
            await janitor.Refresh();
            Check(janitor.Leftovers.Select(l => l.Why ?? l.Name).SequenceEqual(["node", "service"]), "finds what was left, and leaves services");
            var list = janitor.Leftovers.ToList();
            janitor.CleanUp([list[0] with { Path = @"C:\elsewhere.exe" }]);
            Check(await Until(8, () => !janitor.Cleaning) && pc.Done.Count == 0, "never ends one that isn't the same program");
            janitor.CleanUp([list[0]]);
            Check(await Until(8, () => !janitor.Cleaning) && pc.Done.SequenceEqual(["end 501"]) && janitor.Note == null, "ends exactly that one");

            // Quitting: an app is asked, another program ended, and a changed one left alone.
            (pc.All, pc.Done, pc.Visible) = ([P(600, 1, "Paint", @"C:\p\Paint.exe"), P(601, 1)], [], [600]);
            var killer = new ProcessKillerStore(false);
            await killer.Refresh();
            var (app, tool) = (killer.Rows.First(r => r.Name == "Paint"), killer.Rows.First(r => r.Name == "node"));
            killer.Quit(tool with { Path = @"C:\other\node.exe" });
            Check(await Until(5, () => killer.Note == "node already changed") && pc.Done.Count == 0, "a changed program is left alone");
            killer.Quit(app);
            killer.Quit(tool);
            Check(await Until(5, () => pc.Done.Count == 2) && pc.Done.Order(StringComparer.Ordinal).SequenceEqual(["ask 600", "end 601"]), "apps are asked, programs ended");
            Check(killer.Rows.Any(r => r.Kind == ProcessKillerStore.Kind.Rest), "and the rest is added up");

            // Stopping the queue's prompt ends the process this app started for it.
            var me = P(Environment.ProcessId, 1, "GlassWidgets", @"C:\g\GlassWidgets.exe");
            TaskCompletionSource<Shell.Output?> run = new();
            var trust = Path.Combine(_dir, "queue-trust.json");
            var queue = new PromptQueueStore(false, (_, _, _, _) =>
            {
                lock (pc.All) pc.All.Add(P(701, me.Id.Pid, "claude", @"C:\a\claude.exe", DateTime.UtcNow.ToFileTimeUtc()));
                return run.Task;
            }, "claude", trust);
            (pc.All, pc.Done) = ([me], []);
            pc.Lines[701] = "claude -p --output-format json";
            queue.ClearFinished();
            foreach (var i in queue.Items) queue.Remove(i);
            queue.PickFolder(_dir);
            queue.Add("work");
            queue.Begin();
            Check(await Until(5, () => queue.Running?.Child?.Pid == 701) && !queue.Outside, "knows the process it started");
            queue.StopNow();
            Check(await Until(5, () => pc.Done.Contains("tree 701")), "stops it");
            run.SetResult(new(-1, "", ""));
            Check(await Until(5, () => queue.Finished.Count == 1) && queue.Items[0].Result == "You stopped it", "and says so");
        }
        finally { (Pc.Now, AppHost.IsOn) = (real, isOn); }
    }

    /// <summary>The real script against a real folder. Only where Windows PowerShell is.</summary>
    private async Task Script()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateDirectory(Path.Combine(_dir, "hook dir")).FullName;
        var script = Path.Combine(root, "agent-permission.ps1");
        Check(AgentHook.WriteScript(script), "writes the script");
        var box = new ApprovalBox(Path.Combine(root, "approvals"));
        async Task<(string Out, string Error, int Status)> Ask(byte[] request, string? entry = null, bool kill = false, Func<Task>? meanwhile = null)
        {
            var info = new System.Diagnostics.ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script.Replace('\\', '/') }) info.ArgumentList.Add(arg);
            info.Environment["CLAUDE_CODE_ENTRYPOINT"] = entry ?? "cli";
            using var p = System.Diagnostics.Process.Start(info)!;
            var (o, e) = (p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync());
            try { await p.StandardInput.BaseStream.WriteAsync(request); p.StandardInput.Close(); } catch (IOException) { }
            if (meanwhile != null) await meanwhile();
            if (kill) p.Kill();
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25));
            return (await o, await e, p.ExitCode);
        }
        Equal(await Ask(Request()), ("", "", 0), "no app: it says nothing");
        box.Open();
        Equal(await Ask(Request(), "sdk-cli"), ("", "", 0), "a script's run isn't held up");
        var text = Request(input: """{"command":"echo é漢 \"x\""}""");
        async Task Reply(ApprovalBox.Reply reply, bool check = false)
        {
            List<(string Id, byte[] Request)> got = [];
            await Until(20, () => (got = box.Take()).Count > 0);
            if (check) Check(got.Count == 1 && got[0].Request.AsSpan().SequenceEqual(text), "every byte of the question arrives");
            if (got.Count > 0) box.Answer(got[0].Id, reply);
        }
        Equal(await Ask(text, meanwhile: () => Reply(ApprovalBox.Reply.Allow, true)), (AgentHook.Allow, "", 0), "yes gets through");
        Equal(await Ask(text, meanwhile: () => Reply(ApprovalBox.Reply.Deny)), (AgentHook.Deny, "", 0), "no gets through");
        Equal(await Ask(text, meanwhile: () => Reply(ApprovalBox.Reply.None)), ("", "", 0), "no decision says nothing");
        var id = "";
        await Ask(text, kill: true, meanwhile: () => Until(20, () => { if (box.Take() is [var one]) id = one.Id; return id != ""; }));
        Check(id != "" && await Until(5, () => !box.IsWaiting(id)), "a stopped script is noticed");
        // It couldn't tidy up after itself, so the app does.
        box.Drop(id);
        Check(Directory.GetFiles(Path.Combine(root, "approvals"), id + ".*").Length == 0, "and what it left is cleared");
        Equal(await Ask(text, meanwhile: async () => { await Until(20, () => box.Take().Count > 0); box.Close(); }), ("", "", 0), "the app going away lets go");
        Equal(Directory.GetFiles(Path.Combine(root, "approvals")).Length, 0, "nothing is left in the folder");
    }
}
