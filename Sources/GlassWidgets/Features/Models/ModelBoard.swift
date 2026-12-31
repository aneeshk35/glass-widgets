import SwiftUI

/// The newest models and the ones about to be removed, from OpenRouter's public list.
final class ModelBoardStore: FeatureStore {
    static let shared = ModelBoardStore(.modelBoard)
    static let sample = ModelBoardStore(.modelBoard, sample: true)

    enum Tab: String { case new = "New", retiring = "Retiring" }

    @Published private(set) var models: [ModelsEntry] = []
    @Published private(set) var updatedAt: Date?
    @Published private(set) var failed = false
    /// Makers to show. Empty means all of them.
    @Published private(set) var makers: Set<String> = []
    /// Models newer than this get a dot.
    @Published private(set) var seen: Date?
    @Published var tab = Tab.new
    private var restored = false

    /// Every 6 hours, or sooner while the list couldn't be fetched.
    override var interval: TimeInterval { failed ? 600 : 6 * 3600 }
    override var glanceInterval: TimeInterval { 600 }

    override func activeChanged(_ active: Bool) { restore() }

    func restore() {
        guard !restored, !isSample else { return }
        restored = true
        makers = load("makers") ?? []
        seen = load("seen")
    }

    override func refresh() async {
        await MainActor.run { self.restore() }
        // Show the saved list straight away; the fresh one can take a few seconds.
        if let saved = await ModelsCatalog.shared.saved() { publish { if self.models.isEmpty { self.show(saved) } } }
        let latest = await ModelsCatalog.shared.latest(maxAge: 5.5 * 3600)
        publish {
            let failed = latest.map { Date().timeIntervalSince($0.at) > 7 * 3600 } ?? true
            if self.failed != failed { self.failed = failed; self.updateActive() }
            if let latest { self.show(latest) }
        }
    }

    private func show(_ s: ModelsCatalog.Snapshot) {
        if models != s.models { models = s.models }
        if updatedAt != s.at { updatedAt = s.at }
        // Nothing is "new" the first time: you haven't looked before.
        if seen == nil, let newest = s.models.first?.created { seen = newest; save(newest, "seen") }
    }

    /// Called when the pointer has rested on the widget and left it again.
    func markSeen() {
        guard tab == .new, let newest = models.first?.created, newest > (seen ?? .distantPast), !isSample else { return }
        seen = newest
        save(newest, "seen")
    }

    func setMakers(_ m: Set<String>) {
        restore()
        makers = m
        save(m, "makers")
    }

    var shown: [ModelsEntry] { makers.isEmpty ? models : models.filter { makers.contains($0.maker) } }

    func isNew(_ m: ModelsEntry) -> Bool { seen.map { m.created > $0 } ?? false }

    var newCount: Int { shown.prefix { isNew($0) }.count }

    func retiring(at now: Date) -> [ModelsEntry] { Self.retiring(shown, at: now) }

    /// Soonest first. A date that has passed means it's gone, or that the date moved.
    static func retiring(_ models: [ModelsEntry], at now: Date) -> [ModelsEntry] {
        models.compactMap { m in m.daysLeft(at: now).map { (m, $0) } }.filter { $0.1 >= 0 }
            .sorted { ($0.1, $0.0.name) < ($1.1, $1.0.name) }.map(\.0)
    }

    /// Every maker with how many models it has, biggest first.
    var allMakers: [(name: String, count: Int)] {
        Dictionary(grouping: models, by: \.maker).map { ($0.key, $0.value.count) }.sorted { ($1.1, $0.0.lowercased()) < ($0.1, $1.0.lowercased()) }
    }

    override func glance(at now: Date) -> Glance {
        guard let newest = shown.first else {
            let caption = models.isEmpty ? (failed ? "couldn't check" : "checking") : "nothing from your makers"
            return Glance(value: "", caption: caption, art: .symbol("sparkles.rectangle.stack"))
        }
        let n = newCount
        if n > 0 { return Glance(value: "\(n)", caption: n == 1 ? newest.name : "new models", art: .dots(on: min(n, 12), of: max(5, min(n, 12)))) }
        return Glance(value: DateText.short(newest.created, from: now), caption: newest.name)
    }

    override func loadSample() {
        let now = Date()
        func m(_ name: String, _ maker: String, _ days: Double, _ input: Double, _ output: Double, _ context: Int, _ expires: Double? = nil) -> ModelsEntry {
            ModelsEntry(id: "sample/\(name)", name: name, maker: maker, created: now.addingTimeInterval(-days * 86_400 - 3600), input: input, output: output,
                        context: context, expires: expires.map { ModelsCalendar.day(now.addingTimeInterval($0 * 86_400)) })
        }
        models = [m("Kimi K3.2 Flash", "MoonshotAI", 1, 0.3, 1.2, 1_048_576), m("Claude Opus 5.6", "Anthropic", 5, 4, 20, 1_000_000),
                  m("Claude Sonnet 5.6", "Anthropic", 5, 2, 10, 1_000_000), m("INTELLECT-4", "Prime Intellect", 8, 0.1, 0.4, 1_048_576),
                  m("Codestral 2508", "Mistral", 400, 0.3, 0.9, 256_000, 4), m("GPT-4.1 Mini", "OpenAI", 600, 0.4, 1.6, 1_047_576, 18)]
        seen = now.addingTimeInterval(-6 * 86_400)
        updatedAt = now
    }
}

