import AppKit
import SwiftUI

/// Prompts the person saved here, plus the commands and skills their agents already have.
/// Of those, only names and descriptions are read.
final class PromptShelfStore: FeatureStore {
    static let shared = PromptShelfStore(.promptShelf)
    static let sample = PromptShelfStore(.promptShelf, sample: true)

    struct Saved: Identifiable, Codable, Equatable { var id = UUID(); var name = ""; var text: String }

    struct Entry: Identifiable, Equatable {
        enum Kind { case own, command, skill, codexSkill }
        var id: String
        var kind: Kind
        var name: String
        var detail: String
        /// What a click copies.
        var text: String

        var symbol: String { kind == .own ? "text.quote" : kind == .command ? "command" : "wand.and.stars" }
        var source: String {
            switch kind {
            case .own: return "Yours"
            case .command: return "Command"
            case .skill: return "Skill"
            case .codexSkill: return "Codex"
            }
        }
    }

    @Published private(set) var own: [Saved] = []
    @Published private(set) var found: [Entry] = []
    @Published private(set) var pinned: [String] = []
    @Published private(set) var showFound = true
    @Published private(set) var looked = false
    /// Desktop, Documents and the like, when commands or skills are kept there and macOS would ask first.
    @Published private(set) var closed: String?
    @Published var query = ""

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        guard !sample else { return }
        own = load("own") ?? []
        pinned = load("pinned") ?? []
        showFound = load("showFound") ?? true
    }

    override var interval: TimeInterval { 60 }

    override func refresh() async {
        let list = Self.scan(), closed = Self.closedFolder()
        publish {
            if closed != self.closed { self.closed = closed }
            if list != self.found { self.found = list }
            if !self.looked { self.looked = true }
        }
    }

    override func loadSample() {
        looked = true
        own = [Saved(name: "Explain like I'm new", text: "Explain this file to someone new to the project."),
               Saved(name: "Careful review", text: "Review the change for bugs only. No style notes.")]
        found = [Entry(id: "c:deploy", kind: .command, name: "/deploy", detail: "Build, test and ship to staging", text: "/deploy "),
                 Entry(id: "s:release-notes", kind: .skill, name: "/release-notes", detail: "Write notes from merged work", text: "/release-notes ")]
        pinned = ["own:\(own[1].id)"]
    }

    override func glance(at now: Date) -> Glance {
        let n = entries.count
        guard n > 0 else { return Glance(value: "", caption: "save a prompt", art: .symbol("text.quote")) }
        return Glance(value: "\(n)", caption: "ready to copy", art: .none)
    }

    /// Pinned first in the order they were pinned, then the person's own, then what was found.
    var entries: [Entry] {
        let mine = own.map { Entry(id: "own:\($0.id)", kind: .own, name: $0.name.isEmpty ? Self.line($0.text) : $0.name, detail: $0.name.isEmpty ? "" : Self.line($0.text), text: $0.text) }
        let all = mine + (showFound ? found : [])
        return pinned.compactMap { id in all.first { $0.id == id } } + all.filter { !pinned.contains($0.id) }
    }

    static func matches(_ entries: [Entry], _ query: String) -> [Entry] {
        let words = query.lowercased().split(separator: " ")
        guard !words.isEmpty else { return entries }
        return entries.filter { e in
            let text = "\(e.name) \(e.detail) \(e.source) \(e.kind == .own ? e.text : "")".lowercased()
            return words.allSatisfy { text.contains($0) }
        }
    }

    private static func line(_ text: String) -> String { AgentSessions.firstLine(text, max: 80) ?? text }

    func isPinned(_ e: Entry) -> Bool { pinned.contains(e.id) }

    func togglePin(_ e: Entry) {
        if isPinned(e) { pinned.removeAll { $0 == e.id } } else { pinned.append(e.id) }
        save(pinned, "pinned")
    }

    func keep(_ item: Saved) {
        if let i = own.firstIndex(where: { $0.id == item.id }) { own[i] = item } else { own.append(item) }
        save(own, "own")
    }

    func delete(_ item: Saved) {
        own.removeAll { $0.id == item.id }
        pinned.removeAll { $0 == "own:\(item.id)" }
        save(own, "own")
        save(pinned, "pinned")
    }

    func setShowFound(_ on: Bool) { showFound = on; save(on, "showFound") }

    // MARK: Commands and skills

    private static var claude: URL { AgentToolsIndex.home("CLAUDE_CONFIG_DIR", "~/.claude") }
    /// Codex reads personal skills from ~/.agents too.
    private static var codexSkills: [URL] {
        [AgentToolsIndex.home("CODEX_HOME", "~/.codex"), URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent(".agents")].map { $0.appendingPathComponent("skills") }
    }

    private static func scan() -> [Entry] {
        var out = commands(in: claude.appendingPathComponent("commands"))
        out += skills(in: claude.appendingPathComponent("skills"), kind: .skill)
        for dir in codexSkills {
            for s in skills(in: dir, kind: .codexSkill) where !out.contains(where: { $0.id == s.id }) { out.append(s) }
        }
        return out
    }

    /// These folders and files are often links into a dotfiles folder, which can be anywhere.
    private static func real(_ url: URL) -> URL { url.resolvingSymlinksInPath() }

    private static func closedFolder() -> String? {
        ([claude.appendingPathComponent("commands"), claude.appendingPathComponent("skills")] + codexSkills).lazy.map { real($0).path }.first { !AgentToolsFolder.canRead($0) }
    }

    func allow() {
        guard !isSample, let closed else { return }
        AgentToolsFolder.ask(for: closed) { [weak self] _ in self?.refreshNow() }
    }

    /// `commands/deploy.md` is /deploy, `commands/web/check.md` is /web:check.
    static func commands(in root: URL) -> [Entry] {
        // Listing a link itself finds nothing, so list what it points to.
        let root = real(root)
        guard AgentToolsFolder.canRead(root.path),
              let walk = FileManager.default.enumerator(at: root, includingPropertiesForKeys: nil, options: .skipsHiddenFiles) else { return [] }
        var out: [Entry] = []
        for case let url as URL in walk where url.pathExtension == "md" {
            // Its place under the root names it, wherever a linked file really is.
            let name = "/" + url.deletingPathExtension().pathComponents.suffix(walk.level).joined(separator: ":")
            out.append(Entry(id: "c:\(name)", kind: .command, name: name, detail: describe(url).description, text: name + " "))
            if out.count == 200 { break }
        }
        return out.sorted { $0.name < $1.name }
    }

    static func skills(in root: URL, kind: Entry.Kind) -> [Entry] {
        let root = real(root)
        guard AgentToolsFolder.canRead(root.path) else { return [] }
        let dirs = (try? FileManager.default.contentsOfDirectory(at: root, includingPropertiesForKeys: nil, options: .skipsHiddenFiles)) ?? []
        return dirs.sorted { $0.lastPathComponent < $1.lastPathComponent }.prefix(200).compactMap { dir in
            let file = dir.appendingPathComponent("SKILL.md")
            guard FileManager.default.fileExists(atPath: file.path) else { return nil }
            let d = describe(file)
            guard !d.hidden else { return nil }
            let word = d.name ?? dir.lastPathComponent
            // Claude Code runs a skill with a slash, Codex mentions it with a dollar sign.
            let name = (kind == .codexSkill ? "$" : "/") + word
            return Entry(id: "\(kind == .codexSkill ? "x" : "s"):\(word)", kind: kind, name: name, detail: d.description, text: name + " ")
        }
    }

    struct Described: Equatable { var name: String?; var description = ""; var hidden = false }

    private static func describe(_ file: URL) -> Described {
        // Opening one that's linked into Documents would make macOS ask out of nowhere.
        guard AgentToolsFolder.canRead(real(file).path), let h = try? FileHandle(forReadingFrom: file) else { return Described() }
        defer { try? h.close() }
        return front(String(decoding: (try? h.read(upToCount: 8 << 10)) ?? Data(), as: UTF8.self))
    }

    /// The few lines between two "---" at the top of a skill or command file.
    static func front(_ text: String) -> Described {
        var d = Described()
        let lines = text.split(separator: "\n", omittingEmptySubsequences: false).map { $0.hasSuffix("\r") ? String($0.dropLast()) : String($0) }
        guard lines.first == "---" else { return d }
        var i = 1
        while i < lines.count, lines[i] != "---" {
            defer { i += 1 }
            guard let colon = lines[i].firstIndex(of: ":"), !lines[i].hasPrefix(" "), !lines[i].hasPrefix("#") else { continue }
            let key = lines[i][..<colon]
            var value = lines[i][lines[i].index(after: colon)...].trimmingCharacters(in: .whitespaces)
            if [">", ">-", "|", "|-", ">+", "|+", ""].contains(value) {
                var more: [String] = []
                while i + 1 < lines.count, lines[i + 1].hasPrefix(" ") { i += 1; more.append(lines[i].trimmingCharacters(in: .whitespaces)) }
                value = more.joined(separator: " ")
            } else if value.count > 1, let q = value.first, q == "\"" || q == "'", value.last == q {
                value = String(value.dropFirst().dropLast())
            }
            switch key {
            case "name": d.name = value.isEmpty ? nil : value
            case "description": d.description = String(value.prefix(160))
            case "user-invocable": d.hidden = ["false", "no", "off", "0"].contains(value.lowercased())
            default: break
            }
        }
        return d
    }
}

