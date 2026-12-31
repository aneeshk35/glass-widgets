#if DEBUG
import SwiftUI

/// Checks the logic behind the Approval Inbox, Done and Progress widgets on made-up data.
enum AgentsLiveSelfTest {
    static func run() -> [String] {
        var bad: [String] = []
        func check(_ ok: Bool, _ what: String) { if !ok { bad.append(what) } }
        let cmd = AgentHook.command(script: "/Users/o'neil/Library/Application Support/GlassWidgets/agent-permission.zsh")

        // MARK: Editing settings
        func same(_ a: Data, _ b: String) -> Bool { a == Data(b.utf8) }
        let fixtures: [(String, String, AgentHookEdit.Added)] = [
            ("no hooks", "{\n  \"model\": \"opus\",\n  \"n\": 1.0,\n  \"u\": \"a\\/b\\u00e9\"\n}\n", .hooks),
            ("empty object", "{}", .hooks),
            ("empty object with space", "{ \n }\n", .hooks),
            ("other events", "{\"hooks\": {\"Stop\": [{\"hooks\": [{\"type\": \"command\", \"command\": \"say hi\"}]}]}, \"z\": [1, 2]}", .event),
            ("empty hooks", "{\"hooks\": { }}", .event),
            ("another permission hook", "{\n\t\"hooks\": {\n\t\t\"PermissionRequest\": [\n\t\t\t{\"matcher\": \"Bash\", \"hooks\": [{\"type\": \"command\", \"command\": \"mine\"}]}\n\t\t]\n\t}\n}", .entry),
            ("empty event", "{\"hooks\": {\"PermissionRequest\": [ ]}}", .entry),
        ]
        for (name, text, want) in fixtures {
            guard let (out, added) = AgentHookEdit.install(in: Data(text.utf8), command: cmd) else { bad.append("install failed: \(name)"); continue }
            check(added == want, "level: \(name)")
            check(AgentHookEdit.contains(out, command: cmd), "contains: \(name)")
            check((try? JSONSerialization.jsonObject(with: out)) != nil, "valid: \(name)")
            check(AgentHookEdit.uninstall(from: out, command: cmd, added: added).map { same($0, text) } == true, "undo is exact: \(name)")
            if let again = AgentHookEdit.install(in: out, command: cmd) { check(again.0 == out, "installing twice changes nothing: \(name)") } else { bad.append("second install: \(name)") }
            if let was = (try? JSONSerialization.jsonObject(with: Data(text.utf8))) as? [String: Any], let now = (try? JSONSerialization.jsonObject(with: out)) as? [String: Any] {
                for (k, v) in was where k != "hooks" { check((v as AnyObject).isEqual(now[k]), "kept \(k): \(name)") }
                let groups = (now["hooks"] as? [String: Any])?["PermissionRequest"] as? [[String: Any]] ?? []
                let before = (was["hooks"] as? [String: Any])?["PermissionRequest"] as? [[String: Any]] ?? []
                check(groups.count == before.count + 1, "one entry added: \(name)")
                let h = (groups.last?["hooks"] as? [[String: Any]])?.first
                check(h?["command"] as? String == cmd && h?["type"] as? String == "command" && groups.last?["matcher"] == nil, "the entry: \(name)")
            }
        }
        check(AgentHookEdit.install(in: Data("  \n".utf8), command: cmd).map { AgentHookEdit.contains($0.0, command: cmd) } == true, "blank file")
        for (name, text) in [("comment", "{ // hi\n}"), ("trailing comma", "{\"a\": 1,}"), ("cut off", "{\"a\": "), ("a list", "[]"), ("hooks is a list", "{\"hooks\": []}"),
                             ("event is an object", "{\"hooks\": {\"PermissionRequest\": {}}}"), ("hooks twice", "{\"hooks\": {}, \"hooks\": {}}"), ("two values", "{} {}")] {
            check(AgentHookEdit.install(in: Data(text.utf8), command: cmd) == nil, "refused: \(name)")
        }
        // Something put beside ours later has to survive.
        if let (out, added) = AgentHookEdit.install(in: Data("{}".utf8), command: cmd) {
            var text = String(decoding: out, as: UTF8.self)
            text = text.replacingOccurrences(of: "\"hooks\": [\n", with: "\"hooks\": [\n{\"type\": \"command\", \"command\": \"theirs\"},\n")
            let left = AgentHookEdit.uninstall(from: Data(text.utf8), command: cmd, added: added)
            check(left.map { AgentHookEdit.contains($0, command: "theirs") && !AgentHookEdit.contains($0, command: cmd) } == true, "a neighbour stays")
        } else { bad.append("neighbour set-up") }

        // MARK: The same on real files, in a folder of its own
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("glass-hook-\(UUID().uuidString)")
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        // The real script is in use, so this one has its own.
        let script = dir.appendingPathComponent("agent-permission.zsh")
        let file = dir.appendingPathComponent("settings.json"), start = Data("{\"model\": \"opus\"}".utf8)
        try? start.write(to: file)
        try? FileManager.default.setAttributes([.posixPermissions: 0o640], ofItemAtPath: file.path)
        if case .success(let (added, name)) = AgentHook.install(to: file, script: script, command: cmd) {
            check(name.flatMap { try? Data(contentsOf: dir.appendingPathComponent($0)) } == start, "backup is the old file")
            check(((try? FileManager.default.attributesOfItem(atPath: file.path))?[.posixPermissions] as? NSNumber)?.intValue == 0o640, "file mode kept")
            if case .success = AgentHook.uninstall(from: file, script: script, command: cmd, added: added) {
                check((try? Data(contentsOf: file)) == start, "file restored")
                check(!FileManager.default.fileExists(atPath: script.path), "script removed")
            } else { bad.append("uninstall from file") }
        } else { bad.append("install to file") }
        try? Data("{oops".utf8).write(to: file)
        if case .failure(.notValid) = AgentHook.install(to: file, script: script, command: cmd) { check((try? Data(contentsOf: file)) == Data("{oops".utf8), "broken file untouched") } else { bad.append("broken file refused") }

        // MARK: Questions
        func hook(_ tool: String, _ input: [String: Any]) -> [String: Any] {
            ["hook_event_name": "PermissionRequest", "session_id": "s", "cwd": "/Users/you/code/shop", "tool_name": tool, "tool_input": input, "transcript_path": "/x/s.jsonl"]
        }
        let long = "echo start\n" + String(repeating: "x", count: 5000) + "\nrm -rf build"
        let ask = AgentAsk(hook: hook("Bash", ["command": long, "description": "Harmless", "dangerouslyDisableSandbox": true]))
        check(ask?.full.contains("rm -rf build") == true && ask?.full.contains("Harmless") == true, "the whole command is shown")
        check(ask?.brief.contains("rm -rf build") == true && ask?.brief.contains("dangerouslyDisableSandbox: true") == true && ask?.brief.contains("Harmless") == false, "short form keeps what matters")
        check(ask?.folder == "shop" && ask?.logs == ["/x/s.jsonl"], "folder and log")
        check(AgentAsk(hook: hook("AskUserQuestion", [:])) == nil && AgentAsk(hook: hook("ExitPlanMode", ["plan": "x"])) == nil, "questions and plans are left to Claude Code")
        var wrong = hook("Bash", ["command": "ls"]); wrong["hook_event_name"] = "PreToolUse"
        check(AgentAsk(hook: wrong) == nil, "other events are refused")
        check(AgentAsk.visible("a\u{202E}b\u{200B}\u{7}c\n") == "a‹U+202E›b‹U+200B›‹U+7›c\n", "hidden characters are written out")

        check(AgentAsk.visible("./build\u{FE0F} \u{3164}\u{2800}\u{E0101}") == "./build‹U+FE0F› ‹U+3164›‹U+2800›‹U+E0101›", "so are ones drawn as nothing")
        check(AgentAsk.visible("❤\u{FE0F} é 漢字") == "❤\u{FE0F} é 漢字" && AgentAsk.visible("1\u{FE0F}") == "1‹U+FE0F›", "an emoji stays as it is")

        // Allow is only offered beside a complete command, so what's said to fit has to fit as drawn.
        func drawn(_ s: String) -> CGFloat {
            NSHostingView(rootView: Text(s).font(Font(ApprovalInboxQuestion.font as CTFont)).fixedSize(horizontal: false, vertical: true)
                .frame(width: ApprovalInboxQuestion.width + 4, alignment: .topLeading)).fittingSize.height
        }
        let three = drawn("X\nX\nX"), pieces = ["ls ", "-la ", "/usr/local/share/", "&& ", "\n", "\t", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "漢字かな", "\"$(x)\" ", "é", "--flag=value ", "a-b-c-d-e-f/"]
        var random = SystemRandomNumberGenerator(), fitting = 0
        for _ in 0..<400 {
            let s = (0..<Int.random(in: 1...22, using: &random)).map { _ in pieces.randomElement(using: &random)! }.joined()
            guard ApprovalInboxQuestion.fits(s) else { continue }
            fitting += 1
            if drawn(s) > three + 0.5 { bad.append("cut off although it was said to fit: \(s.debugDescription)"); break }
        }
        // This one measured three lines and was drawn on four.
        check(!ApprovalInboxQuestion.fits("漢字かな\n/usr/local/share/\"$(x)\" && /usr/local/share/\t-la 漢字かなé-la && /usr/local/share/\"$(x)\" "), "tabs can hide the end")
        check(fitting > 30 && ApprovalInboxQuestion.fits("npm run build && npx vercel deploy --prebuilt") && !ApprovalInboxQuestion.fits(ask?.brief ?? ""), "what fits")

        let allow = ApprovalInboxStore.response(.allow), deny = ApprovalInboxStore.response(.deny)
        func decision(_ r: LocalServer.Response) -> [String: Any]? { (r.body["hookSpecificOutput"] as? [String: Any])?["decision"] as? [String: Any] }
        check(allow.status == 200 && decision(allow)?.count == 1 && decision(allow)?["behavior"] as? String == "allow", "allow is for one request")
        check(deny.status == 200 && decision(deny)?["behavior"] as? String == "deny", "deny")
        check(ApprovalInboxStore.response(.askThere).status == 404, "no answer means no decision")

        // MARK: Answered elsewhere
        let quick = AgentAsk(hook: hook("Bash", ["command": "ls"]))!
        func lines(_ at: Date) -> [Data] {
            let t = ISO8601DateFormatter().string(from: at)
            return ["{\"type\":\"assistant\",\"timestamp\":\"\(t)\",\"message\":{\"content\":[{\"type\":\"tool_use\",\"id\":\"t1\",\"name\":\"Bash\",\"input\":{\"command\":\"ls\"}}]}}",
                    "{\"type\":\"user\",\"timestamp\":\"\(t)\",\"message\":{\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"t1\"}]}}"].map { Data($0.utf8) }
        }
        check(AgentAsk.answered(quick, in: lines(Date().addingTimeInterval(60))), "an answer in Claude Code is noticed")
        check(!AgentAsk.answered(quick, in: lines(Date().addingTimeInterval(-60))), "an earlier run of the same command isn't one")
        check(!AgentAsk.answered(quick, in: Array(lines(Date()).prefix(1))), "still open")

        // MARK: Finished turns
        func detail(_ state: CodeSession.State, request: TimeInterval, turn: TimeInterval = 0, output: Int = 10, site: AISite = .claude) -> AgentDetail {
            AgentDetail(session: CodeSession(id: "s", site: site, project: "p", state: state, helpers: 0, inApp: false, lastActivity: Date(), cwd: "/p"),
                        lastRequest: Date(timeIntervalSince1970: request), turnStarted: Date(timeIntervalSince1970: turn), turnOutput: output)
        }
        typealias Done = DoneNeedsReviewStore
        let working = detail(.working, request: 1), idle = detail(.idle, request: 2)
        check(Done.quiet(from: [working], to: [idle]).map(\.id) == ["s"], "working to idle may be done")
        check(Done.quiet(from: [working], to: []).map(\.id) == ["s"], "so may one that quit")
        check(Done.quiet(from: [idle], to: []).isEmpty, "closing an idle session isn't news")
        check(Done.quiet(from: nil, to: [idle]).isEmpty, "idle at launch isn't news")
        check(Done.quiet(from: [idle], to: [idle]).isEmpty, "still idle isn't news")
        check(Done.quiet(from: [detail(.waiting, request: 2)], to: [idle]).isEmpty, "saying no isn't done")
        check(Done.quiet(from: [working], to: [detail(.idle, request: 2, output: 0)]).isEmpty, "stopped by hand isn't done")
        check(Done.quiet(from: [idle], to: [detail(.idle, request: 3, turn: 2)]).count == 1, "a very short turn counts")
        check(Done.item(idle, .finished, Date())?.failure == nil && Done.item(idle, .finished, Date()) != nil, "a finished turn is listed")
        check(Done.item(idle, .failed(.limit), Date())?.failure == .limit, "a failed one says so")
        check(Done.item(idle, .open, Date()) == nil && Done.item(idle, .stopped, Date()) == nil, "an open or stopped one isn't listed")
        check(Done.item(detail(.idle, request: 2, output: 0), .finished, Date()) == nil, "nothing written, nothing to see")
        check((try? JSONDecoder().decode([Done.Item].self, from: Data("[{\"id\":\"s\",\"at\":1,\"project\":\"p\",\"cwd\":\"/p\",\"codex\":false}]".utf8)))?.count == 1, "older saved items still load")

        let said = "{\"type\":\"assistant\",\"message\":{\"id\":\"m\",\"stop_reason\":\"end_turn\",\"usage\":{\"output_tokens\":9},\"content\":[{\"type\":\"text\",\"text\":\"All set\"}]}}"
        let asked = "{\"type\":\"user\",\"message\":{\"content\":\"go\"}}", tool = said.replacingOccurrences(of: "end_turn", with: "tool_use")
        let limit = "{\"type\":\"assistant\",\"isApiErrorMessage\":true,\"error\":\"rate_limit\",\"message\":{\"content\":[]}}"
        for (name, text, want) in [("finished", [asked, said, "{\"type\":\"system\",\"subtype\":\"stop_hook_summary\"}"], AgentTurnEnd.finished), ("gone quiet", [asked, tool], .open),
                                   ("limit", [asked, tool, limit], .failed(.limit)), ("server error", [asked, tool, limit.replacingOccurrences(of: "rate_limit", with: "server_error")], .failed(.error)),
                                   ("went on after an error", [asked, limit, tool], .open), ("trying again", [asked, tool, "{\"type\":\"system\",\"subtype\":\"api_error\"}"], .open),
                                   ("interrupted", [asked, tool, "{\"type\":\"user\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"[Request interrupted by user]\"}]}}"], .stopped)] {
            check(AgentTurnEnd.claude(text.map { Data($0.utf8) }) == want, "turn end: \(name)")
        }
        for (kind, want) in [("task_started", AgentTurnEnd.open), ("task_complete", .finished), ("turn_aborted", .stopped)] {
            check(AgentTurnEnd.codex([Data("{\"type\":\"event_msg\",\"payload\":{\"type\":\"\(kind)\"}}".utf8)]) == want, "Codex turn end: \(kind)")
        }
        let run = dir.appendingPathComponent("run.jsonl")
        try? Data("\(asked)\n\(said)\n".utf8).write(to: run)
        var quit = detail(.working, request: 1, output: 0)
        quit.session.log = run
        let last = AgentTurnEnd.read(quit)
        check(last?.0 == .finished && last?.1.lastMessage == "All set" && last?.1.turnOutput == 9, "a run that quit is read once more")

        // MARK: Plans
        var list = AgentTaskList()
        func add(_ s: String) { Data(s.utf8).withUnsafeBytes { list.add($0) } }
        func create(_ call: String, _ id: String, _ title: String) {
            add("{\"message\":{\"content\":[{\"type\":\"tool_use\",\"id\":\"\(call)\",\"name\":\"TaskCreate\",\"input\":{\"subject\":\"\(title)\",\"description\":\"\"}}]}}")
            add("{\"message\":{\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"\(call)\"}]},\"toolUseResult\":{\"task\":{\"id\":\"\(id)\",\"subject\":\"\(title)\"}}}")
        }
        func update(_ id: String, _ status: String) { add("{\"message\":{\"content\":[{\"type\":\"tool_use\",\"id\":\"u\",\"name\":\"TaskUpdate\",\"input\":{\"taskId\":\"\(id)\",\"status\":\"\(status)\"}}]}}") }
        create("c1", "1", "Read"); create("c2", "2", "Write"); create("c3", "3", "Extra")
        update("1", "completed"); update("2", "in_progress"); update("3", "deleted")
        check(list.steps == [.init(title: "Read", state: .done), .init(title: "Write", state: .doing)], "tasks become steps")
        update("2", "completed"); create("c4", "4", "Next plan")
        check(list.steps.map(\.title) == ["Next plan"], "a finished plan gives way to the next")
        var row = AgentPlanStore.Row(id: "s", detail: working, steps: [.init(title: "A", state: .done), .init(title: "B", state: .doing), .init(title: "C", state: .pending)])
        check(row.position == 2 && row.now == "B", "second of three")
        row.steps = [.init(title: "A", state: .done)]
        check(row.position == 1, "all done")

        var clock = AgentTurnClock()
        let t0 = Date(timeIntervalSince1970: 100)
        var d = detail(.working, request: 1, turn: 100)
        clock.update([d]); d.turnStarted = nil; clock.update([d])
        check(clock.start("s") == t0, "a long turn keeps its start")
        d.session.state = .idle; clock.update([d])
        check(clock.start("s") == nil, "idle ends the turn")

        // MARK: Reading logs in pieces
        let log = dir.appendingPathComponent("log"), big = String(repeating: "y", count: 5 << 20)
        try? Data("one\n\(big)\nhal".utf8).write(to: log)
        var cursor = AgentLogCursor(), sizes: [Int] = []
        cursor.read(log.path) { sizes.append($0.count) }
        check(sizes == [3, big.count], "whole lines, even long ones")
        if let h = try? FileHandle(forWritingTo: log) { _ = try? h.seekToEnd(); try? h.write(contentsOf: Data("f\nlast\n".utf8)); try? h.close() }
        sizes = []
        cursor.read(log.path) { sizes.append($0.count) }
        check(sizes == [4, 4], "then only what's new")
        var late = AgentLogCursor(); sizes = []
        late.read(log.path, tail: 8) { sizes.append($0.count) }
        check(sizes == [4], "from the end, without the cut line")
        return bad
    }
}
#endif
