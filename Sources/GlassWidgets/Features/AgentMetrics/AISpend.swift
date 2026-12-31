import SwiftUI

final class AISpendStore: FeatureStore {
    static let shared = AISpendStore(.aiSpend)
    static let sample = AISpendStore(.aiSpend, sample: true)

    struct Summary: Equatable {
        struct Model: Equatable, Identifiable { var id: String; var cost: Double }
        struct Day: Equatable, Identifiable { var id: Int; var letter: String; var cost: Double }
        var models: [Model] = []
        /// Oldest first; the last one is today.
        var days: [Day] = []
        /// Used today, but without a known price.
        var unpriced: [String] = []
        /// Codex worked today without logging its tokens.
        var codexBlank = false
        /// Earlier days are still being read.
        var filling = false
        var today: Double { days.last?.cost ?? 0 }
        var week: Double { days.reduce(0) { $0 + $1.cost } }
        var gaps: String? {
            if !unpriced.isEmpty { return "Without \(unpriced[0])" + (unpriced.count > 1 ? " +\(unpriced.count - 1)" : "") + ", no price" }
            return codexBlank ? "Without Codex, no counts" : nil
        }
    }

    enum Trouble { case none, nothingHere, unreadable }

    @Published private(set) var summary: Summary?
    @Published private(set) var trouble = Trouble.none

    override var interval: TimeInterval { 60 }

    // Only touched inside `refresh`, which never overlaps.
    private var ledger: SpendLedger?
    private var savedAt = Date.distantPast
    private var unsaved = false
    /// Whether every day on the chart has been read at least once.
    private var filled = false
    private static let file = AppEnv.supportDirectory.appendingPathComponent("ai-spend.json")

    override func refresh() async {
        if ledger == nil {
            if let d = try? Data(contentsOf: Self.file), let l = try? JSONDecoder().decode(SpendLedger.self, from: d), l.version == SpendLedger().version { ledger = l }
            else { ledger = SpendLedger() }
        }
        let today = SpendLedger.day(Date())
        ledger!.trim(today: today)
        await SpendPrices.shared.refreshIfNeeded()

        let (logs, found, readable) = Self.logs(since: Date().addingTimeInterval(-Double(SpendLedger.days) * 86_400))
        guard found, readable else {
            let t: Trouble = found ? .unreadable : .nothingHere
            publish { if self.trouble != t { self.trouble = t } }
            return
        }
        // Today first, so the number people look for doesn't wait for last week.
        let midnight = Calendar.current.startOfDay(for: Date())
        let fresh = logs.filter { $0.changed >= midnight }, older = logs.filter { $0.changed < midnight }
        for log in fresh { if ledger!.read(log.path, codex: log.codex, today: today) { unsaved = true } }
        let first = !filled
        if first { show(today, filling: !older.isEmpty) }
        for log in older {
            // Turned off or covered in the middle of the first long read.
            guard await MainActor.run(body: { self.active }) else { return }
            if ledger!.read(log.path, codex: log.codex, today: today) { unsaved = true }
        }
        filled = true
        show(today, filling: false)
        if unsaved, first || Date().timeIntervalSince(savedAt) > 600 { store() }
    }

