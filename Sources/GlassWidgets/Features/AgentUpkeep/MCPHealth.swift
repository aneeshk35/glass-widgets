import SwiftUI

/// Which of Claude Code's tool servers connect. Checking starts those servers, so it only happens
/// when asked, or every half hour for people who turned that on.
final class MCPHealthStore: FeatureStore {
    static let shared = MCPHealthStore(.mcpHealth)
    static let sample = MCPHealthStore(.mcpHealth, sample: true)

    struct Server: Identifiable, Equatable {
        /// In the order they're listed.
        enum State: Int { case failed, signIn, pending, unknown, off, connected }
        var id: String
        var state: State
        /// What Claude Code said, for the tooltip.
        var detail: String

        /// "plugin:docs:search" and "claude.ai Gmail" without the prefix.
        var name: String {
            if id.hasPrefix("claude.ai ") { return String(id.dropFirst(10)) }
            return id.hasPrefix("plugin:") ? id.split(separator: ":").last.map(String.init) ?? id : id
        }
        var problem: Bool { state == .failed || state == .signIn || state == .pending }
        var word: String {
            switch state {
            case .failed: return "failed"
            case .signIn: return "sign in"
            case .pending: return "approve"
            case .unknown: return "unchecked"
            case .off: return "off"
            case .connected: return ""
            }
        }
    }

