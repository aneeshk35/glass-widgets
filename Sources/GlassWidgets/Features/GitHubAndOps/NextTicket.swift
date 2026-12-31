import SwiftUI

final class NextTicketStore: OpsStore {
    static let shared = NextTicketStore(.nextTicket)
    static let sample = NextTicketStore(.nextTicket, sample: true)

    enum Priority: Int { case low, none, medium, high, urgent }

    struct Ticket: Identifiable, Equatable {
        var id: String
        /// "#123" or "ENG-42".
        var number: String
        var title: String
        /// The repository or Linear team.
        var place: String
        var url: String
        var branch: String
        var priority: Priority
        /// A calendar day, at midnight here.
        var due: Date?
        var updated: Date
        var started = false
        var blocked = false
        var backlog = false
        /// A pull request that closes it is already open.
        var hasPR = false
    }

    @Published private(set) var tickets: [Ticket] = []
    /// How many are open in all, which can be more than were fetched.
    @Published private(set) var total = 0
    /// Linear has more than it sent, and doesn't say how many.
    @Published private(set) var more = false
    /// One of the two sources that didn't answer while the other did.
    @Published private(set) var missing: OpsProblem?
    /// GitHub left something out, usually because an organization wants a fresh sign-in.
    @Published private(set) var partial = false
    // Only touched by `refresh`: the last good answer of each source.
    private var github: (tickets: [Ticket], total: Int, partial: Bool)?
    private var linear: (tickets: [Ticket], total: Int, more: Bool)?
    private var linearKey: String?

    override var usualPace: TimeInterval { 300 }
    override func activeChanged(_ active: Bool) { followKeys() }

    // MARK: Reading

    private static let githubQuery = """
        query($q: String!) {
          search(type: ISSUE, query: $q, first: 60) {
            issueCount
            nodes { ... on Issue {
              id number title url updatedAt
              repository { nameWithOwner }
              labels(first: 20) { nodes { name } }
              milestone { dueOn }
              closedByPullRequestsReferences(first: 1, includeClosedPrs: false) { totalCount }
            } }
          }
        }
        """

    private static let linearQuery = """
        query { viewer { assignedIssues(first: 60, orderBy: updatedAt,
          filter: { state: { type: { nin: ["completed", "canceled", "duplicate"] } } }) {
            pageInfo { hasNextPage }
            nodes { id identifier title url branchName priority dueDate updatedAt
              state { type } team { name } projectMilestone { targetDate } labels(first: 20) { nodes { name } } }
        } } }
        """

    override func refresh() async {
        let key = Secrets.shared.values(.linear)?["key"]
        if key != linearKey {
            linear = nil; linearKey = key
            // Never keep one account's issues on screen under another key.
            publish { self.tickets.removeAll { !$0.number.hasPrefix("#") } }
        }

        var githubProblem: OpsProblem?, linearProblem: OpsProblem?
        switch await Self.readGitHub() {
        case .success(let found): github = found
        case .failure(let p):
            githubProblem = p
            // Someone who only uses Linear shouldn't be told about gh forever, but signed-out issues are out of reach.
            if p.kind == .noTool { github = nil }
        }
        if let key {
            switch await Self.readLinear(key) {
            case .success(let found): linear = found
            case .failure(let p): linearProblem = p
            }
        } else if await Self.isLocked(.linear) {
            linearProblem = OpsProblem(.locked, "Linear")
        }
        // Both down, or the only one: keep what's on screen, with its age.
        if let githubProblem, key == nil || linearProblem != nil { return fail(githubProblem.kind == .noTool ? linearProblem ?? githubProblem : githubProblem) }
        let all = Self.ranked((github?.tickets ?? []) + (linear?.tickets ?? []), now: Date())
        let count = (github?.total ?? 0) + (linear?.total ?? 0)
        let more = linear?.more ?? false, partial = github?.partial ?? false
        let left = githubProblem?.kind == .noTool ? linearProblem : githubProblem ?? linearProblem
        publish {
            if self.tickets != all { self.tickets = all }
            if self.total != count { self.total = count }
            if self.more != more { self.more = more }
            if self.missing != left { self.missing = left }
            if self.partial != partial { self.partial = partial }
            self.succeed(pace: left == nil ? nil : 120)
        }
    }

