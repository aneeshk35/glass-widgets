import AppKit
import CSystem

// `GlassWidgets --probe` prints raw sensor readings and exits. Handy for checking a new Mac model.
if CommandLine.arguments.contains("--probe") {
    _ = smc_open()
    print("fans:", smc_read_number("FNum"), "fan0 rpm:", smc_read_number("F0Ac"), "max:", smc_read_number("F0Mx"))
    let net = net_read_totals()
    print("net in/out bytes:", net.ibytes, net.obytes)
    var procs = [ai_proc_t](repeating: ai_proc_t(), count: 32)
    let n = Int(ai_scan(&procs, 32))
    print("ai cli processes:", procs.prefix(n).map { "pid \($0.pid) kind \($0.kind) cpu \($0.cpu_ns / 1_000_000)ms" })
    exit(0)
}

#if DEBUG
// `GlassWidgets --limits-selftest` checks the usage parsers against sample responses, then exits.
AILimitsSelfTest.runIfRequested()
GridSelfTest.runIfRequested()
// `GlassWidgets --selftest` runs every widget group's checks on made-up data, then exits.
if CommandLine.arguments.contains("--selftest") {
    let groups: [(String, () -> [String])] = [
        ("agent tools", AgentToolsSelfTest.run), ("github and ops", GitHubAndOpsSelfTest.run), ("local code", LocalCodeSelfTest.run),
        ("models", ModelsSelfTest.run), ("day", DaySelfTest.run), ("desk", DeskSelfTest.run), ("servers", ServersSelfTest.run),
        ("agents live", AgentsLiveSelfTest.run), ("agent metrics", AgentMetricsSelfTest.run), ("shared", SharedSelfTest.run), ("agent logs", AgentLogsSelfTest.run), ("school", SchoolSelfTest.run),
    ]
    var failed = 0
    for (name, run) in groups {
        let failures = run()
        failed += failures.count
        print("\(name): \(failures.isEmpty ? "passed" : "\(failures.count) FAILED")")
        failures.forEach { print("   ", $0) }
    }
    exit(failed == 0 ? 0 : 1)
}
#endif

// `GlassWidgets --ai-probe` runs one screen scan and one session-log read, then prints what it found:
// counts, roles and flags only, never text from a chat.
if CommandLine.arguments.contains("--ai-probe") {
    AIProbe.run()
    exit(0)
}

// A bare test build never opens windows on the person's screen: with no known flag it just quits.
// Only the packaged app (or GLASS_ALLOW_UI=1) runs for real.
if Bundle.main.bundleIdentifier == nil, ProcessInfo.processInfo.environment["GLASS_ALLOW_UI"] != "1",
   !["--widget-sheet", "--layout-sheet", "--window-preview"].contains(where: CommandLine.arguments.contains) {
    print("Not opening the app from a bare build. Use scripts/build-app.sh, or set GLASS_ALLOW_UI=1.")
    exit(2)
}

let app = NSApplication.shared
let delegate = AppDelegate()
app.delegate = delegate
app.setActivationPolicy(.accessory)
app.run()

