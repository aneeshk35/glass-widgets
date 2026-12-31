import AppKit
import SwiftUI
import UserNotifications

final class DoneNeedsReviewStore: AgentFeedStore {
    static let shared = DoneNeedsReviewStore(.doneNeedsReview)
    static let sample = DoneNeedsReviewStore(.doneNeedsReview, sample: true)

    /// One finished turn. Only this is saved; the name and message are read again from the log.
    struct Item: Codable, Identifiable, Equatable {
        var id: String
        var at: Date
        var project: String
        var cwd: String
        var codex: Bool
        /// Why it stopped, when that wasn't because it was done.
        var failure: AgentTurnEnd.Failure?
    }

    @Published private(set) var items: [Item] = []
    @Published private(set) var notify = false
    @Published private(set) var notifyDenied = false
    /// The listed sessions as they ended, for the name and message of ones that quit. In memory only.
    private var ended: [String: AgentDetail] = [:]
    /// Some turns carry on after an error, so a turn's end is only looked up after a moment.
    private static let pause: TimeInterval = 5

    override var runsWhenCovered: Bool { true }

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        guard !sample else { return }
        let weekAgo = Date().addingTimeInterval(-7 * 86_400)
        items = (load("unread") as [Item]? ?? []).filter { $0.at > weekAgo }
        notify = load("notify") ?? false
    }

    override func changed(from old: [AgentDetail]?, to new: [AgentDetail]) {
        // A session that's at work again isn't waiting to be looked at.
        let busy = items.filter { i in new.contains { $0.id == i.id && $0.session.state != .idle } }
        if !busy.isEmpty {
            items.removeAll { busy.contains($0) }
            save(items, "unread")
        }
        let at = Date()
        for d in Self.quiet(from: old, to: new) {
            DispatchQueue.global(qos: .utility).asyncAfter(deadline: .now() + Self.pause) {
                guard let (end, last) = AgentTurnEnd.read(d) else { return }
                DispatchQueue.main.async { self.settle(last, end, at) }
            }
        }
    }

    private func settle(_ d: AgentDetail, _ end: AgentTurnEnd, _ at: Date) {
        guard active, let item = Self.item(d, end, at) else { return }
        if let live = details.first(where: { $0.id == d.id }) { guard live.session.state == .idle else { return } }
        ended[d.id] = d
        items = Array(([item] + items.filter { $0.id != d.id }).sorted { $0.at > $1.at }.prefix(30))
        ended = ended.filter { g in items.contains { $0.id == g.key } }
        save(items, "unread")
        if notify { post(item) }
    }

    /// Sessions whose turn may just have ended: ones that fell quiet, and ones that quit while at work,
    /// as `claude -p` and `codex exec` do. Their logs say whether it did.
    static func quiet(from old: [AgentDetail]?, to new: [AgentDetail]) -> [AgentDetail] {
        guard let old else { return [] }
        return new.filter { d in d.session.state == .idle && old.contains { $0.id == d.id && finished($0, d) } }
            + old.filter { b in b.session.state == .working && !new.contains { $0.id == b.id } }
    }

    /// nil when there's nothing to look at: still open, stopped by hand, or nothing written.
    static func item(_ d: AgentDetail, _ end: AgentTurnEnd, _ at: Date) -> Item? {
        if d.session.site == .claude, d.turnOutput == 0 { return nil }
        var item = Item(id: d.id, at: at, project: d.session.project, cwd: d.session.cwd, codex: d.session.site == .chatgpt)
        switch end {
        case .open, .stopped: return nil
        case .finished: return item
        case .failed(let why): item.failure = why; return item
        }
    }

    private static func finished(_ before: AgentDetail, _ d: AgentDetail) -> Bool {
        // Stopping an agent by hand also ends its turn, but leaves nothing written since.
        if d.session.site == .claude, d.turnOutput == 0 { return false }
        let wrote = (d.lastRequest ?? .distantPast) > (before.lastRequest ?? .distantPast)
        switch before.session.state {
        case .working: return true
        case .waiting: return wrote
        // A turn so short that nobody saw it working.
        case .idle: return wrote && (d.turnStarted ?? .distantPast) > (before.turnStarted ?? .distantFuture)
        }
    }

    private func live(_ item: Item) -> AgentDetail? { details.first { $0.id == item.id } }

    func detail(_ item: Item) -> AgentDetail? { live(item) ?? ended[item.id] }

    func name(_ item: Item) -> String {
        detail(item)?.name ?? (item.project.isEmpty ? (item.codex ? "Codex" : "Claude Code") : item.project)
    }

    func seen(_ item: Item) {
        items.removeAll { $0.id == item.id }
        save(items, "unread")
    }

    func seenAll() {
        items = []
        save(items, "unread")
    }

    func open(_ item: Item) {
        if let d = live(item) { AgentOpen.focus(d.session) } else if !item.cwd.isEmpty { OpenIn.finder(item.cwd) }
        seen(item)
    }

    // MARK: Notifications

    /// Notifications need a real app bundle; asking without one crashes.
    static var canNotify: Bool { Bundle.main.bundleIdentifier != nil && Bundle.main.bundlePath.hasSuffix(".app") }

    func setNotify(_ on: Bool) {
        notifyDenied = false
        guard on, Self.canNotify else { notify = false; save(false, "notify"); return }
        NSApp.activate(ignoringOtherApps: true)
        UNUserNotificationCenter.current().requestAuthorization(options: [.alert, .sound]) { ok, _ in
            DispatchQueue.main.async {
                self.notify = ok
                self.notifyDenied = !ok
                self.save(ok, "notify")
            }
        }
    }

    private func post(_ item: Item) {
        guard Self.canNotify else { return }
        let content = UNMutableNotificationContent()
        content.title = name(item)
        // The message itself stays out of it: notifications show on the lock screen.
        content.body = item.failure.map { "\($0.words)." } ?? "Finished and ready for you to look at."
        UNUserNotificationCenter.current().add(UNNotificationRequest(identifier: "done-\(item.id)", content: content, trigger: nil))
    }

    override func loadSample() {
        let now = Date()
        super.loadSample()
        var second = details[1]
        second.session.state = .idle
        second.lastMessage = "The rate limiter is in place. Two tests still need a decision."
        var first = details[2]
        first.title = "Docs search"
        details = [first, second]
        items = [Item(id: first.id, at: now.addingTimeInterval(-190), project: "docs-site", cwd: "", codex: false),
                 Item(id: second.id, at: now.addingTimeInterval(-1500), project: "api-server", cwd: "", codex: true)]
    }

    override func glance(at now: Date) -> Glance {
        if items.isEmpty { return Glance(value: "", caption: "all caught up", art: .symbol("checkmark")) }
        return Glance(value: "\(items.count)", caption: items.count == 1 ? "\(name(items[0])) \(items[0].failure == nil ? "is done" : "stopped")" : "ready to review", alert: true)
    }
}

