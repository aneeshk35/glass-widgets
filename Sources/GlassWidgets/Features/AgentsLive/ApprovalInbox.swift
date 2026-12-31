import AppKit
import SwiftUI

/// One permission question from Claude Code, held open until the person answers.
struct AgentAsk: Identifiable, Equatable {
    var id = UUID()
    var sessionID: String
    var tool: String
    var folder: String
    /// Everything the tool would be given, with nothing left out.
    var full: String
    /// The same without the agent's own description of it.
    var brief: String
    var received = Date()
    /// Where the answer would show up if it's given in Claude Code instead.
    var logs: [String] = []
    /// The tool's input, to find this call in the log.
    var input = Data()

    init(sessionID: String, tool: String, folder: String, input: [String: Any]) {
        self.sessionID = sessionID
        self.tool = tool
        self.folder = folder
        full = Self.text(input, tool: tool, everything: true)
        brief = Self.text(input, tool: tool, everything: false)
        self.input = (try? JSONSerialization.data(withJSONObject: input, options: .sortedKeys)) ?? Data()
    }

    /// Reads a hook's request. nil for anything that isn't a plain permission question.
    init?(hook json: [String: Any]) {
        guard json["hook_event_name"] as? String == AgentHook.event, let tool = json["tool_name"] as? String, !tool.isEmpty,
              let input = json["tool_input"] as? [String: Any], let session = json["session_id"] as? String,
              // These need more than a yes or no, so Claude Code asks them itself.
              !["AskUserQuestion", "ExitPlanMode"].contains(tool) else { return nil }
        self.init(sessionID: session, tool: tool, folder: AISessionLogs.projectName(json["cwd"] as? String ?? ""), input: input)
        if let log = json["transcript_path"] as? String, log.hasSuffix(".jsonl") {
            if let agent = json["agent_id"] as? String, !agent.contains("/") {
                logs = [String(log.dropLast(6)) + "/subagents/agent-\(agent).jsonl"]
            } else { logs = [log] }
        }
    }

    /// "Run a command", "Edit Cart.tsx"
    var title: String {
        switch tool {
        case "Bash": return "Run a command"
        case "Monitor": return "Watch a command"
        case "Edit", "MultiEdit", "Write", "NotebookEdit": return "Change a file"
        case "Read": return "Read a file"
        case "WebFetch": return "Open a web page"
        case "WebSearch": return "Search the web"
        default:
            let parts = tool.components(separatedBy: "__")
            return Self.visible(parts.count >= 3 && parts[0] == "mcp" ? "Use \(parts[1]): \(parts[2...].joined(separator: " "))" : "Use \(tool)")
        }
    }

    private static let order = ["command", "file_path", "notebook_path", "path", "url", "query", "pattern", "old_string", "new_string", "content"]

    static func text(_ input: [String: Any], tool: String, everything: Bool) -> String {
        var keys = input.keys.sorted { a, b in
            let x = order.firstIndex(of: a) ?? .max, y = order.firstIndex(of: b) ?? .max
            return x == y ? a < b : x < y
        }
        if !everything { keys.removeAll { $0 == "description" && (tool == "Bash" || tool == "Monitor") } }
        if keys.isEmpty { return "No details were given." }
        let parts = keys.map { key -> String in
            let value: String
            if let s = input[key] as? String { value = s }
            else {
                value = (try? JSONSerialization.data(withJSONObject: input[key]!, options: [.fragmentsAllowed, .sortedKeys, .prettyPrinted, .withoutEscapingSlashes]))
                    .map { String(decoding: $0, as: UTF8.self) } ?? "\(input[key]!)"
            }
            if key == "command" { return value }
            return "\(key):" + (value.contains("\n") ? "\n" : " ") + value
        }
        return visible(parts.joined(separator: "\n"))
    }

    /// Characters that can't be seen, or that flip the direction of text, are written out, so what
    /// is read here is what would run.
    static func visible(_ s: String) -> String {
        var out = String.UnicodeScalarView()
        var before: Unicode.Scalar?
        for u in s.unicodeScalars {
            defer { before = u }
            // Drawn as nothing, though their category says letter or mark. U+FE0F belongs after an emoji.
            if u.properties.isDefaultIgnorableCodePoint || u.properties.isVariationSelector || u == "\u{2800}",
               !(u == "\u{FE0F}" && before.map { $0.properties.isEmoji && !$0.isASCII } == true) {
                out.append(contentsOf: "‹U+\(String(u.value, radix: 16, uppercase: true))›".unicodeScalars)
                continue
            }
            switch u.properties.generalCategory {
            case .control where u == "\n" || u == "\t": out.append(u)
            case .control, .format, .lineSeparator, .paragraphSeparator, .privateUse, .unassigned, .surrogate:
                out.append(contentsOf: "‹U+\(String(u.value, radix: 16, uppercase: true))›".unicodeScalars)
            case .spaceSeparator where u != " ": out.append(contentsOf: "‹U+\(String(u.value, radix: 16, uppercase: true))›".unicodeScalars)
            default: out.append(u)
            }
        }
        return String(out)
    }

