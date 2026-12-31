import SwiftUI

/// This month's API cost at each provider with a key. All providers count UTC months.
final class ProviderBillsStore: FeatureStore {
    static let shared = ProviderBillsStore(.providerBills)
    static let sample = ProviderBillsStore(.providerBills, sample: true)

    enum Provider: String, Codable, CaseIterable, Identifiable {
        case anthropic, openAI, openRouter, xai
        var id: String { rawValue }

        var title: String {
            switch self {
            case .anthropic: return "Anthropic"
            case .openAI: return "OpenAI"
            case .openRouter: return "OpenRouter"
            case .xai: return "xAI"
            }
        }

        var key: ServiceKey {
            switch self {
            case .anthropic: return .anthropicAdmin
            case .openAI: return .openAIAdmin
            case .openRouter: return .openRouter
            case .xai: return .xai
            }
        }

        var page: URL {
            switch self {
            case .anthropic: return URL(string: "https://platform.claude.com/spending/cost")!
            case .openAI: return URL(string: "https://platform.openai.com/usage")!
            case .openRouter: return URL(string: "https://openrouter.ai/activity")!
            case .xai: return URL(string: "https://console.x.ai")!
            }
        }
    }

    enum Outcome: Equatable {
        /// Dollars so far, and what the number leaves out, if anything.
        case cost(Double, note: String?)
        /// The provider hasn't counted anything for this month yet, which isn't the same as $0.
        case notYet
        case failed(ModelsProblem)
    }

    struct Row: Codable, Equatable, Identifiable {
        var provider: Provider
        var cost: Double?
        var note: String?
        /// When `cost` was last read.
        var at: Date?
        var problem: ModelsProblem?
        var id: Provider { provider }
    }

    struct Budget: Codable, Equatable {
        var amount: Double?
        var warnAt = 0.8
    }

    private struct Saved: Codable { var month: String; var rows: [Row] }

    @Published private(set) var rows: [Row] = []
    @Published private(set) var loaded = false
    @Published private(set) var budget = Budget()
    /// Month-to-date dollars as read on each UTC day, per provider. Stays on this Mac.
    @Published private(set) var history: [String: [String: Double]] = [:]
    private var month = ""
    /// Whose numbers these are, per provider.
    private var accounts: [String: String] = [:]
    private var restored = false
    private var keysObserver: NSObjectProtocol?

    override var interval: TimeInterval { rows.contains { $0.problem == .offline } ? 300 : 1800 }

    override func activeChanged(_ active: Bool) {
        restore()
        guard active, keysObserver == nil else { return }
        keysObserver = NotificationCenter.default.addObserver(forName: .serviceKeysChanged, object: nil, queue: .main) { [weak self] _ in
            if self?.enabled == true { self?.refreshNow() }
        }
    }

    /// Reads back what was saved. The options can open before the widget was ever on.
    func restore() {
        guard !restored, !isSample else { return }
        restored = true
        budget = load("budget") ?? Budget()
        history = load("history") ?? [:]
        accounts = load("accounts") ?? [:]
        if let saved: Saved = load("rows"), saved.month == Self.month(Date()) { rows = saved.rows; month = saved.month; loaded = true }
    }

    func setBudget(_ b: Budget) {
        restore()
        budget = b
        save(b, "budget")
    }

    static func month(_ date: Date) -> String { String(ModelsCalendar.day(date).prefix(7)) }

    override func refresh() async {
        let saved = await ModelsKeys.saved()
        let wanted = Provider.allCases.filter { saved.contains($0.key) }
        let now = Date()
        let keys = Dictionary(uniqueKeysWithValues: wanted.map { ($0, Secrets.shared.values($0.key)) })
        let found = await withTaskGroup(of: (Provider, Outcome).self) { group -> [Provider: Outcome] in
            for (p, values) in keys { group.addTask { (p, await Self.fetch(p, values, now: now)) } }
            var out: [Provider: Outcome] = [:]
            for await (p, o) in group { out[p] = o }
            return out
        }
        publish { self.apply(found, accounts: keys.compactMapValues(ModelsKeys.account), at: now) }
    }

