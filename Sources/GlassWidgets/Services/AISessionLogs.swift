import CSystem
import Foundation

/// One Claude Code or Codex session running on this Mac.
struct CodeSession: Equatable, Identifiable {
    enum State: Equatable { case working, waiting, idle }

    var id: String
    var site: AISite            // .claude for Claude Code, .chatgpt for Codex
    /// The project folder's name. Never anything from the conversation.
    var project: String
    var state: State
    /// Subagents of this session that are working (counted as part of the session, not as prompts).
    var helpers: Int
    /// Started by the Claude or ChatGPT desktop app rather than a terminal.
    var inApp: Bool
    var lastActivity: Date
    /// The full path of the project folder, or "".
    var cwd = ""
    /// nil for a thread inside the ChatGPT app, which shares one process.
    var pid: Int32?
    /// The session's own log.
    var log: URL?

    var working: Bool { state == .working }
}

/// An AI command-line process found by the process scan.
struct AIProcess {
    var pid: Int32
    var site: AISite
    var info: ai_proc_info_t?
}

struct SessionLogSnapshot {
    var sessions: [CodeSession] = []
    var geminiCLI = 0
    /// Claude Code's last reply in a live session was a usage-limit error.
    var claudeLimited = false
    var claudeResetText: String?
    /// Latest Codex rate limits, with the time Codex recorded them.
    var codexWindows: [UsageWindow] = []
    var codexWindowsAt: Date?
    var codexLimited = false
}

/// Exact session state from the logs Claude Code and Codex write as they work:
/// `~/.claude/projects/<project>/<session>.jsonl` and `~/.codex/sessions/YYYY/MM/DD/rollout-*.jsonl`.
///
/// Only the last 64 KB of a recently changed file is read, and only entry types, stop reasons, tool
/// names and timestamps are looked at. Message text is never kept. Not thread-safe: use one queue.
final class AISessionLogs {
    /// A turn with no new log line for this long is treated as finished. Tool calls time out after
    /// 10 minutes, so a longer silence means the session was stopped.
    static let staleAfter: TimeInterval = 11 * 60
    /// A tool call that has written nothing for this long, with no command of its own running, is
    /// waiting for the person to allow it. These tools finish in a moment once allowed…
    static let quickToolSilence: TimeInterval = 5
    static let quickTools: Set<String> = ["Bash", "Edit", "MultiEdit", "Write", "NotebookEdit", "Read", "Glob", "Grep", "LS"]
    /// …while web and MCP tools can work silently for a while, so they get longer.
    static let slowToolSilence: TimeInterval = 60
    /// Tools that wait on other work by design (subagents, whose own logs show whether they work,
    /// workflows, background output): never taken for a permission question.
    static let waitingTools: Set<String> = ["Task", "Agent", "Workflow", "TaskOutput", "BashOutput", "Monitor"]
    private let tailBytes = 64 * 1024

    private struct FileStamp: Equatable { var mtime: Date; var size: UInt64; var created = Date.distantPast }

    struct ClaudeTail {
        var state: CodeSession.State?
        var limited = false
        var resetText: String?
        var at: Date?
        /// The last entry asks to run these tools (other than a question for the person), and nothing
        /// came back yet: either they're running, or Claude Code is asking for permission to run them.
        var pendingTools: [String] = []
    }
    struct CodexTail {
        var working: Bool?
        var rateLimits: [String: Any]?
        var rateLimitsAt: Date?
    }
    private struct CodexMeta { var cwd: String; var inApp: Bool; var subagent: Bool }

    private var claudeCache: [String: (FileStamp, ClaudeTail)] = [:]
    private var codexCache: [String: (FileStamp, CodexTail)] = [:]
    private var codexMeta: [String: CodexMeta] = [:]
    /// Rollouts whose first line couldn't be read, with their size then, so they're retried only once they grow.
    private var codexMetaMisses: [String: UInt64] = [:]
    private var infoCache: [Int32: ai_proc_info_t] = [:]
    private var projectDirs: [String: URL] = [:]
    /// Processes that moved from the session named in their arguments to a newer file (after /clear).
    private var movedTo: [Int32: String] = [:]
    /// The file picked for a process that nothing names, kept so two of them can't trade files.
    private var guessed: [Int32: String] = [:]
    private var dirListings: [String: (mtime: Date, files: [String])] = [:]
    private var lastFullCodexScan = Date.distantPast
    private var olderCodexDirs: [URL] = []
    private var olderCodexRoots: [URL] = []
    private let fm = FileManager.default

    // MARK: Roots

