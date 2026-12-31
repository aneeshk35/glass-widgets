import AppKit
import SwiftUI
import UniformTypeIdentifiers

final class ActionButtonsStore: FeatureStore {
    static let shared = ActionButtonsStore(.actionButtons)
    static let sample = ActionButtonsStore(.actionButtons, sample: true)

    enum Kind: String, Codable, CaseIterable {
        case shortcut, command, link, app
        var title: String {
            switch self {
            case .shortcut: return "Shortcut"
            case .command: return "Command"
            case .link: return "Link"
            case .app: return "App"
            }
        }
    }

    struct Item: Codable, Equatable, Identifiable {
        var id = UUID()
        var name = ""
        var symbol = "bolt"
        var kind = Kind.shortcut
        /// The shortcut's identifier, the command, the address, or the app's path.
        var value = ""
        /// The shortcut's name, to show in the editor.
        var shown: String?
        var confirm = false

        var ready: Bool {
            guard !value.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return false }
            return kind != .link || ActionButtonsStore.address(value) != nil
        }
    }

    enum Phase: Equatable { case asking, running, worked, failed(String) }

    static let most = 8

    @Published private(set) var items: [Item] = []
    @Published private(set) var phases: [UUID: Phase] = [:]

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        if !sample { items = Array((load("items", as: [Item].self) ?? []).prefix(Self.most)) }
    }

    override var interval: TimeInterval { .infinity }

    func set(_ next: [Item]) {
        guard !isSample else { return }
        items = Array(next.prefix(Self.most))
        phases = phases.filter { id, _ in items.contains { $0.id == id } }
        save(items, "items")
    }

    // MARK: Pressing

    private var turns: [UUID: Int] = [:]
    private var asked: [UUID: Date] = [:]

    static func isAnswer(asked: Date?, at now: Date) -> Bool { asked.map { now.timeIntervalSince($0) >= ConfirmChip.pause } ?? false }

    func press(_ item: Item) {
        guard !isSample, item.ready else { return }
        switch phases[item.id] {
        case .running: return
        case .asking:
            // The second half of a double-click isn't an answer to a question nobody has read yet.
            guard Self.isAnswer(asked: asked[item.id], at: Date()) else { return }
        default:
            if item.confirm { asked[item.id] = Date(); show(.asking, item.id, for: 3); return }
        }
        // Commands share a few slots with the other widgets, so don't let buttons take them all.
        guard phases.values.filter({ $0 == .running }).count < 3 else {
            show(.failed("Three are already running. Try again when one is done."), item.id, for: 4)
            return
        }
        show(.running, item.id, for: nil)
        run(item) { problem in
            self.show(problem.map(Phase.failed) ?? .worked, item.id, for: problem == nil ? 2 : 6)
        }
    }

    private func show(_ phase: Phase, _ id: UUID, for seconds: Double?) {
        phases[id] = phase
        let turn = (turns[id] ?? 0) + 1
        turns[id] = turn
        guard let seconds else { return }
        DispatchQueue.main.asyncAfter(deadline: .now() + seconds) { if self.turns[id] == turn { self.phases[id] = nil } }
    }

    static let timeout: TimeInterval = 300

    /// Calls `done` on the main thread with what went wrong, or nil.
    private func run(_ item: Item, done: @escaping (String?) -> Void) {
        let finish: (String?) -> Void = { problem in DispatchQueue.main.async { done(problem) } }
        switch item.kind {
        case .link:
            // Typed by the person, so app links such as raycast:// are fine too.
            guard let url = Self.address(item.value) else { finish("That address doesn't look right"); return }
            NSWorkspace.shared.open(url, configuration: NSWorkspace.OpenConfiguration()) { _, error in
                finish(error == nil ? nil : "Nothing on this Mac opens that link")
            }
        case .app:
            guard FileManager.default.fileExists(atPath: item.value) else { finish("That app isn't there any more"); return }
            NSWorkspace.shared.openApplication(at: URL(fileURLWithPath: item.value), configuration: NSWorkspace.OpenConfiguration()) { _, error in
                finish(error == nil ? nil : "The app didn't open")
            }
        case .shortcut:
            let id = item.value
            Task.detached(priority: .userInitiated) {
                finish(Self.problem(await Shell.run("/usr/bin/shortcuts", ["run", id], timeout: Self.timeout)))
            }
        case .command:
            let command = item.value
            Task.detached(priority: .userInitiated) {
                finish(Self.problem(await Shell.runUserCommand(command, cwd: URL(fileURLWithPath: LocalCodePath.home), timeout: Self.timeout)))
            }
        }
    }

    static func problem(_ out: Shell.Output?) -> String? {
        guard let out else { return "It couldn't be started" }
        if out.timedOut { return "Stopped after 5 minutes" }
        if out.ok { return nil }
        let last = MyCommandStore.lines(out.err).last ?? MyCommandStore.lines(out.out).last
        return "Exit \(out.status)" + (last.map { ": \($0)" } ?? "")
    }

    /// Accepts "example.com" and any app's own links, but not files or scripts dressed up as links.
    static func address(_ text: String) -> URL? {
        let t = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !t.isEmpty, !t.contains(where: \.isWhitespace) else { return nil }
        if let url = URL(string: t), let scheme = url.scheme?.lowercased(), t.contains("://") || ["mailto", "tel", "facetime", "sms"].contains(scheme) {
            return ["file", "javascript", "data", "vbscript"].contains(scheme) ? nil : url
        }
        // "localhost:3000" and "example.com/a", but not "javascript:…"
        let host = t.split(separator: "/", omittingEmptySubsequences: false).first.map(String.init) ?? ""
        let name = host.split(separator: ":").first.map(String.init) ?? ""
        guard name == "localhost" || name.contains("."), host.split(separator: ":").dropFirst().allSatisfy({ Int($0) != nil }) else { return nil }
        return URL(string: (name == "localhost" || name.hasPrefix("127.") ? "http://" : "https://") + t)
    }

    // MARK: Shortcuts

    struct Shortcut: Equatable, Identifiable { var name: String; var id: String }

    /// nil when the list couldn't be read.
    static func shortcuts() async -> [Shortcut]? {
        guard let out = await Shell.run("/usr/bin/shortcuts", ["list", "--show-identifiers"], timeout: 20), out.ok else { return nil }
        return parseShortcuts(out.out).sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
    }

    /// "Morning light (0A1B2C3D-…)" per line. The identifier keeps working after the shortcut is renamed.
    static func parseShortcuts(_ text: String) -> [Shortcut] {
        text.split(separator: "\n").compactMap { line in
            guard line.hasSuffix(")"), let open = line.range(of: " (", options: .backwards) else { return nil }
            let id = String(line[open.upperBound...].dropLast())
            return UUID(uuidString: id) == nil ? nil : Shortcut(name: String(line[..<open.lowerBound]), id: id)
        }
    }

    // MARK: Looks

    override func loadSample() {
        items = [
            Item(name: "Focus lights", symbol: "lightbulb", value: "a"), Item(name: "Deploy", symbol: "paperplane", kind: .command, value: "a", confirm: true),
            Item(name: "Standup", symbol: "video", kind: .link, value: "https://example.com"), Item(name: "Sync notes", symbol: "arrow.triangle.2.circlepath", kind: .command, value: "a"),
            Item(name: "Music", symbol: "music.note", kind: .app, value: "a"), Item(name: "Dashboard", symbol: "chart.bar", kind: .link, value: "https://example.com"),
        ]
        phases = [items[3].id: .worked]
    }

    override func glance(at now: Date) -> Glance {
        if items.isEmpty { return Glance(value: "", caption: "Add your buttons", art: .symbol("square.grid.3x2")) }
        let busy = items.filter { phases[$0.id] == .running }
        let failed = items.first { if case .failed = phases[$0.id] { return true }; return false }
        let caption = failed.map { "\($0.name) failed" } ?? (busy.count == 1 ? "Running \(busy[0].name)" : busy.isEmpty
            ? (items.count == 1 ? items[0].name : "\(items.count) buttons") : "\(busy.count) running")
        if items.count == 1 { return Glance(value: "", caption: caption, art: .symbol(items[0].symbol), alert: failed != nil) }
        return Glance(value: "", caption: caption, art: .view(AnyView(ActionButtonsMark(symbols: items.prefix(4).map(\.symbol)))), alert: failed != nil)
    }
}

