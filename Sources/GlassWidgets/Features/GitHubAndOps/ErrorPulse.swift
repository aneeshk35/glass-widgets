import SwiftUI

final class ErrorPulseStore: OpsStore {
    static let shared = ErrorPulseStore(.errorPulse)
    static let sample = ErrorPulseStore(.errorPulse, sample: true)

    enum Trend: Int { case rising, new, back, steady }

    struct Issue: Identifiable, Equatable {
        var id: String
        var title: String
        var culprit: String?
        var project: String
        var url: String
        var trend: Trend
        /// Both in the last 24 hours.
        var events: Int
        var users: Int
        /// Events per hour, oldest first.
        var hours: [Double]
        var lastSeen: Date
    }

    @Published private(set) var issues: [Issue] = []
    /// There were more than Sentry sends at once.
    @Published private(set) var capped = false
    /// Sentry has no issue of any age for this token, so "no errors" may only mean it can't see the projects.
    @Published private(set) var blank = false
    private var account: [String: String]?

    override var usualPace: TimeInterval { 300 }
    override func activeChanged(_ active: Bool) { followKeys() }

    // MARK: Reading

    override func refresh() async {
        guard let saved = Secrets.shared.values(.sentry), let key = saved["key"], let org = saved["org"] else {
            forget(nil)
            return fail(await Self.isLocked(.sentry) ? OpsProblem(.locked, "Sentry") : OpsProblem(.needsKey, "Sentry", "Add a Sentry token and your organization to see new and rising errors."))
        }
        if saved != account { forget(saved) }
        guard let server = Secrets.server(saved["host"], fallback: "sentry.io") else {
            return fail(OpsProblem(.badKey, "Sentry", "The Sentry server in Accounts can't be used. Enter its address, like sentry.example.com."))
        }

        // The busiest and the newest, so a new error with few events isn't lost behind loud old ones.
        var found: [String: Issue] = [:], full = false
        for (query, sort) in [("is:unresolved", "freq"), ("is:unresolved firstSeen:-24h", "new")] {
            switch await Self.get(server: server, org: org, key: key, query: query, sort: sort) {
            case .failure(let p): return fail(p)
            case .success(let list):
                guard let parsed = Self.parse(list, now: Date()) else { return fail(OpsProblem(.failed, "Sentry")) }
                for i in parsed { found[i.id] = i }
                full = full || parsed.count >= Self.page
            }
        }
        var empty = false
        if found.isEmpty {
            // Sentry sends the same empty list when the token sees no projects, so look for any issue at all.
            switch await Self.get(server: server, org: org, key: key, query: "", sort: "date", period: "90d", limit: 1) {
            case .failure(let p): return fail(p)
            case .success(let list): empty = (list as? [Any])?.isEmpty != false
            }
        }
        let list = Self.ranked(Array(found.values)), more = full, none = empty
        publish {
            if self.issues != list { self.issues = list }
            if self.capped != more { self.capped = more }
            if self.blank != none { self.blank = none }
            self.succeed()
        }
    }

    private func forget(_ new: [String: String]?) {
        guard account != new || new == nil else { return }
        account = new
        publish {
            if !self.issues.isEmpty { self.issues = [] }
            if self.checkedAt != nil { self.checkedAt = nil }
        }
    }

    private static let page = 100

    /// `server` is "https://host:port".
    static func address(server: String, org: String, query: String, sort: String, period: String = "24h", limit: Int = page) -> URL? {
        // An organization slug is letters, numbers and dashes; anything else would change the address.
        let slug = org.lowercased()
        guard !slug.isEmpty, slug.allSatisfy({ $0.isASCII && ($0.isLetter || $0.isNumber || $0 == "-" || $0 == "_") }),
              var parts = URLComponents(string: server) else { return nil }
        parts.path = "/api/0/organizations/\(slug)/issues/"
        // -1 is every project the token can open. Without it Sentry only looks at teams the person is on.
        parts.queryItems = [URLQueryItem(name: "query", value: query), URLQueryItem(name: "project", value: "-1"), URLQueryItem(name: "statsPeriod", value: period),
                            URLQueryItem(name: "groupStatsPeriod", value: "24h"), URLQueryItem(name: "sort", value: sort),
                            URLQueryItem(name: "limit", value: "\(limit)"), URLQueryItem(name: "collapse", value: "filtered")]
        return parts.url
    }

    /// "sentry.example.com:9000"
    private static func place(_ url: URL) -> String { (url.host ?? "") + (url.port.map { ":\($0)" } ?? "") }

    private static func get(server: String, org: String, key: String, query: String, sort: String, period: String = "24h", limit: Int = page) async -> Result<Any?, OpsProblem> {
        guard let url = address(server: server, org: org, query: query, sort: sort, period: period, limit: limit) else {
            return .failure(OpsProblem(.badKey, "Sentry", "The Sentry organization should be its short name from the web address, like my-team."))
        }
        let host = place(url)
        guard let r = await Net.send(url, headers: ["Authorization": "Bearer \(key)"], timeout: 30) else {
            return .failure(OpsProblem(.offline, "Sentry", "Can't reach \(host). It will try again by itself."))
        }
        if let p = problem(r, host: host) { return .failure(p) }
        return .success(r.json)
    }