    /// Where a process keeps its logs: CLAUDE_CONFIG_DIR / CODEX_HOME from its own environment (an
    /// app opened from the Dock doesn't see variables set in ~/.zshrc), then this app's, then the default.
    private func roots(_ fromProcess: String?, env key: String, fallback: String, sub: String) -> [URL] {
        var dirs: [String] = []
        if let d = fromProcess, !d.isEmpty { dirs.append(d) }
        if let d = ProcessInfo.processInfo.environment[key], !d.isEmpty { dirs.append(d) }
        dirs.append(fallback)
        var seen = Set<String>()
        return dirs.compactMap { d in
            let url = URL(fileURLWithPath: (d as NSString).expandingTildeInPath).appendingPathComponent(sub).standardizedFileURL
            return seen.insert(url.path).inserted ? url : nil
        }
    }

    private func claudeProjectRoots(_ info: ai_proc_info_t?) -> [URL] {
        roots(info.flatMap { Self.string($0.claude_dir) }, env: "CLAUDE_CONFIG_DIR", fallback: "~/.claude", sub: "projects")
    }

    private func codexSessionRoots(_ procs: [AIProcess]) -> [URL] {
        var all: [URL] = []
        for p in procs + [AIProcess(pid: 0, site: .chatgpt, info: nil)] {
            for root in roots(p.info.flatMap { Self.string($0.codex_home) }, env: "CODEX_HOME", fallback: "~/.codex", sub: "sessions")
            where !all.contains(root) { all.append(root) }
        }
        return all
    }

    // MARK: Read

    /// Turns the raw process scan into processes with their working folder and session id.
    func processes(from scan: [ai_proc_t]) -> [AIProcess] {
        var result: [AIProcess] = []
        var alive = Set<Int32>()
        for p in scan {
            let site: AISite
            switch Int(p.kind) {
            case Int(AI_KIND_CLAUDE): site = .claude
            case Int(AI_KIND_CODEX): site = .chatgpt
            case Int(AI_KIND_GEMINI): site = .gemini
            default: continue
            }
            alive.insert(p.pid)
            var info = infoCache[p.pid]
            if info == nil {
                var fresh = ai_proc_info_t()
                if ai_proc_info(p.pid, &fresh) == 0 { info = fresh; infoCache[p.pid] = fresh }
            }
            result.append(AIProcess(pid: p.pid, site: site, info: info))
        }
        infoCache = infoCache.filter { alive.contains($0.key) }
        return result
    }

    func read(_ processes: [AIProcess], now: Date = Date()) -> SessionLogSnapshot {
        var snapshot = SessionLogSnapshot()
        snapshot.geminiCLI = processes.filter { $0.site == .gemini }.count
        readClaude(processes.filter { $0.site == .claude }, now: now, into: &snapshot)
        readCodex(processes.filter { $0.site == .chatgpt }, now: now, into: &snapshot)
        snapshot.sessions.sort { a, b in
            if a.state != b.state { return rank(a.state) < rank(b.state) }
            return a.lastActivity > b.lastActivity
        }
        return snapshot
    }

    private func rank(_ s: CodeSession.State) -> Int {
        switch s { case .working: return 0; case .waiting: return 1; case .idle: return 2 }
    }

    // MARK: Claude Code

