import SwiftUI

/// Prepaid balance at each provider with a key, and how long it lasts at the current rate.
final class CreditsLeftStore: FeatureStore {
    static let shared = CreditsLeftStore(.creditsLeft)
    static let sample = CreditsLeftStore(.creditsLeft, sample: true)

    enum Provider: String, Codable, CaseIterable, Identifiable {
        case openRouter, xai, runpod, huggingFace
        var id: String { rawValue }

        var title: String {
            switch self {
            case .openRouter: return "OpenRouter"
            case .xai: return "xAI"
            case .runpod: return "Runpod"
            case .huggingFace: return "Hugging Face"
            }
        }

        var key: ServiceKey {
            switch self {
            case .openRouter: return .openRouter
            case .xai: return .xai
            case .runpod: return .runpod
            case .huggingFace: return .huggingFace
            }
        }

        var page: URL {
            switch self {
            case .openRouter: return URL(string: "https://openrouter.ai/settings/credits")!
            case .xai: return URL(string: "https://console.x.ai")!
            case .runpod: return URL(string: "https://console.runpod.io/user/billing")!
            case .huggingFace: return URL(string: "https://huggingface.co/settings/billing")!
            }
        }
    }

    struct Balance: Equatable {
        var dollars: Double
        /// Everything ever spent, where the provider says. Makes the burn rate exact across top-ups.
        var spent: Double?
        /// Dollars per hour right now, where the provider says.
        var hourly: Double?
        /// The account is invoiced, so running out doesn't stop anything.
        var invoiced = false
    }

    enum Outcome: Equatable { case balance(Balance), failed(ModelsProblem) }

    struct Reading: Codable, Equatable { var at: Date; var dollars: Double; var spent: Double? }

    struct Row: Codable, Equatable, Identifiable {
        var provider: Provider
        var dollars: Double?
        var perDay: Double?
        var invoiced = false
        var at: Date?
        var problem: ModelsProblem?
        var id: Provider { provider }

        /// nil when nothing is being spent, or it isn't known yet.
        var daysLeft: Double? {
            guard let dollars, let perDay, perDay > 0.0001, !invoiced else { return nil }
            return max(0, dollars) / perDay
        }

        func low(under limit: Double) -> Bool {
            guard let dollars, !invoiced else { return false }
            return dollars < limit || (daysLeft ?? .infinity) < 3
        }
    }

    @Published private(set) var rows: [Row] = []
    @Published private(set) var loaded = false
    @Published private(set) var limit = 5.0
    private var readings: [String: [Reading]] = [:]
    /// Whose numbers these are, per provider.
    private var accounts: [String: String] = [:]
    private var restored = false
    private var keysObserver: NSObjectProtocol?

    override var interval: TimeInterval { rows.contains { $0.problem == .offline } ? 300 : 900 }

    override func activeChanged(_ active: Bool) {
        restore()
        guard active, keysObserver == nil else { return }
        keysObserver = NotificationCenter.default.addObserver(forName: .serviceKeysChanged, object: nil, queue: .main) { [weak self] _ in
            if self?.enabled == true { self?.refreshNow() }
        }
    }

    func restore() {
        guard !restored, !isSample else { return }
        restored = true
        limit = load("limit") ?? 5
        readings = load("readings") ?? [:]
        accounts = load("accounts") ?? [:]
        if let saved: [Row] = load("rows"), !saved.isEmpty { rows = saved; loaded = true }
    }

    func setLimit(_ v: Double) {
        restore()
        limit = v
        save(v, "limit")
    }

    override func refresh() async {
        let saved = await ModelsKeys.saved()
        let wanted = Provider.allCases.filter { saved.contains($0.key) }
        let now = Date()
        let keys = Dictionary(uniqueKeysWithValues: wanted.map { ($0, Secrets.shared.values($0.key)) })
        let found = await withTaskGroup(of: (Provider, Outcome).self) { group -> [Provider: Outcome] in
            for (p, values) in keys { group.addTask { (p, await Self.fetch(p, values)) } }
            var out: [Provider: Outcome] = [:]
            for await (p, o) in group { out[p] = o }
            return out
        }
        publish { self.apply(found, accounts: keys.compactMapValues(ModelsKeys.account), at: now) }
    }