/// Up to four of the person's symbols in a square, for the simple look.
private struct ActionButtonsMark: View {
    let symbols: [String]

    var body: some View {
        VStack(spacing: 8) {
            ForEach(0..<((symbols.count + 1) / 2), id: \.self) { r in
                HStack(spacing: 8) {
                    ForEach((r * 2)..<min(r * 2 + 2, symbols.count), id: \.self) { i in
                        Image(systemName: symbols[i]).font(.system(size: 16, weight: .light)).frame(width: 36, height: 36)
                            .background(Circle().fill(G.chip))
                    }
                }
            }
        }
    }
}

struct ActionButtonsWidget: FeatureWidget {
    static let shared = ActionButtonsStore.shared
    static let sample = ActionButtonsStore.sample
    static var options: AnyView? { AnyView(ActionButtonsOptions(store: .shared)) }
    @ObservedObject var store: ActionButtonsStore

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            WidgetHeader("Actions", "square.grid.3x2") {
                if let problem {
                    Text(problem).font(G.caption).foregroundStyle(G.alert).lineLimit(1).help(problem)
                } else if !store.items.isEmpty {
                    IconButton("slider.horizontal.3", "Edit buttons") { if !store.isSample { WidgetOptions.show(.actionButtons) } }
                }
            }
            if store.items.isEmpty {
                SetupHint("Make buttons for the Shortcuts, commands, links and apps you use most.", button: "Add buttons") {
                    WidgetOptions.show(.actionButtons)
                }
            } else {
                grid
            }
        }
    }

    private var problem: String? {
        store.items.lazy.compactMap { item -> String? in
            if case .failed(let why) = store.phases[item.id] { return "\(item.name): \(why)" }
            return nil
        }.first
    }

    /// Three across, or four for more than six (and two by two for four).
    private var columns: Int {
        switch store.items.count {
        case ...3: return store.items.count
        case 4: return 2
        case 5, 6: return 3
        default: return 4
        }
    }

    private var grid: some View {
        let rows = (store.items.count + columns - 1) / columns
        return VStack(spacing: 6) {
            ForEach(0..<rows, id: \.self) { r in
                HStack(spacing: 6) {
                    ForEach(0..<columns, id: \.self) { c in
                        if r * columns + c < store.items.count {
                            tile(store.items[r * columns + c])
                        } else {
                            Color.clear
                        }
                    }
                }
            }
        }
    }

    private func tile(_ item: ActionButtonsStore.Item) -> some View {
        let phase = store.phases[item.id]
        return Button { store.press(item) } label: {
            VStack(spacing: 4) {
                icon(item, phase).frame(height: 18)
                Text(phase == .asking ? "Sure?" : item.name.isEmpty ? item.kind.title : item.name)
                    .font(.system(size: 10.5, weight: .medium)).lineLimit(1).truncationMode(.tail)
            }
            .foregroundStyle(phase == .asking ? Color.black.opacity(0.85) : G.primary)
            .padding(.horizontal, 5)
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .background(RoundedRectangle(cornerRadius: 10, style: .continuous).fill(phase == .asking ? Color.white.opacity(0.9) : G.chip))
            .contentShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
        }
        .buttonStyle(.plain)
        .opacity(item.ready ? 1 : 0.45)
        .help(item.ready ? item.name : "\(item.name) isn't finished. Edit it in the options.")
        .accessibilityLabel(phase == .asking ? "\(item.name), press again to run" : item.name)
    }

    @ViewBuilder private func icon(_ item: ActionButtonsStore.Item, _ phase: ActionButtonsStore.Phase?) -> some View {
        switch phase {
        case .running: ProgressView().controlSize(.small).scaleEffect(0.8)
        case .worked: Image(systemName: "checkmark").font(.system(size: 14, weight: .semibold))
        case .failed: Image(systemName: "xmark").font(.system(size: 14, weight: .semibold)).foregroundStyle(G.alert)
        default: Image(systemName: item.symbol).font(.system(size: 15, weight: .regular))
        }
    }
}