    private func readClaude(_ procs: [AIProcess], now: Date, into snapshot: inout SessionLogSnapshot) {
        // Group live processes by project folder, then give each one its session file: the one named
        // in its arguments, or else the most recently written file nobody else claimed.
        var claimed = Set<String>()
        var pending: [(AIProcess, URL)] = []
        var named: [(AIProcess, URL, URL)] = []
        var assigned: [(AIProcess, URL?)] = []
        var unnamed: [String: Int] = [:]
        for p in procs {
            guard let info = p.info, let cwd = Self.string(info.cwd), !cwd.isEmpty,
                  let dir = projectDir(for: cwd, roots: claudeProjectRoots(info)) else {
                // Still a live session, just without a log we can find.
                assigned.append((p, nil))
                continue
            }
            // Claude Code's own record of the process is right even after /clear.
            if let session = recordedSession(p) {
                let file = dir.appendingPathComponent(session + ".jsonl")
                guard fm.fileExists(atPath: file.path) else { assigned.append((p, nil)); continue }
                claimed.insert(file.path)
                assigned.append((p, file))
                continue
            }
            // With --fork-session the id names the session it copied, and it writes a new file.
            if info.fork_session == 0, let session = Self.string(info.session), !session.isEmpty {
                let file = dir.appendingPathComponent(session + ".jsonl")
                if fm.fileExists(atPath: file.path) {
                    claimed.insert(file.path)
                    if let moved = movedTo[p.pid], fm.fileExists(atPath: moved) { claimed.insert(moved) }
                    named.append((p, dir, file))
                    continue
                }
            }
            unnamed[dir.path, default: 0] += 1
            if let path = guessed[p.pid], fm.fileExists(atPath: path) {
                claimed.insert(path)
                if let moved = movedTo[p.pid], fm.fileExists(atPath: moved) { claimed.insert(moved) }
                named.append((p, dir, URL(fileURLWithPath: path)))
                continue
            }
            pending.append((p, dir))
        }
        for (p, dir) in pending {
            let file = recentFiles(in: dir).first { !claimed.contains($0.path) }
            // A file last written before this process started belongs to an earlier session.
            if let file, let stamp = stamp(file), stamp.mtime >= started(p).addingTimeInterval(-5) {
                claimed.insert(file.path)
                guessed[p.pid] = file.path
                assigned.append((p, file))
            } else {
                assigned.append((p, nil))
            }
        }
        // A process keeps the id it was started with in its arguments after /clear or /resume moves it
        // to another file. A file nobody claimed that was created after this process started and after
        // its current file was last written is where it went.
        for (p, dir, file) in named {
            var current = file
            if let moved = movedTo[p.pid], fm.fileExists(atPath: moved) { current = URL(fileURLWithPath: moved) }
            if let currentStamp = stamp(current),
               let newer = recentFiles(in: dir).first(where: { !claimed.contains($0.path) }),
               let s = stamp(newer), s.mtime > currentStamp.mtime,
               s.created >= started(p).addingTimeInterval(-5), s.created >= currentStamp.mtime.addingTimeInterval(-5) {
                current = newer
                claimed.insert(newer.path)
            }
            if current != file { movedTo[p.pid] = current.path } else { movedTo[p.pid] = nil }
            assigned.append((p, current))
        }
        let alive = Set(procs.map(\.pid))
        movedTo = movedTo.filter { alive.contains($0.key) }
        guessed = guessed.filter { alive.contains($0.key) }

        for (p, file) in assigned {
            let cwd = p.info.flatMap { Self.string($0.cwd) } ?? ""
            let inApp = p.info?.host == Int32(AI_HOST_CLAUDE_APP)
            guard let file, let stamp = stamp(file) else {
                // Started, nothing sent yet (or its logs aren't where we can find them).
                snapshot.sessions.append(CodeSession(id: "pid-\(p.pid)", site: .claude, project: Self.projectName(cwd),
                                                     state: .idle, helpers: 0, inApp: inApp, lastActivity: .distantPast,
                                                     cwd: cwd, pid: p.pid))
                continue
            }
            let tail = claudeTail(file, stamp: stamp)
            let sessionID = file.deletingPathExtension().lastPathComponent
            let helpers = workingHelpers(of: file.deletingPathExtension(), now: now)
            var state = tail.state ?? (now.timeIntervalSince(stamp.mtime) < 60 ? .working : .idle)
            // With two guessed files in one folder, the process looked at may be the other one's.
            let sure = guessed[p.pid] == nil || unnamed[file.deletingLastPathComponent().path, default: 0] < 2
            if state == .working, helpers.count == 0, sure, awaitingPermission(p, tail: tail, mtime: stamp.mtime, now: now) {
                state = .waiting
            }
            if state == .working, now.timeIntervalSince(stamp.mtime) > Self.staleAfter, !runsCommand(p, tail: tail, mtime: stamp.mtime) { state = .idle }
            if helpers.count > 0, state == .idle { state = .working }
            snapshot.sessions.append(CodeSession(id: sessionID, site: .claude, project: Self.projectName(cwd),
                                                 state: state, helpers: helpers.count, inApp: inApp,
                                                 lastActivity: max(stamp.mtime, helpers.latest),
                                                 cwd: cwd, pid: p.pid, log: file))
            if tail.limited, let at = tail.at, now.timeIntervalSince(at) < 5 * 3600 {
                snapshot.claudeLimited = true
                snapshot.claudeResetText = snapshot.claudeResetText ?? tail.resetText
            }
        }
    }

    private func started(_ p: AIProcess) -> Date {
        Date(timeIntervalSince1970: TimeInterval(p.info?.start_sec ?? 0))
    }

    /// The session a process is in now, from `~/.claude/sessions/<pid>.json`, which newer versions of
    /// Claude Code keep while they run. A record older than the process was left by another one.
    private func recordedSession(_ p: AIProcess) -> String? {
        for root in claudeProjectRoots(p.info) {
            let file = root.deletingLastPathComponent().appendingPathComponent("sessions/\(p.pid).json")
            guard let data = try? Data(contentsOf: file), let json = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
                  (json["pid"] as? NSNumber)?.int32Value == p.pid, let id = json["sessionId"] as? String, UUID(uuidString: id) != nil,
                  let at = (json["startedAt"] as? NSNumber)?.doubleValue, at / 1000 >= started(p).timeIntervalSince1970 - 2 else { continue }
            return id
        }
        return nil
    }