    func apply(_ found: [Provider: Outcome], accounts current: [Provider: String], at now: Date) {
        restore()
        // Another account's costs say nothing about this one's.
        for (p, account) in current where accounts[p.rawValue] != account {
            if accounts[p.rawValue] != nil {
                rows.removeAll { $0.provider == p }
                history[p.rawValue] = nil
                save(history, "history")
            }
            accounts[p.rawValue] = account
            save(accounts, "accounts")
        }
        let thisMonth = Self.month(now)
        let previous = month == thisMonth ? rows : []
        month = thisMonth
        var kept = history
        let fresh = Provider.allCases.compactMap { p -> Row? in
            guard let outcome = found[p] else { return nil }
            let old = previous.first { $0.provider == p }
            switch outcome {
            case .cost(let dollars, let note):
                kept[p.rawValue, default: [:]][ModelsCalendar.day(now)] = dollars
                return Row(provider: p, cost: dollars, note: note, at: now)
            case .notYet: return Row(provider: p)
            case .failed(let why): return Row(provider: p, cost: old?.cost, note: old?.note, at: old?.at, problem: why)
            }
        }
        // Two months back is enough to compare this month with the last one.
        let oldest = ModelsCalendar.day(now.addingTimeInterval(-70 * 86_400))
        kept = kept.mapValues { $0.filter { $0.key >= oldest } }.filter { !$0.value.isEmpty }
        let pause = interval
        if rows != fresh { rows = fresh; save(Saved(month: thisMonth, rows: fresh), "rows") }
        if interval != pause { updateActive() }
        if history != kept { history = kept; save(kept, "history") }
        loaded = true
    }

    // MARK: Asking each provider

    private static func fetch(_ provider: Provider, _ values: [String: String]?, now: Date) async -> Outcome {
        guard let values, let key = values["key"], !key.isEmpty else { return .failed(.keychain) }
        switch provider {
        case .openRouter: return await openRouter(key, now: now)
        case .anthropic: return await anthropic(key, now: now)
        case .openAI: return await openAI(key, now: now)
        case .xai: return await xai(key, team: values["team"] ?? "", now: now)
        }
    }

    private static func openRouter(_ key: String, now: Date) async -> Outcome {
        guard let url = URL(string: "https://openrouter.ai/api/v1/key") else { return .failed(.unexpected) }
        let reply = await Net.send(url, headers: ModelsJSON.bearer(key))
        guard let reply, reply.ok, let data = reply.object?["data"] as? [String: Any] else { return .failed(.from(reply)) }
        // A management key makes no requests itself, but can read the whole account's activity.
        guard data["is_management_key"] as? Bool == true else { return openRouterKey(data) }
        guard let activity = URL(string: "https://openrouter.ai/api/v1/activity") else { return .failed(.unexpected) }
        let rows = await Net.send(activity, headers: ModelsJSON.bearer(key))
        guard let rows, rows.ok else { return .failed(.from(rows)) }
        return openRouterActivity(rows.object, now: now)
    }

    /// Credits this key spent this UTC month, in dollars. Requests on your own provider keys are
    /// billed by that provider, so they're left out here.
    static func openRouterKey(_ data: [String: Any]) -> Outcome {
        guard let spent = ModelsJSON.double(data["usage_monthly"]) else { return .failed(.unexpected) }
        return .cost(spent, note: "this key")
    }

    /// Only holds days that are over, so on the 1st there's nothing about this month yet.
    static func openRouterActivity(_ json: [String: Any]?, now: Date) -> Outcome {
        guard let rows = json?["data"] as? [[String: Any]] else { return .failed(.unexpected) }
        if firstDay(now) { return .notYet }
        let mine = rows.filter { ($0["date"] as? String ?? "").hasPrefix(month(now)) }
        let dollars = mine.compactMap { ModelsJSON.double($0["usage"]) }
        guard dollars.count == mine.count else { return .failed(.unexpected) }
        return .cost(dollars.reduce(0, +), note: "a day old")
    }

    private static func firstDay(_ now: Date) -> Bool { ModelsCalendar.day(now).hasSuffix("-01") }

