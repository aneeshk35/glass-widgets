import AppKit
import SwiftUI

final class QuickLaunchStore: FeatureStore {
    static let shared = QuickLaunchStore(.quickLaunch)
    static let sample = QuickLaunchStore(.quickLaunch, sample: true)

    enum Agent: String, Codable, CaseIterable {
        case claude, codex
        var title: String { self == .claude ? "Claude Code" : "Codex" }
    }
    struct Note: Equatable { var text: String; var failed = false; var attach: String? }

    @Published var draft = ""
    @Published private(set) var agent = Agent.claude
    @Published private(set) var folder: String?
    @Published private(set) var recents: [String] = []
    @Published private(set) var inBackground = false
    @Published private(set) var note: Note?
    @Published private(set) var starting = false
    /// nil until looked for.
    @Published private(set) var installed: [Agent]?
    @Published private(set) var canBackground = false
    @Published private(set) var mode: String?
    private var pickedFolder = false

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        guard !sample else { return }
        agent = load("agent") ?? .claude
        inBackground = load("background") ?? false
        folder = load("folder")
        pickedFolder = folder != nil
    }

    override var interval: TimeInterval { 120 }

    override func refresh() async {
        let claude = await Shell.which("claude"), codex = await Shell.which("codex")
        let found = [claude.map { _ in Agent.claude }, codex.map { _ in Agent.codex }].compactMap { $0 }
        var background = false
        if let claude { background = await AgentToolsCLI.hasBackground(claude) }
        let folders = await AgentToolsIndex.shared.recentFolders()
        let folder = await MainActor.run { () -> String? in self.settle(folders); return self.folder }
        let mode = AgentToolsCLI.claudeMode(in: folder), canBackground = background
        publish {
            if found != self.installed { self.installed = found }
            if canBackground != self.canBackground { self.canBackground = canBackground }
            if folders != self.recents { self.recents = folders }
            if self.folder == folder { if mode != self.mode { self.mode = mode } } else { self.refreshNow() }
            if let only = found.first, !found.contains(self.agent) { self.agent = only }
        }
    }

    /// Fills in the latest project until the person chooses one. Once shown it stays, or an agent busy
    /// elsewhere could change where the next one starts while they type.
    func settle(_ folders: [String]) {
        guard !pickedFolder, let first = folders.first, first != folder else { return }
        if let folder, !AgentToolsFolder.isGone(folder) || !draft.isEmpty || starting { return }
        folder = first
    }

    override func loadSample() {
        installed = Agent.allCases
        canBackground = true
        folder = "/Users/you/code/storefront"
        recents = ["/Users/you/code/storefront", "/Users/you/code/api-server"]
        draft = "Fix the flaky checkout test"
    }

    override func glance(at now: Date) -> Glance {
        if installed?.isEmpty == true { return Glance(value: "", caption: "get an agent first", art: .symbol("paperplane")) }
        return Glance(value: "", caption: folder.map { "start in \(AgentToolsFolder.name($0))" } ?? "start an agent", art: .symbol("paperplane"))
    }

    func pick(_ agent: Agent) { self.agent = agent; save(agent, "agent") }
    func pick(folder: String) {
        self.folder = folder
        pickedFolder = true
        save(folder, "folder")
        note = nil
        // Another project can have other permissions, so promise nothing until they're read.
        mode = AgentToolsCLI.unknownMode
        refreshNow()
    }
    func setBackground(_ on: Bool) { inBackground = on; save(on, "background") }

    var usesBackground: Bool { agent == .claude && inBackground && canBackground }
    /// A terminal can open on an empty prompt; the background needs something to do.
    var canStart: Bool {
        guard !isSample, !starting, folder != nil else { return isSample }
        return !usesBackground || !draft.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
    }

    var permission: String { agent == .codex ? "Your Codex permissions" : AgentToolsCLI.permissionText(mode) }

    /// Only ever called from the Start button or the return key.
    func begin() {
        guard !isSample, canStart, let folder else { return }
        guard AgentToolsFolder.exists(folder) else { say(Note(text: "That folder is gone", failed: true)); return }
        let prompt = draft, agent = agent, background = usesBackground
        starting = true
        note = nil
        Task.detached(priority: .userInitiated) {
            guard let tool = await Shell.which(agent.rawValue) else {
                self.finish(Note(text: "\(agent.title) isn't installed", failed: true), clear: nil)
                return
            }
            // Read again: the setting may have changed since the widget last looked.
            var arguments = agent == .claude ? AgentToolsCLI.permissionArguments(AgentToolsCLI.claudeMode(in: folder)) : []
            let words = prompt.trimmingCharacters(in: .whitespacesAndNewlines)
            if background {
                arguments += ["--bg", AgentToolsCLI.argument(words)]
                let reply = await Shell.run(tool, arguments, cwd: URL(fileURLWithPath: folder), timeout: 60)
                guard let reply, reply.ok else {
                    let why = reply.map { $0.err.isEmpty ? $0.out : $0.err } ?? ""
                    let text = why.localizedCaseInsensitiveContains("not trusted") ? "Open this folder in Claude Code once first"
                        : reply?.timedOut == true ? "Claude Code didn't answer" : AgentToolsIndex.clean(why) ?? "It didn't start"
                    self.finish(Note(text: text, failed: true), clear: nil)
                    return
                }
                self.finish(Note(text: "Working in the background", attach: AgentToolsCLI.backgroundID(reply.out)), clear: prompt, used: folder)
            } else {
                if !words.isEmpty { arguments.append(AgentToolsCLI.argument(words)) }
                let command = [tool] + arguments
                DispatchQueue.main.async { OpenIn.terminal(run: command, at: folder) }
                self.finish(Note(text: "Opened in a terminal"), clear: prompt, used: folder)
            }
        }
    }

    func attach(_ id: String) {
        guard let folder else { return }
        Task.detached(priority: .userInitiated) {
            guard let tool = await Shell.which("claude") else { return }
            DispatchQueue.main.async { OpenIn.terminal(run: [tool, "attach", id], at: folder) }
        }
    }

    private func finish(_ note: Note, clear prompt: String?, used folder: String? = nil) {
        publish {
            self.starting = false
            // Starting there is as good as choosing it.
            if let folder, folder == self.folder { self.pickedFolder = true; self.save(folder, "folder") }
            // Keep anything typed since.
            if let prompt, self.draft == prompt { self.draft = "" }
            self.say(note)
        }
    }

    private func say(_ note: Note) {
        self.note = note
        DispatchQueue.main.asyncAfter(deadline: .now() + (note.attach != nil || note.failed ? 20 : 5)) { if self.note == note { self.note = nil } }
    }
}

