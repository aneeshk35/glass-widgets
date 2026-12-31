import SwiftUI

/// The last hour of a live AI app, from Langfuse: calls to models, failures, speed and cost.
final class LLMPulseStore: FeatureStore {
    static let shared = LLMPulseStore(.llmPulse)
    static let sample = LLMPulseStore(.llmPulse, sample: true)

    struct Hour: Codable, Equatable {
        var requests = 0
        var errors = 0
        var cost = 0.0
        /// Seconds.
        var p50: Double?
        var p95: Double?
        /// Requests in each five minutes, oldest first.
        var line: [Double] = []
        /// The end of the hour these numbers cover.
        var at: Date

        var errorRate: Double { requests > 0 ? Double(errors) / Double(requests) : 0 }
    }

    struct Choice: Codable, Equatable { var minutes = 15.0; var errorAlert = 0.05 }

    @Published private(set) var hour: Hour?
    @Published private(set) var problem: ModelsProblem?
    @Published private(set) var hasKey: Bool?
    @Published private(set) var choice = Choice()
    private var waitUntil: Date?
    private var restored = false
    private var keysObserver: NSObjectProtocol?

    override var interval: TimeInterval { problem == .offline ? 300 : choice.minutes * 60 }

    override func activeChanged(_ active: Bool) {
        restore()
        guard active, keysObserver == nil else { return }
        keysObserver = NotificationCenter.default.addObserver(forName: .serviceKeysChanged, object: nil, queue: .main) { [weak self] _ in
            guard let self, self.enabled else { return }
            self.waitUntil = nil
            self.refreshNow()
        }
    }

    func restore() {
        guard !restored, !isSample else { return }
        restored = true
        choice = load("choice") ?? Choice()
        if let saved: Hour = load("hour"), Date().timeIntervalSince(saved.at) < 86_400 { hour = saved; hasKey = true }
    }

    func setChoice(_ c: Choice) {
        restore()
        guard c != choice else { return }
        let faster = c.minutes != choice.minutes
        choice = c
        save(c, "choice")
        if faster { updateActive() }
    }

    override func refresh() async {
        guard await ModelsKeys.saved().contains(.langfuse) else {
            publish { self.hasKey = false; self.hour = nil; self.problem = nil }
            return
        }
        let wait = await MainActor.run { self.waitUntil }
        if let wait, Date() < wait { return }
        guard let values = Secrets.shared.values(.langfuse), let secret = values["key"], let open = values["public"] else {
            publish { self.hasKey = true; self.problem = .keychain }
            return
        }
        guard let server = Secrets.server(values["host"], fallback: "cloud.langfuse.com") else {
            publish { self.hasKey = true; self.problem = .server }
            return
        }
        let auth = ["Authorization": "Basic " + Data("\(open):\(secret)".utf8).base64EncodedString()]
        let result = await Self.fetch(server: server, headers: auth, now: Date())
        publish {
            self.hasKey = true
            let pause = self.interval
            defer { if self.interval != pause { self.updateActive() } }
            switch result {
            case .success(let h): self.hour = h; self.problem = nil; self.waitUntil = nil; self.save(h, "hour")
            case .failure(let f): self.problem = f.why; self.waitUntil = f.retry.map { Date().addingTimeInterval($0) }
            }
        }
    }

    struct Failure: Error { var why: ModelsProblem; var retry: TimeInterval? }

    // MARK: Asking Langfuse

    private static func fetch(server: String, headers: [String: String], now: Date) async -> Result<Hour, Failure> {
        // Two questions: Langfuse can't give percentiles for the whole hour and counts per minute in one.
        let totals = await ask(server, headers, query(now, metrics: [("count", "count"), ("totalCost", "sum"), ("latency", "p50"), ("latency", "p95")]))
        guard case .success(let totalRows) = totals else { return .failure(failure(totals)) }
        let minutes = await ask(server, headers, query(now, metrics: [("count", "count")], byLevel: true))
        guard case .success(let minuteRows) = minutes else { return .failure(failure(minutes)) }
        guard let hour = hour(totals: totalRows, minutes: minuteRows, now: now) else { return .failure(Failure(why: .unexpected)) }
        return .success(hour)
    }

    private static func failure(_ r: Result<[[String: Any]], Failure>) -> Failure {
        if case .failure(let f) = r { return f }
        return Failure(why: .unexpected)
    }

    /// Generations are the calls to a model. Everything else in a trace is your own code around them.
    static func query(_ now: Date, metrics: [(String, String)], byLevel: Bool = false) -> [String: Any] {
        var q: [String: Any] = [
            "view": "observations",
            "metrics": metrics.map { ["measure": $0.0, "aggregation": $0.1] },
            "dimensions": byLevel ? [["field": "level"]] : [[String: String]](),
            "filters": [["column": "type", "operator": "any of", "value": ["GENERATION"], "type": "stringOptions"] as [String: Any]],
            "fromTimestamp": ModelsCalendar.iso(now.addingTimeInterval(-3600)),
            "toTimestamp": ModelsCalendar.iso(now),
        ]
        if byLevel {
            q["timeDimension"] = ["granularity": "minute"]
            q["config"] = ["row_limit": 1000]
        }
        return q
    }