    private static func anthropic(_ key: String, now: Date) async -> Outcome {
        let start = ModelsCalendar.monthStart(now)
        // Ranges are cut to whole hours, so the first hour of a month is an empty range.
        guard now.timeIntervalSince(start) >= 3600 else { return .notYet }
        var headers = ["x-api-key": key, "anthropic-version": "2026-10-21"]
        headers["anthropic-beta"] = "analytics-usage-cost-2026-08-24"
        let from = [("starting_at", ModelsCalendar.iso(start))]
        guard let url = ModelsJSON.url("https://api.anthropic.com/v1/organizations/analytics/cost", from) else { return .failed(.unexpected) }
        let reply = await Net.send(url, headers: headers)
        if let reply, reply.ok { return anthropicCost(reply.object) }
        guard let reply, [400, 403, 404].contains(reply.status) else { return .failed(.from(reply)) }

        // Some organizations only have the older daily report.
        headers["anthropic-beta"] = nil
        guard let old = ModelsJSON.url("https://api.anthropic.com/v1/organizations/cost_report", from + [("limit", "31")]) else { return .failed(.unexpected) }
        let report = await Net.send(old, headers: headers)
        guard let report, report.ok else { return .failed(.from(report)) }
        return anthropicReport(report.object, now: now)
    }

    /// Amounts are strings of US cents. No rows and no refresh time means nothing has arrived yet.
    static func anthropicCost(_ json: [String: Any]?) -> Outcome {
        guard let rows = json?["data"] as? [[String: Any]] else { return .failed(.unexpected) }
        let cents = rows.compactMap { ModelsJSON.double(($0["cost"] as? [String: Any])?["amount"]) }
        guard cents.count == rows.count else { return .failed(.unexpected) }
        if rows.isEmpty, DateText.parse(json?["data_refreshed_at"]) == nil { return .notYet }
        return .cost(cents.reduce(0, +) / 100, note: nil)
    }

    static func anthropicReport(_ json: [String: Any]?, now: Date) -> Outcome {
        guard let days = json?["data"] as? [[String: Any]] else { return .failed(.unexpected) }
        let rows = days.flatMap { $0["results"] as? [[String: Any]] ?? [] }, cents = rows.compactMap { ModelsJSON.double($0["amount"]) }
        guard cents.count == rows.count else { return .failed(.unexpected) }
        return days.isEmpty || (cents.isEmpty && firstDay(now)) ? .notYet : .cost(cents.reduce(0, +) / 100, note: "a day old")
    }

    private static func openAI(_ key: String, now: Date) async -> Outcome {
        let start = Int(ModelsCalendar.monthStart(now).timeIntervalSince1970)
        var total = 0.0, page: String?
        for _ in 0..<6 {
            var query = [("start_time", "\(start)"), ("bucket_width", "1d"), ("limit", "31")]
            if let page { query.append(("page", page)) }
            guard let url = ModelsJSON.url("https://api.openai.com/v1/organization/costs", query) else { return .failed(.unexpected) }
            let reply = await Net.send(url, headers: ModelsJSON.bearer(key))
            guard let reply, reply.ok else { return .failed(.from(reply)) }
            guard let part = openAICosts(reply.object) else { return .failed(.unexpected) }
            total += part
            guard reply.object?["has_more"] as? Bool == true, let next = reply.object?["next_page"] as? String else { return .cost(total, note: nil) }
            page = next
        }
        return .failed(.unexpected)
    }

    /// Amounts are dollars here, not cents.
    static func openAICosts(_ json: [String: Any]?) -> Double? {
        guard let days = json?["data"] as? [[String: Any]] else { return nil }
        var total = 0.0
        for result in days.flatMap({ $0["results"] as? [[String: Any]] ?? [] }) {
            guard let amount = result["amount"] as? [String: Any], let v = ModelsJSON.double(amount["value"]),
                  (amount["currency"] as? String ?? "usd").lowercased() == "usd" else { return nil }
            total += v
        }
        return total
    }