    static func problem(_ r: Net.Reply, host: String) -> OpsProblem? {
        switch r.status {
        case 200..<300: return nil
        // Keys aren't sent along to another address, so say which one it wants.
        case 300..<400:
            guard let other = r.headers["location"].flatMap(URL.init(string:)).map(place), !other.isEmpty, other != host else { return OpsProblem(.failed, "Sentry") }
            return OpsProblem(.badKey, "Sentry", "Your Sentry lives at \(other). Enter that as the server in Accounts.")
        case 401: return OpsProblem(.badKey, "Sentry")
        case 403: return OpsProblem(.badKey, "Sentry", "This Sentry token can't read issues there. It needs the event:read scope.")
        case 404: return OpsProblem(.badKey, "Sentry", "\(host) has no organization by that name for this token. Check it in Accounts.")
        case 429:
            let reset = DateText.parse(r.headers["x-sentry-rate-limit-reset"].flatMap(Double.init).map { NSNumber(value: $0) })
            return OpsProblem(.limited, "Sentry", until: reset.flatMap { $0 > Date() ? $0 : nil })
        case 500...: return OpsProblem(.failed, "Sentry", "Sentry is having trouble. It will try again by itself.")
        default: return OpsProblem(.failed, "Sentry")
        }
    }

    // MARK: Parsing

    static func parse(_ json: Any?, now: Date) -> [Issue]? {
        guard let list = json as? [[String: Any]] else { return nil }
        return list.compactMap { i in
            guard let id = i["id"] as? String, let title = OpsText.string(i["title"]) else { return nil }
            let stats = i["stats"] as? [String: Any]
            let points = stats?["24h"] as? [[Any]] ?? stats?.values.first as? [[Any]] ?? []
            let hours = points.compactMap { $0.count > 1 ? ($0[1] as? NSNumber)?.doubleValue : nil }
            let project = i["project"] as? [String: Any]
            // With a time range, "firstSeen" itself means the first event in that range, which would make
            // every issue look new. Only the lifetime one is the real first time.
            let firstSeen = DateText.parse((i["lifetime"] as? [String: Any])?["firstSeen"])
            return Issue(id: id, title: title, culprit: OpsText.string(i["culprit"]),
                         project: OpsText.string(project?["slug"]) ?? OpsText.string(project?["name"]) ?? "",
                         url: i["permalink"] as? String ?? "",
                         trend: trend(substatus: i["substatus"] as? String, firstSeen: firstSeen, hours: hours, now: now),
                         events: OpsText.int(i["count"]) ?? Int(hours.reduce(0, +)), users: OpsText.int(i["userCount"]) ?? 0,
                         hours: hours, lastSeen: DateText.parse(i["lastSeen"]) ?? .distantPast)
        }
    }

    static func trend(substatus: String?, firstSeen: Date?, hours: [Double], now: Date) -> Trend {
        if substatus == "escalating" { return .rising }
        // Twice the day's usual rate over the last three hours, with enough events to mean something.
        if hours.count >= 12 {
            let recent = hours.suffix(3).reduce(0, +) / 3, before = hours.dropLast(3).reduce(0, +) / Double(hours.count - 3)
            // A first burst is "new", not "rising".
            if recent * 3 >= 10, before > 0, recent >= before * 2 { return .rising }
        }
        if let firstSeen, now.timeIntervalSince(firstSeen) < 86_400 { return .new }
        return substatus == "regressed" ? .back : .steady
    }

    static func ranked(_ list: [Issue]) -> [Issue] {
        list.sorted { ($0.trend.rawValue, $1.events, $1.users, $0.id) < ($1.trend.rawValue, $0.events, $0.users, $1.id) }
    }

    // MARK: Showing

    func count(_ t: Trend) -> Int { issues.filter { $0.trend == t }.count }
    var events: Int { issues.reduce(0) { $0 + $1.events } }

    /// Events per hour across every issue.
    var pulse: [Double] {
        let n = issues.map(\.hours.count).max() ?? 0
        return (0..<n).map { i in issues.reduce(0) { sum, issue in
            let j = i - (n - issue.hours.count)
            return j >= 0 ? sum + issue.hours[j] : sum
        } }
    }

    override func loadSample() {
        let now = Date()
        checkedAt = now
        func issue(_ id: String, _ title: String, _ project: String, _ trend: Trend, _ users: Int, _ hours: [Double]) -> Issue {
            Issue(id: id, title: title, culprit: nil, project: project, url: "", trend: trend, events: Int(hours.reduce(0, +)), users: users,
                  hours: hours, lastSeen: now - 240)
        }
        issues = [
            issue("1", "TimeoutError: payment provider took too long", "api", .rising, 214, [4, 6, 5, 3, 2, 2, 1, 2, 4, 5, 6, 8, 7, 9, 8, 10, 9, 12, 14, 19, 31, 52, 78, 96]),
            issue("2", "TypeError: undefined is not a function", "web", .new, 38, [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 3, 9, 12, 8, 6, 7, 5, 4, 6, 5]),
            issue("3", "KeyError: 'shipping_address'", "worker", .back, 9, [0, 1, 0, 0, 2, 0, 0, 0, 1, 0, 0, 3, 1, 0, 0, 2, 0, 1, 0, 4, 2, 1, 0, 2]),
            issue("4", "ConnectionResetError in image resizer", "worker", .steady, 61, [6, 5, 7, 6, 4, 3, 3, 2, 4, 6, 8, 7, 9, 8, 7, 6, 8, 9, 7, 6, 5, 6, 7, 6]),
        ]
    }