    /// Whether a command started for the pending tool call is still going, however long it's been silent.
    private func runsCommand(_ p: AIProcess, tail: ClaudeTail, mtime: Date) -> Bool {
        !tail.pendingTools.isEmpty && Double(ai_newest_child_start_ms(p.pid)) >= (tail.at ?? mtime).timeIntervalSince1970 * 1000 - 2000
    }

    /// Claude Code writes nothing while it asks for permission to run a tool, so a tool call that has
    /// gone quiet is either running or waiting for the person. Running tools that take a while start a
    /// command (Bash, hooks), so a call with no child process started since it was logged is waiting.
    private func awaitingPermission(_ p: AIProcess, tail: ClaudeTail, mtime: Date, now: Date) -> Bool {
        guard !tail.pendingTools.isEmpty, !tail.pendingTools.contains(where: Self.waitingTools.contains) else { return false }
        let quick = tail.pendingTools.allSatisfy(Self.quickTools.contains)
        guard now.timeIntervalSince(mtime) > (quick ? Self.quickToolSilence : Self.slowToolSilence) else { return false }
        let child = ai_newest_child_start_ms(p.pid)
        guard child >= 0 else { return false }
        let askedAt = (tail.at ?? mtime).timeIntervalSince1970 * 1000
        return Double(child) < askedAt - 2000
    }

    /// Claude Code names a project folder after its path with every non-alphanumeric character
    /// replaced by "-", cut to 200 characters plus a hash when longer.
    private func projectDir(for cwd: String, roots: [URL]) -> URL? {
        for root in roots {
            if let dir = projectDir(for: cwd, root: root) { return dir }
        }
        return nil
    }

    private func projectDir(for cwd: String, root: URL) -> URL? {
        let cacheKey = root.path + "\u{0}" + cwd
        if let cached = projectDirs[cacheKey] { return cached }
        // Per UTF-16 unit, like the JavaScript it mirrors.
        let sanitized = String(cwd.utf16.map { unit -> Character in
            let isAlnum = (48...57).contains(unit) || (65...90).contains(unit) || (97...122).contains(unit)
            return isAlnum ? Character(Unicode.Scalar(UInt8(unit))) : "-"
        })
        var dir: URL?
        let exact = root.appendingPathComponent(sanitized)
        if fm.fileExists(atPath: exact.path) {
            dir = exact
        } else if sanitized.count > 200, let names = try? fm.contentsOfDirectory(atPath: root.path) {
            let prefix = String(sanitized.prefix(200))
            dir = names.first { $0.hasPrefix(prefix) }.map { root.appendingPathComponent($0) }
        }
        if let dir { projectDirs[cacheKey] = dir }
        return dir
    }

    /// Top-level session files in a project folder, newest first. Re-listed only when the folder changes.
    private func recentFiles(in dir: URL) -> [URL] {
        guard let dirStamp = stamp(dir) else { return [] }
        var names: [String]
        if let cached = dirListings[dir.path], cached.mtime == dirStamp.mtime {
            names = cached.files
        } else {
            names = ((try? fm.contentsOfDirectory(atPath: dir.path)) ?? []).filter { $0.hasSuffix(".jsonl") }
            dirListings[dir.path] = (dirStamp.mtime, names)
        }
        let stamped = names.compactMap { name -> (URL, Date)? in
            let url = dir.appendingPathComponent(name)
            return stamp(url).map { (url, $0.mtime) }
        }
        return stamped.sorted { $0.1 > $1.1 }.map(\.0)
    }

    /// Subagent transcripts live in `<session>/subagents/**`. Ones still working keep the session working.
    private func workingHelpers(of sessionDir: URL, now: Date) -> (count: Int, latest: Date) {
        let root = sessionDir.appendingPathComponent("subagents")
        guard fm.fileExists(atPath: root.path),
              let walker = fm.enumerator(at: root, includingPropertiesForKeys: [.contentModificationDateKey, .fileSizeKey],
                                         options: [.skipsHiddenFiles]) else { return (0, .distantPast) }
        var count = 0
        var latest = Date.distantPast
        var seen = 0
        for case let url as URL in walker {
            seen += 1
            if seen > 2000 { break }
            guard url.pathExtension == "jsonl", url.lastPathComponent.hasPrefix("agent-"),
                  let values = try? url.resourceValues(forKeys: [.contentModificationDateKey, .fileSizeKey]),
                  let mtime = values.contentModificationDate else { continue }
            guard now.timeIntervalSince(mtime) < Self.staleAfter else { continue }
            let stamp = FileStamp(mtime: mtime, size: UInt64(values.fileSize ?? 0))
            let state = claudeTail(url, stamp: stamp, subagent: true).state ?? (now.timeIntervalSince(mtime) < 60 ? .working : .idle)
            if state == .working { count += 1; latest = max(latest, mtime) }
        }
        return (count, latest)
    }

