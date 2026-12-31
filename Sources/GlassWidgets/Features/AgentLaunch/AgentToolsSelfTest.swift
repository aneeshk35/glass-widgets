#if DEBUG
import Foundation

/// Checks the launch and upkeep widgets' parsing and safety rules with made-up data, small
/// throwaway files and its own `sleep` processes. Call it on the main thread. Never starts an agent.
enum AgentToolsSelfTest {
    nonisolated(unsafe) private(set) static var checks = 0

    static func run() -> [String] {
        checks = 0
        var failures: [String] = []
        func check(_ what: String, _ ok: Bool) { checks += 1; if !ok { failures.append(what) } }
        let fm = FileManager.default
        let dir = fm.temporaryDirectory.appendingPathComponent("gw-agenttools-\(UUID().uuidString)")
        try? fm.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: dir) }
        func lines(_ s: String...) -> [Data] { s.map { Data($0.utf8) } }

        // Starting agents
        check("one word can't be a command", AgentToolsCLI.argument("purge") == " purge")
        check("a dash can't be an option", AgentToolsCLI.argument("--dangerously-skip-permissions now") == " --dangerously-skip-permissions now")
        check("normal prompt unchanged", AgentToolsCLI.argument(" fix it now\n") == "fix it now")
        check("bypass is turned back to default", AgentToolsCLI.permissionArguments("bypassPermissions") == ["--permission-mode", "default"])
        check("other modes add nothing", AgentToolsCLI.permissionArguments("acceptEdits").isEmpty && AgentToolsCLI.permissionArguments(nil).isEmpty)
        check("background id", AgentToolsCLI.backgroundID("Starting background service…\nbackgrounded · 7c5dcf5d · flaky\n  claude agents") == "7c5dcf5d")
        check("no background id", AgentToolsCLI.backgroundID("done") == nil)
        func settings(_ name: String, _ mode: String) -> URL {
            let url = dir.appendingPathComponent(name)
            try? fm.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try? Data(#"{"permissions":{"defaultMode":"\#(mode)"}}"#.utf8).write(to: url)
            return url
        }
        let me = dir.appendingPathComponent("me"), managed = dir.appendingPathComponent("managed"), project = dir.appendingPathComponent("project")
        func mode(_ folder: String?) -> String? { AgentToolsCLI.claudeMode(in: folder, home: me, managed: managed) }
        check("mode: none set", mode(project.path) == nil)
        _ = settings("me/settings.json", "default")
        check("mode: your own", mode(project.path) == "default" && mode(nil) == "default")
        let shared = settings("project/.claude/settings.json", "acceptEdits")
        check("mode: the project's wins", mode(project.path) == "acceptEdits" && mode(nil) == "default")
        _ = settings("project/.claude/settings.local.json", "bypassPermissions")
        check("mode: a project can't skip checks", mode(project.path) == "acceptEdits")
        try? fm.removeItem(at: shared)
        check("mode: ignored ones fall back to yours", mode(project.path) == "default")
        check("mode: no promise for a folder it can't read", mode(NSHomeDirectory() + "/Documents/gw-not-there") == AgentToolsCLI.unknownMode)
        _ = settings("managed/managed-settings.json", "plan")
        check("mode: the organization's wins", mode(project.path) == "plan")
        check("trust covers what's inside", AgentToolsCLI.isTrusted("/usr/bin", ["/usr"]) && !AgentToolsCLI.isTrusted("/usr", ["/usr/bin"]) && !AgentToolsCLI.isTrusted("/usr/bin", ["/us"]))
        let trust = dir.appendingPathComponent("trust.json")
        try? Data(#"{"projects":{"/a":{"hasTrustDialogAccepted":true},"/b":{"hasTrustDialogAccepted":false},"/c":{}}}"#.utf8).write(to: trust)
        check("trust is read, not assumed", AgentToolsCLI.trustedFolders(trust) == ["/a"] && AgentToolsCLI.trustedFolders(dir.appendingPathComponent("none")).isEmpty)
        func live(_ log: String?, _ site: AISite) -> CodeSession {
            CodeSession(id: "x", site: site, project: "", state: .idle, helpers: 0, inApp: false, lastActivity: Date(), pid: 5, log: log.map { URL(fileURLWithPath: $0) })
        }
        let chat = AgentToolsSession(id: "abc", codex: false, title: "", folder: "", updated: Date())
        let codexChat = AgentToolsSession(id: "01a2ba11-01b2-73b1-ba10-d6e2049f3950", codex: true, title: "", folder: "", updated: Date())
        check("open chats are found by their log", AgentToolsCLI.match(chat, [live(nil, .claude), live("/p/abc.jsonl", .claude)])?.log != nil
              && AgentToolsCLI.match(codexChat, [live("/s/rollout-2026-12-27T17-33-26-01a2ba11-01b2-73b1-ba10-d6e2049f3950.jsonl", .chatgpt)]) != nil
              && AgentToolsCLI.match(chat, [live("/p/other.jsonl", .claude), live("/p/abc.jsonl", .chatgpt)]) == nil)
        let launch = QuickLaunchStore(.fan)
        launch.settle(["/usr/bin", "/usr/lib"])
        launch.settle(["/usr/lib", "/usr/bin"])
        check("the folder stays once it's shown", launch.folder == "/usr/bin")
        check("queue arguments", PromptQueueStore.arguments(mode: nil) == ["-p", "--output-format", "json"])

        // Logs
        let head = AgentToolsIndex.claudeHead(lines(
            #"{"type":"mode","mode":"default"}"#, #"{"type":"user","isMeta":true,"cwd":"/Users/x/a.b","message":{"content":"meta"}}"#,
            #"{"type":"user","cwd":"/Users/x/a.b","message":{"content":"<command-name>/clear</command-name>"}}"#,
            #"{"type":"user","cwd":"/Users/x/a.b","message":{"content":[{"type":"text","text":"<system-reminder>x</system-reminder>"},{"type":"text","text":"\nFix the **login**\nplease"}]}}"#))
        check("claude head folder", head.folder == "/Users/x/a.b")
        check("claude head prompt", head.prompt == "Fix the login")
        let tail = AgentToolsIndex.claudeTail(lines(#"{"type":"custom-title","customTitle":"Old"}"#, #"{"type":"ai-title","aiTitle":"Auto"}"#,
                                                    #"{"type":"custom-title","customTitle":"New"}"#, #"{"type":"user","cwd":"/Users/x/b"}"#))
        check("latest title wins", tail.title == "New" && tail.folder == "/Users/x/b")
        check("folder that matches the log", AgentToolsIndex.resumeFolder(head: "/Users/x/a.b", tail: "/Users/x/b", logFolder: "-Users-x-a-b") == "/Users/x/a.b")
        check("folder after a move", AgentToolsIndex.resumeFolder(head: "/Users/x/a.b", tail: "/Users/x/b", logFolder: "-Users-x-b") == "/Users/x/b")
        let codex = AgentToolsIndex.codexHead(lines(
            #"{"type":"session_meta","payload":{"id":"i1","cwd":"/c","source":"cli"}}"#,
            #"{"type":"event_msg","payload":{"type":"user_message","message":"<environment_context>"}}"#,
            #"{"type":"event_msg","payload":{"type":"item_completed","item":{"type":"UserMessage","content":[{"type":"text","text":"Add dark mode"}]}}}"#))
        check("codex head", codex.id == "i1" && codex.folder == "/c" && codex.prompt == "Add dark mode" && !codex.helper)
        check("codex helper chats are skipped", AgentToolsIndex.codexHead(lines(#"{"type":"session_meta","payload":{"id":"i","cwd":"/c","source":{"subagent":{}}}}"#)).helper)
        check("codex id", AgentToolsIndex.codexID("/s/rollout-2026-12-27T17-33-26-01a2ba11-01b2-73b1-ba10-d6e2049f3950.jsonl.zst") == "01a2ba11-01b2-73b1-ba10-d6e2049f3950")
        let log = dir.appendingPathComponent("log.jsonl")
        try? Data("aaaa\nbbbb\ncccc\ndd".utf8).write(to: log)
        check("cut lines are dropped", AgentToolsIndex.lines(log.path, from: 2, count: 9).map { String(decoding: $0, as: UTF8.self) } == ["bbbb"])
        check("whole file", AgentToolsIndex.lines(log.path, from: 0, count: 1000).count == 4)
        func session(_ title: String, _ folder: String) -> AgentToolsSession { AgentToolsSession(id: title, codex: false, title: title, folder: folder, updated: Date()) }
        let folders = AgentToolsIndex.folders([session("a", dir.path), session("b", "/usr/bin"), session("c", "/usr/bin/.claude/worktrees/x"), session("d", "/not/there"),
                                               session("e", NSHomeDirectory()), session("f", "/private/tmp/x")])
        check("recent folders", folders == ["/usr/bin"])
        check("guarded folders", AgentToolsFolder.guardedRoot(NSHomeDirectory() + "/Desktop/x/y") == NSHomeDirectory() + "/Desktop"
              && AgentToolsFolder.guardedRoot("/Volumes/Disk/x") == "/Volumes/Disk" && AgentToolsFolder.guardedRoot(NSHomeDirectory() + "/code") == nil)
        check("search needs every word", SessionFinderStore.matches([session("Fix login", "/a/shop"), session("Fix cart", "/a/shop")], "shop LOGIN").map(\.title) == ["Fix login"])

        // Queue
        typealias Q = PromptQueueStore
        let good = Q.outcome(status: 0, out: Data(#"{"type":"result","subtype":"success","is_error":false,"result":"All good.\nMore","session_id":"s1","permission_denials":[{}]}"#.utf8), err: Data())
        check("queue success", good == .init(ok: true, line: "All good.", refused: 1, session: "s1"))
        check("queue error in a success", !Q.outcome(status: 0, out: Data(#"{"type":"result","subtype":"success","is_error":true,"result":"Limit reached"}"#.utf8), err: Data()).ok)
        check("queue turn limit", !Q.outcome(status: 0, out: Data(#"{"type":"result","subtype":"error_max_turns","is_error":false}"#.utf8), err: Data()).ok)
        check("queue list output", Q.outcome(status: 0, out: Data(#"[{"type":"system"},{"type":"result","subtype":"success","result":"Hi"}]"#.utf8), err: Data()).line == "Hi")
        check("queue no answer", Q.outcome(status: 0, out: Data(), err: Data()) == .init(ok: false, line: "No answer came back"))
        check("queue error text", Q.outcome(status: 1, out: Data(), err: Data("Error: bad\n".utf8)).line == "Error: bad")
        let a = Q.Item(prompt: "a", folder: "/"), b = Q.Item(prompt: "b", folder: "/", state: .running), c = Q.Item(prompt: "c", folder: "/")
        check("queue reorder skips the running one", Q.moved([a, b, c], c.id, by: -1).map(\.prompt) == ["c", "b", "a"])
        check("queue reorder at the end", Q.moved([a, b, c], c.id, by: 1) == [a, b, c])
        check("queue after relaunch", Q.afterRelaunch([a, b, c]) { _ in false }.map(\.state) == [.waiting, .failed, .waiting])
        var left = b
        left.child = .init(pid: 5, start: 1)
        check("queue: an agent that outlived the app", Q.afterRelaunch([left]) { $0.pid == 5 } == [left] && Q.afterRelaunch([left]) { _ in false }.first?.state == .failed)
        check("queue: nothing starts without trust", Q.obstacle(["/usr/bin", "/usr/lib"], trusted: ["/usr/bin"]) == .init(why: .trust, folder: "/usr/lib")
              && Q.obstacle(["/usr/bin", "/not/there"], trusted: ["/usr"]) == nil)
        queueRun(dir, check)

        // Shelf
        let front = PromptShelfStore.front("---\nname: \"my-skill\"\ndescription: >-\n  Two\n  lines\nuser-invocable: False\n---\ndescription: body")
        check("shelf front matter", front == .init(name: "my-skill", description: "Two lines", hidden: true))
        check("shelf without front matter", PromptShelfStore.front("Just text\nname: x") == .init())
        let commands = dir.appendingPathComponent("commands"), skills = dir.appendingPathComponent("skills")
        try? fm.createDirectory(at: commands.appendingPathComponent("web"), withIntermediateDirectories: true)
        try? fm.createDirectory(at: skills.appendingPathComponent("folder-name"), withIntermediateDirectories: true)
        try? Data("---\ndescription: Ship: now\n---\n".utf8).write(to: commands.appendingPathComponent("deploy.md"))
        try? Data("Check".utf8).write(to: commands.appendingPathComponent("web/check.md"))
        try? Data("---\ndescription: d\n---\n".utf8).write(to: skills.appendingPathComponent("folder-name/SKILL.md"))
        check("shelf commands", PromptShelfStore.commands(in: commands).map { "\($0.name)|\($0.detail)" } == ["/deploy|Ship: now", "/web:check|"])
        check("shelf claude skill", PromptShelfStore.skills(in: skills, kind: .skill).map(\.text) == ["/folder-name "])
        check("shelf codex skill", PromptShelfStore.skills(in: skills, kind: .codexSkill).map(\.text) == ["$folder-name "])

        let linked = dir.appendingPathComponent("linked commands"), linkedSkills = dir.appendingPathComponent("linked skills")
        try? fm.createSymbolicLink(at: linked, withDestinationURL: commands)
        try? fm.createSymbolicLink(at: linkedSkills, withDestinationURL: skills)
        try? fm.createSymbolicLink(at: commands.appendingPathComponent("web/again.md"), withDestinationURL: commands.appendingPathComponent("deploy.md"))
        check("shelf follows links", PromptShelfStore.commands(in: linked).map(\.name) == ["/deploy", "/web:again", "/web:check"]
              && PromptShelfStore.skills(in: linkedSkills, kind: .skill).map(\.text) == ["/folder-name "])

        // Keep awake
        typealias K = AgentKeepAwakeStore
        let now = Date()
        check("awake while working", K.decide(mode: .agents, working: 2, until: nil, now: now, battery: nil) == .working(2))
        check("lets go when done", K.decide(mode: .agents, working: 0, until: nil, now: now, battery: nil) == .noAgents)
        check("lets go on a low battery", K.decide(mode: .agents, working: 1, until: nil, now: now, battery: 0.14) == .lowBattery
              && K.decide(mode: .oneHour, working: 0, until: now + 60, now: now, battery: 0.1) == .lowBattery)
        check("timer", K.decide(mode: .oneHour, working: 0, until: now + 60, now: now, battery: 0.5) == .timed && K.decide(mode: .oneHour, working: 0, until: now - 1, now: now, battery: nil) == .off)

        // MCP
        typealias M = MCPHealthStore
        let list = M.parse("""
        Checking MCP server health…

        github: https://x.example/mcp (HTTP) - ✔ Connected
        claude.ai Mail: https://y.example - ! Needs authentication
        plugin:docs:search: npx -y tool - with - dashes - ✘ Failed to connect - HTTP 500: gone
        team: npx thing - ⏸ Pending approval (run `claude` here and approve when asked)
        local: ./run - - Not checked (folder not trusted; run `claude` here)
        old: x - ⊘ Disabled for this project (re-enable via /mcp)
        """)
        check("mcp order", list?.map(\.name) == ["search", "Mail", "team", "local", "old", "github"])
        check("mcp states", list?.map(\.state) == [.failed, .signIn, .pending, .unknown, .off, .connected])
        check("mcp none", M.parse("No MCP servers configured. Use `claude mcp add` to add a server.") == [])
        check("mcp nonsense isn't healthy", M.parse("Error: something broke") == nil)
        let health = M(.mcpHealth, sample: true), fine = [M.Server(id: "docs", state: .connected, detail: "")]
        func said(_ ago: TimeInterval, _ problem: String? = nil) -> String { health.pose(fine, checked: now - ago, problem: problem); return health.glance(at: now).caption }
        check("mcp: old answers say so", said(60) == "tools connected" && said(7_300) == "connected 2h ago" && said(7_300, "Couldn't check") == "couldn't check, 2h old")

        // Janitor
        typealias J = AgentJanitorStore
        func proc(_ pid: Int32, _ parent: Int32, _ start: UInt64 = 1) -> AgentToolsProc { AgentToolsProc(id: .init(pid: pid, start: start), parent: parent, user: getuid(), name: "p\(pid)") }
        var seen = J.track([:], processes: [proc(10, 5), proc(11, 10), proc(12, 11), proc(20, 1)], agents: [10], now: now)
        check("janitor notes children of agents", Set(seen.keys.map(\.pid)) == [11, 12] && seen.values.allSatisfy { $0.alone == nil })
        check("janitor: agent alive", J.track(seen, processes: [proc(10, 5), proc(12, 1)], agents: [10], now: now).values.allSatisfy { $0.alone == nil })
        let after = J.track(seen, processes: [proc(11, 1), proc(12, 11), proc(20, 1)], agents: [], now: now)
        check("janitor: only orphans, never strangers", after.values.filter { $0.alone != nil }.map(\.id.pid) == [11] && after[.init(pid: 20, start: 1)] == nil)
        check("janitor: reused pid is a stranger", J.track(seen, processes: [proc(12, 1, 99)], agents: [], now: now).isEmpty)
        check("janitor: reused agent pid counts as gone", J.track(seen, processes: [proc(10, 1, 50), proc(12, 1)], agents: [], now: now)[.init(pid: 12, start: 1)]?.alone != nil)
        seen = J.track([:], processes: [proc(10, 5), proc(30, 10), proc(31, 30)], agents: [10, 30], now: now)
        check("janitor: outer agent still alive", J.track(seen, processes: [proc(10, 5), proc(31, 1)], agents: [10], now: now)[.init(pid: 31, start: 1)]?.alone == nil)
        check("janitor: shared tools", J.isShared("tmux: server") && J.isShared("ssh-agent") && !J.isShared("node"))

        check("janitor: services are left alone", J.isService("postgres") && J.isService("redis-server") && J.isService("gradle-daemon-main-8.5") && !J.isService("vite"))
        check("janitor: busy ones too", J.isBusy(9_000_000_000, started: now - 100, before: (5_000_000_000, now - 10), now: now)
              && !J.isBusy(9_000_000_000, started: now - 100, before: (8_900_000_000, now - 10), now: now) && !J.isBusy(9_000_000_000, started: now - 100, before: nil, now: now))

        // Processes
        check("macOS is protected", AgentToolsProc.isProtected(pid: 1, name: "launchd", path: "/sbin/launchd") && AgentToolsProc.isProtected(pid: 400, name: "Finder", path: "/x")
              && AgentToolsProc.isProtected(pid: 400, name: "x", path: "/System/Library/x") && AgentToolsProc.isProtected(pid: getpid(), name: "x", path: "/x"))
        check("normal programs aren't", !AgentToolsProc.isProtected(pid: 400, name: "node", path: "/opt/homebrew/bin/node") && !AgentToolsProc.isProtected(pid: 400, name: "Mail", path: "/System/Applications/Mail.app/Contents/MacOS/Mail"))
        check("script names", AgentToolsProc.script(["node", "/a/node_modules/.bin/vite", "--port", "3000"]) == "vite" && AgentToolsProc.script(["python3", "-m", "http.server"]) == "http.server"
              && AgentToolsProc.script(["node", "/a/some-mcp/dist/index.js"]) == "some-mcp" && AgentToolsProc.script(["node", "--key", "secret"]) == nil)
        typealias P = ProcessKillerStore
        func use(_ pid: Int32, _ name: String, _ path: String, _ cpu: Double) -> P.Sample { .init(id: .init(pid: pid, start: 1), name: name, path: path, cpu: cpu, memory: 10) }
        let rows = P.group([use(400, "Chrome", "/Applications/Chrome.app/Contents/MacOS/Chrome", 0.1), use(401, "Chrome Helper", "/Applications/Chrome.app/Contents/Frameworks/H.app/Contents/MacOS/H", 0.4),
                            use(402, "node", "/bin/node", 0.2), use(403, "node", "/bin/node", 0.3), use(404, "Finder", "/System/Library/CoreServices/Finder.app/Contents/MacOS/Finder", 0.1)],
                           apps: ["/Applications/Chrome.app": (400, "Chrome"), "/System/Library/CoreServices/Finder.app": (404, "Finder")])
        check("app and helpers are one row", rows.first { $0.name == "Chrome" }.map { abs($0.cpu - 0.5) < 0.001 && $0.target?.pid == 400 && $0.memory == 20 } == true)
        check("programs get a row each", rows.filter { $0.name == "node" }.count == 2)
        check("Finder can't be quit", rows.first { $0.name == "Finder" }.map { $0.kind == .system && $0.target == nil } == true)
        check("tools inside Xcode aren't Xcode", P.appPath("/Applications/Xcode.app/Contents/Developer/usr/bin/git") == nil)
        let rest = P.rest(cpu: 3, memory: 100, listed: [use(1, "a", "/a", 0.5), use(2, "b", "/b", 0.5)])
        check("the rest is what isn't listed", rest.cpu == 2 && rest.memory == 80 && rest.target == nil && P.rest(cpu: 0, memory: 0, listed: [use(1, "a", "/a", 1)]).cpu == 0)
        let whole = AgentToolsProc.everything()
        check("the whole Mac", (whole?.cpu ?? 0) > 0 && (whole?.memory ?? 0) > 1 << 28 && (whole?.memory ?? .max) < 2 * ProcessInfo.processInfo.physicalMemory)
        quitting(check)

        // Live diff
        typealias D = LiveDiffStore
        check("numstat", D.numstat("3\t1\ta.txt\u{0}-\t-\tp.png\u{0}2\t2\t\u{0}old\u{0}new\u{0}") == .init(added: 5, removed: 3, files: 3))
        check("line counts", D.lines(Data("a\nb".utf8)) == 2 && D.lines(Data("a\n".utf8)) == 1 && D.lines(Data()) == 0 && D.lines(Data([1, 0, 10])) == 0)
        diffing(dir, check)
        return failures
    }

    /// Waits for async work without blocking the main thread's queue.
    private static func wait<T>(_ work: @escaping () async -> T) -> T {
        nonisolated(unsafe) var result: T?
        nonisolated(unsafe) let work = work
        Task.detached { let r = await work(); DispatchQueue.main.async { result = r } }
        while result == nil { RunLoop.main.run(until: Date().addingTimeInterval(0.02)) }
        return result!
    }

    private static func until(_ seconds: TimeInterval, _ done: () -> Bool) -> Bool {
        let end = Date().addingTimeInterval(seconds)
        while !done(), Date() < end { RunLoop.main.run(until: Date().addingTimeInterval(0.05)) }
        return done()
    }

    /// The whole queue with a script standing in for Claude Code.
    private static func queueRun(_ dir: URL, _ check: (String, Bool) -> Void) {
        let script = dir.appendingPathComponent("stand-in")
        let text = """
        #!/bin/sh
        p=$(cat)
        case "$p" in
          slow) exec sleep 30 ;;
          skips) echo '{"type":"result","subtype":"success","is_error":false,"result":"Partly","session_id":"s","permission_denials":[{}]}'; exit 0 ;;
          bad) echo "Error: no luck" >&2; exit 1 ;;
        esac
        printf '{"type":"result","subtype":"success","is_error":false,"result":"%s %s","session_id":"s"}' "$p" "$*"
        """
        FileManager.default.createFile(atPath: script.path, contents: Data(text.utf8), attributes: [.posixPermissions: 0o700])
        // Another widget's name, so the person's own queue isn't touched.
        let q = PromptQueueStore(.fan)
        defer { for k in ["items", "folder"] { AppEnv.defaults.removeObject(forKey: "feature.fan.\(k)") } }
        q.standIn = script.path
        let trust = dir.appendingPathComponent("queue-trust.json")
        q.trustFile = trust
        q.pick(folder: dir.path)
        check("queue says so when a folder isn't trusted", until(5) { q.hold?.why == .trust })
        for p in ["one", "--two", "bad", "slow"] { q.draft = p; q.add() }
        _ = until(0.3) { false }
        check("queue waits for Start", q.items.allSatisfy { $0.state == .waiting })
        q.begin()
        check("queue doesn't start there", until(10) { !q.going && q.running == nil } && q.hold?.why == .trust && q.items.allSatisfy { $0.state == .waiting })
        let real = realpath(dir.path, nil).map { p in defer { free(p) }; return String(cString: p) } ?? dir.path
        try? JSONSerialization.data(withJSONObject: ["projects": [real: ["hasTrustDialogAccepted": true]]]).write(to: trust)
        q.begin()
        check("queue runs one at a time and stops at a failure", until(20) { q.running == nil && !q.going } && q.items.map(\.state) == [.done, .done, .failed, .waiting])
        check("queue keeps the first line", q.items[1].result == "two -p --output-format json" && q.items[2].result == "Error: no luck")
        check("queue says it stopped", q.problem != nil)
        q.begin()
        check("queue goes on after a failure", until(10) { q.running != nil })
        _ = until(0.5) { false }
        q.pause()
        check("pause lets the running one go on", q.running != nil && !q.going)
        q.resume()
        check("pause can be taken back", q.going)
        q.stopNow()
        check("stop ends it", until(10) { q.running == nil } && q.items.last?.result == "You stopped it")
        check("queue is saved", PromptQueueStore(.fan).items.count == 4)
        for p in ["skips", "after"] { q.draft = p; q.add() }
        q.begin()
        check("queue stops when a step was skipped", until(10) { q.running == nil && !q.going } && q.items.suffix(2).map(\.state) == [.needsOK, .waiting]
              && q.glance(at: Date()).alert)
        outliving(check)
    }

    /// A crash leaves the agent running. The next launch has to notice, and wait for it.
    private static func outliving(_ check: (String, Bool) -> Void) {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/bin/sleep")
        p.arguments = ["60"]
        guard (try? p.run()) != nil, let id = AgentToolsProc.info(p.processIdentifier)?.id else { check("own sleep started", false); return }
        defer { if p.isRunning { p.terminate() } }
        let items = [PromptQueueStore.Item(prompt: "a", folder: "/usr/bin", state: .running, child: id), PromptQueueStore.Item(prompt: "b", folder: "/usr/bin")]
        AppEnv.defaults.set(try? JSONEncoder().encode(items), forKey: "feature.fan.items")
        let q = PromptQueueStore(.fan)
        check("queue knows its old agent", q.outside && q.running?.prompt == "a")
        q.begin()
        check("queue waits for it", !q.going && q.waiting.count == 1)
        q.stopNow()
        check("queue can stop it", until(5) { q.running == nil } && !p.isRunning && q.items.first?.result == "You stopped it")
    }

    /// Quits its own `sleep`, and only when everything matches.
    private static func quitting(_ check: (String, Bool) -> Void) {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/bin/sleep")
        p.arguments = ["60"]
        guard (try? p.run()) != nil, let info = AgentToolsProc.info(p.processIdentifier) else { check("own sleep started", false); return }
        let path = AgentToolsProc.path(p.processIdentifier)
        check("reads a process", path == "/bin/sleep" && info.parent == getpid() && info.mine && abs(info.started.timeIntervalSinceNow) < 10)
        check("wrong start time is refused", !AgentToolsProc.quit(.init(pid: info.id.pid, start: info.id.start + 1), path: path))
        check("wrong program is refused", !AgentToolsProc.quit(info.id, path: "/bin/cat"))
        check("wrong parent is refused", !AgentToolsProc.quit(info.id, path: path, parent: 1))
        check("still running after that", AgentToolsProc.isAlive(info.id))
        check("the right one quits", AgentToolsProc.quit(info.id, path: path) && until(5) { !p.isRunning } && p.terminationReason == .uncaughtSignal)
    }

    /// Counts a real, throwaway repository.
    private static func diffing(_ dir: URL, _ check: (String, Bool) -> Void) {
        let repo = dir.appendingPathComponent("repo ü")
        try? FileManager.default.createDirectory(at: repo, withIntermediateDirectories: true)
        func write(_ name: String, _ text: String) { try? Data(text.utf8).write(to: repo.appendingPathComponent(name)) }
        func git(_ a: String...) -> Bool {
            wait { await Shell.run("git", ["-C", repo.path, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null"] + a) }?.ok == true
        }
        guard git("init", "-q") else { return }      // no git here, nothing to test
        write("a.txt", "1\n2\n3\n")
        check("diff before the first commit", wait { await LiveDiffStore.count("git", repo.path) } == .init(added: 3, removed: 0, files: 1))
        check("staged before the first commit", git("add", ".") && wait { await LiveDiffStore.count("git", repo.path) } == .init(added: 3, removed: 0, files: 1))
        check("commit", git("commit", "-qm", "x"))
        check("clean diff", wait { await LiveDiffStore.count("git", repo.path) } == .init())
        write("a.txt", "1\nchanged\n3\n4\n")
        write("new ü.txt", "x\ny\n")
        check("diff with a new file", wait { await LiveDiffStore.count("git", repo.path) } == .init(added: 4, removed: 1, files: 2))
        write("big.txt", String(repeating: "x\n", count: 400_000))
        check("huge new files aren't read", wait { await LiveDiffStore.count("git", repo.path) } == .init(added: 4, removed: 1, files: 3, capped: true))
        func session(_ cwd: String, _ state: CodeSession.State) -> CodeSession {
            CodeSession(id: UUID().uuidString, site: .claude, project: "", state: state, helpers: 0, inApp: false, lastActivity: Date(), cwd: cwd)
        }
        try? FileManager.default.createDirectory(at: repo.appendingPathComponent("sub"), withIntermediateDirectories: true)
        let store = LiveDiffStore(.fan), guarded = NSHomeDirectory() + "/Documents/gw-not-there"
        let sessions = [session("/usr/bin", .idle), session(repo.path, .idle), session(repo.appendingPathComponent("sub").path, .working), session(guarded, .idle)]
        let projects = wait { await store.measure(sessions, git: "git") }
        check("agents in one repository are one project", projects.count == 3 && projects[0].name == repo.lastPathComponent && projects[0].agents == 2
              && projects[0].working && projects[0].count?.files == 3)
        check("guarded folders wait for a click", projects.first { $0.id == guarded }?.state == .needsAccess && projects.first { $0.id == "/usr/bin" }?.state == .notGit)
        check("not a repository", wait { await LiveDiffStore.count("git", "/usr/bin") } == nil)
    }
}
#endif
