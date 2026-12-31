import SwiftUI

final class RunawayAlarmStore: AgentFeedStore {
    static let shared = RunawayAlarmStore(.runawayAlarm)
    static let sample = RunawayAlarmStore(.runawayAlarm, sample: true)

    struct Rules: Codable, Equatable {
        var failsOn = true, fails = 4
        var longOn = true, minutes = 60
        var burnOn = true, burn = 5
    }

    struct Flag: Identifiable, Equatable {
        enum Why: Equatable { case failing(Int), long(TimeInterval), burning(Double) }
        var id: String
        var name: String
        var why: Why
        var session: CodeSession

        var words: String {
            switch why {
            case .failing(let n): return "The same step failed \(n) times in a row"
            case .long(let t): return "On one turn for \(AgentWords.elapsed(Date(timeIntervalSince1970: 0), Date(timeIntervalSince1970: t)))"
            case .burning(let x): return "Using tokens \(Int(x.rounded()))x faster than usual"
            }
        }
        var short: String {
            switch why {
            case .failing: return "keeps failing"
            case .long: return "is taking long"
            case .burning: return "is burning tokens"
            }
        }
    }

    /// A session of Claude Code's own background service, the only kind that can be stopped from here.
    struct Background: Equatable { var id: String; var session: String; var started: Double }

    @Published private(set) var flags: [Flag] = []
    @Published private(set) var background: [String: Background] = [:]
    @Published private(set) var stopping: String?
    /// What came of pressing Stop, and which agent it's about.
    @Published private(set) var note: (id: String, text: String)?
    /// The flag on show, kept while others come and go.
    @Published private var shown: String?
    @Published var rules = Rules() { didSet { save(rules, "rules"); judge() } }

    private var clock = AgentTurnClock()
    /// Session -> the turn the person said is fine.
    private var fine: [String: Date] = [:]
    /// Dollars a minute at API prices, for turns that have kept it up. A yardstick for tokens of all kinds.
    private var rates: [String: Double] = [:]
    // Only touched inside `refresh`, which never overlaps.
    private var readers: [String: (file: SpendFile, spent: [UInt64: (at: Date, cost: Double)])] = [:]
    private var usual: [Double] = []
    private var sampled: [String: Date] = [:]
    /// Session -> since when its turn has been over the limit.
    private var fast: [String: Date] = [:]
    private var askedAgents = Date.distantPast

    static let window: TimeInterval = 600, hold: TimeInterval = 270, floor = 0.10, needed = 12