    func apply(_ found: [Provider: Outcome], accounts current: [Provider: String], at now: Date) {
        restore()
        // Another account's balance says nothing about how fast this one is spent.
        for (p, account) in current where accounts[p.rawValue] != account {
            if accounts[p.rawValue] != nil {
                rows.removeAll { $0.provider == p }
                readings[p.rawValue] = nil
                save(readings, "readings")
            }
            accounts[p.rawValue] = account
            save(accounts, "accounts")
        }
        var kept = readings.filter { key, _ in found.keys.contains { $0.rawValue == key } }
        let fresh = Provider.allCases.compactMap { p -> Row? in
            guard let outcome = found[p] else { return nil }
            switch outcome {
            case .balance(let b):
                let list = Self.adding(Reading(at: now, dollars: b.dollars, spent: b.spent), to: kept[p.rawValue] ?? [])
                kept[p.rawValue] = list
                let live = b.hourly.map { $0 * 24 }.flatMap { $0 > 0 ? $0 : nil }
                return Row(provider: p, dollars: b.dollars, perDay: live ?? Self.burn(list, now: now), invoiced: b.invoiced, at: now)
            case .failed(let why):
                var old = rows.first { $0.provider == p } ?? Row(provider: p)
                old.problem = why
                return old
            }
        }
        let pause = interval
        if rows != fresh { rows = fresh; save(fresh, "rows") }
        if interval != pause { updateActive() }
        if readings != kept { readings = kept; save(kept, "readings") }
        loaded = true
    }

    // MARK: Burn rate

    /// Keeps two weeks of readings, a few hours apart, always with the newest one.
    static func adding(_ r: Reading, to list: [Reading]) -> [Reading] {
        // What was ever spent can't shrink, so this is another account.
        if let spent = r.spent, let before = list.last?.spent, spent < before - 0.01 { return [r] }
        var out = list.filter { r.at.timeIntervalSince($0.at) < 14 * 86_400 && $0.at < r.at }
        // The last one is only a placeholder until it's far enough from the one before it.
        if out.count >= 2, out[out.count - 1].at.timeIntervalSince(out[out.count - 2].at) < 3 * 3600 { out.removeLast() }
        out.append(r)
        return out
    }

    /// Dollars a day over the last week. nil until there's half a day to go on.
    static func burn(_ list: [Reading], now: Date) -> Double? {
        let recent = list.filter { now.timeIntervalSince($0.at) <= 7 * 86_400 }
        guard let first = recent.first, let last = recent.last, last.at.timeIntervalSince(first.at) >= 12 * 3600 else { return nil }
        let days = last.at.timeIntervalSince(first.at) / 86_400
        if let a = first.spent, let b = last.spent { return max(0, b - a) / days }
        // Without a running total, add up the drops. Rises are top-ups.
        return zip(recent, recent.dropFirst()).reduce(0) { $0 + max(0, $1.0.dollars - $1.1.dollars) } / days
    }

    // MARK: Asking each provider

    private static func fetch(_ provider: Provider, _ values: [String: String]?) async -> Outcome {
        guard let values, let key = values["key"], !key.isEmpty else { return .failed(.keychain) }
        let auth = ModelsJSON.bearer(key)
        switch provider {
        case .openRouter:
            let reply = await get("https://openrouter.ai/api/v1/credits", auth)
            if reply?.status == 403 { return .failed(.needsManagementKey) }
            guard let reply, reply.ok else { return .failed(.from(reply)) }
            return openRouter(reply.object)
        case .xai:
            guard let team = ProviderBillsStore.xaiTeam(values["team"] ?? "") else { return .failed(.needsTeam) }
            let base = "https://management-api.x.ai/v1/billing/teams/\(team)"
            let reply = await get("\(base)/prepaid/balance", auth)
            if reply?.status == 400 || reply?.status == 404 { return .failed(.needsTeam) }
            guard let reply, reply.ok else { return .failed(.from(reply)) }
            let preview = await get("\(base)/postpaid/invoice/preview", auth)
            // Without this month's use the balance looks fuller than it is. The last good one is better.
            guard let preview, preview.ok, let month = preview.object else { return .failed(.from(preview)) }
            return xai(reply.object, preview: month)
        case .runpod:
            let reply = await get("https://api.runpod.io/v2/billing/balance", auth)
            guard let reply, reply.ok else { return .failed(.from(reply)) }
            let limits = await get("https://api.runpod.io/v2/account/limits", auth)
            return runpod(reply.object, limits: limits?.ok == true ? limits?.object : nil)
        case .huggingFace:
            let reply = await get("https://huggingface.co/api/settings/billing/credits", auth)
            guard let reply, reply.ok else { return .failed(.from(reply)) }
            return huggingFace(reply.object)
        }
    }