    /// Every entry in a subagent's own log is marked as a side chain, so those aren't skipped there.
    private func claudeTail(_ file: URL, stamp: FileStamp, subagent: Bool = false) -> ClaudeTail {
        if let cached = claudeCache[file.path], cached.0 == stamp { return cached.1 }
        var tail = ClaudeTail()
        // A line can be bigger than the usual window (a long tool result), so widen once if needed.
        for bytes in [tailBytes, 1024 * 1024] {
            guard let lines = readTail(file, bytes: bytes, size: stamp.size) else { break }
            if let found = Self.parseClaude(lines, includeSidechain: subagent) { tail = found; break }
            if UInt64(bytes) >= stamp.size { break }
        }
        claudeCache[file.path] = (stamp, tail)
        if claudeCache.count > 400 { claudeCache = claudeCache.filter { $0.key == file.path || Date().timeIntervalSince($0.value.0.mtime) < 3600 } }
        return tail
    }

    /// Works out the state from the last meaningful entry. Bookkeeping entries (titles, snapshots,
    /// queue operations, hook summaries, compaction summaries...) are skipped. Side-chain entries belong
    /// to subagents, so a session's own log skips them; a subagent's log is all side chain.
    static func parseClaude(_ lines: [Data], includeSidechain: Bool = false) -> ClaudeTail? {
        for line in lines.reversed() {
            // Most lines are bookkeeping; only parse the ones that can be a turn.
            guard claudeMarkers.contains(where: { line.range(of: $0) != nil }) else { continue }
            guard let entry = (try? JSONSerialization.jsonObject(with: line)) as? [String: Any],
                  let type = entry["type"] as? String else { continue }
            let at = (entry["timestamp"] as? String).flatMap(Self.date)
            switch type {
            case "assistant":
                if !includeSidechain, entry["isSidechain"] as? Bool == true { continue }
                if entry["isApiErrorMessage"] as? Bool == true {
                    if entry["error"] as? String == "rate_limit" {
                        return ClaudeTail(state: .idle, limited: true, resetText: resetText(entry), at: at)
                    }
                    return ClaudeTail(state: .idle, at: at)
                }
                guard let message = entry["message"] as? [String: Any] else { continue }
                switch message["stop_reason"] as? String {
                case "end_turn", "stop_sequence", "max_tokens", "refusal":
                    return ClaudeTail(state: .idle, at: at)
                case "tool_use":
                    // A question for the user, or a plan waiting for approval.
                    // Each content block is its own entry, so this one may be the thinking or text before the call.
                    let tools = (message["content"] as? [[String: Any]] ?? [])
                        .filter { $0["type"] as? String == "tool_use" }.compactMap { $0["name"] as? String }
                    let asks = tools.contains { $0 == "AskUserQuestion" || $0 == "ExitPlanMode" }
                    return ClaudeTail(state: asks ? .waiting : .working, at: at, pendingTools: asks ? [] : tools)
                default:
                    return ClaudeTail(state: .working, at: at)
                }
            case "user":
                if entry["isMeta"] as? Bool == true || (!includeSidechain && entry["isSidechain"] as? Bool == true) { continue }
                // The summary /compact leaves (shown in the transcript only) isn't a prompt. Before it
                // comes the turn it summarised: finished for a manual /compact, mid-turn for an automatic one.
                if entry["isCompactSummary"] as? Bool == true || entry["isVisibleInTranscriptOnly"] as? Bool == true { continue }
                guard let message = entry["message"] as? [String: Any] else { continue }
                if let text = message["content"] as? String {
                    // Slash commands and ! shell commands don't start a turn by themselves.
                    if text.hasPrefix("<command-") || text.hasPrefix("<local-command") || text.hasPrefix("<bash-") { continue }
                    if text.hasPrefix("[Request interrupted") { return ClaudeTail(state: .idle, at: at) }
                    return ClaudeTail(state: .working, at: at)
                }
                let blocks = message["content"] as? [[String: Any]] ?? []
                if blocks.contains(where: { ($0["text"] as? String)?.hasPrefix("[Request interrupted") == true }) {
                    return ClaudeTail(state: .idle, at: at)
                }
                return ClaudeTail(state: .working, at: at)
            case "system":
                // Retrying after an API error.
                if entry["subtype"] as? String == "api_error" { return ClaudeTail(state: .working, at: at) }
                continue
            default:
                continue
            }
        }
        return nil
    }