    private static func ask(_ server: String, _ headers: [String: String], _ query: [String: Any]) async -> Result<[[String: Any]], Failure> {
        guard let data = try? JSONSerialization.data(withJSONObject: query) else { return .failure(Failure(why: .unexpected)) }
        let text = String(decoding: data, as: UTF8.self)
        var reply: Net.Reply?
        // Version 2 is the current one. Servers people run themselves may still be on Langfuse 3, which only has the first.
        for path in server.hasSuffix("cloud.langfuse.com") ? ["v2/metrics"] : ["v2/metrics", "metrics"] {
            guard let url = ModelsJSON.url("\(server)/api/public/\(path)", [("query", text)]) else { return .failure(Failure(why: .unexpected)) }
            reply = await Net.send(url, headers: headers, timeout: 30)
            if reply?.status != 404 { break }
        }
        guard let reply, reply.ok, let rows = reply.object?["data"] as? [[String: Any]] else {
            let retry = reply?.status == 429 ? ModelsJSON.double(reply?.headers["retry-after"]) ?? 900 : nil
            return .failure(Failure(why: .from(reply), retry: retry))
        }
        return .success(rows)
    }

    // MARK: Reading the answer

    /// Counts can arrive as strings. Latencies are milliseconds, cost is dollars.
    static func hour(totals: [[String: Any]], minutes: [[String: Any]], now: Date) -> Hour? {
        var out = Hour(at: now)
        var line = [Double](repeating: 0, count: 12), seen = 0
        for row in minutes {
            guard let n = ModelsJSON.double(row["count_count"]) else { return nil }
            seen += Int(n)
            if (row["level"] as? String)?.uppercased() == "ERROR" { out.errors += Int(n) }
            guard let at = time(row["time_dimension"]) else { continue }
            let ago = now.timeIntervalSince(at)
            line[11 - min(11, max(0, Int(ago / 300)))] += n
        }
        guard let first = totals.first else { return seen == 0 ? out : nil }
        guard let count = ModelsJSON.double(first["count_count"]) else { return nil }
        out.requests = Int(count)
        out.errors = min(out.errors, out.requests)
        out.cost = ModelsJSON.double(first["sum_totalCost"]) ?? 0
        if out.requests > 0 {
            out.p50 = ModelsJSON.double(first["p50_latency"]).map { $0 / 1000 }
            out.p95 = ModelsJSON.double(first["p95_latency"]).map { $0 / 1000 }
            out.line = line
        }
        return out
    }

    /// Some versions leave out the "T" and the time zone, and mean UTC.
    static func time(_ any: Any?) -> Date? {
        if let d = DateText.parse(any) { return d }
        guard let s = any as? String, s.count >= 16 else { return nil }
        let t = s.replacingOccurrences(of: " ", with: "T")
        return DateText.parse(t.count == 16 ? t + ":00Z" : t + "Z")
    }

    // MARK: What to say

    var errorsHigh: Bool { hour.map { $0.errors > 0 && $0.errorRate >= choice.errorAlert } ?? false }

    static func seconds(_ v: Double?) -> String {
        guard let v else { return "none" }
        if v < 0.995 { return "\(Int((v * 1000).rounded()))ms" }
        return v < 99.5 ? String(format: v < 9.95 ? "%.1fs" : "%.0fs", v) : Format.duration(v)
    }

    static func rate(_ v: Double) -> String { v == 0 ? "0%" : v < 0.001 ? "<0.1%" : String(format: v < 0.0995 ? "%.1f%%" : "%.0f%%", v * 100) }

    override func glance(at now: Date) -> Glance {
        if hasKey == false { return Glance(value: "", caption: "connect Langfuse", art: .symbol("waveform")) }
        guard let hour else { return Glance(value: "", caption: problem == nil ? "checking" : "couldn't check", art: .symbol("waveform")) }
        let gone = isSample ? 0 : now.timeIntervalSince(hour.at), old = gone > choice.minutes * 90 || (problem != nil && gone >= 60)
        let age = "\(DateText.short(hour.at, from: now)) old", refused = problem?.needsYou == true ? problem?.short : nil
        if hour.requests == 0 { return Glance(value: "", caption: refused ?? (old ? age : "quiet this hour"), art: .symbol("waveform"), alert: refused != nil) }
        if let refused { return Glance(value: Format.compact(hour.requests), caption: old ? "\(refused), \(age)" : refused, art: .line(hour.line), alert: true) }
        if errorsHigh {
            return Glance(value: Self.rate(hour.errorRate).replacingOccurrences(of: "%", with: ""), unit: "%", caption: old ? "failing, \(age)" : "requests failing",
                          art: .line(hour.line), alert: true)
        }
        if old { return Glance(value: Format.compact(hour.requests), caption: "requests, \(age)", art: .line(hour.line)) }
        return Glance(value: Format.compact(hour.requests), caption: "requests this hour", art: .line(hour.line))
    }