    private static func readGitHub() async -> Result<([Ticket], Int, Bool), OpsProblem> {
        if case .failure(let p) = await GitHubOps.shared.viewer() { return .failure(p) }
        switch await GitHubOps.graphql(githubQuery, ["q": "is:issue is:open archived:false assignee:@me sort:updated-desc"]) {
        case .failure(let p): return .failure(p)
        case .success(let r): return parseGitHub(r.data).map { .success(($0.0, $0.1, r.partial)) } ?? .failure(OpsProblem(.failed, "GitHub"))
        }
    }

    static func parseGitHub(_ data: [String: Any]) -> ([Ticket], Int)? {
        guard let search = data["search"] as? [String: Any], let nodes = search["nodes"] as? [Any] else { return nil }
        let found = nodes.compactMap { any -> Ticket? in
            guard let n = any as? [String: Any], let id = n["id"] as? String, let number = OpsText.int(n["number"]),
                  let title = n["title"] as? String, let url = n["url"] as? String else { return nil }
            let labels = Self.labels(n), repo = (n["repository"] as? [String: Any])?["nameWithOwner"] as? String ?? ""
            return Ticket(id: id, number: "#\(number)", title: title, place: OpsText.repo(repo), url: url, branch: branch(number, title),
                          priority: priority(labels), due: day((n["milestone"] as? [String: Any])?["dueOn"]),
                          updated: DateText.parse(n["updatedAt"]) ?? .distantPast, blocked: blocked(labels),
                          hasPR: (OpsText.int((n["closedByPullRequestsReferences"] as? [String: Any])?["totalCount"]) ?? 0) > 0)
        }
        return (found, max(OpsText.int(search["issueCount"]) ?? 0, found.count))
    }

    private static func readLinear(_ key: String) async -> Result<([Ticket], Int, Bool), OpsProblem> {
        // A personal key goes in as it is, without "Bearer".
        guard let r = await Net.send(URL(string: "https://api.linear.app/graphql")!, method: "POST", headers: ["Authorization": key],
                                     body: ["query": linearQuery]) else { return .failure(OpsProblem(.offline, "Linear")) }
        if let p = linearProblem(r) { return .failure(p) }
        return parseLinear(r.object).map { .success($0) } ?? .failure(OpsProblem(.failed, "Linear"))
    }

    static func linearProblem(_ r: Net.Reply) -> OpsProblem? {
        let codes = (r.object?["errors"] as? [[String: Any]] ?? []).compactMap { ($0["extensions"] as? [String: Any])?["code"] as? String }
        if r.status == 429 || codes.contains("RATELIMITED") {
            let wait = r.headers["retry-after"].flatMap(Double.init)
            return OpsProblem(.limited, "Linear", until: wait.map { Date().addingTimeInterval($0) })
        }
        if r.status == 401 || r.status == 403 || codes.contains("AUTHENTICATION_ERROR") { return OpsProblem(.badKey, "Linear") }
        return r.ok && codes.isEmpty ? nil : OpsProblem(.failed, "Linear")
    }