struct PromptShelfWidget: FeatureWidget {
    static let shared = PromptShelfStore.shared
    static let sample = PromptShelfStore.sample
    static var options: AnyView? { AnyView(PromptShelfOptions(store: .shared)) }
    @ObservedObject var store: PromptShelfStore
    @FocusState private var focused: Bool

    var body: some View {
        let all = store.entries, shown = PromptShelfStore.matches(all, store.query), cut = shown.count > 4
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Prompt Shelf", "text.quote") {
                IconButton("plus", "Add a prompt") { WidgetOptions.show(.promptShelf) }
            }
            if all.isEmpty, store.showFound, let closed = store.closed {
                SetupHint("Your commands and skills are in \(AgentToolsFolder.guardedName(closed)). macOS asks before this widget can list them.", button: "Allow") { store.allow() }
            } else if all.isEmpty, store.looked {
                SetupHint("Keep the prompts you use again and again. One click copies them.", button: "Add a prompt") { WidgetOptions.show(.promptShelf) }
            } else {
                TextField("", text: $store.query, prompt: Text(all.count > 1 ? "Search \(all.count) prompts and skills" : "Search").foregroundStyle(G.tertiary))
                    .widgetField(focused: focused).focused($focused)
                    .onSubmit { if let first = shown.first { Clip.copy(first.text); store.query = "" } }
                    .padding(.top, 2)
                    .padding(.bottom, 5)
                ForEach(shown.prefix(cut ? 3 : 4)) { PromptShelfRow(store: store, entry: $0) }
                if cut { Text("+\(shown.count - 3) more, search to find them").font(G.caption).foregroundStyle(G.tertiary).frame(height: 16) }
                if shown.isEmpty, store.looked { EmptyHint(text: "Nothing matches.").padding(.top, 4) }
                Spacer(minLength: 0)
            }
        }
    }
}

