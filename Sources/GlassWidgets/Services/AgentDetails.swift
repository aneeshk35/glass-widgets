import Foundation

/// What a widget can say about one running agent beyond "working": how full it is, what it's doing.
/// Read from the end of the session's own log on this Mac, kept in memory only.
struct AgentDetail: Identifiable, Equatable {
    struct Step: Equatable { enum State { case done, doing, pending }; var title: String; var state: State }

    var session: CodeSession
    var id: String { session.id }
    /// "claude-opus-5-6"
    var model: String?
    /// The name the session was given, or nil.
    var title: String?
    /// Tokens the last request sent (input plus everything read from or written to the cache).
    var contextTokens: Int?
    /// Only when the log says so (Codex). See `window` for a fallback by model.
    var loggedWindow: Int?
    var lastRequest: Date?
    /// How long the prompt cache of the last request lives. nil when there's no cache to speak of.
    var cacheLife: TimeInterval?
    /// "Editing Theme.swift", "Running a command": from the last tool call. Never its contents.
    var action: String?
    var steps: [Step] = []
    /// The first line of the agent's last finished message.
    var lastMessage: String?
    /// When the person's latest prompt was sent.
    var turnStarted: Date?
    /// Output tokens since then, and how often the same tool call failed in a row.
    var turnOutput = 0
    var repeatedFailures = 0

    /// The model's context window: from the log, or looked up by model.
    var window: Int { AgentWindow.size(self) }

    var contextFraction: Double? { contextTokens.map { min(1, Double($0) / Double(max(window, 1))) } }

    /// When the prompt cache goes cold, or nil.
    var cacheExpires: Date? { lastRequest.flatMap { r in cacheLife.map { r.addingTimeInterval($0) } } }

    /// Only the end of a log is read, and one long line (a picture) can take up all of it. What it no
    /// longer says is kept from the last time.
    mutating func fill(from old: AgentDetail) {
        model = model ?? old.model
        title = title ?? old.title
        lastMessage = lastMessage ?? old.lastMessage
        if steps.isEmpty { steps = old.steps }
        if loggedWindow == nil { loggedWindow = old.loggedWindow }
        if contextTokens == nil { contextTokens = old.contextTokens; lastRequest = old.lastRequest; cacheLife = old.cacheLife }
        if turnStarted == nil { turnStarted = old.turnStarted; turnOutput = max(turnOutput, old.turnOutput) }
    }

    /// What to call it in a list: its title, else its folder.
    var name: String { title ?? (session.project.isEmpty ? session.site.title : session.project) }
}

/// The running Claude Code and Codex sessions with their details, shared by every agent widget so
/// each log is read once. Observe it, or use `Services.shared.ai.sessions` for just the states.
final class AgentSessions: FeatureStore {
    static let shared = AgentSessions(kinds: Services.agentWidgets)
    static let sample: AgentSessions = {
        let s = AgentSessions(kinds: Services.agentWidgets, sample: true)
        return s
    }()

    /// Working sessions first, then ones waiting for the person, then idle ones.
    @Published private(set) var details: [AgentDetail] = []
    /// Read on a background thread; only touched inside `refresh`, which never overlaps.
    private var cache: [String: (mtime: Date, detail: AgentDetail)] = [:]

    override var interval: TimeInterval { WidgetManager.shared.anyVisible ? 3 : 10 }
    override var runsWhenCovered: Bool { !Services.watchfulAgentWidgets.isDisjoint(with: Settings.shared.enabled) }

    override func refresh() async {
        let sessions = await MainActor.run { Services.shared.ai.sessions }
        var next: [AgentDetail] = []
        var keep: [String: (mtime: Date, detail: AgentDetail)] = [:]
        for session in sessions {
            guard let log = session.log,
                  let mtime = (try? FileManager.default.attributesOfItem(atPath: log.path))?[.modificationDate] as? Date else {
                next.append(AgentDetail(session: session))
                continue
            }
            var detail: AgentDetail
            if let c = cache[log.path], c.mtime == mtime { detail = c.detail } else {
                detail = session.site == .claude ? Self.claude(log, session) : Self.codex(log, session)
                if let c = cache[log.path] { detail.fill(from: c.detail) }
            }
            detail.session = session
            keep[log.path] = (mtime, detail)
            next.append(detail)
        }
        cache = keep
        let done = next
        publish { if done != self.details { self.details = done } }
    }