    private static let claudeMarkers = ["\"type\":\"assistant\"", "\"type\":\"user\"", "\"type\":\"system\""].map { Data($0.utf8) }

    /// The reset time from Claude Code's limit message ("You've hit your limit · resets 3pm"), at most 40 characters.
    private static func resetText(_ entry: [String: Any]) -> String? {
        let blocks = (entry["message"] as? [String: Any])?["content"] as? [[String: Any]] ?? []
        for block in blocks {
            guard let text = block["text"] as? String, let reset = LimitNotice.match(text), !reset.isEmpty else { continue }
            return reset
        }
        return nil
    }

    // MARK: Codex

    private func readCodex(_ procs: [AIProcess], now: Date, into snapshot: inout SessionLogSnapshot) {
        let files = codexFiles(roots: codexSessionRoots(procs), now: now)

        var rateLimits: [String: Any]?
        var rateLimitsAt: Date?
        func noteRateLimits(_ tail: CodexTail) {
            guard let rl = tail.rateLimits, let at = tail.rateLimitsAt else { return }
            if rateLimitsAt == nil || at > rateLimitsAt! { rateLimits = rl; rateLimitsAt = at }
        }

        // Rate limits are per account, so the newest file has the latest numbers even when no session runs.
        if let newest = files.first { noteRateLimits(codexTail(newest.0, stamp: newest.1)) }

        func session(_ file: URL, _ stamp: FileStamp, _ meta: CodexMeta?, pid: Int32? = nil) -> CodeSession {
            let tail = codexTail(file, stamp: stamp)
            noteRateLimits(tail)
            var working = tail.working ?? (now.timeIntervalSince(stamp.mtime) < 60)
            if working, now.timeIntervalSince(stamp.mtime) > Self.staleAfter { working = false }
            return CodeSession(id: file.lastPathComponent, site: .chatgpt, project: Self.projectName(meta?.cwd ?? ""),
                               state: working ? .working : .idle, helpers: 0, inApp: meta?.inApp ?? false,
                               lastActivity: stamp.mtime, cwd: meta?.cwd ?? "", pid: pid, log: file)
        }

        // A terminal's `codex` (or `codex exec`) writes one rollout: the newest one in its folder written
        // since it started. It's shown for as long as the process lives, working or not.
        var claimed = Set<String>()
        var unmatched = 0
        for p in procs {
            guard let info = p.info, info.host != Int32(AI_HOST_CODEX_APP), let cwd = Self.string(info.cwd), !cwd.isEmpty else {
                unmatched += 1
                continue
            }
            let since = started(p).addingTimeInterval(-5)
            let match = files.first { file, stamp in
                guard stamp.mtime >= since, !claimed.contains(file.path), let meta = codexMeta(file, stamp: stamp) else { return false }
                return !meta.subagent && meta.cwd == cwd
            }
            if let (file, stamp) = match {
                claimed.insert(file.path)
                snapshot.sessions.append(session(file, stamp, codexMeta(file, stamp: stamp), pid: p.pid))
            } else {
                snapshot.sessions.append(CodeSession(id: "pid-\(p.pid)", site: .chatgpt, project: Self.projectName(cwd),
                                                     state: .idle, helpers: 0, inApp: false, lastActivity: .distantPast,
                                                     cwd: cwd, pid: p.pid))
            }
        }

        // The ChatGPT/Codex app runs one built-in Codex for all its threads, so while it's running, its
        // recently written rollouts are its sessions. Rollouts a terminal started are left out: their
        // process has ended, or it claimed them above.
        if unmatched > 0 {
            for (file, stamp) in files where now.timeIntervalSince(stamp.mtime) < Self.staleAfter && !claimed.contains(file.path) {
                let meta = codexMeta(file, stamp: stamp)
                if meta?.subagent == true || meta?.inApp == false { continue }
                snapshot.sessions.append(session(file, stamp, meta))
            }
        }

        if let rateLimits, let at = rateLimitsAt {
            // A window that has reset since Codex last wrote says nothing about now.
            snapshot.codexWindows = Self.usageWindows(rateLimits, recordedAt: at).filter { $0.resetsAt.map { $0 > now } ?? true }
            snapshot.codexWindowsAt = at
            snapshot.codexLimited = snapshot.codexWindows.contains {
                ($0.usedFraction ?? 0) >= 1 && ($0.resetsAt.map { $0 > now } ?? true)
            }
        }
    }