private struct PromptShelfRow: View {
    @ObservedObject var store: PromptShelfStore
    let entry: PromptShelfStore.Entry
    @State private var hovering = false
    @State private var copied = false

    var body: some View {
        WidgetRow(entry.name, detail: entry.detail, mark: .symbol(entry.symbol), action: copy) {
            HStack(spacing: 4) {
                if copied { Text("Copied").font(G.caption).foregroundStyle(G.primary) } else if hovering || entry.kind != .own {
                    Text(entry.source).font(G.caption).foregroundStyle(G.tertiary)
                }
                if hovering || store.isPinned(entry) {
                    IconButton(store.isPinned(entry) ? "pin.fill" : "pin", store.isPinned(entry) ? "Unpin" : "Pin to the top", size: 9) { store.togglePin(entry) }
                }
            }
        }
        .onHover { hovering = $0 }
        .help(entry.kind == .own ? "Click to copy" : "\(entry.detail)\nClick to copy \(entry.name)")
    }

    private func copy() {
        guard !store.isSample else { return }
        Clip.copy(entry.text)
        copied = true
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { copied = false }
    }
}

private struct PromptShelfOptions: View {
    @ObservedObject var store: PromptShelfStore
    @State private var editing: PromptShelfStore.Saved?
    @State private var name = ""
    @State private var text = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            TextField("Name (optional)", text: $name).textFieldStyle(.roundedBorder)
            TextEditor(text: $text).font(.system(size: 12)).scrollContentBackground(.hidden).padding(6).frame(height: 84)
                .background(RoundedRectangle(cornerRadius: 6).fill(G.chip))
            HStack {
                ActionChip(editing == nil ? "Add prompt" : "Save changes", prominent: true, action: keep)
                    .disabled(empty).opacity(empty ? 0.7 : 1)
                if editing != nil { ActionChip("Cancel", action: reset) }
            }
            if !store.own.isEmpty {
                Divider()
                ScrollView {
                    VStack(spacing: 0) {
                        ForEach(store.own) { item in
                            WidgetRow(item.name.isEmpty ? item.text : item.name, detail: item.name.isEmpty ? nil : item.text, strong: false) {
                                HStack(spacing: 4) {
                                    IconButton("pencil", "Edit") { editing = item; name = item.name; text = item.text }
                                    ConfirmChip("Delete") { store.delete(item); if editing?.id == item.id { reset() } }
                                }
                            }
                            .frame(height: 26)
                        }
                    }
                }
                .frame(height: min(CGFloat(store.own.count) * 26, 180))
            }
            Divider()
            Toggle("Show my commands and skills too", isOn: Binding(get: { store.showFound }, set: store.setShowFound))
            if store.showFound, let closed = store.closed {
                HStack {
                    Text("Some are in \(AgentToolsFolder.guardedName(closed)), which macOS asks about first.").foregroundStyle(G.secondary)
                    ActionChip("Allow") { store.allow() }
                }
            }
            Text("Prompts are kept on this Mac, so don't save passwords or keys here.").font(G.caption).foregroundStyle(G.secondary)
        }
        .font(G.body)
    }

    private var empty: Bool { text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }

    private func keep() {
        var item = editing ?? PromptShelfStore.Saved(text: "")
        item.name = name.trimmingCharacters(in: .whitespacesAndNewlines)
        item.text = text.trimmingCharacters(in: .whitespacesAndNewlines)
        store.keep(item)
        reset()
    }

    private func reset() { editing = nil; name = ""; text = "" }
}