    private func store() {
        guard let data = try? JSONEncoder().encode(ledger) else { return }
        if (try? data.write(to: Self.file, options: .atomic)) != nil {
            try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: Self.file.path)
        }
        savedAt = Date()
        unsaved = false
    }

    private func show(_ today: Int, filling: Bool) {
        var s = Self.summary(ledger!, today: today) { SpendPrices.shared.cost($0, of: $1) }
        s.filling = filling
        publish {
            if self.trouble != .none { self.trouble = .none }
            if s != self.summary { self.summary = s }
        }
    }

    static func summary(_ ledger: SpendLedger, today: Int, cost: (SpendTokens, SpendUse) -> Double?) -> Summary {
        var s = Summary()
        var models: [String: Double] = [:], unpriced: [String: Int] = [:]
        let letters = Calendar.current.veryShortStandaloneWeekdaySymbols
        for day in (today - SpendLedger.days + 1)...today {
            var sum = 0.0
            for (key, tokens) in ledger.used[day] ?? [:] {
                guard let use = SpendUse(key: key) else { continue }
                let title = SpendUse.title(use.model)
                guard let c = cost(tokens, use) else {
                    if day == today { unpriced[title, default: 0] += tokens.prompt + tokens.output }
                    continue
                }
                sum += c
                if day == today { models[title, default: 0] += c }
            }
            // Day 0 was a Thursday.
            s.days.append(.init(id: day, letter: letters[((day + 4) % 7 + 7) % 7], cost: sum))
        }
        s.models = models.map { .init(id: $0.key, cost: $0.value) }.sorted { ($0.cost, $1.id) > ($1.cost, $0.id) }
        s.unpriced = unpriced.sorted { ($0.value, $1.key) > ($1.value, $0.key) }.map(\.key)
        s.codexBlank = ledger.unlogged.contains(today)
        return s
    }

    private struct Log { var path: String; var codex: Bool; var changed: Date }

    /// Logs written to since then, newest first.
    private static func logs(since: Date) -> (logs: [Log], found: Bool, readable: Bool) {
        let fm = FileManager.default, env = ProcessInfo.processInfo.environment, home = NSHomeDirectory()
        func dirs(_ key: String, _ usual: String) -> [String] {
            var all = [home + usual]
            if let d = env[key], !d.isEmpty { all.append((d as NSString).expandingTildeInPath) }
            return Array(Set(all.map { URL(fileURLWithPath: $0).resolvingSymlinksInPath().path }))
        }
        let roots = dirs("CLAUDE_CONFIG_DIR", "/.claude").map { ($0 + "/projects", false) }
            + dirs("CODEX_HOME", "/.codex").flatMap { [($0 + "/sessions", true), ($0 + "/archived_sessions", true)] }
        let here = roots.filter { fm.fileExists(atPath: $0.0) }
        let open = here.filter { fm.isReadableFile(atPath: $0.0) }
        var out: [Log] = []
        for (root, codex) in open {
            guard let walker = fm.enumerator(at: URL(fileURLWithPath: root), includingPropertiesForKeys: [.contentModificationDateKey], options: [.skipsHiddenFiles]) else { continue }
            for case let url as URL in walker {
                if url.pathExtension != "jsonl" {
                    if url.lastPathComponent == "tool-results" { walker.skipDescendants() }
                    continue
                }
                guard let m = (try? url.resourceValues(forKeys: [.contentModificationDateKey]))?.contentModificationDate, m >= since else { continue }
                out.append(Log(path: url.path, codex: codex, changed: m))
            }
        }
        return (out.sorted { $0.changed > $1.changed }, !here.isEmpty, !open.isEmpty)
    }

    override func loadSample() {
        let today = SpendLedger.day(Date()), letters = Calendar.current.veryShortStandaloneWeekdaySymbols
        let costs = [9.1, 14.8, 6.2, 21.4, 17.9, 4.6, 12.46]
        summary = Summary(models: [.init(id: "Opus 5.6", cost: 9.12), .init(id: "GPT-6.2 Sol", cost: 2.05), .init(id: "Sonnet 5.6", cost: 1.29)],
                          days: costs.enumerated().map { i, c in
                              let day = today - 6 + i
                              return .init(id: day, letter: letters[(day + 4) % 7], cost: c)
                          })
    }

    override func glance(at now: Date) -> Glance { Self.glance(summary, trouble) }

    /// While the logs can't be read, the last sum isn't today's any more.
    static func glance(_ summary: Summary?, _ trouble: Trouble) -> Glance {
        guard trouble == .none, let s = summary else {
            return Glance(value: "", caption: trouble == .none ? "adding it up" : trouble == .nothingHere ? "no agent work here" : "couldn't read the logs", art: .symbol("dollarsign.circle"))
        }
        if s.today == 0 {
            return Glance(value: "", caption: s.gaps == nil ? "nothing yet today" : "no price for today", art: .symbol("dollarsign.circle"))
        }
        return Glance(value: Format.money(s.today), caption: "today at API prices", art: s.filling ? .none : .bars(s.days.map(\.cost)))
    }
}