    private static func get(_ address: String, _ headers: [String: String]) async -> Net.Reply? {
        guard let url = URL(string: address) else { return nil }
        return await Net.send(url, headers: headers)
    }

    /// Dollars bought and dollars used, since the account began.
    static func openRouter(_ json: [String: Any]?) -> Outcome {
        guard let data = json?["data"] as? [String: Any], let bought = ModelsJSON.double(data["total_credits"]),
              let used = ModelsJSON.double(data["total_usage"]) else { return .failed(.unexpected) }
        return .balance(Balance(dollars: bought - used, spent: used))
    }

    /// Cents, kept the bookkeeper's way: credit you hold is negative. This month's use may only be
    /// booked when the month closes, so take it off unless the list already has it.
    static func xai(_ json: [String: Any]?, preview: [String: Any]) -> Outcome {
        func cents(_ any: Any?) -> Double? { ModelsJSON.double((any as? [String: Any])?["val"]) }
        guard let total = cents(json?["total"]) else { return .failed(.unexpected) }
        var left = -total / 100
        if let cycle = preview["billingCycle"] as? [String: Any], let year = ModelsJSON.double(cycle["year"]), let month = ModelsJSON.double(cycle["month"]),
           let used = cents((preview["coreInvoice"] as? [String: Any])?["prepaidCreditsUsed"]) {
            let booked = (json?["changes"] as? [[String: Any]] ?? []).contains {
                $0["changeOrigin"] as? String == "SPEND" && ModelsJSON.double($0["spendBpKeyYear"]) == year && ModelsJSON.double($0["spendBpKeyMonth"]) == month
            }
            if !booked { left -= abs(used) / 100 }
        }
        return .balance(Balance(dollars: left))
    }

    static func runpod(_ json: [String: Any]?, limits: [String: Any]?) -> Outcome {
        guard let left = ModelsJSON.double(json?["balanceAmount"]) else { return .failed(.unexpected) }
        return .balance(Balance(dollars: left, hourly: ModelsJSON.double((limits?["spendRate"] as? [String: Any])?["current"]),
                                invoiced: json?["billingMode"] as? String == "POSTPAID"))
    }

    static func huggingFace(_ json: [String: Any]?) -> Outcome {
        guard let left = ModelsJSON.double(json?["balanceUsd"]) else { return .failed(.unexpected) }
        return .balance(Balance(dollars: left, invoiced: json?["billingMode"] as? String == "postpaid"))
    }

    // MARK: What to say

    /// The balance that runs out first, then the smallest one.
    var tightest: Row? {
        rows.filter { $0.dollars != nil && !$0.invoiced }.min {
            ($0.daysLeft ?? .infinity, $0.dollars ?? 0) < ($1.daysLeft ?? .infinity, $1.dollars ?? 0)
        } ?? rows.first { $0.dollars != nil }
    }

    /// "about 9 days left", or why that can't be said.
    func outlook(_ row: Row) -> String {
        if row.invoiced { return "billed monthly" }
        if let dollars = row.dollars, dollars <= 0 { return "used up" }
        if let days = row.daysLeft {
            if days < 1 { return "less than a day left" }
            if days > 365 { return "over a year left" }
            return days < 2 ? "about a day left" : "about \(Int(days)) days left"
        }
        return row.perDay == nil ? "learning your pace" : "not being spent"
    }

    override func glance(at now: Date) -> Glance {
        if rows.isEmpty { return Glance(value: "", caption: loaded ? "add an API key" : "checking", art: .symbol("banknote")) }
        guard let row = tightest, let dollars = row.dollars else { return Glance(value: "", caption: "couldn't check", art: .symbol("banknote")) }
        let low = row.low(under: limit)
        let stale = row.problem != nil ? row.at.map { "\(DateText.short($0, from: now)) old" } : nil
        return Glance(value: Self.money(dollars), caption: stale ?? (rows.count > 1 ? row.provider.title + (low ? " is low" : "") : outlook(row)), alert: low)
    }