    override var interval: TimeInterval { 30 }
    override var runsWhenCovered: Bool { true }

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        guard !sample else { return }
        if let r: Rules = load("rules") { rules = r }
        usual = load("pace") ?? []
    }

    override func changed(from old: [AgentDetail]?, to new: [AgentDetail]) {
        clock.update(new)
        judge()
    }

    /// Looks at every working session again. Main thread.
    private func judge() {
        guard !isSample else { return }
        let next = Self.steady(Self.flags(details, clock: clock, rates: rates, usual: typical, rules: rules, fine: fine, now: Date()), after: flags)
        if next != flags { flags = next }
        if let n = note, !next.contains(where: { $0.id == n.id }) { note = nil }
        if let s = shown, !next.contains(where: { $0.id == s }) { shown = nil }
    }

    /// The order they were raised in. The sessions themselves trade places whenever one of them writes.
    static func steady(_ next: [Flag], after old: [Flag]) -> [Flag] {
        old.compactMap { o in next.first { $0.id == o.id } } + next.filter { n in !old.contains { $0.id == n.id } }
    }

    var current: Flag? { flags.first { $0.id == shown } ?? flags.first }

    func showNext() {
        guard let c = current, let i = flags.firstIndex(where: { $0.id == c.id }) else { return }
        shown = flags[(i + 1) % flags.count].id
    }

    /// What this Mac's agents usually use, once there's enough to go by. Main thread.
    private var typical: Double?

    static func flags(_ details: [AgentDetail], clock: AgentTurnClock, rates: [String: Double], usual: Double?, rules: Rules,
                      fine: [String: Date], now: Date) -> [Flag] {
        details.compactMap { d in
            guard d.session.state == .working else { return nil }
            let start = clock.start(d.id)
            if let ok = fine[d.id], ok == start { return nil }
            var why: Flag.Why?
            if rules.failsOn, d.repeatedFailures >= rules.fails { why = .failing(d.repeatedFailures) }
            else if rules.burnOn, let usual, usual > 0, let rate = rates[d.id], rate >= floor, rate >= usual * Double(rules.burn) { why = .burning(rate / usual) }
            else if rules.longOn, let start, now.timeIntervalSince(start) >= Double(rules.minutes) * 60 {
                // To the minute, so the widget isn't redrawn for every second.
                why = .long((now.timeIntervalSince(start) / 60).rounded(.down) * 60)
            }
            return why.map { Flag(id: d.id, name: d.name, why: $0, session: d.session) }
        }
    }

    /// The pace three quarters of the work stays under. The middle is too low a bar: a turn with a few
    /// helpers is often several times that.
    static func typical(_ v: [Double]) -> Double? {
        guard v.count >= needed else { return nil }
        return v.sorted()[v.count * 3 / 4]
    }

    /// Dollars a minute over the last ten minutes, from this turn's requests only. nil until the turn
    /// is that old, so one large request can't make up a rate by itself.
    static func rate(_ spent: [(at: Date, cost: Double)], since start: Date, now: Date) -> Double? {
        guard now.timeIntervalSince(start) >= window else { return nil }
        return spent.reduce(0) { $1.at >= start && now.timeIntervalSince($1.at) < window ? $0 + $1.cost : $0 } / (window / 60)
    }

    /// What a request says about pace. Writing the cache is left out: a big chat that has gone cold is
    /// written again in one go, which costs a lot and means nothing.
    static func cost(_ e: SpendEvent) -> Double? {
        var t = e.tokens
        t.write5 = 0
        t.write60 = 0
        return SpendPrices.shared.cost(t, of: e.use)
    }

    override func refresh() async {
        let (work, starts, flagged, limits) = await MainActor.run {
            (working, Dictionary(working.map { ($0.id, clock.start($0.id)) }, uniquingKeysWith: { a, _ in a }), flags.contains { $0.session.site == .claude }, rules)
        }
        let now = Date()
        var next: [String: Double] = [:], keep: [String: (file: SpendFile, spent: [UInt64: (at: Date, cost: Double)])] = [:]
        let middle = Self.typical(usual)
        if limits.burnOn {
            for d in work {
                guard let log = d.session.log else { continue }
                var spent: [(at: Date, cost: Double)] = []
                for path in Self.files(log, d.session.site, now: now) {
                    var r = readers[path] ?? (SpendFile(), [:])
                    r.file.read(path, codex: d.session.site == .chatgpt, tail: 4 << 20) { e in
                        guard now.timeIntervalSince(e.at) < Self.window, let cost = Self.cost(e) else { return }
                        r.spent[e.key] = (e.at, max(cost, r.spent[e.key]?.cost ?? 0))
                    }
                    r.spent = r.spent.filter { now.timeIntervalSince($0.value.at) < Self.window }
                    spent += r.spent.values
                    keep[path] = r
                }
                guard let start = starts[d.id] ?? nil, let rate = Self.rate(spent, since: start, now: now) else { fast[d.id] = nil; continue }
                if let middle, rate >= max(Self.floor, middle * Double(limits.burn)) {
                    let since = fast[d.id] ?? now
                    fast[d.id] = since
                    if now.timeIntervalSince(since) >= Self.hold { next[d.id] = rate }
                } else { fast[d.id] = nil }
                // One sample per five minutes of work.
                if rate > 0, now.timeIntervalSince(sampled[d.id] ?? .distantPast) >= 300 {
                    sampled[d.id] = now
                    usual = Array((usual + [rate]).suffix(200))
                    save(usual, "pace")
                }
            }
        }
        readers = keep
        let ids = Set(work.map(\.id))
        sampled = sampled.filter { ids.contains($0.key) }
        fast = fast.filter { ids.contains($0.key) }

        var found: [String: Background]?
        if flagged, now.timeIntervalSince(askedAgents) > 60 {
            askedAgents = now
            found = await Self.backgrounds()
        }
        let done = next, list = found
        publish {
            self.rates = done
            self.typical = middle
            if let list, list != self.background { self.background = list }
            self.judge()
        }
    }

    /// The session's own log and the ones of helpers that were busy just now.
    private static func files(_ log: URL, _ site: AISite, now: Date) -> [String] {
        guard site == .claude else { return [log.path] }
        let root = log.deletingPathExtension().appendingPathComponent("subagents")
        var out = [log.path]
        guard let walker = FileManager.default.enumerator(at: root, includingPropertiesForKeys: [.contentModificationDateKey]) else { return out }
        for case let url as URL in walker where url.pathExtension == "jsonl" {
            if let m = (try? url.resourceValues(forKeys: [.contentModificationDateKey]))?.contentModificationDate, now.timeIntervalSince(m) < window { out.append(url.path) }
            if out.count > 200 { break }
        }
        return out
    }

    // MARK: Stopping

    /// nil when Claude Code couldn't be asked, which says nothing about what's running.
    private static func backgrounds() async -> [String: Background]? {
        guard let reply = await Shell.run("claude", ["agents", "--json"], timeout: 15), reply.ok else { return nil }
        return parse(reply.json)
    }

    static func parse(_ json: Any?) -> [String: Background]? {
        guard let list = json as? [[String: Any]] else { return nil }
        var out: [String: Background] = [:]
        for a in list where a["kind"] as? String == "background" {
            guard let id = a["id"] as? String, id.range(of: #"^[A-Za-z0-9_][A-Za-z0-9_-]*$"#, options: .regularExpression) != nil,
                  let session = a["sessionId"] as? String, let started = (a["startedAt"] as? NSNumber)?.doubleValue else { continue }
            out[session] = Background(id: id, session: session, started: started)
        }
        return out
    }

    /// Only from the person's second click. Asks Claude Code again first, so nothing but this very session is stopped.
    func stop(_ flag: Flag) {
        guard let target = background[flag.id], stopping == nil else { return }
        stopping = flag.id
        note = nil
        // Safe to hand over: its state only changes on main.
        nonisolated(unsafe) let store = self
        Task.detached(priority: .userInitiated) {
            let running = await Self.backgrounds()
            let same = running?[flag.id] == target
            let reply = same ? await Shell.run("claude", ["stop", target.id], timeout: 30) : nil
            DispatchQueue.main.async {
                store.stopping = nil
                if running == nil { store.say("Couldn't check, so nothing was stopped", flag.id) }
                else if !same { store.say("It's no longer running", flag.id); store.background[flag.id] = nil }
                else if reply?.ok == true { store.say("Stopped. The chat is kept.", flag.id); store.background[flag.id] = nil }
                else { store.say("Couldn't stop it", flag.id) }
            }
        }
    }

    private func say(_ text: String, _ id: String) {
        guard flags.contains(where: { $0.id == id }) else { return }
        note = (id, text)
        DispatchQueue.main.asyncAfter(deadline: .now() + 8) { if self.note?.id == id, self.note?.text == text { self.note = nil } }
    }

    func markFine(_ flag: Flag) {
        fine[flag.id] = clock.start(flag.id)
        fine = fine.filter { f in details.contains { $0.id == f.key } }
        judge()
    }

    override func loadSample() {
        super.loadSample()
        flags = [Flag(id: "a", name: "Checkout redesign", why: .failing(6), session: details[0].session)]
        background = ["a": Background(id: "a", session: "a", started: 0)]
    }

    override func glance(at now: Date) -> Glance {
        if let f = current {
            return Glance(value: "", caption: flags.count > 1 ? "\(flags.count) agents need a look" : "\(AgentWords.cut(f.name, 14)) \(f.short)", art: .symbol("exclamationmark.triangle"), alert: true)
        }
        if !loaded { return Glance(value: "", caption: "looking for agents", art: .symbol("exclamationmark.arrow.circlepath")) }
        return working.isEmpty ? Glance(value: "", caption: "no agents working", art: .symbol("moon"))
            : Glance(value: "", caption: "nothing out of hand", art: .symbol("checkmark"))
    }
}

