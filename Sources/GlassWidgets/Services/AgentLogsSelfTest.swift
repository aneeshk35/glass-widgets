#if DEBUG
import CSystem
import Foundation

/// Checks which log goes with which process, and what a log says about its session, on made-up files.
enum AgentLogsSelfTest {
    static func run() -> [String] {
        var bad: [String] = []
        func check(_ ok: Bool, _ what: String) { if !ok { bad.append(what) } }
        let fm = FileManager.default, now = Date()
        let root = fm.temporaryDirectory.appendingPathComponent("glass-logs-\(UUID().uuidString)")
        let dir = root.appendingPathComponent("projects/-p"), records = root.appendingPathComponent("sessions")
        try? fm.createDirectory(at: dir, withIntermediateDirectories: true)
        try? fm.createDirectory(at: records, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: root) }

        func iso(_ ago: TimeInterval) -> String {
            let f = ISO8601DateFormatter()
            f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
            return f.string(from: now.addingTimeInterval(-ago))
        }
        func call(_ ago: TimeInterval) -> String {
            "{\"type\":\"assistant\",\"timestamp\":\"\(iso(ago))\",\"message\":{\"id\":\"m\",\"model\":\"claude-opus-5-6\",\"stop_reason\":\"tool_use\",\"usage\":{\"input_tokens\":1,\"cache_read_input_tokens\":940000,\"cache_creation\":{\"ephemeral_1h_input_tokens\":5},\"output_tokens\":9},\"content\":[{\"type\":\"tool_use\",\"id\":\"t\",\"name\":\"Bash\",\"input\":{\"command\":\"x\"}}]}}\n"
        }
        func write(_ name: String, _ text: String, ago: TimeInterval) {
            let url = dir.appendingPathComponent(name + ".jsonl")
            try? Data(text.utf8).write(to: url)
            try? fm.setAttributes([.modificationDate: now.addingTimeInterval(-ago)], ofItemAtPath: url.path)
        }
        /// Real processes, so their children can be looked up. `busy` has a command of its own running.
        func start(_ script: String) -> Process {
            let p = Process()
            p.executableURL = URL(fileURLWithPath: "/bin/sh")
            p.arguments = ["-c", script]
            p.standardInput = Pipe()
            try? p.run()
            return p
        }
        // MARK: Half an emoji
        func text(_ s: String) -> String? { AgentLogCursor.object(Data("{\"a\":\"\(s)\"}".utf8))?["a"] as? String }
        check(text("x \\ud83d y") == "x \u{FFFD} y" && text("\\ude00\\ud83d") == "\u{FFFD}\u{FFFD}" && text("\\ud83d\\n") == "\u{FFFD}\n", "half an emoji doesn't hide its line")
        check(text("\\ud83d\\ude00") == "😀" && text("\\ud83d\\ud83d\\ude00") == "\u{FFFD}😀" && text("\\\\ud83d \\ud83d") == "\\ud83d \u{FFFD}", "a whole one stays")
        check(AgentLogCursor.object(Data("{\"a\":\"\\ud83".utf8)) == nil && AgentLogCursor.object(Data("{\"a\":\"\\ud83d".utf8)) == nil, "half a line is still no line")
        let said = "{\"type\":\"assistant\",\"timestamp\":\"\(iso(5))\",\"message\":{\"stop_reason\":\"end_turn\",\"content\":[{\"type\":\"text\",\"text\":\"done \\ud83d\"}]}}"
        check(AISessionLogs.parseClaude([Data(call(9).utf8), Data(said.utf8)])?.state == .idle, "a last reply with half an emoji ends the turn")

        let quiet = start("read x"), busy = start("sleep 20 & wait")
        defer { for p in [quiet, busy] where p.isRunning { kill(ai_child(p.processIdentifier), SIGTERM); p.terminate() } }
        Thread.sleep(forTimeInterval: 0.3)
        func process(_ p: Process) -> AIProcess {
            var info = ai_proc_info_t()
            _ = ai_proc_info(p.processIdentifier, &info)
            withUnsafeMutableBytes(of: &info.cwd) { $0.copyBytes(from: Array("/p".utf8) + [0]) }
            withUnsafeMutableBytes(of: &info.claude_dir) { $0.copyBytes(from: Array(root.path.utf8) + [0]) }
            info.start_sec = Int64(now.timeIntervalSince1970) - 3600
            return AIProcess(pid: p.processIdentifier, site: .claude, info: info)
        }
        let a = process(quiet), b = process(busy)
        let one = "11111111-1111-4111-8111-111111111111", two = "22222222-2222-4222-8222-222222222222"
        write(one, call(10), ago: 10)
        write(two, call(8), ago: 8)