    private static func xai(_ key: String, team: String, now: Date) async -> Outcome {
        guard let team = xaiTeam(team), let url = URL(string: "https://management-api.x.ai/v1/billing/teams/\(team)/usage") else { return .failed(.needsTeam) }
        let start = ModelsCalendar.day(ModelsCalendar.monthStart(now)), end = ModelsCalendar.day(now.addingTimeInterval(86_400))
        let body: [String: Any] = ["analyticsRequest": [
            "timeRange": ["startTime": "\(start) 00:00:00", "endTime": "\(end) 00:00:00", "timezone": "Etc/GMT"],
            "timeUnit": "TIME_UNIT_DAY",
            "values": [["name": "usd", "aggregation": "AGGREGATION_SUM"]],
            "groupBy": [String](), "filters": [String](),
        ]]
        let reply = await Net.send(url, method: "POST", headers: ModelsJSON.bearer(key), body: body)
        if reply?.status == 400 || reply?.status == 404 { return .failed(.needsTeam) }
        guard let reply, reply.ok else { return .failed(.from(reply)) }
        return xaiUsage(reply.object)
    }

    /// The team ID goes into the address, so only let through what an ID can hold.
    static func xaiTeam(_ s: String) -> String? {
        let ok = !s.isEmpty && s.count <= 64 && s.allSatisfy { $0.isASCII && ($0.isLetter || $0.isNumber || $0 == "-") }
        return ok ? s : nil
    }

    /// Dollars per day.
    static func xaiUsage(_ json: [String: Any]?) -> Outcome {
        guard let json, json["limitReached"] as? Bool != true else { return .failed(.unexpected) }
        // Empty lists may be left out of the reply, but an answer about something else isn't $0.
        guard let series = json["timeSeries"] as? [[String: Any]] else { return json.isEmpty || json["limitReached"] != nil ? .cost(0, note: nil) : .failed(.unexpected) }
        let points = series.flatMap { $0["dataPoints"] as? [[String: Any]] ?? [] }
        return .cost(points.compactMap { ModelsJSON.double(($0["values"] as? [Any])?.first) }.reduce(0, +), note: nil)
    }

    // MARK: Sums

    /// nil until at least one provider has given a number.
    var total: Double? {
        let known = rows.compactMap(\.cost)
        return known.isEmpty ? nil : known.reduce(0, +)
    }

    /// Providers whose cost isn't in the total.
    var missing: [Provider] { rows.filter { $0.cost == nil }.map(\.provider) }

    /// Why the total may be too low: "without Anthropic", "Anthropic is 3d old". Costs run hours
    /// behind anyway, so a check that failed just now isn't worth a word.
    func gap(at now: Date) -> String? {
        if !missing.isEmpty { return "without \(missing.count == 1 ? missing[0].title : "\(missing.count) providers")" }
        let old = rows.filter { r in r.problem != nil && r.at.map { now.timeIntervalSince($0) > 3600 } ?? false }
        guard let oldest = old.min(by: { ($0.at ?? now) < ($1.at ?? now) }), let at = oldest.at else { return nil }
        return old.count == 1 ? "\(oldest.provider.title) is \(DateText.short(at, from: now)) old" : "\(old.count) are up to \(DateText.short(at, from: now)) old"
    }

    var budgetUsed: Double? {
        guard let total, let amount = budget.amount, amount > 0 else { return nil }
        return total / amount
    }

    var overBudget: Bool { (budgetUsed ?? 0) >= budget.warnAt }

    /// What the month comes to at this rate. Says nothing in the first days, when it would swing wildly.
    func pace(at now: Date) -> Double? {
        guard let total, total > 0, gap(at: now) == nil, let month = ModelsCalendar.utc.dateInterval(of: .month, for: now) else { return nil }
        let done = now.timeIntervalSince(month.start) / month.duration
        return done > 3.0 / 31 ? total / done : nil
    }

    /// Spending per day over the last two weeks. A gap in the readings is spread over its days.
    static func daily(_ history: [String: [String: Double]], days: Int = 14, now: Date) -> [Double] {
        var out = [Double](repeating: 0, count: days)
        let today = ModelsCalendar.utc.startOfDay(for: now)
        var known = 0
        for readings in history.values {
            let sorted = readings.compactMap { k, v in ModelsCalendar.date(k).map { ($0, v) } }.sorted { $0.0 < $1.0 }
            for (a, b) in zip(sorted, sorted.dropFirst()) {
                let sameMonth = month(a.0) == month(b.0)
                let from = sameMonth ? a.0 : ModelsCalendar.monthStart(b.0).addingTimeInterval(-86_400)
                let span = max(1, Int((b.0.timeIntervalSince(from) / 86_400).rounded()))
                let spent = max(0, sameMonth ? b.1 - a.1 : b.1) / Double(span)
                for i in 0..<span {
                    let ago = Int((today.timeIntervalSince(b.0) / 86_400).rounded()) + i
                    if ago >= 0, ago < days { out[days - 1 - ago] += spent; known += 1 }
                }
            }
        }
        guard known >= 3, let first = out.firstIndex(where: { $0 > 0 }) else { return [] }
        return Array(out[min(first, days - 5)...])
    }