struct RunawayAlarmWidget: FeatureWidget {
    static let shared = RunawayAlarmStore.shared
    static let sample = RunawayAlarmStore.sample
    static var options: AnyView? { AnyView(RunawayAlarmOptions(store: shared)) }
    @ObservedObject var store: RunawayAlarmStore

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Runaway Alarm", "exclamationmark.arrow.circlepath")
            if let flag = store.current { RunawayAlarmCard(store: store, f: flag).id(flag.id) } else { calm }
        }
    }

    private var calm: some View {
        let n = store.working.count
        return VStack(spacing: 7) {
            Image(systemName: !store.loaded ? "hourglass" : n > 0 ? "checkmark" : "moon").font(.system(size: 30, weight: .light)).frame(height: 38)
            Text(!store.loaded ? "Looking for agents" : n > 0 ? "Nothing out of hand" : "All quiet").font(G.bodyStrong).lineLimit(1).minimumScaleFactor(0.9)
            if store.loaded {
                Text(n > 0 ? "\(AgentWords.count(n, "agent", "agents")) working" : "No agents working").font(G.caption).foregroundStyle(G.secondary)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}

private struct RunawayAlarmCard: View {
    @ObservedObject var store: RunawayAlarmStore
    let f: RunawayAlarmStore.Flag
    /// Another agent can slide in under the pointer, so nothing here can be pressed for a moment.
    @State private var ready = false

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            Button { AgentOpen.focus(f.session) } label: {
                VStack(alignment: .leading, spacing: 4) {
                    HStack(spacing: 6) {
                        Circle().fill(G.alert).frame(width: 6, height: 6)
                        Text(f.name).font(G.bodyStrong).lineLimit(1)
                    }
                    Text(store.note.flatMap { $0.id == f.id ? $0.text : nil } ?? f.words).font(G.body).foregroundStyle(G.secondary).lineLimit(2).fixedSize(horizontal: false, vertical: true)
                }
                .frame(maxWidth: .infinity, alignment: .leading).contentShape(Rectangle())
            }
            .buttonStyle(.plain).help("Go to this session")
            if store.flags.count > 1 {
                Button { store.showNext() } label: {
                    Text("+\(store.flags.count - 1) more").font(G.caption).foregroundStyle(G.secondary).contentShape(Rectangle())
                }
                .buttonStyle(.plain).help("Show the next one")
            }
            Spacer(minLength: 0)
            HStack(spacing: 6) {
                ActionChip("Fine") { store.markFine(f) }.help("Don't flag this turn again")
                if store.background[f.id] != nil {
                    if store.stopping == f.id { Text("Stopping").font(G.caption).foregroundStyle(G.secondary) }
                    else { ConfirmChip("Stop", confirm: "Stop it?") { store.stop(f) } }
                } else {
                    ActionChip("Open") { AgentOpen.focus(f.session) }
                }
            }
        }
        .padding(.top, 10)
        .allowsHitTesting(ready)
        .onAppear { DispatchQueue.main.asyncAfter(deadline: .now() + 0.7) { ready = true } }
    }
}

private struct RunawayAlarmOptions: View {
    @ObservedObject var store: RunawayAlarmStore

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("Flag an agent when").font(.system(size: 12)).foregroundStyle(.secondary)
            rule($store.rules.failsOn, "the same step fails \(store.rules.fails) times in a row") { Stepper("Failures", value: $store.rules.fails, in: 3...12) }
            rule($store.rules.longOn, "one turn takes \(store.rules.minutes) minutes") { Stepper("Minutes", value: $store.rules.minutes, in: 10...480, step: 10) }
            rule($store.rules.burnOn, "it uses tokens \(store.rules.burn)x faster than usual") { Stepper("Times faster", value: $store.rules.burn, in: 2...20) }
            Text("Usual is learned from about an hour of your agents' own work on this Mac. The alarm never stops anything by itself.")
                .font(.system(size: 11.5)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        }
        .font(.system(size: 13))
    }

    private func rule<S: View>(_ on: Binding<Bool>, _ text: String, @ViewBuilder stepper: () -> S) -> some View {
        HStack {
            Toggle(text, isOn: on)
            Spacer()
            stepper().labelsHidden().disabled(!on.wrappedValue)
        }
    }
}