// MARK: Editor

private struct ActionButtonsOptions: View {
    @ObservedObject var store: ActionButtonsStore
    @State private var editing: ActionButtonsStore.Item?

    var body: some View {
        // A steady height, so the window doesn't jump between the list and the form.
        Group {
            if let item = editing {
                ActionButtonsForm(item: item, isNew: !store.items.contains { $0.id == item.id }) { result in
                    if let result {
                        var next = store.items
                        if let i = next.firstIndex(where: { $0.id == result.id }) { next[i] = result } else { next.append(result) }
                        store.set(next)
                    }
                    editing = nil
                }
                .id(item.id)
            } else {
                list
            }
        }
        .font(.system(size: 12.5))
        .frame(height: 400, alignment: .top)
    }

    private var list: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("Up to eight buttons. Click one to change it.").font(.caption).foregroundStyle(.secondary)
            ForEach(Array(store.items.enumerated()), id: \.element.id) { i, item in
                HStack(spacing: 8) {
                    Button { editing = item } label: {
                        HStack(spacing: 8) {
                            Image(systemName: item.symbol).frame(width: 20)
                            Text(item.name.isEmpty ? "Untitled" : item.name).lineLimit(1)
                            Text(item.kind.title).font(.caption).foregroundStyle(.secondary)
                            Spacer(minLength: 0)
                        }
                        .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    small("chevron.up", "Move \(item.name) up", off: i == 0) { move(i, by: -1) }
                    small("chevron.down", "Move \(item.name) down", off: i == store.items.count - 1) { move(i, by: 1) }
                    small("minus.circle", "Remove \(item.name)", off: false) { store.set(store.items.filter { $0.id != item.id }) }
                }
                .frame(height: 24)
            }
            Button("Add button") { editing = ActionButtonsStore.Item() }.disabled(store.items.count >= ActionButtonsStore.most)
            Spacer(minLength: 0)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    private func small(_ symbol: String, _ help: String, off: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) { Image(systemName: symbol).font(.system(size: 11)).frame(width: 18, height: 18).contentShape(Rectangle()) }
            .buttonStyle(.plain).foregroundStyle(.secondary).disabled(off).opacity(off ? 0.3 : 1).help(help).accessibilityLabel(help)
    }