    /// Rollouts from the last week, newest first. A resumed session keeps writing to its original
    /// file, which lives in the folder of the day it started.
    private func codexFiles(roots: [URL], now: Date) -> [(URL, FileStamp)] {
        let calendar = Calendar.current
        var dirs: [URL] = []
        for root in roots {
            for back in 0..<7 {
                guard let day = calendar.date(byAdding: .day, value: -back, to: now) else { continue }
                let c = calendar.dateComponents([.year, .month, .day], from: day)
                dirs.append(root.appendingPathComponent(String(format: "%04d/%02d/%02d", c.year ?? 0, c.month ?? 0, c.day ?? 0)))
            }
        }
        // Once a minute, look through every day folder for older sessions that were resumed.
        if now.timeIntervalSince(lastFullCodexScan) > 60 || roots != olderCodexRoots {
            lastFullCodexScan = now
            olderCodexRoots = roots
            olderCodexDirs = roots.flatMap(allCodexDayDirs).filter { dir in
                !dirs.contains(dir) && ((try? fm.contentsOfDirectory(atPath: dir.path)) ?? []).contains { name in
                    stamp(dir.appendingPathComponent(name)).map { now.timeIntervalSince($0.mtime) < Self.staleAfter } ?? false
                }
            }
        }
        dirs += olderCodexDirs

        var result: [(URL, FileStamp)] = []
        for dir in dirs {
            guard let dirStamp = stamp(dir) else { continue }
            var names: [String]
            if let cached = dirListings[dir.path], cached.mtime == dirStamp.mtime {
                names = cached.files
            } else {
                names = ((try? fm.contentsOfDirectory(atPath: dir.path)) ?? []).filter { $0.hasPrefix("rollout-") && $0.hasSuffix(".jsonl") }
                dirListings[dir.path] = (dirStamp.mtime, names)
            }
            for name in names {
                let url = dir.appendingPathComponent(name)
                if let s = stamp(url) { result.append((url, s)) }
            }
        }
        return result.sorted { $0.1.mtime > $1.1.mtime }
    }

    private func allCodexDayDirs(_ root: URL) -> [URL] {
        func subdirs(_ url: URL) -> [URL] {
            ((try? fm.contentsOfDirectory(atPath: url.path)) ?? []).filter { Int($0) != nil }.map { url.appendingPathComponent($0) }
        }
        return subdirs(root).flatMap(subdirs).flatMap(subdirs).prefix(2000).map { $0 }
    }

    private func codexTail(_ file: URL, stamp: FileStamp) -> CodexTail {
        if let cached = codexCache[file.path], cached.0 == stamp { return cached.1 }
        var tail = CodexTail()
        if let lines = readTail(file, bytes: tailBytes, size: stamp.size) {
            tail = Self.parseCodex(lines)
        }
        codexCache[file.path] = (stamp, tail)
        return tail
    }

    /// A turn runs from `task_started` to `task_complete` (or `turn_aborted`). Rate limits ride along
    /// on `token_count` events.
    static func parseCodex(_ lines: [Data]) -> CodexTail {
        var tail = CodexTail()
        for line in lines.reversed() {
            if tail.working != nil && tail.rateLimits != nil { break }
            guard let entry = (try? JSONSerialization.jsonObject(with: line)) as? [String: Any],
                  entry["type"] as? String == "event_msg",
                  let payload = entry["payload"] as? [String: Any],
                  let kind = payload["type"] as? String else { continue }
            switch kind {
            case "task_started":
                if tail.working == nil { tail.working = true }
            case "task_complete", "turn_aborted":
                if tail.working == nil { tail.working = false }
            case "token_count":
                if tail.rateLimits == nil, let rl = payload["rate_limits"] as? [String: Any] {
                    tail.rateLimits = rl
                    tail.rateLimitsAt = (entry["timestamp"] as? String).flatMap(Self.date)
                }
            default:
                break
            }
        }
        return tail
    }