    /// Whether the log shows this call has been answered since it arrived.
    static func answered(_ ask: AgentAsk, in lines: [Data]) -> Bool {
        var calls = Set<String>()
        for line in lines {
            guard let e = AgentLogCursor.object(line), let m = e["message"] as? [String: Any],
                  let blocks = m["content"] as? [[String: Any]] else { continue }
            for b in blocks {
                switch b["type"] as? String {
                case "tool_use":
                    if b["name"] as? String == ask.tool, let id = b["id"] as? String, let input = b["input"] as? [String: Any],
                       (try? JSONSerialization.data(withJSONObject: input, options: .sortedKeys)) == ask.input { calls.insert(id) }
                case "tool_result":
                    if let id = b["tool_use_id"] as? String, calls.contains(id), let at = DateText.parse(e["timestamp"]), at > ask.received { return true }
                default: break
                }
            }
        }
        return false
    }
}

final class ApprovalInboxStore: AgentFeedStore {
    static let shared = ApprovalInboxStore(.approvalInbox)
    static let sample = ApprovalInboxStore(.approvalInbox, sample: true)

    enum Answer { case allow, deny, askThere }

    @Published private(set) var asks: [AgentAsk] = []
    @Published private(set) var installed = false
    /// The question on show, kept while others come and go.
    @Published var shown: UUID?
    /// How long a question waits here before Claude Code's own prompt takes over.
    @Published var patience: TimeInterval = 120 { didSet { save(patience, "patience") } }
    @Published private(set) var problem: String?
    @Published private(set) var backup: String?

    private var replies: [UUID: (LocalServer.Response) -> Void] = [:]
    private var listening = false
    private var checker: Timer?
    private var checking = false
    private var logTimes: [String: Date] = [:]
    private static let most = 12