    private func move(_ i: Int, by step: Int) {
        var next = store.items
        guard next.indices.contains(i + step) else { return }
        next.swapAt(i, i + step)
        store.set(next)
    }
}

enum ActionButtonsSymbols {
    static let list = ["bolt", "play", "paperplane", "hammer", "terminal", "arrow.triangle.2.circlepath", "globe", "link",
                       "folder", "doc.text", "envelope", "message", "video", "calendar", "chart.bar", "music.note",
                       "lightbulb", "moon", "house", "cup.and.saucer", "camera", "lock", "star", "power"]
}

private struct ActionButtonsForm: View {
    @State var item: ActionButtonsStore.Item
    let isNew: Bool
    let done: (ActionButtonsStore.Item?) -> Void
    @State private var shortcuts: [ActionButtonsStore.Shortcut]?
    @State private var listing = false
    @State private var listFailed = false

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                TextField("Name", text: $item.name).textFieldStyle(.roundedBorder)
                Image(systemName: item.symbol).font(.system(size: 15)).frame(width: 28)
            }
            LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 4), count: 8), spacing: 4) {
                ForEach(ActionButtonsSymbols.list, id: \.self) { s in
                    Button { item.symbol = s } label: {
                        Image(systemName: s).font(.system(size: 13)).frame(maxWidth: .infinity).frame(height: 26)
                            .background(RoundedRectangle(cornerRadius: 6).fill(Color.white.opacity(item.symbol == s ? 0.22 : 0.05)))
                            .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel(s.replacingOccurrences(of: ".", with: " "))
                    .accessibilityAddTraits(item.symbol == s ? .isSelected : [])
                }
            }
            Picker("Does", selection: $item.kind) {
                ForEach(ActionButtonsStore.Kind.allCases, id: \.self) { Text($0.title).tag($0) }
            }
            .pickerStyle(.segmented)
            .labelsHidden()
            .onChange(of: item.kind) { _, _ in item.value = ""; item.shown = nil }
            target
            Toggle("Ask before running", isOn: $item.confirm).toggleStyle(.checkbox)
            Spacer(minLength: 0)
            HStack {
                Button("Cancel") { done(nil) }.keyboardShortcut(.cancelAction)
                Spacer()
                Button(isNew ? "Add" : "Save") {
                    var result = item
                    result.name = item.name.trimmingCharacters(in: .whitespacesAndNewlines)
                    if result.name.isEmpty { result.name = item.shown ?? item.kind.title }
                    done(result)
                }
                .keyboardShortcut(.defaultAction)
                .disabled(!item.ready)
            }
        }
    }

    @ViewBuilder private var target: some View {
        switch item.kind {
        case .shortcut:
            if let shortcuts {
                if shortcuts.isEmpty {
                    note("You don't have any shortcuts yet. Make one in the Shortcuts app.")
                } else {
                    Picker("Shortcut", selection: Binding(get: { item.value }, set: { pick($0) })) {
                        if !shortcuts.contains(where: { $0.id == item.value }) { Text(item.shown ?? "Choose…").tag(item.value) }
                        ForEach(shortcuts) { Text($0.name).tag($0.id) }
                    }
                }
            } else {
                HStack {
                    Button(listing ? "Reading…" : item.value.isEmpty ? "Choose a shortcut…" : "Change…") { list() }.disabled(listing)
                    if let shown = item.shown { Text(shown).lineLimit(1) }
                    if listing { ProgressView().controlSize(.small) }
                }
                if listFailed { note("Couldn't read your shortcuts. Try again.") }
            }
        case .command:
            TextField("say hello", text: $item.value, axis: .vertical)
                .font(.system(size: 12, design: .monospaced)).lineLimit(2...4).textFieldStyle(.roundedBorder).autocorrectionDisabled()
            note("Runs in your own shell, from your home folder, for up to 5 minutes. It's kept in this app's settings, so leave passwords out of it.")
        case .link:
            TextField("https://example.com", text: $item.value).textFieldStyle(.roundedBorder).autocorrectionDisabled()
            if !item.value.isEmpty, !item.ready { note("That address doesn't look right.") } else { note("Links into apps work too.") }
        case .app:
            HStack {
                Button(item.value.isEmpty ? "Choose an app…" : "Change…") { chooseApp() }
                if let shown = item.shown { Text(shown).lineLimit(1) }
            }
        }
    }

    private func note(_ text: String) -> some View {
        Text(text).font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
    }

    private func pick(_ id: String) {
        guard let s = shortcuts?.first(where: { $0.id == id }) else { return }
        if item.name.isEmpty || item.name == item.shown { item.name = s.name }
        item.value = s.id
        item.shown = s.name
    }

    private func list() {
        listing = true
        listFailed = false
        Task { @MainActor in
            let found = await ActionButtonsStore.shortcuts()
            listing = false
            shortcuts = found
            listFailed = found == nil
        }
    }

    private func chooseApp() {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = [.applicationBundle]
        panel.directoryURL = URL(fileURLWithPath: "/Applications")
        panel.prompt = "Choose"
        NSApp.activate(ignoringOtherApps: true)
        panel.begin { result in
            guard result == .OK, let url = panel.url else { return }
            let name = FileManager.default.displayName(atPath: url.path).replacingOccurrences(of: ".app", with: "")
            if item.name.isEmpty || item.name == item.shown { item.name = name }
            item.value = url.path
            item.shown = name
        }
    }
}