    static func parseLinear(_ root: [String: Any]?) -> ([Ticket], Int, Bool)? {
        guard let viewer = (root?["data"] as? [String: Any])?["viewer"] as? [String: Any],
              let list = viewer["assignedIssues"] as? [String: Any], let nodes = list["nodes"] as? [[String: Any]] else { return nil }
        let found = nodes.compactMap { n -> Ticket? in
            guard let id = n["id"] as? String, let number = n["identifier"] as? String, let title = n["title"] as? String,
                  let url = n["url"] as? String else { return nil }
            // Linear counts 1 as urgent and 4 as low, with 0 for "no priority".
            let priority: Priority = [1: .urgent, 2: .high, 3: .medium, 4: .low][OpsText.int(n["priority"]) ?? 0] ?? .none
            let state = (n["state"] as? [String: Any])?["type"] as? String
            let due = day(n["dueDate"]) ?? day((n["projectMilestone"] as? [String: Any])?["targetDate"])
            return Ticket(id: id, number: number, title: title, place: (n["team"] as? [String: Any])?["name"] as? String ?? "Linear", url: url,
                          branch: OpsText.string(n["branchName"]) ?? slug(number + " " + title), priority: priority, due: due,
                          updated: DateText.parse(n["updatedAt"]) ?? .distantPast, started: state == "started",
                          blocked: blocked(Self.labels(n)), backlog: state == "backlog" || state == "triage")
        }
        return (found, found.count, ((list["pageInfo"] as? [String: Any])?["hasNextPage"] as? Bool) == true)
    }

    private static func labels(_ node: [String: Any]) -> [String] {
        ((node["labels"] as? [String: Any])?["nodes"] as? [[String: Any]] ?? []).compactMap { $0["name"] as? String }
    }

    // MARK: Ranking

    /// Reads the usual ways teams write a priority: "P1", "priority: high", "prio/2", "critical", "urgent".
    static func priority(_ labels: [String]) -> Priority {
        var best: Priority?
        for label in labels {
            let words = label.lowercased().split { !$0.isLetter && !$0.isNumber }.map(String.init)
            let named = words.contains { ["priority", "prio", "severity", "sev"].contains($0) }
            var found: Priority?
            for w in words {
                switch w {
                case "p0", "sev0", "urgent", "critical", "blocker", "asap": found = .urgent
                case "p1", "sev1": found = .high
                case "p2", "sev2": found = .medium
                case "p3", "p4", "sev3", "sev4": found = .low
                // Too common in other labels ("high contrast") to count by themselves unless they're the whole label.
                case "high", "major", "important": if named || words.count == 1 { found = .high }
                case "medium", "normal", "moderate": if named || words.count == 1 { found = .medium }
                case "low", "minor", "trivial": if named || words.count == 1 { found = .low }
                case "0": if named { found = .urgent }
                case "1": if named { found = .high }
                case "2": if named { found = .medium }
                case "3", "4": if named { found = .low }
                default: break
                }
            }
            if let found, found.rawValue > (best?.rawValue ?? -1) { best = found }
        }
        return best ?? .none
    }

    static func blocked(_ labels: [String]) -> Bool {
        labels.contains { ["blocked", "on hold", "on-hold", "waiting", "status: blocked", "status/blocked"].contains($0.lowercased()) }
    }

    static func score(_ t: Ticket, now: Date) -> Int {
        var s = [Priority.urgent: 100, .high: 60, .medium: 30, .none: 20, .low: 0][t.priority] ?? 0
        if let days = t.due.map({ days(until: $0, now: now) }) {
            s += days < 0 ? 60 : days <= 2 ? 45 : days <= 7 ? 25 : days <= 14 ? 10 : 0
        }
        let age = now.timeIntervalSince(t.updated) / 86_400
        s += age < 3 ? 8 : age < 14 ? 4 : 0
        if t.started { s += 15 }
        if t.backlog { s -= 15 }
        if t.hasPR { s -= 25 }
        if t.blocked { s -= 80 }
        return s
    }

    static func ranked(_ tickets: [Ticket], now: Date) -> [Ticket] {
        tickets.map { ($0, score($0, now: now)) }.sorted { ($0.1, $0.0.updated, $1.0.id) > ($1.1, $1.0.updated, $0.0.id) }.map(\.0)
    }