struct QuickLaunchWidget: FeatureWidget {
    static let shared = QuickLaunchStore.shared
    static let sample = QuickLaunchStore.sample
    static var options: AnyView? { AnyView(QuickLaunchOptions(store: .shared)) }
    @ObservedObject var store: QuickLaunchStore
    @FocusState private var focused: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Quick Launch Agent", "paperplane") {
                if let installed = store.installed, installed.count > 1 {
                    AgentToolsMenu(title: store.agent.title) {
                        ForEach(installed, id: \.self) { a in Button(a.title) { store.pick(a) } }
                    }
                } else if store.installed?.isEmpty == false {
                    Text(store.agent.title).font(G.caption).foregroundStyle(G.secondary)
                }
            }
            if store.installed?.isEmpty == true {
                SetupHint("Start Claude Code or Codex from here once one of them is installed.", button: "Get Claude Code") {
                    OpenIn.url(CommandTool.claude.website)
                }
            } else {
                form
            }
        }
    }

    private var form: some View {
        VStack(alignment: .leading, spacing: 0) {
            Spacer(minLength: 0)
            TextField("", text: $store.draft, prompt: Text("What should it do?").foregroundStyle(G.tertiary))
                .widgetField(focused: focused)
                .focused($focused)
                .onSubmit { if store.canStart { store.begin() } }
            Spacer(minLength: 0)
            HStack(spacing: 8) {
                AgentToolsFolderMenu(folder: store.folder, recents: store.recents) { store.pick(folder: $0) }
                    .frame(maxWidth: 170, alignment: .leading).fixedSize(horizontal: false, vertical: true)
                Spacer(minLength: 0)
                if store.agent == .claude, store.canBackground {
                    AgentToolsMenu(title: store.inBackground ? "Background" : "Terminal", symbol: store.inBackground ? "moon" : "terminal") {
                        Button("In a new terminal window") { store.setBackground(false) }
                        Button("In the background") { store.setBackground(true) }
                    }
                    .fixedSize()
                }
            }
            .frame(height: 20)
            Spacer(minLength: 0)
            HStack(spacing: 6) {
                if let note = store.note {
                    Text(note.text).font(G.caption).foregroundStyle(note.failed ? G.alert : G.primary).lineLimit(1).help(note.text)
                    if let id = note.attach { ActionChip("Open") { store.attach(id) } }
                } else {
                    Image(systemName: "hand.raised").font(.system(size: 10, weight: .medium)).foregroundStyle(G.secondary)
                    Text(store.permission).font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
                }
                Spacer(minLength: 4)
                ActionChip(store.starting ? "Starting" : "Start", symbol: store.starting ? nil : "play.fill", prominent: true) { store.begin() }
                    .disabled(!store.canStart)
                    .opacity(store.canStart ? 1 : 0.7)
            }
            .frame(height: 20)
        }
        .padding(.top, 4)
    }
}

private struct QuickLaunchOptions: View {
    @ObservedObject var store: QuickLaunchStore

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("Agents start with the permissions you already use in Claude Code or Codex. This widget never lets Claude Code skip permission checks, even if that's your usual setting.")
            Text("In the background, Claude Code may work in its own copy of the project. Find it later with \"claude agents\" in a terminal.")
            if let folder = store.folder { Text("Folder: \(AgentToolsFolder.short(folder))").foregroundStyle(G.secondary).textSelection(.enabled) }
        }
        .font(G.body)
        .fixedSize(horizontal: false, vertical: true)
    }
}