    /// The first line (`session_meta`) says where the session runs and what started it. It can be
    /// long (it holds the system instructions), so up to 512 KB are read, once per file.
    private func codexMeta(_ file: URL, stamp: FileStamp) -> CodexMeta? {
        if let cached = codexMeta[file.path] { return cached }
        // A first line that couldn't be read is tried again only once the file has grown (it may have
        // been half written), and never once it's past the 512 KB read.
        let headBytes = 512 * 1024
        if let missed = codexMetaMisses[file.path], missed == stamp.size || missed >= UInt64(headBytes) { return nil }
        func miss() -> CodexMeta? {
            codexMetaMisses[file.path] = stamp.size
            return nil
        }
        guard let handle = try? FileHandle(forReadingFrom: file) else { return miss() }
        defer { try? handle.close() }
        guard let head = try? handle.read(upToCount: headBytes),
              let end = head.firstIndex(of: 0x0A),
              let entry = (try? JSONSerialization.jsonObject(with: head[..<end])) as? [String: Any],
              let payload = entry["payload"] as? [String: Any] else { return miss() }
        let originator = (payload["originator"] as? String ?? "").lowercased()
        let meta = CodexMeta(cwd: payload["cwd"] as? String ?? "",
                             inApp: originator.contains("desktop"),
                             subagent: payload["source"] is [String: Any])
        codexMeta[file.path] = meta
        codexMetaMisses[file.path] = nil
        return meta
    }

    static func usageWindows(_ rl: [String: Any], recordedAt: Date) -> [UsageWindow] {
        var windows: [UsageWindow] = []
        for key in ["primary", "secondary"] {
            guard let w = rl[key] as? [String: Any], let used = (w["used_percent"] as? NSNumber)?.doubleValue else { continue }
            let minutes = (w["window_minutes"] as? NSNumber)?.intValue
            var resets: Date?
            if let at = (w["resets_at"] as? NSNumber)?.doubleValue { resets = Date(timeIntervalSince1970: at) }
            else if let s = (w["resets_in_seconds"] as? NSNumber)?.doubleValue { resets = recordedAt.addingTimeInterval(s) }
            windows.append(UsageWindow(id: "codex_\(key)", label: label(minutes: minutes, fallback: key == "primary" ? "Codex" : "Codex weekly"),
                                       usedFraction: min(max(used / 100, 0), 1), remaining: nil, total: nil, resetsAt: resets))
        }
        return windows
    }

    /// Same wording as the account check ("Codex 5-hour", "Codex weekly"), so the source doesn't change the label.
    private static func label(minutes: Int?, fallback: String) -> String {
        guard let m = minutes, m > 0 else { return fallback }
        if m % 60 == 0 { return "Codex \(UsageParsers.windowName(Double(m * 60)))" }
        return "Codex \(m)-minute"
    }

    // MARK: Files

    private func stamp(_ url: URL) -> FileStamp? {
        var st = stat()
        guard stat(url.path, &st) == 0 else { return nil }
        func date(_ t: timespec) -> Date { Date(timeIntervalSince1970: TimeInterval(t.tv_sec) + TimeInterval(t.tv_nsec) / 1e9) }
        return FileStamp(mtime: date(st.st_mtimespec), size: UInt64(st.st_size), created: date(st.st_birthtimespec))
    }

    /// Complete lines from the last `bytes` of a file. A partial first line is dropped.
    private func readTail(_ file: URL, bytes: Int, size: UInt64) -> [Data]? {
        guard let handle = try? FileHandle(forReadingFrom: file) else { return nil }
        defer { try? handle.close() }
        let offset = size > UInt64(bytes) ? size - UInt64(bytes) : 0
        guard (try? handle.seek(toOffset: offset)) != nil, let data = try? handle.read(upToCount: bytes) else { return nil }
        var lines = data.split(separator: 0x0A, omittingEmptySubsequences: true).map { Data($0) }
        if offset > 0, !lines.isEmpty { lines.removeFirst() }
        return lines
    }

    // MARK: Helpers

    static func string<T>(_ tuple: T) -> String? {
        withUnsafeBytes(of: tuple) { raw in
            guard let base = raw.baseAddress else { return nil }
            let bytes = base.assumingMemoryBound(to: CChar.self)
            let length = strnlen(bytes, raw.count)
            return String(decoding: UnsafeRawBufferPointer(start: base, count: length), as: UTF8.self)
        }
    }

    /// "widgets" for ~/Code/widgets. Claude Code worktrees (`repo/.claude/worktrees/name`) show the repo.
    static func projectName(_ cwd: String) -> String {
        guard !cwd.isEmpty else { return "" }
        let parts = cwd.split(separator: "/").map(String.init)
        if let i = parts.firstIndex(of: ".claude"), i > 0, parts.count > i + 1, parts[i + 1] == "worktrees" {
            return parts[i - 1]
        }
        if cwd == NSHomeDirectory() { return "Home" }
        return parts.last ?? ""
    }

    private static let isoFractional: ISO8601DateFormatter = {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return f
    }()
    private static let iso = ISO8601DateFormatter()

    static func date(_ s: String) -> Date? { isoFractional.date(from: s) ?? iso.date(from: s) }
}