    /// The calendar day a due date names, as midnight here. Both services send a day, not a moment.
    static func day(_ any: Any?) -> Date? {
        guard let s = any as? String, s.count >= 10 else { return nil }
        let parts = s.prefix(10).split(separator: "-").compactMap { Int($0) }
        guard parts.count == 3 else { return nil }
        return Calendar.current.date(from: DateComponents(year: parts[0], month: parts[1], day: parts[2]))
    }

    static func days(until due: Date, now: Date) -> Int {
        let c = Calendar.current
        return c.dateComponents([.day], from: c.startOfDay(for: now), to: c.startOfDay(for: due)).day ?? 0
    }

    static func dueText(_ due: Date, now: Date) -> String {
        switch days(until: due, now: now) {
        case ..<0: return "\(-days(until: due, now: now))d overdue"
        case 0: return "due today"
        case 1: return "due tomorrow"
        case let n where n <= 14: return "due in \(n)d"
        default: return "due \(due.formatted(.dateTime.month(.abbreviated).day()))"
        }
    }

    /// The name GitHub itself suggests: "123-fix-the-login-page".
    static func branch(_ number: Int, _ title: String) -> String { slug("\(number) \(title)") }

    static func slug(_ s: String) -> String {
        let plain = s.folding(options: [.diacriticInsensitive, .caseInsensitive], locale: Locale(identifier: "en_US")).lowercased()
        var out = ""
        for word in plain.split(whereSeparator: { !($0.isASCII && ($0.isLetter || $0.isNumber)) }) {
            if !out.isEmpty, out.count + word.count + 1 > 60 { break }
            out += (out.isEmpty ? "" : "-") + word.prefix(60)
        }
        return out
    }

    // MARK: Showing

    /// Why it ranks where it does, in a few words.
    static func reasons(_ t: Ticket, now: Date) -> [String] {
        var r: [String] = []
        switch t.priority {
        case .urgent: r.append("urgent")
        case .high: r.append("high priority")
        default: break
        }
        if let due = t.due { r.append(dueText(due, now: now)) }
        if t.blocked { r.append("blocked") }
        else if t.hasPR { r.append("PR open") }
        else if t.started { r.append("in progress") }
        return r
    }

    static func pressing(_ t: Ticket, now: Date) -> Bool {
        !t.blocked && (t.priority == .urgent || t.due.map { days(until: $0, now: now) <= 0 } ?? false)
    }

    override func loadSample() {
        let now = Date(), today = Calendar.current.startOfDay(for: now)
        checkedAt = now
        total = 7
        func ticket(_ number: String, _ title: String, _ place: String, _ p: Priority, due: Int? = nil, started: Bool = false) -> Ticket {
            Ticket(id: number, number: number, title: title, place: place, url: "", branch: Self.slug(number + " " + title), priority: p,
                   due: due.flatMap { Calendar.current.date(byAdding: .day, value: $0, to: today) }, updated: now - 7_200, started: started)
        }
        tickets = [
            ticket("#318", "Checkout fails when the cart holds a gift card", "web", .high, due: 2),
            ticket("ENG-42", "Rate limit the public search endpoint", "Platform", .medium, due: 5, started: true),
            ticket("#291", "Show the tax line on receipts", "billing", .none, due: 9),
            ticket("#305", "Sort saved carts by date", "web", .none),
        ]
    }

    /// The simple look without a ticket.
    static func empty(_ missing: OpsProblem?, partial: Bool) -> Glance {
        if let missing { return Glance(value: "", caption: "\(missing.service) unchecked", art: .symbol("questionmark")) }
        return Glance(value: "", caption: partial ? "none seen, some hidden" : "nothing assigned", art: .symbol(partial ? "questionmark" : "checkmark"))
    }

    override func glance(at now: Date) -> Glance {
        if let g = placeholder() { return g }
        guard let t = tickets.first else {
            return aged(Self.empty(missing, partial: partial), at: now)
        }
        let why = Self.reasons(t, now: now).prefix(2).joined(separator: ", ")
        return aged(Glance(value: t.number, caption: why.isEmpty ? (total == 1 ? "your only issue" : "first of \(total)") : why,
                           alert: Self.pressing(t, now: now)), at: now)
    }
}