    /// nil until the first check.
    @Published private(set) var servers: [Server]?
    @Published private(set) var checked: Date?
    @Published private(set) var checking = false
    @Published private(set) var problem: String?
    @Published private(set) var installed: Bool?
    @Published private(set) var everyHalfHour = false
    @Published private(set) var folder: String?
    @Published private(set) var recents: [String] = []
    private let lock = NSLock()
    private var asked = false

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        guard !sample else { return }
        everyHalfHour = load("auto") ?? false
        folder = load("folder")
    }

    /// Without Claude Code, only looks whether it's there by now, which costs next to nothing.
    override var interval: TimeInterval { installed == false ? 60 : everyHalfHour ? 1800 : .infinity }

    func check() {
        guard !isSample, !checking else { return }
        lock.withLock { asked = true }
        checking = true
        refreshNow()
    }

    func setEveryHalfHour(_ on: Bool) {
        everyHalfHour = on
        save(on, "auto")
        updateActive()
    }

    func pick(folder: String?) {
        self.folder = folder
        save(folder, "folder")
        servers = nil
        problem = nil
    }

    override func refresh() async {
        let wanted = lock.withLock { () -> Bool in defer { asked = false }; return asked }
        let tool = await Shell.which("claude")
        let folders = await AgentToolsIndex.shared.recentFolders()
        let (auto, chosen) = await MainActor.run { (self.everyHalfHour, self.folder) }
        publish {
            if self.installed != (tool != nil) { self.installed = tool != nil; self.updateActive() }
            if self.recents != folders { self.recents = folders }
        }
        guard let tool, wanted || auto else { publish { self.checking = false }; return }
        // Claude Code only starts servers in a folder it trusts, so look from a project it knows.
        // One that macOS would ask about is only used when the person pressed Check or chose it.
        let place = chosen ?? folders.first { wanted || AgentToolsFolder.canRead($0) } ?? NSHomeDirectory()
        guard AgentToolsFolder.exists(place) else { publish { self.checking = false; self.problem = "That folder is gone" }; return }
        publish { self.checking = true }
        let reply = await Shell.run(tool, ["mcp", "list"], cwd: URL(fileURLWithPath: place), timeout: 90)
        let found = reply.flatMap { $0.ok ? Self.parse($0.out) : nil }
        publish {
            self.checking = false
            // Another folder was chosen meanwhile, and these results aren't about that one.
            guard self.folder == chosen else { self.check(); return }
            if let found {
                self.servers = found
                self.checked = Date()
                self.problem = nil
            } else {
                self.problem = reply?.timedOut == true ? "No answer in time" : "Couldn't check"
            }
        }
    }

    #if DEBUG
    /// For checking the simple look. Sample stores only.
    func pose(_ servers: [Server], checked: Date, problem: String? = nil) {
        guard isSample else { return }
        (self.servers, self.checked, self.problem, installed) = (servers, checked, problem, true)
    }
    #endif

    /// `name: address or command - ✔ Connected`, one line each. nil when it doesn't look like that at all.
    static func parse(_ text: String) -> [Server]? {
        var out: [Server] = []
        for raw in text.split(whereSeparator: \.isNewline) {
            let line = raw.trimmingCharacters(in: .whitespaces)
            guard let colon = line.range(of: ": ") else { continue }
            // The status is the first " - " that's followed by a known one: commands can hold dashes too.
            var from = colon.upperBound, state: (Server.State, String)?
            // An empty address leaves "name: - Not configured".
            if let s = status(String(line[from...])), line[from...].hasPrefix("- ") { state = (s, String(line[from...].dropFirst(2))) }
            while state == nil, let dash = line.range(of: " - ", range: from..<line.endIndex) {
                let rest = String(line[dash.upperBound...])
                if let s = status(rest) { state = (s, rest) }
                from = dash.upperBound
            }
            guard let state else { continue }
            out.append(Server(id: String(line[..<colon.lowerBound]), state: state.0, detail: String(state.1.prefix(200))))
        }
        if out.isEmpty { return text.contains("No MCP servers") ? [] : nil }
        return out.sorted { ($0.state.rawValue, $0.name.lowercased()) < ($1.state.rawValue, $1.name.lowercased()) }
    }

    static func status(_ text: String) -> Server.State? {
        let words = text.drop { !$0.isLetter }.lowercased()
        // At most a mark and a space may come before the words.
        guard text.prefix(while: { !$0.isLetter }).count <= 4 else { return nil }
        for (start, state) in [("connected", Server.State.connected), ("failed", .failed), ("connection error", .failed), ("blocked", .failed),
                               ("needs auth", .signIn), ("pending", .pending), ("not checked", .unknown), ("not configured", .failed),
                               ("disabled", .off), ("rejected", .off)] where words.hasPrefix(start) { return state }
        return nil
    }

    override func loadSample() {
        installed = true
        checked = Date().addingTimeInterval(-240)
        servers = [Server(id: "linear", state: .failed, detail: ""), Server(id: "notion", state: .signIn, detail: "")]
            + ["github", "postgres", "playwright", "docs", "sentry"].map { Server(id: $0, state: .connected, detail: "") }
    }

    override func glance(at now: Date) -> Glance {
        if installed == false { return Glance(value: "", caption: "needs Claude Code", art: .symbol("point.3.connected.trianglepath.dotted")) }
        if checking { return Glance(value: "", caption: "checking", art: .symbol("point.3.connected.trianglepath.dotted")) }
        guard let servers else {
            return Glance(value: "", caption: problem?.lowercased() ?? "not checked yet", art: .symbol("point.3.connected.trianglepath.dotted"), alert: problem != nil)
        }
        let used = servers.filter { $0.state != .off }, up = used.filter { $0.state == .connected }.count, bad = used.filter(\.problem)
        guard !used.isEmpty else { return Glance(value: "", caption: "no tools added", art: .symbol("point.3.connected.trianglepath.dotted")) }
        // Checks can be far apart, so an old answer says so, like the detailed look.
        let age = checked.map { DateText.short($0, from: now) } ?? "now"
        if let problem { return Glance(value: "\(up)/\(used.count)", caption: age == "now" ? problem.lowercased() : "\(problem.lowercased()), \(age) old", art: .ring(Double(up) / Double(used.count)), alert: true) }
        let old = checked.map { now.timeIntervalSince($0) >= 3600 } ?? false
        let caption = bad.count == 1 ? "\(bad[0].name): \(bad[0].word)" : bad.count > 1 ? "\(bad.count) need a look" : up < used.count ? "some not checked" : old ? "connected \(age) ago" : "tools connected"
        return Glance(value: "\(up)/\(used.count)", caption: caption, art: .ring(Double(up) / Double(used.count)), alert: !bad.isEmpty)
    }
}