    override func glance(at now: Date) -> Glance {
        if rows.isEmpty { return Glance(value: "", caption: loaded ? "add an API key" : "checking", art: .symbol("creditcard")) }
        guard let total else { return Glance(value: "", caption: rows.contains { $0.problem != nil } ? "couldn't check" : "no costs yet", art: .symbol("creditcard")) }
        let gap = gap(at: now), caption = gap ?? "this month"
        if let used = budgetUsed { return Glance(value: Self.short(total), caption: (overBudget ? nil : gap) ?? "of \(Self.short(budget.amount ?? 0)) this month", art: .ring(used), alert: overBudget) }
        let bars = Self.daily(history, now: now)
        return Glance(value: Self.short(total), caption: caption, art: bars.isEmpty ? .none : .bars(bars))
    }

    static func short(_ v: Double) -> String { v >= 100 && v < 10_000 || v == v.rounded() ? String(format: "$%.0f", v) : Format.money(v) }

    override func loadSample() {
        let now = Date()
        rows = [Row(provider: .anthropic, cost: 74.12, at: now), Row(provider: .openAI, cost: 38.6, at: now),
                Row(provider: .openRouter, cost: 11.94, note: "this key", at: now), Row(provider: .xai, cost: 3.75, at: now)]
        budget = Budget(amount: 200)
        var sum = 0.0, days: [String: Double] = [:]
        for (i, v) in [3.1, 6.4, 5.2, 9.8, 4.1, 2.2, 7.7, 11.3, 8.4, 6.9, 5.1, 9.6, 12.8, 7.2, 8.8].enumerated() {
            sum += v
            days[ModelsCalendar.day(now.addingTimeInterval(Double(i - 14) * 86_400))] = sum
        }
        history = ["sample": days]
        loaded = true
    }
}