struct DoneNeedsReviewWidget: FeatureWidget {
    static let shared = DoneNeedsReviewStore.shared
    static let sample = DoneNeedsReviewStore.sample
    static var options: AnyView? { AnyView(DoneNeedsReviewOptions(store: shared)) }
    @ObservedObject var store: DoneNeedsReviewStore

    var body: some View {
        TimelineView(.periodic(from: .now, by: 30)) { context in
            VStack(alignment: .leading, spacing: 0) {
                WidgetHeader("Done, Needs Review", "checkmark.bubble") {
                    if store.items.count > 3 { Text("+\(store.items.count - 3) more").font(G.caption).foregroundStyle(G.secondary) }
                    if store.items.count > 1 { ActionChip("All seen") { store.seenAll() } }
                }
                if store.items.isEmpty {
                    let n = store.working.count
                    AgentQuiet(symbol: "checkmark", title: "All caught up",
                               detail: n > 0 ? "\(AgentWords.count(n, "agent is", "agents are")) still working." : "When an agent finishes, it waits here until you've looked.")
                } else {
                    VStack(spacing: 6) {
                        ForEach(store.items.prefix(3)) { item in row(item, now: context.date) }
                    }
                    .padding(.top, 8)
                    Spacer(minLength: 0)
                }
            }
        }
    }

    private func row(_ item: DoneNeedsReviewStore.Item, now: Date) -> some View {
        HStack(spacing: 8) {
            Button { store.open(item) } label: {
                VStack(alignment: .leading, spacing: 1) {
                    HStack(spacing: 6) {
                        Text(store.name(item)).font(G.bodyStrong).lineLimit(1)
                        Spacer(minLength: 4)
                        Text(DateText.short(item.at, from: now)).font(G.number(10.5, weight: .medium)).foregroundStyle(G.secondary)
                    }
                    Text(item.failure?.words ?? store.detail(item)?.lastMessage ?? "Finished").font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
                }
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain).help("Open it")
            IconButton("checkmark.circle", "Mark as seen", size: 13) { store.seen(item) }
        }
        .frame(height: 30)
    }
}

private struct DoneNeedsReviewOptions: View {
    @ObservedObject var store: DoneNeedsReviewStore

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Toggle("Notify me when an agent finishes", isOn: Binding(get: { store.notify }, set: { store.setNotify($0) }))
                .font(.system(size: 13)).disabled(!DoneNeedsReviewStore.canNotify)
            Text(store.notifyDenied ? "macOS isn't allowing notifications from Glass Widgets. Turn them on in System Settings, then try again."
                 : "The notification names the session, not what it said.")
                .font(.system(size: 11.5)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            if store.notifyDenied {
                Button("Open System Settings") {
                    if let url = URL(string: "x-apple.systempreferences:com.apple.Notifications-Settings.extension") { NSWorkspace.shared.open(url) }
                }
            }
        }
    }
}