struct ModelBoardWidget: FeatureWidget {
    static let shared = ModelBoardStore.shared
    static let sample = ModelBoardStore.sample
    static var options: AnyView? { AnyView(ModelBoardOptions(store: shared)) }
    @ObservedObject var store: ModelBoardStore
    @State private var arrived: Date?

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Model Board", "sparkles.rectangle.stack") {
                HStack(spacing: 10) { tab(.new); tab(.retiring) }
            }
            if store.models.isEmpty {
                if store.failed {
                    SetupHint("Couldn't reach OpenRouter's model list.", button: "Try again") { store.refreshNow() }
                } else {
                    SetupHint("Getting the model list")
                }
            } else {
                TimelineView(.periodic(from: .now, by: 600)) { context in list(at: context.date) }
            }
        }
        .onHover { inside in
            // A pointer that only passes over doesn't count as looking.
            if inside { arrived = Date() } else if let a = arrived, Date().timeIntervalSince(a) > 1 { store.markSeen() }
        }
    }

    private func tab(_ t: ModelBoardStore.Tab) -> some View {
        Button { store.tab = t } label: {
            Text(t.rawValue).font(.system(size: 10.5, weight: store.tab == t ? .semibold : .regular))
                .foregroundStyle(store.tab == t ? G.primary : G.secondary)
                .frame(height: 16).contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(store.tab == t ? .isSelected : [])
    }

    @ViewBuilder private func list(at now: Date) -> some View {
        let retiring = store.tab == .retiring
        let rows = retiring ? store.retiring(at: now) : store.shown
        VStack(alignment: .leading, spacing: 0) {
            Spacer(minLength: 6)
            if rows.isEmpty {
                Text(retiring ? "No shutdowns announced." : "Nothing from the makers you picked.").font(G.body).foregroundStyle(G.secondary)
                    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
            } else {
                ForEach(rows.prefix(4)) { retiring ? AnyView(retiringRow($0, now)) : AnyView(newRow($0, now)) }
                Spacer(minLength: 0)
            }
            HStack(spacing: 6) {
                Text(retiring ? (rows.count > 4 ? "+\(rows.count - 4) more. Dates can still move." : "Dates can still move.") : "Dollars per million tokens, in / out")
                Spacer(minLength: 4)
                if let at = store.updatedAt, now.timeIntervalSince(at) > 7 * 3600 { Text("list is \(DateText.short(at, from: now)) old") }
            }
            .font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
        }
    }

    private func newRow(_ m: ModelsEntry, _ now: Date) -> some View {
        WidgetRow(m.name, detail: m.maker, mark: store.isNew(m) ? .dot(.white) : store.newCount > 0 ? .dot(.clear) : .none, action: { OpenIn.url(m.page) }) {
            HStack(spacing: 0) {
                Text(m.priceText).frame(minWidth: 72, alignment: .trailing).foregroundStyle(G.primary)
                Text(ModelsPrice.context(m.context)).frame(width: 35, alignment: .trailing)
                Text(DateText.short(m.created, from: now)).frame(width: 29, alignment: .trailing)
            }
            .font(G.number(10.5, weight: .medium)).foregroundStyle(G.secondary).lineLimit(1).fixedSize()
        }
        .help("\(m.maker) \(m.name): \(m.priceText) per million tokens in and out, \(ModelsPrice.context(m.context)) context\(m.tiers.isEmpty ? "" : ", more for long prompts")\(m.varies == true ? ", changes by time of day" : "")")
    }

    private func retiringRow(_ m: ModelsEntry, _ now: Date) -> some View {
        let days = m.daysLeft(at: now) ?? 0
        return WidgetRow(m.name, detail: m.maker, action: { OpenIn.url(m.page) }) {
            HStack(spacing: 0) {
                Text(m.expires.flatMap(ModelsCalendar.date).map { $0.formatted(Date.FormatStyle(timeZone: ModelsCalendar.utc.timeZone).month(.abbreviated).day()) } ?? "")
                Text(days == 0 ? "today" : "\(days)d").foregroundStyle(G.primary).frame(width: 40, alignment: .trailing)
            }
            .font(G.number(10.5, weight: .medium)).foregroundStyle(G.secondary).lineLimit(1).fixedSize()
        }
        .help("OpenRouter may remove \(m.name) on this day.")
    }
}

private struct ModelBoardOptions: View {
    @ObservedObject var store: ModelBoardStore

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text(store.makers.isEmpty ? "Showing every maker" : "Showing \(store.makers.count) \(store.makers.count == 1 ? "maker" : "makers")")
                Spacer()
                Button("Show all") { store.setMakers([]) }.disabled(store.makers.isEmpty).controlSize(.small)
            }
            if store.models.isEmpty {
                Text("Turn the widget on once to load the list of makers.").foregroundStyle(.secondary)
            } else {
                ScrollView {
                    LazyVGrid(columns: [GridItem(.flexible(), alignment: .leading), GridItem(.flexible(), alignment: .leading)], alignment: .leading, spacing: 7) {
                        ForEach(store.allMakers, id: \.name) { maker in
                            Toggle(isOn: Binding(get: { store.makers.contains(maker.name) }, set: { on in
                                store.setMakers(on ? store.makers.union([maker.name]) : store.makers.subtracting([maker.name]))
                            })) { Text(maker.name).lineLimit(1) }
                        }
                    }
                }
                .frame(height: 210)
            }
            Text("Prices and dates come from OpenRouter's public list, checked every 6 hours. The dot means it's new since your pointer last rested here.")
                .font(.system(size: 11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        }
        .toggleStyle(.checkbox)
        .onAppear { store.restore() }
    }
}