    override func glance(at now: Date) -> Glance {
        if let g = placeholder() { return g }
        if issues.isEmpty, blank { return aged(Glance(value: "", caption: "no issues found", art: .symbol("questionmark")), at: now) }
        guard !issues.isEmpty else { return aged(Glance(value: "", caption: "no errors today", art: .symbol("checkmark")), at: now) }
        let rising = count(.rising), new = count(.new), back = count(.back)
        let caption = rising > 0 ? "errors, \(rising) rising" : new > 0 ? "errors, \(new) new" : back > 0 ? "errors, \(back) back" : "errors in a day"
        return aged(Glance(value: Format.compact(events) + (capped ? "+" : ""), caption: caption, art: .line(pulse), alert: rising > 0 || new > 0), at: now)
    }
}

struct ErrorPulseWidget: FeatureWidget {
    static let shared = ErrorPulseStore.shared
    static let sample = ErrorPulseStore.sample
    @ObservedObject var store: ErrorPulseStore

    var body: some View {
        TimelineView(.periodic(from: .now, by: 60)) { context in
            VStack(alignment: .leading, spacing: 0) {
                OpsHeader(title: "Error Pulse", symbol: "waveform.path.ecg", note: note, alert: store.count(.rising) + store.count(.new) > 0,
                          problem: store.problem, checkedAt: store.checkedAt, now: context.date)
                if store.checkedAt == nil {
                    OpsHint(problem: store.problem) { store.refreshNow() }
                } else if store.issues.isEmpty, store.blank {
                    OpsCalm(symbol: "questionmark", title: "No issues found", detail: "Sentry has none from the last 90 days for this token. If you expected some, check what it can see.")
                } else if store.issues.isEmpty {
                    OpsCalm(symbol: "checkmark", title: "No errors in 24 hours", detail: "Nothing unresolved happened in any project this token can see.")
                } else {
                    HStack(spacing: 0) {
                        Text(more).font(G.caption)
                        Spacer(minLength: 4)
                        Text("Events").font(G.caption).frame(width: 46, alignment: .trailing)
                        Text("Users").font(G.caption).frame(width: 35, alignment: .trailing)
                    }
                    .foregroundStyle(G.tertiary).lineLimit(1).frame(height: 14).padding(.top, 7).padding(.bottom, 3)
                    ForEach(store.issues.prefix(4)) { row($0) }
                    Spacer(minLength: 0)
                }
            }
        }
    }

    private var note: String {
        [(store.count(.rising), "rising"), (store.count(.new), "new"), (store.count(.back), "back")]
            .filter { $0.0 > 0 }.map { "\($0.0) \($0.1)" }.joined(separator: ", ")
    }

    private var more: String {
        let n = store.issues.count
        return store.capped ? "Last 24 hours, over \(n - 1) issues" : n > 4 ? "Last 24 hours, +\(n - 4) more" : "Last 24 hours"
    }

    private func row(_ i: ErrorPulseStore.Issue) -> some View {
        Button { OpenIn.url(URL(string: i.url)) } label: {
            HStack(spacing: 7) {
                switch i.trend {
                case .rising: OpsMark(symbol: "arrow.up.right", alert: true)
                case .new: OpsMark(symbol: "plus", alert: true)
                case .back: OpsMark(symbol: "arrow.uturn.left")
                case .steady: OpsMark(symbol: "minus")
                }
                Text(i.title).font(i.trend == .steady ? G.body : G.bodyStrong).lineLimit(1)
                    .frame(maxWidth: .infinity, alignment: .leading)
                SparkLine(values: i.hours, lineWidth: 1.2).frame(width: 40, height: 13)
                HStack(spacing: 0) {
                    Text(Format.compact(i.events)).frame(width: 30, alignment: .trailing)
                    Text(Format.compact(i.users)).frame(width: 35, alignment: .trailing)
                }
                .font(G.number(10.5, weight: .medium)).foregroundStyle(G.secondary).lineLimit(1)
            }
            .frame(height: 20)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help("\(i.project): \(i.title)\n\(word(i.trend)). \(i.events) events and \(i.users) users in 24 hours, last seen \(DateText.short(i.lastSeen)) ago"
              .replacingOccurrences(of: "last seen now ago", with: "last seen just now"))
    }

    private func word(_ t: ErrorPulseStore.Trend) -> String {
        switch t {
        case .rising: return "Rising"
        case .new: return "New in the last 24 hours"
        case .back: return "Came back after being resolved"
        case .steady: return "Steady"
        }
    }
}