struct MCPHealthWidget: FeatureWidget {
    static let shared = MCPHealthStore.shared
    static let sample = MCPHealthStore.sample
    static var options: AnyView? { AnyView(MCPHealthOptions(store: .shared)) }
    @ObservedObject var store: MCPHealthStore

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("MCP Health", "point.3.connected.trianglepath.dotted") {
                if store.servers != nil, !store.checking { IconButton("arrow.clockwise", "Check again") { store.check() } }
            }
            if store.installed == false {
                SetupHint("Shows the tools Claude Code can reach.", button: "Get Claude Code") { OpenIn.url(CommandTool.claude.website) }
            } else if let servers = store.servers {
                if servers.isEmpty {
                    EmptyHint(text: "Claude Code has no tool servers in this folder.").frame(maxHeight: .infinity)
                } else {
                    list(servers)
                }
            } else {
                VStack(alignment: .leading, spacing: 9) {
                    Text(store.checking ? "Checking. This can take a minute." : store.problem ?? "Not checked yet").font(G.body)
                        .foregroundStyle(store.problem != nil && !store.checking ? G.alert : G.secondary).fixedSize(horizontal: false, vertical: true)
                    if !store.checking {
                        ActionChip(store.problem == nil ? "Check" : "Try again", prominent: true) { store.check() }
                            .help("Starts your tool servers for a moment to see if they connect")
                    }
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
            }
        }
    }

    @ViewBuilder private func list(_ servers: [MCPHealthStore.Server]) -> some View {
        let up = servers.filter { $0.state == .connected }.count
        VStack(spacing: 0) {
            ForEach(servers.prefix(4)) { s in
                WidgetRow(s.name, mark: .dot(s.problem ? G.alert : s.state == .connected ? .white : G.tertiary), strong: s.problem, value: s.word, alert: s.problem)
                    .help(s.detail.isEmpty ? s.id : "\(s.id)\n\(s.detail)")
            }
        }
        .padding(.top, 6)
        Spacer(minLength: 0)
        TimelineView(.periodic(from: .now, by: 60)) { context in
            Text(footer(up, context.date)).font(G.caption).foregroundStyle(store.problem == nil || store.checking ? G.secondary : G.alert).lineLimit(1)
        }
    }

    private func footer(_ up: Int, _ now: Date) -> String {
        if store.checking { return "Checking" }
        let age = store.checked.map { let s = DateText.short($0, from: now); return s == "now" ? "just now" : "\(s) ago" } ?? ""
        return store.problem.map { "\($0), from \(age)" } ?? "\(up) connected, \(age)"
    }
}

private struct MCPHealthOptions: View {
    @ObservedObject var store: MCPHealthStore

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("A check asks Claude Code to connect to each tool server, which starts the ones that run on your Mac for a moment.")
            Toggle("Check every 30 minutes while the widget is on screen", isOn: Binding(get: { store.everyHalfHour }, set: store.setEveryHalfHour))
            HStack {
                Text("Check from").foregroundStyle(G.secondary)
                AgentToolsFolderMenu(folder: store.folder ?? store.recents.first, recents: store.recents) { store.pick(folder: $0) }
                if store.folder != nil { ActionChip("Use latest project") { store.pick(folder: nil) } }
            }
            Text("Projects can have their own tools. \"Unchecked\" means Claude Code hasn't been opened in that folder yet.")
                .font(G.caption).foregroundStyle(G.secondary)
            if let servers = store.servers, !servers.isEmpty {
                Divider()
                ScrollView {
                    VStack(spacing: 0) {
                        ForEach(servers) { s in
                            WidgetRow(s.name, detail: s.state == .failed ? s.detail : nil, mark: .dot(s.problem ? G.alert : s.state == .connected ? .white : G.tertiary),
                                      strong: false, value: s.word.isEmpty ? "connected" : s.word, alert: s.problem).help(s.detail)
                        }
                    }
                }
                .frame(height: min(CGFloat(servers.count) * 20, 200))
            }
        }
        .font(G.body)
        .fixedSize(horizontal: false, vertical: true)
    }
}