    override var runsWhenCovered: Bool { true }

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        guard !sample else { return }
        if let p: TimeInterval = load("patience"), (30...300).contains(p) { patience = p }
        NotificationCenter.default.addObserver(forName: PermissionWatcher.hookCheck, object: nil, queue: .main) { [weak self] _ in self?.checkHook() }
        checkHook()
    }

    /// Whether the hook is in Claude Code's settings. Reads one small file; never prompts.
    static func hookInstalled() -> Bool { AgentHook.isInstalled() }

    private func checkHook() {
        DispatchQueue.global(qos: .utility).async {
            // Also keeps the script in step with this version of the app. Without it the hook does nothing.
            let on = AgentHook.isInstalled() && AgentHook.writeScript()
            DispatchQueue.main.async { self.setInstalled(on) }
        }
    }

    private func setInstalled(_ on: Bool) {
        if on != installed { installed = on }
        if PermissionWatcher.shared.agentHook != on { PermissionWatcher.shared.agentHook = on }
        if on, active { listen() }
    }

    override func activeChanged(_ active: Bool) {
        super.activeChanged(active)
        if active { checkHook() } else { for ask in asks { answer(ask.id, .askThere) } }
    }

    // MARK: Installing

    func install() {
        switch AgentHook.install() {
        case .success(let (added, name)):
            if name != nil || (load("added") as AgentHookEdit.Added?) == nil { save(added, "added") }
            problem = nil
            backup = name
            setInstalled(true)
        case .failure(let f): problem = f.words
        }
    }

    func uninstall() {
        switch AgentHook.uninstall(added: load("added") ?? .entry) {
        case .success(let (_, name)):
            AppEnv.defaults.removeObject(forKey: "feature.\(WidgetKind.approvalInbox.rawValue).added")
            problem = nil
            backup = name
            setInstalled(false)
        case .failure(let f): problem = f.words
        }
    }

    // MARK: Questions from the hook

    private func listen() {
        Services.shared.ensureServerStarted()
        guard !listening else { return }
        listening = true
        let server = Services.shared.server
        let others = server.slowHandler
        server.slowHandler = { [weak self] request, reply, gone in
            guard request.path == AgentHook.path else { return others?(request, reply, gone) ?? false }
            return self?.take(request, reply, gone) ?? false
        }
    }

    /// Returning false answers "not found", which makes the script say nothing.
    private func take(_ request: LocalServer.Request, _ reply: @escaping (LocalServer.Response) -> Void,
                      _ gone: (@escaping () -> Void) -> Void) -> Bool {
        guard request.trusted, request.method == "POST", active, enabled, asks.count < Self.most,
              let json = request.json, let ask = AgentAsk(hook: json) else { return false }
        replies[ask.id] = reply
        asks.append(ask)
        if shown == nil { shown = ask.id }
        gone { [weak self] in self?.drop(ask.id) }
        DispatchQueue.main.asyncAfter(deadline: .now() + patience) { [weak self] in self?.answer(ask.id, .askThere) }
        updateChecker()
        return true
    }

    /// The only place a decision is sent from. `.allow` comes from the person's click and covers this one call.
    func answer(_ id: UUID, _ answer: Answer) {
        guard let reply = replies.removeValue(forKey: id) else { return }
        reply(Self.response(answer))
        drop(id)
    }

    static func response(_ answer: Answer) -> LocalServer.Response {
        let decision: [String: Any]
        switch answer {
        case .askThere: return .notFound
        case .allow: decision = ["behavior": "allow"]
        case .deny: decision = ["behavior": "deny", "message": "The user said no to this in Glass Widgets."]
        }
        return .ok(["hookSpecificOutput": ["hookEventName": AgentHook.event, "decision": decision] as [String: Any]])
    }

    private func drop(_ id: UUID) {
        replies[id] = nil
        guard let i = asks.firstIndex(where: { $0.id == id }) else { return }
        asks.remove(at: i)
        if shown == id { shown = asks.isEmpty ? nil : asks[min(i, asks.count - 1)].id }
        updateChecker()
    }

    /// While something waits, notices when it was answered in Claude Code instead.
    private func updateChecker() {
        guard asks.isEmpty == (checker != nil) else { return }
        checker?.invalidate()
        checker = nil
        logTimes = [:]
        guard !asks.isEmpty else { return }
        let t = Timer(timeInterval: 3, repeats: true) { [weak self] _ in self?.checkAnswered() }
        t.tolerance = 0.5
        RunLoop.main.add(t, forMode: .common)
        checker = t
    }

    private func checkAnswered() {
        guard !checking else { return }
        checking = true
        let waiting = asks, seen = logTimes
        DispatchQueue.global(qos: .utility).async {
            var done: [UUID] = [], times = seen
            for path in Set(waiting.flatMap(\.logs)) {
                guard let m = (try? FileManager.default.attributesOfItem(atPath: path))?[.modificationDate] as? Date, m != seen[path] else { continue }
                times[path] = m
                let lines = AgentSessions.tail(URL(fileURLWithPath: path))
                done += waiting.filter { $0.logs.contains(path) && AgentAsk.answered($0, in: lines) }.map(\.id)
            }
            DispatchQueue.main.async {
                self.checking = false
                if !self.asks.isEmpty { self.logTimes = times }
                for id in done { self.answer(id, .askThere) }
            }
        }
    }

    // MARK: What the widget shows

    var current: AgentAsk? { asks.first { $0.id == shown } ?? asks.first }

    /// Sessions waiting for the person that have no question open here.
    var waiting: [AgentDetail] {
        let asked = Set(asks.map(\.sessionID))
        return details.filter { $0.session.state == .waiting && !asked.contains($0.id) }
    }

    func detail(for ask: AgentAsk) -> AgentDetail? { details.first { $0.id == ask.sessionID } }

    func name(for ask: AgentAsk) -> String { detail(for: ask)?.name ?? (ask.folder.isEmpty ? "Claude Code" : ask.folder) }

    func showNext() {
        guard let c = current, let i = asks.firstIndex(of: c) else { return }
        shown = asks[(i + 1) % asks.count].id
    }

    /// "Wants to run a command", from the last thing the agent tried to do.
    static func wants(_ d: AgentDetail) -> String {
        guard let a = d.action else { return "Needs you" }
        for (from, to) in [("Editing ", "Wants to edit "), ("Reading ", "Wants to read "), ("Running ", "Wants to run "),
                           ("Searching ", "Wants to search "), ("Using ", "Wants to use ")] where a.hasPrefix(from) {
            return to + a.dropFirst(from.count)
        }
        if a.hasPrefix("Asking you") { return "Has a question for you" }
        if a.hasPrefix("Waiting for you") { return "Has a plan for you to approve" }
        return "Needs you"
    }

    override func loadSample() {
        super.loadSample()
        installed = true
        asks = [AgentAsk(sessionID: "a", tool: "Bash", folder: "storefront",
                         input: ["command": "npm run build && npx vercel deploy --prebuilt", "description": "Build and deploy a preview"])]
        shown = asks[0].id
    }

    override func glance(at now: Date) -> Glance {
        let n = asks.count + waiting.count
        if n > 0 {
            let only = n == 1 ? (current.map(name) ?? waiting.first?.name) : nil
            return Glance(value: "\(n)", caption: only.map { "\($0) needs you" } ?? "waiting for you", alert: true)
        }
        if !loaded { return Glance(value: "", caption: "looking for agents", art: .symbol("hand.tap")) }
        return Glance(value: "", caption: "nothing needs you", art: .symbol("checkmark"))
    }
}