struct ProviderBillsWidget: FeatureWidget {
    static let shared = ProviderBillsStore.shared
    static let sample = ProviderBillsStore.sample
    static var options: AnyView? { AnyView(ProviderBillsOptions(store: shared)) }
    @ObservedObject var store: ProviderBillsStore

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Provider Bills", "creditcard") {
                Text(Date().formatted(Date.FormatStyle(timeZone: ModelsCalendar.utc.timeZone).month(.wide))).font(G.caption).foregroundStyle(G.secondary)
            }
            if store.rows.isEmpty, store.loaded {
                SetupHint("Add an API key to see what this month has cost so far.", button: "Add a key") { ModelsKeys.openAccounts() }
            } else if store.rows.isEmpty {
                SetupHint("Adding up this month")
            } else {
                HStack(alignment: .top, spacing: 18) {
                    summary.frame(width: 116, alignment: .leading)
                    VStack(spacing: 0) {
                        ForEach(store.rows) { row($0) }
                        Spacer(minLength: 0)
                    }
                    .padding(.top, 6)
                }
                .padding(.top, 8)
            }
        }
    }

    private var summary: some View {
        VStack(alignment: .leading, spacing: 0) {
            if let total = store.total {
                Text(Format.money(total)).font(G.number(28)).foregroundStyle(store.overBudget ? G.alert : G.primary)
                    .lineLimit(1).minimumScaleFactor(0.6).frame(height: 34)
            } else {
                Text(store.rows.contains { $0.problem != nil } ? "Couldn't check" : "Nothing yet").font(G.bodyStrong).frame(height: 32)
            }
            if let used = store.budgetUsed, let amount = store.budget.amount {
                Text(used >= 1 ? "over your \(ProviderBillsStore.short(amount)) budget" : "of your \(ProviderBillsStore.short(amount)) budget")
                    .font(G.caption).foregroundStyle(store.overBudget ? G.alert : G.secondary).lineLimit(1).padding(.bottom, 5)
                MeterBar(value: used, height: 3.5)
                if let gap = store.gap(at: Date()) { Text(gap).font(G.caption).foregroundStyle(G.secondary).lineLimit(1).minimumScaleFactor(0.85).padding(.top, 5) }
            } else {
                Text(caption).font(G.caption).foregroundStyle(G.secondary).lineLimit(store.total == nil ? 4 : 1).fixedSize(horizontal: false, vertical: true)
            }
            Spacer(minLength: 4)
            let bars = ProviderBillsStore.daily(store.history, now: Date())
            if !bars.isEmpty { SparkBars(values: bars).frame(height: store.budgetUsed == nil ? 24 : 16).help("Spending per day, as this Mac saw it") }
            if let pace = store.pace(at: Date()) {
                Text("on pace for \(ProviderBillsStore.short(pace.rounded()))").font(G.caption).foregroundStyle(G.secondary).lineLimit(1).padding(.top, 4)
            }
        }
        .frame(maxHeight: .infinity)
    }

    private var caption: String {
        guard store.total != nil else {
            return store.rows.first { $0.problem != nil }.flatMap { r in r.problem?.sentence(r.provider.title) } ?? "Costs show up here a few hours after you spend."
        }
        return store.gap(at: Date()) ?? "this month so far"
    }

    private func row(_ r: ProviderBillsStore.Row) -> some View {
        WidgetRow(r.provider.title, detail: detail(r), value: value(r), alert: r.cost == nil && r.problem?.needsYou == true) {
            if r.problem?.needsYou == true { ModelsKeys.openAccounts() } else { OpenIn.url(r.provider.page) }
        }
        .help(help(r))
    }

    private func value(_ r: ProviderBillsStore.Row) -> String {
        if let cost = r.cost { return Format.money(cost) }
        return r.problem?.short ?? "not yet"
    }

    private func detail(_ r: ProviderBillsStore.Row) -> String? {
        if r.problem != nil, r.cost != nil, let at = r.at { return "\(DateText.short(at)) old" }
        return r.cost == nil ? nil : r.note
    }

    private func help(_ r: ProviderBillsStore.Row) -> String {
        if let problem = r.problem { return problem.sentence(r.provider.title) }
        switch (r.provider, r.note) {
        case (_, _) where r.cost == nil: return "\(r.provider.title) hasn't counted anything for this month yet."
        case (.openRouter, "this key"): return "What this one key spent. A management key can show the whole account."
        case (.openRouter, _): return "Everything this management key can see, up to the end of yesterday."
        case (.anthropic, _): return "Anthropic's numbers can run several hours behind."
        default: return "Open \(r.provider.title)"
        }
    }
}

private struct ProviderBillsOptions: View {
    @ObservedObject var store: ProviderBillsStore
    @State private var text = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text("Monthly budget")
                Spacer()
                Text("$")
                TextField("None", text: $text).textFieldStyle(.roundedBorder).multilineTextAlignment(.trailing).frame(width: 90)
                    .onChange(of: text) { _, new in
                        // "200,50" has a decimal comma, "1,000" doesn't.
                        let point = new.replacingOccurrences(of: #",(\d{1,2})$"#, with: ".$1", options: .regularExpression)
                        let v = Double(point.replacingOccurrences(of: ",", with: "").trimmingCharacters(in: .whitespaces))
                        var b = store.budget
                        b.amount = v.flatMap { $0 > 0 && $0.isFinite ? $0 : nil }
                        if b != store.budget { store.setBudget(b) }
                    }
            }
            Picker("Light up at", selection: Binding(get: { store.budget.warnAt }, set: { var b = store.budget; b.warnAt = $0; store.setBudget(b) })) {
                ForEach([0.5, 0.8, 0.9, 1.0], id: \.self) { Text(Format.percent($0)).tag($0) }
            }
            .disabled(store.budget.amount == nil)
            Text("Months follow UTC, as the providers' bills do. The daily history stays on this Mac.")
                .font(.system(size: 11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        }
        .onAppear {
            store.restore()
            text = store.budget.amount.map { $0 == $0.rounded() ? String(format: "%.0f", $0) : String($0) } ?? ""
        }
    }
}