    override func loadSample() {
        hasKey = true
        hour = Hour(requests: 1284, errors: 10, cost: 3.12, p50: 1.24, p95: 4.8, line: [84, 91, 102, 96, 118, 125, 109, 98, 112, 121, 116, 112], at: Date())
    }
}

struct LLMPulseWidget: FeatureWidget {
    static let shared = LLMPulseStore.shared
    static let sample = LLMPulseStore.sample
    static var options: AnyView? { AnyView(LLMPulseOptions(store: shared)) }
    @ObservedObject var store: LLMPulseStore

    var body: some View {
        TimelineView(.periodic(from: .now, by: 60)) { context in
            VStack(alignment: .leading, spacing: 0) {
                WidgetHeader("Production LLM Pulse", "waveform") {
                    if let at = store.hour?.at { age(at, context.date) }
                }
                content
            }
        }
    }

    private func age(_ at: Date, _ now: Date) -> some View {
        let text = DateText.short(at, from: now)
        return Text(store.problem != nil ? "\(store.problem!.short), \(text == "now" ? "just now" : "\(text) old")" : text == "now" ? "just now" : "\(text) ago")
            .font(G.caption).foregroundStyle(store.problem?.needsYou == true ? G.alert : G.secondary)
            .help(store.problem?.sentence("Langfuse") ?? "When these numbers were read")
    }

    @ViewBuilder private var content: some View {
        if store.hasKey == false {
            SetupHint("Connect Langfuse to see your app's last hour: requests, errors, speed and cost.", button: "Add keys") { ModelsKeys.openAccounts() }
        } else if let hour = store.hour {
            if hour.requests == 0 { quiet } else { full(hour) }
        } else if let problem = store.problem {
            if problem == .rejected {
                SetupHint("Langfuse refused the keys. Each region has its own, so check the server too.", button: "Open Accounts") { ModelsKeys.openAccounts() }
            } else if problem.needsYou {
                SetupHint(problem.sentence("Langfuse"), button: "Open Accounts") { ModelsKeys.openAccounts() }
            } else {
                SetupHint(problem.sentence("Langfuse"), button: problem == .limited ? nil : "Try again") { store.refreshNow() }
            }
        } else {
            SetupHint("Reading the last hour")
        }
    }

    private var quiet: some View {
        VStack(alignment: .leading, spacing: 3) {
            Spacer(minLength: 0)
            Text("Quiet").font(G.number(26))
            Text("No model calls in the hour before the last check.").font(G.caption).foregroundStyle(G.secondary)
            Spacer(minLength: 0)
        }
    }

    private func full(_ hour: LLMPulseStore.Hour) -> some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .bottom, spacing: 16) {
                VStack(alignment: .leading, spacing: 0) {
                    Text(hour.requests < 10_000 ? hour.requests.formatted(.number.locale(Locale(identifier: "en_US"))) : Format.compact(hour.requests)).font(G.number(30))
                        .lineLimit(1).minimumScaleFactor(0.7)
                    Text("requests in an hour").font(G.caption).foregroundStyle(G.secondary)
                }
                .fixedSize()
                SparkLine(values: hour.line).frame(maxWidth: .infinity).frame(height: 40)
            }
            .padding(.top, 8)
            Spacer(minLength: 6)
            HStack(spacing: 0) {
                stat("errors", LLMPulseStore.rate(hour.errorRate), alert: store.errorsHigh).help("\(hour.errors) of \(hour.requests) failed")
                stat("typical", LLMPulseStore.seconds(hour.p50)).help("Half of the replies took less than this (p50)")
                stat("slowest 5%", LLMPulseStore.seconds(hour.p95)).help("One reply in twenty took longer than this (p95)")
                stat("cost", Format.money(hour.cost)).help("What Langfuse worked out for this hour")
            }
        }
    }

    private func stat(_ name: String, _ value: String, alert: Bool = false) -> some View {
        VStack(alignment: .leading, spacing: 0) {
            Text(value).font(G.number(14)).foregroundStyle(alert ? G.alert : G.primary)
            Text(name).font(G.caption).foregroundStyle(G.secondary)
        }
        .lineLimit(1)
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}

private struct LLMPulseOptions: View {
    @ObservedObject var store: LLMPulseStore

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Picker("Check every", selection: Binding(get: { store.choice.minutes }, set: { var c = store.choice; c.minutes = $0; store.setChoice(c) })) {
                ForEach([5.0, 15, 30, 60], id: \.self) { Text($0 == 60 ? "hour" : "\(Int($0)) minutes").tag($0) }
            }
            Picker("Light up when errors reach", selection: Binding(get: { store.choice.errorAlert }, set: { var c = store.choice; c.errorAlert = $0; store.setChoice(c) })) {
                ForEach([0.01, 0.02, 0.05, 0.1, 0.25], id: \.self) { Text(Format.percent($0)).tag($0) }
            }
            Text("Each check asks Langfuse twice. Its free plan allows 100 questions a day, so 5 minutes only suits the paid plans.")
                .font(.system(size: 11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        }
        .onAppear { store.restore() }
    }
}