struct NextTicketWidget: FeatureWidget {
    static let shared = NextTicketStore.shared
    static let sample = NextTicketStore.sample
    @ObservedObject var store: NextTicketStore

    var body: some View {
        TimelineView(.periodic(from: .now, by: 60)) { context in
            VStack(alignment: .leading, spacing: 0) {
                OpsHeader(title: "Next Ticket", symbol: "ticket", note: note, alert: store.missing?.needsYou == true,
                          problem: store.problem, checkedAt: store.checkedAt, now: context.date)
                    .help(store.missing?.text ?? "")
                if store.checkedAt == nil {
                    OpsHint(problem: store.problem) { store.refreshNow() }
                } else if let top = store.tickets.first {
                    first(top, now: context.date)
                    Spacer(minLength: 4)
                    ForEach(store.tickets.dropFirst().prefix(3)) { row($0, now: context.date) }
                } else if let missing = store.missing {
                    OpsHint(problem: missing) { store.refreshNow() }
                } else {
                    OpsCalm(symbol: "checkmark", title: "Nothing assigned to you",
                            detail: store.partial ? "But GitHub hid some issues. An organization may want you to sign in again."
                                : "New issues show up here when someone assigns them.")
                }
            }
        }
    }

    private var note: String {
        if let missing = store.missing { return "\(missing.service): \(missing.short.lowercased())" }
        if store.partial { return "Some are hidden" }
        return store.total > 1 ? "\(store.total)\(store.more ? "+" : "") open" : ""
    }

    private func first(_ t: NextTicketStore.Ticket, now: Date) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Button { OpenIn.url(URL(string: t.url)) } label: {
                Text(t.title).font(.system(size: 14.5, weight: .semibold)).lineLimit(1).truncationMode(.tail)
                    .frame(maxWidth: .infinity, alignment: .leading).contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .help("\(t.place) \(t.number): \(t.title)")
            HStack(spacing: 6) {
                let reasons = NextTicketStore.reasons(t, now: now), lit = NextTicketStore.pressing(t, now: now)
                // The place and then the last reason give way when the line gets long.
                ViewThatFits(in: .horizontal) {
                    meta("\(t.number)  \(OpsText.clip(t.place, 16))", reasons, lit)
                    meta(t.number, reasons, lit)
                    meta(t.number, Array(reasons.prefix(2)), lit)
                    meta(t.number, Array(reasons.prefix(1)), lit)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                CopyChip("Copy branch name", text: t.branch).help(t.branch)
            }
        }
        .padding(.top, 9)
    }

    private func meta(_ place: String, _ reasons: [String], _ lit: Bool) -> some View {
        HStack(spacing: 6) {
            Text(place).foregroundStyle(G.secondary)
            Text(reasons.joined(separator: ", ")).foregroundStyle(lit ? G.alert : G.primary)
        }
        .font(G.caption).lineLimit(1)
    }

    private func row(_ t: NextTicketStore.Ticket, now: Date) -> some View {
        Button { OpenIn.url(URL(string: t.url)) } label: {
            HStack(spacing: 7) {
                Text(t.number).font(G.number(10.5, weight: .medium)).foregroundStyle(G.secondary).fixedSize()
                Text(t.title).font(G.body).lineLimit(1).frame(maxWidth: .infinity, alignment: .leading)
                Text(NextTicketStore.reasons(t, now: now).first ?? DateText.short(t.updated, from: now))
                    .font(G.caption).foregroundStyle(NextTicketStore.pressing(t, now: now) ? G.alert : G.secondary).fixedSize()
            }
            .frame(height: 20)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help("\(t.place) \(t.number): \(t.title)")
    }
}