    override func loadSample() {
        let now = Date()
        func make(_ id: String, _ site: AISite, _ project: String, _ state: CodeSession.State, _ ago: TimeInterval) -> CodeSession {
            CodeSession(id: id, site: site, project: project, state: state, helpers: 0, inApp: false, lastActivity: now.addingTimeInterval(-ago), cwd: "/Users/you/code/\(project)")
        }
        details = [
            AgentDetail(session: make("a", .claude, "storefront", .working, 4), model: "claude-opus-5-6", title: "Checkout redesign", contextTokens: 612_000,
                        lastRequest: now.addingTimeInterval(-40), cacheLife: 3600, action: "Editing Cart.tsx",
                        steps: [.init(title: "Read the cart code", state: .done), .init(title: "Move totals to the server", state: .done),
                                .init(title: "Rework the payment form", state: .doing), .init(title: "Run the tests", state: .pending)],
                        turnStarted: now.addingTimeInterval(-540), turnOutput: 18_400),
            AgentDetail(session: make("b", .chatgpt, "api-server", .waiting, 90), model: "gpt-5.3-codex", contextTokens: 96_000, loggedWindow: 272_000,
                        lastRequest: now.addingTimeInterval(-95), action: "Running a command", turnStarted: now.addingTimeInterval(-300), turnOutput: 6_100),
            AgentDetail(session: make("c", .claude, "docs-site", .idle, 1500), model: "claude-sonnet-5-6", contextTokens: 210_000,
                        lastRequest: now.addingTimeInterval(-1500), cacheLife: 3600, lastMessage: "All 14 pages build now, and the search index is back.",
                        turnStarted: now.addingTimeInterval(-2100), turnOutput: 9_800),
        ]
    }

    // MARK: Reading logs

    /// The last `bytes` of a log as whole lines.
    static func tail(_ file: URL, bytes: Int = 1 << 20) -> [Data] {
        guard let handle = try? FileHandle(forReadingFrom: file) else { return [] }
        defer { try? handle.close() }
        let size = (try? handle.seekToEnd()) ?? 0
        let from = size > UInt64(bytes) ? size - UInt64(bytes) : 0
        guard (try? handle.seek(toOffset: from)) != nil, var data = try? handle.readToEnd() else { return [] }
        if from > 0, let nl = data.firstIndex(of: 0x0A) { data = data[data.index(after: nl)...] }
        return data.split(separator: 0x0A).map { Data($0) }
    }

    private static func object(_ line: Data) -> [String: Any]? { (try? JSONSerialization.jsonObject(with: line)) as? [String: Any] }

    /// The first line of some text, cut to a length that fits a widget.
    static func firstLine(_ text: String, max: Int = 140) -> String? {
        let line = text.split(whereSeparator: \.isNewline).first { !$0.trimmingCharacters(in: .whitespaces).isEmpty }
        guard let line else { return nil }
        let clean = line.replacingOccurrences(of: "**", with: "").replacingOccurrences(of: "`", with: "")
            .trimmingCharacters(in: CharacterSet(charactersIn: "#-* ").union(.whitespaces))
        return clean.isEmpty ? nil : String(clean.prefix(max))
    }

    static func claude(_ file: URL, _ session: CodeSession) -> AgentDetail {
        var d = AgentDetail(session: session)
        var seen = Set<String>()
        var lastFailure: String?
        var calls: [String: String] = [:]      // tool call id -> what it was, to spot repeats
        for line in tail(file) {
            guard let e = object(line), e["isSidechain"] as? Bool != true, let type = e["type"] as? String else { continue }
            let at = DateText.parse(e["timestamp"])
            switch type {
            case "custom-title", "ai-title":
                if let t = (e["customTitle"] ?? e["title"] ?? e["aiTitle"]) as? String { d.title = firstLine(t, max: 60) }
            case "system":
                // Compacting leaves a much smaller conversation, and no cache until the next reply.
                guard e["subtype"] as? String == "compact_boundary" else { continue }
                d.contextTokens = ((e["compactMetadata"] as? [String: Any])?["postTokens"] as? NSNumber)?.intValue
                d.lastRequest = nil
                d.cacheLife = nil
            case "user":
                guard e["isMeta"] as? Bool != true, e["isCompactSummary"] as? Bool != true, let m = e["message"] as? [String: Any] else { continue }
                let blocks = m["content"] as? [[String: Any]] ?? []
                let results = blocks.filter { $0["type"] as? String == "tool_result" }
                if results.isEmpty {
                    if let text = m["content"] as? String, text.hasPrefix("<") { continue }
                    d.turnStarted = at
                    d.turnOutput = 0
                    d.repeatedFailures = 0
                    lastFailure = nil
                } else {
                    for r in results {
                        let what = (r["tool_use_id"] as? String).flatMap { calls[$0] }
                        if r["is_error"] as? Bool == true, let what {
                            d.repeatedFailures = what == lastFailure ? d.repeatedFailures + 1 : 1
                            lastFailure = what
                        } else { d.repeatedFailures = 0; lastFailure = nil }
                    }
                }
            case "assistant":
                guard let m = e["message"] as? [String: Any], e["isApiErrorMessage"] as? Bool != true else { continue }
                if let model = m["model"] as? String, !model.hasPrefix("<") { d.model = model }
                if let u = m["usage"] as? [String: Any] {
                    func n(_ k: String) -> Int { (u[k] as? NSNumber)?.intValue ?? 0 }
                    let total = n("input_tokens") + n("cache_read_input_tokens") + n("cache_creation_input_tokens")
                    if total > 0 { d.contextTokens = total; d.lastRequest = at }
                    let made = u["cache_creation"] as? [String: Any]
                    if (made?["ephemeral_1h_input_tokens"] as? NSNumber)?.intValue ?? 0 > 0 { d.cacheLife = 3600 }
                    else if (made?["ephemeral_5m_input_tokens"] as? NSNumber)?.intValue ?? 0 > 0 { d.cacheLife = 300 }
                    else if d.cacheLife == nil, n("cache_read_input_tokens") > 0 { d.cacheLife = 300 }
                    // One reply is several lines with the same usage.
                    if let id = m["id"] as? String, seen.insert(id).inserted { d.turnOutput += n("output_tokens") }
                }
                for block in m["content"] as? [[String: Any]] ?? [] {
                    switch block["type"] as? String {
                    case "text":
                        if let t = block["text"] as? String, let l = firstLine(t) { d.lastMessage = l }
                    case "tool_use":
                        guard let name = block["name"] as? String else { continue }
                        let input = block["input"] as? [String: Any] ?? [:]
                        if let id = block["id"] as? String {
                            calls[id] = name + ((try? JSONSerialization.data(withJSONObject: input, options: .sortedKeys)).map { String($0.hashValue) } ?? "")
                        }
                        if let steps = steps(name, input) { d.steps = steps } else { d.action = action(name, input) }
                    default: break
                    }
                }
            default: continue
            }
        }
        return d
    }