    static func money(_ v: Double) -> String { v < 0 ? "-" + Format.money(-v) : Format.money(v) }

    override func loadSample() {
        let now = Date()
        rows = [Row(provider: .openRouter, dollars: 42.18, perDay: 4.4, at: now), Row(provider: .xai, dollars: 18.5, perDay: 0.6, at: now),
                Row(provider: .runpod, dollars: 96.02, perDay: 3.1, at: now)]
        loaded = true
    }
}

struct CreditsLeftWidget: FeatureWidget {
    static let shared = CreditsLeftStore.shared
    static let sample = CreditsLeftStore.sample
    static var options: AnyView? { AnyView(CreditsLeftOptions(store: shared)) }
    @ObservedObject var store: CreditsLeftStore

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Credits Left", "banknote")
            if store.rows.isEmpty, store.loaded {
                SetupHint("Add a key to see your prepaid balance.", button: "Add a key") { ModelsKeys.openAccounts() }
            } else if store.rows.isEmpty {
                SetupHint("Checking")
            } else if store.rows.count == 1, store.rows[0].dollars == nil, let problem = store.rows[0].problem, problem.needsYou {
                SetupHint(problem.sentence(store.rows[0].provider.title), button: "Open Accounts") { ModelsKeys.openAccounts() }
            } else if store.rows.count == 1 {
                single(store.rows[0])
            } else {
                list
            }
        }
    }

    private func single(_ r: CreditsLeftStore.Row) -> some View {
        Button { open(r) } label: {
            VStack(alignment: .leading, spacing: 3) {
                Spacer(minLength: 0)
                if let dollars = r.dollars {
                    Text(CreditsLeftStore.money(dollars)).font(G.number(30)).foregroundStyle(r.low(under: store.limit) ? G.alert : G.primary)
                        .lineLimit(1).minimumScaleFactor(0.6)
                }
                Text(r.provider.title).font(G.bodyStrong)
                Text(line(r)).font(G.caption).foregroundStyle(G.secondary).lineLimit(3).fixedSize(horizontal: false, vertical: true)
                Spacer(minLength: 0)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(r.problem?.sentence(r.provider.title) ?? "Open \(r.provider.title) billing")
    }

    private var list: some View {
        VStack(alignment: .leading, spacing: 0) {
            Spacer(minLength: 5)
            ForEach(store.rows) { r in
                WidgetRow(r.provider.title, value: r.dollars.map(CreditsLeftStore.money) ?? r.problem?.short ?? "",
                          alert: r.low(under: store.limit) || (r.dollars == nil && r.problem?.needsYou == true)) { open(r) }
                    .help(r.problem?.sentence(r.provider.title) ?? "\(r.provider.title): \(store.outlook(r))")
            }
            Spacer(minLength: 2)
            Text(footer).font(G.caption).foregroundStyle(G.secondary).lineLimit(2).fixedSize(horizontal: false, vertical: true)
                .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    private var footer: String {
        if let r = store.rows.first(where: { $0.problem != nil && $0.dollars != nil }), let at = r.at { return "\(r.provider.title) is from \(DateText.short(at)) ago" }
        guard let r = store.tightest else { return "Couldn't check any balance" }
        return "\(r.provider.title): \(store.outlook(r))"
    }

    private func line(_ r: CreditsLeftStore.Row) -> String {
        guard let problem = r.problem else { return store.outlook(r) }
        if r.dollars != nil, let at = r.at { return "From \(DateText.short(at)) ago, \(problem.short)" }
        return problem.sentence(r.provider.title)
    }

    private func open(_ r: CreditsLeftStore.Row) {
        if r.problem?.needsYou == true { ModelsKeys.openAccounts() } else { OpenIn.url(r.provider.page) }
    }
}

private struct CreditsLeftOptions: View {
    @ObservedObject var store: CreditsLeftStore

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Picker("Light up under", selection: Binding(get: { store.limit }, set: { store.setLimit($0) })) {
                ForEach([1.0, 2, 5, 10, 20, 50, 100], id: \.self) { Text(String(format: "$%.0f", $0)).tag($0) }
            }
            Text("It also lights up when less than 3 days are left. Your pace is learned on this Mac from how the balance moves, and needs about half a day of readings.")
                .font(.system(size: 11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        }
        .onAppear { store.restore() }
    }
}