struct ApprovalInboxWidget: FeatureWidget {
    static let shared = ApprovalInboxStore.shared
    static let sample = ApprovalInboxStore.sample
    static var options: AnyView? { AnyView(ApprovalInboxOptions(store: shared)) }
    @ObservedObject var store: ApprovalInboxStore

    var body: some View {
        TimelineView(.periodic(from: .now, by: 30)) { context in
            VStack(alignment: .leading, spacing: 0) {
                header
                if let ask = store.current {
                    ApprovalInboxQuestion(store: store, ask: ask).id(ask.id).padding(.top, 7)
                } else if !store.waiting.isEmpty {
                    list(now: context.date)
                } else {
                    quiet
                }
            }
        }
    }

    private var header: some View {
        WidgetHeader("Approval Inbox", "hand.tap") {
            if store.asks.count > 1 {
                Button { store.showNext() } label: {
                    HStack(spacing: 3) {
                        Text("\((store.current.flatMap { store.asks.firstIndex(of: $0) } ?? 0) + 1) of \(store.asks.count)")
                        Image(systemName: "chevron.right").font(.system(size: 8, weight: .bold))
                    }
                    .font(G.number(10.5, weight: .medium)).foregroundStyle(G.secondary).contentShape(Rectangle())
                }
                .buttonStyle(.plain).help("Next question")
            } else if store.current != nil, !store.waiting.isEmpty {
                Text("+\(store.waiting.count) more waiting").font(G.caption).foregroundStyle(G.secondary)
            }
        }
    }

    private func list(now: Date) -> some View {
        let rows = store.waiting, room = store.installed ? 5 : 4
        let cut = rows.count > room ? room - 1 : rows.count
        return VStack(alignment: .leading, spacing: 2) {
            ForEach(rows.prefix(cut)) { d in
                WidgetRow(AgentWords.cut(d.name, 24), detail: ApprovalInboxStore.wants(d), mark: .dot(G.alert),
                          value: d.session.lastActivity == .distantPast ? "" : AgentWords.elapsed(d.session.lastActivity, now),
                          action: { AgentOpen.focus(d.session) })
                    .help("Go to this session")
            }
            if rows.count > cut { Text("+\(rows.count - cut) more").font(G.caption).foregroundStyle(G.secondary).frame(height: 18) }
            Spacer(minLength: 0)
            if !store.installed {
                HStack {
                    Text("Want to answer from here?").font(G.caption).foregroundStyle(G.secondary)
                    Spacer()
                    ActionChip("Set up") { WidgetOptions.show(.approvalInbox) }
                }
            }
        }
        .padding(.top, 6)
    }

    @ViewBuilder private var quiet: some View {
        if !store.loaded {
            AgentQuiet(symbol: "hand.tap", title: "Looking for agents")
        } else {
            let n = store.working.count
            AgentQuiet(symbol: "checkmark", title: "Nothing needs you",
                       detail: n > 0 ? "\(AgentWords.count(n, "agent is", "agents are")) working." : "Questions from your agents show up here.")
        }
    }
}

/// The question itself. Allow is only offered next to the complete command.
struct ApprovalInboxQuestion: View {
    @ObservedObject var store: ApprovalInboxStore
    let ask: AgentAsk
    /// A new question can slide in under the pointer, so its buttons wait a moment.
    @State private var ready = false