    static func codex(_ file: URL, _ session: CodeSession) -> AgentDetail {
        var d = AgentDetail(session: session)
        for line in tail(file) {
            guard let e = object(line), let p = e["payload"] as? [String: Any] else { continue }
            let at = DateText.parse(e["timestamp"])
            switch e["type"] as? String {
            case "turn_context":
                if let m = p["model"] as? String { d.model = m }
            case "event_msg":
                switch p["type"] as? String {
                case "task_started":
                    d.turnStarted = at
                    d.turnOutput = 0
                    if let w = (p["model_context_window"] as? NSNumber)?.intValue { d.loggedWindow = w }
                case "token_count":
                    guard let info = p["info"] as? [String: Any] else { continue }
                    if let last = info["last_token_usage"] as? [String: Any] {
                        d.contextTokens = (last["input_tokens"] as? NSNumber)?.intValue ?? d.contextTokens
                        d.turnOutput += (last["output_tokens"] as? NSNumber)?.intValue ?? 0
                        d.lastRequest = at
                    }
                    if let w = (info["model_context_window"] as? NSNumber)?.intValue { d.loggedWindow = w }
                case "agent_message", "task_complete":
                    if let t = (p["message"] ?? p["last_agent_message"]) as? String, let l = firstLine(t) { d.lastMessage = l }
                default: continue
                }
            case "response_item":
                guard ["function_call", "custom_tool_call", "local_shell_call"].contains(p["type"] as? String ?? "") else { continue }
                let name = p["name"] as? String ?? "shell"
                let input = (p["arguments"] as? String).flatMap { object(Data($0.utf8)) } ?? [:]
                if let steps = steps(name, input) { d.steps = steps } else { d.action = action(name, input) }
            default: continue
            }
        }
        return d
    }

    /// A plan or to-do list the agent wrote with this tool call.
    private static func steps(_ tool: String, _ input: [String: Any]) -> [AgentDetail.Step]? {
        guard tool == "TodoWrite" || tool.hasSuffix("update_plan"),
              let list = (input["todos"] ?? input["items"] ?? input["plan"]) as? [[String: Any]], !list.isEmpty else { return nil }
        return list.compactMap { item in
            guard let title = (item["content"] ?? item["step"]) as? String else { return nil }
            let state: AgentDetail.Step.State
            switch item["status"] as? String {
            case "completed": state = .done
            case "in_progress": state = .doing
            default: state = .pending
            }
            return .init(title: String(title.prefix(80)), state: state)
        }
    }

    /// A few words for a tool call. File names are shown; commands, searches and contents aren't.
    static func action(_ tool: String, _ input: [String: Any]) -> String {
        let file = ((input["file_path"] ?? input["path"] ?? input["notebook_path"]) as? String).map { ($0 as NSString).lastPathComponent }
        switch tool {
        case "Edit", "MultiEdit", "Write", "NotebookEdit": return file.map { "Editing \($0)" } ?? "Editing a file"
        case "apply_patch": return "Editing files"
        case "Read": return file.map { "Reading \($0)" } ?? "Reading a file"
        case "Bash", "shell", "exec_command", "local_shell": return "Running a command"
        case "Grep", "Glob", "LS": return "Searching the code"
        case "WebFetch", "WebSearch", "web_search": return "Searching the web"
        case "Task", "Agent", "Workflow": return "Waiting on helpers"
        case "AskUserQuestion": return "Asking you a question"
        case "ExitPlanMode": return "Waiting for you to approve a plan"
        default: return tool.hasPrefix("mcp__") ? "Using \(tool.split(separator: "_").dropFirst().first.map(String.init) ?? "a tool")" : "Using \(tool)"
        }
    }
}