struct AISpendWidget: FeatureWidget {
    static let shared = AISpendStore.shared
    static let sample = AISpendStore.sample
    @ObservedObject var store: AISpendStore

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("AI Spend Today", "dollarsign.circle") {
                Text(store.summary != nil && store.trouble != .none ? "Couldn't read the logs" : "Estimate, not a bill").font(G.caption).foregroundStyle(G.secondary)
                    .help("What today's Claude Code and Codex work on this Mac would cost at API prices. A subscription doesn't charge this.")
            }
            if let s = store.summary {
                HStack(alignment: .top, spacing: 18) {
                    left(s).frame(width: 142, alignment: .topLeading)
                    chart(s)
                }
                .padding(.top, 8)
            } else {
                switch store.trouble {
                case .none: AgentQuiet(symbol: "dollarsign.circle", title: "Adding up today's work", detail: "The first time takes a moment.")
                case .nothingHere: AgentQuiet(symbol: "dollarsign.circle", title: "No agent work on this Mac yet", detail: "Claude Code and Codex sessions are counted from their own logs.")
                case .unreadable: AgentQuiet(symbol: "exclamationmark.triangle", title: "Couldn't read the logs", detail: "Claude Code's and Codex's folders didn't open.")
                }
            }
        }
    }

    private func left(_ s: AISpendStore.Summary) -> some View {
        VStack(alignment: .leading, spacing: 0) {
            if s.today > 0 {
                Text(Format.money(s.today)).font(G.number(32)).lineLimit(1).minimumScaleFactor(0.6)
                    .contentTransition(.numericText()).animation(.snappy, value: s.today)
                Text("at API prices").font(G.caption).foregroundStyle(G.secondary)
            } else {
                // Work without a known price isn't work that cost nothing.
                Text(s.gaps == nil ? "Nothing yet today" : "No price for today").font(.system(size: 14, weight: .semibold)).lineLimit(1).padding(.top, 4)
                if s.gaps == nil { Text("Agent work shows up here as it happens.").font(G.caption).foregroundStyle(G.secondary).lineLimit(2).padding(.top, 2) }
            }
            Spacer(minLength: 4)
            let room = s.gaps == nil ? 3 : 2, cut = s.models.count > room ? room - 1 : s.models.count
            VStack(spacing: 2) {
                ForEach(s.models.prefix(cut)) { m in line(m.id, m.cost) }
                if s.models.count > cut { line("\(s.models.count - cut) more", s.models.dropFirst(cut).reduce(0) { $0 + $1.cost }) }
                if let gaps = s.gaps { Text(gaps).font(G.caption).foregroundStyle(G.secondary).lineLimit(1).frame(maxWidth: .infinity, alignment: .leading) }
            }
        }
        .frame(maxHeight: .infinity, alignment: .top)
    }

    private func line(_ name: String, _ cost: Double) -> some View {
        HStack(spacing: 6) {
            Text(name).font(G.caption).lineLimit(1)
            Spacer(minLength: 4)
            Text(cost > 0 && cost < 0.01 ? "<$0.01" : Format.money(cost)).font(G.number(10.5, weight: .medium)).foregroundStyle(G.secondary)
        }
    }

    private func chart(_ s: AISpendStore.Summary) -> some View {
        let peak = max(s.days.map(\.cost).max() ?? 0, 0.01)
        return VStack(spacing: 5) {
            HStack {
                Text(s.filling ? "Reading earlier days" : "7 days").foregroundStyle(G.secondary)
                Spacer(minLength: 2)
                if !s.filling { Text(Format.money(s.week)).font(G.number(10.5, weight: .medium)).foregroundStyle(G.secondary) }
            }
            .font(G.caption)
            HStack(alignment: .bottom, spacing: 7) {
                ForEach(s.days) { d in
                    let today = d.id == s.days.last?.id
                    VStack(spacing: 4) {
                        GeometryReader { geo in
                            RoundedRectangle(cornerRadius: 3, style: .continuous)
                                .fill(d.cost > 0 ? Color.white.opacity(today ? 0.92 : 0.36) : G.track)
                                .frame(height: d.cost > 0 ? max(3, geo.size.height * d.cost / peak) : 2)
                                .frame(maxHeight: .infinity, alignment: .bottom)
                        }
                        Text(d.letter).font(.system(size: 9, weight: today ? .semibold : .regular)).foregroundStyle(today ? G.primary : G.secondary)
                    }
                    .help(Format.money(d.cost))
                }
            }
        }
    }
}