    static let font = NSFont.monospacedSystemFont(ofSize: 10.5, weight: .regular)
    /// The widget's 326 points less the box's own margins, and a little to spare.
    static let width: CGFloat = 304

    /// Whether every character shows in the widget's three lines.
    static func fits(_ text: String) -> Bool {
        let room = CGSize(width: width, height: CGFloat.greatestFiniteMagnitude)
        func height(_ s: String) -> CGFloat {
            (s as NSString).boundingRect(with: room, options: [.usesLineFragmentOrigin, .usesFontLeading], attributes: [.font: font]).height
        }
        // Long text can't fit, and measuring it on every redraw would be slow. Tabs are drawn wider than they measure.
        return text.utf16.count < 400 && !text.contains("\t") && height(text) <= height("X") * 3 + 1
    }

    var body: some View {
        let fits = Self.fits(ask.brief)
        VStack(alignment: .leading, spacing: 7) {
            Button { goThere() } label: {
                HStack(spacing: 6) {
                    Text(AgentWords.cut(store.name(for: ask), 28)).font(G.bodyStrong).lineLimit(1).layoutPriority(1)
                    Text(ask.title).font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
                    Spacer(minLength: 0)
                }
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain).help("Go to this session and answer there")
            Text(ask.brief)
                .font(Font(Self.font as CTFont)).lineLimit(3).truncationMode(.tail)
                .frame(maxWidth: .infinity, minHeight: 40, alignment: .topLeading)
                .padding(.horizontal, 9).padding(.vertical, 6)
                .background(RoundedRectangle(cornerRadius: 8, style: .continuous).fill(G.chip))
                .help(fits ? ask.full : "Use Read it all to see the rest")
            HStack(spacing: 6) {
                if fits { ActionChip("Allow once", prominent: true) { act(.allow) } }
                else { ActionChip("Read it all", symbol: "text.magnifyingglass", prominent: true) { ApprovalInboxReview.show(ask, store) } }
                ActionChip("Deny") { act(.deny) }
                Spacer(minLength: 0)
                ActionChip("Answer there") { goThere() }
            }
            .opacity(ready || store.isSample ? 1 : 0.5)
        }
        .onAppear { DispatchQueue.main.asyncAfter(deadline: .now() + 0.7) { ready = true } }
    }

    private func act(_ answer: ApprovalInboxStore.Answer) { if ready { store.answer(ask.id, answer) } }

    private func goThere() {
        let session = store.detail(for: ask)?.session
        store.answer(ask.id, .askThere)
        if let session { AgentOpen.focus(session) }
    }
}

/// A window with the complete request, for ones too long for the widget.
private enum ApprovalInboxReview {
    private static var window: NSWindow?

    static func show(_ ask: AgentAsk, _ store: ApprovalInboxStore) {
        window?.close()
        let host = NSHostingController(rootView: ApprovalInboxReviewView(store: store, ask: ask) { window?.close() })
        let w = NSWindow(contentViewController: host)
        w.title = "Permission question"
        w.styleMask = [.titled, .closable, .resizable]
        w.appearance = NSAppearance(named: .darkAqua)
        w.isReleasedWhenClosed = false
        w.level = .floating
        w.setContentSize(NSSize(width: 560, height: 420))
        w.center()
        window = w
        NSApp.activate(ignoringOtherApps: true)
        w.makeKeyAndOrderFront(nil)
    }
}

struct ApprovalInboxReviewView: View {
    @ObservedObject var store: ApprovalInboxStore
    let ask: AgentAsk
    let close: () -> Void
    /// The window can open under the pointer, so its buttons wait a moment.
    @State private var ready = false
    /// Allow is only offered once the end of the request has been on screen.
    @State private var readAll = false