        // MARK: Nothing names them
        let guess = AISessionLogs()
        let first = guess.read([a, b], now: now).sessions
        check(first.count == 2 && first.allSatisfy { $0.state == .working }, "two guesses never say an agent waits")
        write(one, call(6), ago: 6)
        let again = guess.read([a, b], now: now).sessions
        check(first.allSatisfy { f in again.contains { $0.pid == f.pid && $0.id == f.id } }, "a guess is kept")

        // MARK: Claude Code's own record
        func record(_ p: AIProcess, _ session: String, ago: TimeInterval = 3600) {
            let json: [String: Any] = ["pid": p.pid, "sessionId": session, "startedAt": now.addingTimeInterval(-ago).timeIntervalSince1970 * 1000]
            try? JSONSerialization.data(withJSONObject: json).write(to: records.appendingPathComponent("\(p.pid).json"))
        }
        record(a, one); record(b, two)
        for order in [[a, b], [b, a]] {
            let found = AISessionLogs().read(order, now: now).sessions
            check(found.first { $0.pid == a.pid }?.id == one && found.first { $0.pid == b.pid }?.id == two, "each process gets its own log")
            check(found.first { $0.pid == a.pid }?.state == .waiting && found.first { $0.pid == b.pid }?.state == .working, "only the quiet one waits")
        }
        // MARK: A long silence
        write(two, call(15 * 60), ago: 15 * 60)
        write(one, call(15 * 60), ago: 15 * 60)
        let late = AISessionLogs().read([b], now: now).sessions
        check(late.first?.state == .working, "a command that's still running keeps the turn going")
        write(one, call(7200), ago: 7200)
        check(AISessionLogs().read([a], now: now).sessions.first?.id == one, "the record beats a newer file")
        record(a, one, ago: 9999)
        check(AISessionLogs().read([a], now: now).sessions.first?.id == two, "an old record is somebody else's")

        // MARK: Details
        let session = CodeSession(id: one, site: .claude, project: "p", state: .idle, helpers: 0, inApp: false, lastActivity: now)
        let log = dir.appendingPathComponent(one + ".jsonl")
        write(one, call(60), ago: 0)
        let full = AgentSessions.claude(log, session)
        check(full.contextTokens == 940_001 && full.cacheLife == 3600, "a big chat")
        let squeeze = "{\"type\":\"system\",\"subtype\":\"compact_boundary\",\"timestamp\":\"\(iso(30))\",\"compactMetadata\":{\"preTokens\":940000,\"postTokens\":21000}}\n"
        write(one, call(60) + squeeze, ago: 0)
        let small = AgentSessions.claude(log, session)
        check(small.contextTokens == 21_000 && small.lastRequest == nil && small.cacheExpires == nil, "compacting empties it and ends the cache")
        write(one, call(60) + squeeze + call(5), ago: 0)
        check(AgentSessions.claude(log, session).cacheLife == 3600, "the next reply starts a new cache")
        write(one, call(60) + "{\"type\":\"user\",\"message\":{\"content\":[{\"type\":\"tool_result\",\"content\":\"\(String(repeating: "x", count: 1_300_000))\"}]}}\n", ago: 0)
        var lost = AgentSessions.claude(log, session)
        check(lost.contextTokens == nil, "one long line fills the end of the log")
        lost.fill(from: full)
        check(lost.contextTokens == 940_001 && lost.cacheLife == 3600 && lost.turnOutput == 9, "what was known is kept")
        return bad
    }

    /// The one child of a test shell, or a pid no signal reaches.
    private static func ai_child(_ pid: Int32) -> Int32 {
        var kids = [pid_t](repeating: 0, count: 8)
        let n = proc_listpids(UInt32(PROC_PPID_ONLY), UInt32(pid), &kids, Int32(MemoryLayout<pid_t>.size * kids.count))
        return n > 0 && kids[0] > 1 ? kids[0] : Int32.max
    }
}
#endif