enum AIProbe {
    static func run() {
        let repeats = Int(ProcessInfo.processInfo.environment["GLASS_AI_PROBE_REPEAT"] ?? "") ?? 5
        print("Accessibility:", AccessibilityAccess.isGranted ? "granted" : "not granted")

        let reader = AIScreenReader()
        // Electron apps and browsers build their tree a moment after they're first asked.
        let warmup = reader.scan(checkNotices: false, collectStats: true)
        let asked = warmup.stats.filter { !$0.flags.isEmpty }
        if !asked.isEmpty {
            print("Asked for accessibility trees:", asked.map { "\($0.appName) (\($0.flags.joined(separator: ", ")))" }.joined(separator: "; "))
            Thread.sleep(forTimeInterval: 1.5)
        }
        let first = reader.scan(checkNotices: true, collectStats: true)
        for s in first.stats {
            let areas = s.webAreas.sorted { $0.key < $1.key }.map { "\($0.key) \($0.value)" }.joined(separator: ", ")
            print("\(s.appName) [\(s.bundleID)]")
            print("  windows \(s.windows)\(s.minimized > 0 ? " (+\(s.minimized) minimized, skipped)" : "")"
                  + " · web areas: \(areas.isEmpty ? "none" : areas)")
            print("  stop buttons \(s.stopButtons) · Code tab stop buttons \(s.codeTabStops)"
                  + " · limit notice \(s.notice ? "yes" : "no") · \(s.nodes) nodes · \(String(format: "%.1f", s.ms)) ms"
                  + (s.flags.isEmpty ? "" : " · set \(s.flags.joined(separator: ", "))") + (s.truncated ? " · budget hit" : ""))
        }
        if first.stats.isEmpty { print("No AI apps or browsers with windows") }
        for site in AISite.allCases {
            let mine = first.surfaces.filter { $0.site == site }
            guard !mine.isEmpty else { continue }
            print("  → \(site.title): \(mine.map { "\($0.appName): \($0.views) open, \($0.writing) writing, \($0.codeTabWriting) in Code tab, limited \($0.limited.map { $0 ? "yes" : "no" } ?? "?")" }.joined(separator: "; "))")
        }
        print(String(format: "Scan with limit notices: %.1f ms", first.ms))

        // Steady-state cost: the app scans every 2 seconds and reads notices on every fifth scan.
        for notices in [false, true] {
            var total = 0.0
            let cpuBefore = cpuSeconds()
            for _ in 0..<repeats { total += reader.scan(checkNotices: notices).ms }
            let cpu = (cpuSeconds() - cpuBefore) / Double(max(repeats, 1)) * 1000
            print(String(format: "Average scan %@ notices over %d runs: %.1f ms wall, %.1f ms CPU in this process",
                         notices ? "with" : "without", repeats, total / Double(max(repeats, 1)), cpu))
        }

        let logs = AISessionLogs()
        var buffer = [ai_proc_t](repeating: ai_proc_t(), count: 64)
        let n = Int(ai_scan(&buffer, 64))
        let t0 = Date()
        let processes = logs.processes(from: Array(buffer.prefix(n)))
        let snapshot = logs.read(processes)
        let logMs = Date().timeIntervalSince(t0) * 1000
        // A later tick only re-reads files that changed.
        Thread.sleep(forTimeInterval: 2)
        let t1 = Date()
        _ = logs.read(logs.processes(from: Array(buffer.prefix(n))))
        let cachedMs = Date().timeIntervalSince(t1) * 1000

        for site in [AISite.claude, .chatgpt, .gemini] {
            let procs = processes.filter { $0.site == site }
            let sessions = snapshot.sessions.filter { $0.site == site }
            let name = site.cliName ?? site.title
            if site == .gemini { print("\(name): \(procs.count) processes (no logs read)"); continue }
            let working = sessions.filter { $0.state == .working }.count
            let waiting = sessions.filter { $0.state == .waiting }.count
            for p in procs {
                let cwd = p.info.flatMap { AISessionLogs.string($0.cwd) } ?? ""
                let session = p.info.flatMap { AISessionLogs.string($0.session) } ?? ""
                print("  pid \(p.pid): folder \(cwd.isEmpty ? "unknown" : AISessionLogs.projectName(cwd)), session id in args \(session.isEmpty ? "no" : "yes"), host \(p.info?.host ?? -1)")
            }
            print("\(name): \(procs.count) processes · \(sessions.count) sessions · \(working) working · \(waiting) waiting · \(sessions.count - working - waiting) idle")
            for s in sessions {
                print("  \(s.project.isEmpty ? "(no folder)" : s.project): \(s.state)\(s.helpers > 0 ? ", \(s.helpers) helpers working" : "")\(s.inApp ? ", in app" : "")")
            }
        }
        print("Claude Code limit notice in logs:", snapshot.claudeLimited ? "yes" : "no")
        if snapshot.codexWindows.isEmpty {
            print("Codex rate limits: none in logs")
        } else {
            let df = DateFormatter()
            df.dateStyle = .short
            df.timeStyle = .short
            for w in snapshot.codexWindows {
                print("Codex \(w.label): \(Int(((w.usedFraction ?? 0) * 100).rounded()))% used, resets \(w.resetsAt.map(df.string(from:)) ?? "?")")
            }
            print("  recorded \(snapshot.codexWindowsAt.map(df.string(from:)) ?? "?") · limited \(snapshot.codexLimited ? "yes" : "no")")
        }
        print(String(format: "Session logs: %.1f ms first read, %.1f ms two seconds later", logMs, cachedMs))
        reader.reset()
    }

    private static func cpuSeconds() -> Double {
        var usage = rusage()
        getrusage(RUSAGE_SELF, &usage)
        return Double(usage.ru_utime.tv_sec + usage.ru_stime.tv_sec) + Double(usage.ru_utime.tv_usec + usage.ru_stime.tv_usec) / 1e6
    }
}
