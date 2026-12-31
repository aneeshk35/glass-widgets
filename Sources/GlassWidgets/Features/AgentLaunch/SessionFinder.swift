import AppKit
import SwiftUI

final class SessionFinderStore: FeatureStore {
    static let shared = SessionFinderStore(.sessionFinder)
    static let sample = SessionFinderStore(.sessionFinder, sample: true)

    /// nil until the logs were looked at once.
    @Published private(set) var sessions: [AgentToolsSession]?
    @Published private(set) var note: String?
    @Published var query = ""

    override var interval: TimeInterval { 45 }

    override func refresh() async {
        let list = await AgentToolsIndex.shared.sessions()
        publish { if list != self.sessions { self.sessions = list } }
    }

    override func loadSample() {
        let now = Date()
        func make(_ id: String, _ codex: Bool, _ title: String, _ project: String, _ ago: TimeInterval) -> AgentToolsSession {
            AgentToolsSession(id: id, codex: codex, title: title, folder: "/Users/you/code/\(project)", updated: now.addingTimeInterval(-ago))
        }
        sessions = [make("a", false, "Checkout redesign", "storefront", 700), make("b", true, "Speed up the search endpoint", "api-server", 9000),
                    make("c", false, "Broken links in the docs", "docs-site", 30_000), make("d", false, "Move settings to the new store", "storefront", 90_000),
                    make("e", true, "Add dark mode", "docs-site", 200_000)]
    }

    override func glance(at now: Date) -> Glance {
        guard let sessions else { return Glance(value: "", caption: "looking", art: .symbol("magnifyingglass")) }
        guard let latest = sessions.first else { return Glance(value: "", caption: "no chats yet", art: .symbol("bubble.left.and.text.bubble.right")) }
        let today = sessions.filter { Calendar.current.isDate($0.updated, inSameDayAs: now) }.count
        if today > 0 { return Glance(value: "\(today)", caption: today == 1 ? "agent chat today" : "agent chats today") }
        return Glance(value: "", caption: "last in \(latest.project.isEmpty ? "Codex" : latest.project)", art: .symbol("magnifyingglass"))
    }

    static func matches(_ sessions: [AgentToolsSession], _ query: String) -> [AgentToolsSession] {
        let words = query.lowercased().split(separator: " ")
        guard !words.isEmpty else { return sessions }
        return sessions.filter { s in
            let text = "\(s.title) \(s.project) \(s.codex ? "codex" : "claude")".lowercased()
            return words.allSatisfy { text.contains($0) }
        }
    }

    func open(_ session: AgentToolsSession) {
        guard !isSample else { return }
        say("Opening")
        AgentToolsCLI.open(session) { [weak self] why in if let why { self?.say(why) } }
    }

    private func say(_ text: String) {
        note = text
        DispatchQueue.main.asyncAfter(deadline: .now() + 3) { if self.note == text { self.note = nil } }
    }
}

struct SessionFinderWidget: FeatureWidget {
    static let shared = SessionFinderStore.shared
    static let sample = SessionFinderStore.sample
    @ObservedObject var store: SessionFinderStore
    @FocusState private var focused: Bool

    var body: some View {
        let all = store.sessions ?? [], shown = SessionFinderStore.matches(all, store.query)
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Session Finder", "magnifyingglass") {
                if let note = store.note {
                    Text(note).font(G.caption).foregroundStyle(G.primary).lineLimit(1)
                } else if !store.query.isEmpty {
                    Text(shown.count == 1 ? "1 chat" : "\(shown.count) chats").font(G.caption).foregroundStyle(G.secondary)
                }
            }
            if store.sessions == nil {
                EmptyHint(text: "Looking for your chats").frame(maxHeight: .infinity)
            } else if all.isEmpty {
                EmptyHint(text: "Your Claude Code and Codex chats show up here once you start one.").frame(maxHeight: .infinity)
            } else {
                TextField("", text: $store.query, prompt: Text(all.count == 1 ? "Search" : "Search \(all.count) recent chats").foregroundStyle(G.tertiary))
                    .widgetField(focused: focused).focused($focused)
                    .onSubmit { if let first = shown.first { store.open(first) } }
                    .padding(.top, 2)
                    .padding(.bottom, 5)
                TimelineView(.periodic(from: .now, by: 60)) { context in
                    VStack(spacing: 0) { ForEach(shown.prefix(4)) { row($0, context.date) } }
                }
                if shown.isEmpty { EmptyHint(text: "No chat matches that. Only titles and first lines are searched.").padding(.top, 4) }
                Spacer(minLength: 0)
            }
        }
    }

    private func place(_ s: AgentToolsSession) -> String {
        guard !s.project.isEmpty else { return "Codex" }
        let name = s.project.count > 16 ? s.project.prefix(15).trimmingCharacters(in: .whitespaces) + "…" : s.project
        return s.codex ? "\(name) · Codex" : name
    }

    private func row(_ s: AgentToolsSession, _ now: Date) -> some View {
        Button { store.open(s) } label: {
            HStack(spacing: 8) {
                Text(s.title).font(G.bodyStrong).lineLimit(1).truncationMode(.tail)
                Spacer(minLength: 4)
                Text(place(s)).font(G.caption).foregroundStyle(G.secondary).fixedSize()
                Text(DateText.short(s.updated, from: now)).font(G.number(10.5, weight: .medium)).foregroundStyle(G.secondary)
                    .frame(width: 30, alignment: .trailing)
            }
            .frame(height: 20)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help("\(s.title)\n\(s.folder.isEmpty ? "Codex" : AgentToolsFolder.short(s.folder))\nClick to continue in a terminal")
    }
}