    var body: some View {
        let open = store.asks.contains { $0.id == ask.id }
        let lines = ask.full.reduce(1) { $1 == "\n" ? $0 + 1 : $0 }
        VStack(alignment: .leading, spacing: 12) {
            VStack(alignment: .leading, spacing: 3) {
                Text("\(store.name(for: ask)): \(ask.title.prefix(1).lowercased() + ask.title.dropFirst())").font(.system(size: 14, weight: .semibold)).lineLimit(2)
                Text([ask.folder.isEmpty ? nil : "In \(ask.folder)", AgentWords.count(lines, "line", "lines")].compactMap { $0 }.joined(separator: ", "))
                    .font(.system(size: 12)).foregroundStyle(.secondary)
            }
            GeometryReader { box in
                ScrollView {
                    Text(ask.full).font(.system(size: 12, design: .monospaced)).textSelection(.enabled)
                        .frame(maxWidth: .infinity, alignment: .topLeading).padding(12)
                        .background(GeometryReader { text in
                            // The last line, not the margin under it.
                            let end = text.frame(in: .named("request")).maxY - 12
                            Color.clear.preference(key: ApprovalInboxEnd.self, value: text.size.height > 24 && end <= box.size.height + 1)
                        })
                }
                .coordinateSpace(.named("request"))
                .scrollIndicatorsFlash(onAppear: true)
                .onPreferenceChange(ApprovalInboxEnd.self) { if $0 { readAll = true } }
            }
            .background(RoundedRectangle(cornerRadius: 10, style: .continuous).fill(.white.opacity(0.06)))
            HStack {
                if open {
                    Text(readAll ? "Allow covers this one request only." : "Scroll to the end to allow this.").font(.system(size: 11.5)).foregroundStyle(.secondary)
                    Spacer()
                    Button("Deny") { store.answer(ask.id, .deny); close() }.disabled(!ready)
                    Button("Allow once") { store.answer(ask.id, .allow); close() }.disabled(!ready || !readAll)
                } else {
                    Text("This question is closed. If it still needs an answer, Claude Code asks for it.").font(.system(size: 11.5)).foregroundStyle(.secondary)
                    Spacer()
                    Button("Close", action: close)
                }
            }
        }
        .padding(18)
        .frame(minWidth: 420, maxWidth: .infinity, minHeight: 260, maxHeight: .infinity)
        .environment(\.colorScheme, .dark)
        .onAppear { DispatchQueue.main.asyncAfter(deadline: .now() + 0.7) { ready = true } }
    }
}

/// Whether the end of the request is on screen.
private struct ApprovalInboxEnd: PreferenceKey {
    static let defaultValue = false
    static func reduce(value: inout Bool, nextValue: () -> Bool) { value = value || nextValue() }
}

private struct ApprovalInboxOptions: View {
    @ObservedObject var store: ApprovalInboxStore
    @State private var confirming = false

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text("Answer from the widget").font(.system(size: 13, weight: .medium))
                Spacer()
                Text(store.installed ? "On" : "Off").font(.system(size: 12)).foregroundStyle(.secondary)
            }
            if store.installed {
                note("When Claude Code asks for permission, the widget shows the exact request with Allow and Deny. Codex can't be answered from here.")
                Picker("Wait for you here", selection: $store.patience) {
                    Text("30 seconds").tag(TimeInterval(30))
                    Text("1 minute").tag(TimeInterval(60))
                    Text("2 minutes").tag(TimeInterval(120))
                    Text("4 minutes").tag(TimeInterval(240))
                }
                .font(.system(size: 12))
                note("After that Claude Code asks in its own window. Runs that can't ask anyone, like claude -p in a script, aren't held up and don't show here.")
                Button("Remove the hook") { store.uninstall() }
            } else if confirming {
                note("This goes into \(shortPath). A dated copy of the file is saved next to it first, and nothing else in it changes.")
                ScrollView([.vertical, .horizontal]) {
                    Text(AgentHookEdit.preview(command: AgentHook.command)).font(.system(size: 10.5, design: .monospaced)).textSelection(.enabled)
                        .fixedSize().padding(10)
                }
                .frame(maxWidth: .infinity).frame(height: 190)
                .background(RoundedRectangle(cornerRadius: 8, style: .continuous).fill(.white.opacity(0.06)))
                HStack {
                    Button("Add it") { store.install(); confirming = false }.buttonStyle(.borderedProminent)
                    Button("Cancel") { confirming = false }
                }
            } else {
                note("Without this the widget lists the agents that wait for you. A small hook in Claude Code's settings adds Allow and Deny. Nothing is ever allowed without your click.")
                Button("Set up…") { confirming = true }
            }
            if let problem = store.problem { note(problem).foregroundStyle(G.alert) }
            else if let backup = store.backup { note("Done. Your earlier settings are saved as \(backup).") }
        }
        .onAppear { PermissionWatcher.shared.check() }
    }

    private var shortPath: String { (AgentHook.settings.path as NSString).abbreviatingWithTildeInPath }

    private func note(_ text: String) -> some View {
        Text(text).font(.system(size: 11.5)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
    }
}
