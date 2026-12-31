import SwiftUI

final class PullRequestsStore: OpsStore {
    static let shared = PullRequestsStore(.pullRequests)
    static let sample = PullRequestsStore(.pullRequests, sample: true)

    /// Why a pull request is on the list, most pressing first.
    enum Need: Int, CaseIterable {
        case review, failing, changes, conflict, behind, ready, unreviewed, checking

        var reason: String {
            switch self {
            case .review: return "Review"
            case .failing: return "Checks failed"
            case .changes: return "Changes asked"
            case .conflict: return "Conflict"
            case .behind: return "Behind"
            case .ready: return "Ready"
            case .unreviewed: return "Passed"
            case .checking: return "Checking"
            }
        }

        var help: String {
            switch self {
            case .review: return "Your review was requested"
            case .failing: return "Checks failed on your pull request"
            case .changes: return "A reviewer asked for changes"
            case .conflict: return "It conflicts with the branch it merges into"
            case .behind: return "Approved, but it needs the latest changes from the branch it merges into"
            case .ready: return "Approved, and every check passed"
            case .unreviewed: return "Every check passed, and nobody reviewed it yet"
            case .checking: return "GitHub is still working out whether it can merge"
            }
        }

        var symbol: String {
            switch self {
            case .review: return "eye"
            case .failing: return "xmark"
            case .changes: return "text.bubble"
            case .conflict: return "arrow.triangle.branch"
            case .behind: return "arrow.down"
            case .ready, .unreviewed: return "checkmark"
            case .checking: return "ellipsis"
            }
        }

        var alert: Bool { self == .failing || self == .changes || self == .conflict }
        var open: Bool { self != .checking }
    }

    struct Item: Identifiable, Equatable {
        var id: String
        var number: Int
        var title: String
        var repo: String
        var url: String
        var updated: Date
        var need: Need
        var head = ""
        /// Nothing tests it, so "passed" would be wrong.
        var unchecked = false
        /// MERGE, SQUASH or REBASE when it can be merged from here, else nil.
        var method: String?

        var reason: String { unchecked && need == .unreviewed ? "No checks" : need.reason }
        var help: String {
            guard unchecked else { return need.help }
            switch need {
            case .ready: return "Approved. It has no checks, so merge it on GitHub"
            case .unreviewed: return "It has no checks, and nobody reviewed it yet"
            default: return need.help
            }
        }
    }

    @Published private(set) var items: [Item] = []
    /// Review requests on GitHub, which can be more than were fetched.
    @Published private(set) var reviews = 0
    @Published private(set) var partial = false
    @Published private(set) var merging: Set<String> = []
    @Published var teamReviews = true
    private var quickLooks = 0

    override func activeChanged(_ active: Bool) { if active { restore() } }

    func restore() {
        if let saved = load("teamReviews", as: Bool.self), saved != teamReviews { teamReviews = saved }
    }

    func setTeamReviews(_ on: Bool) {
        teamReviews = on
        save(on, "teamReviews")
        refreshNow()
    }

    // MARK: Reading

    private static let fields = """
        id number title url isDraft state updatedAt headRefOid mergeable mergeStateStatus reviewDecision
        isInMergeQueue isMergeQueueEnabled autoMergeRequest { enabledAt }
        latestOpinionatedReviews(first: 20, writersOnly: true) { nodes { state } }
        commits(last: 1) { nodes { commit { statusCheckRollup { state } } } }
        repository { nameWithOwner viewerPermission viewerDefaultMergeMethod mergeCommitAllowed squashMergeAllowed rebaseMergeAllowed }
        """

    private static let listQuery = """
        query($reviews: String!, $mine: String!) {
          reviews: search(type: ISSUE, query: $reviews, first: 20) {
            issueCount
            nodes { ... on PullRequest { id number title url updatedAt headRefOid repository { nameWithOwner } } }
          }
          mine: search(type: ISSUE, query: $mine, first: 40) { nodes { ... on PullRequest { \(fields) } } }
        }
        """

    private static let oneQuery = "query($id: ID!) { node(id: $id) { ... on PullRequest { \(fields) } } }"

    override func refresh() async {
        if case .failure(let p) = await GitHubOps.shared.viewer() { return fail(p) }
        let asked = teamReviews ? "review-requested:@me" : "user-review-requested:@me"
        let result = await GitHubOps.graphql(Self.listQuery, [
            "reviews": "is:pr is:open archived:false draft:false \(asked) sort:updated-desc",
            "mine": "is:pr is:open archived:false draft:false author:@me sort:updated-desc",
        ])
        switch result {
        case .failure(let p): fail(p)
        case .success(let reply):
            guard let (found, count) = Self.parse(reply.data) else { return fail(OpsProblem(.failed, "GitHub")) }
            publish {
                if self.items != found { self.items = found }
                if self.reviews != count { self.reviews = count }
                if self.partial != reply.partial { self.partial = reply.partial }
                // GitHub works out "can it merge" only once asked, and usually has it seconds later.
                let waiting = found.contains { $0.need == .checking }
                self.quickLooks = waiting ? self.quickLooks + 1 : 0
                self.succeed(pace: waiting && self.quickLooks <= 3 ? 15 : nil)
            }
        }
    }

    /// nil when either half of the answer is missing, so half an answer never looks like "all clear".
    static func parse(_ data: [String: Any]) -> (items: [Item], reviews: Int)? {
        guard let reviews = data["reviews"] as? [String: Any], let mine = data["mine"] as? [String: Any],
              let asked = reviews["nodes"] as? [Any], let own = mine["nodes"] as? [Any] else { return nil }
        var items = asked.compactMap { item($0, need: .review) }
        items += own.compactMap { node in need(node).flatMap { item(node, need: $0) } }
        items.sort { ($0.need.rawValue, $1.updated) < ($1.need.rawValue, $0.updated) }
        return (items, max(OpsText.int(reviews["issueCount"]) ?? 0, items.filter { $0.need == .review }.count))
    }

    private static func item(_ any: Any, need: Need) -> Item? {
        guard let pr = any as? [String: Any], let id = pr["id"] as? String, let number = OpsText.int(pr["number"]),
              let title = pr["title"] as? String, let url = pr["url"] as? String,
              let repo = (pr["repository"] as? [String: Any])?["nameWithOwner"] as? String else { return nil }
        return Item(id: id, number: number, title: title, repo: repo, url: url, updated: DateText.parse(pr["updatedAt"]) ?? .distantPast,
                    need: need, head: pr["headRefOid"] as? String ?? "", unchecked: need != .review && checks(pr) == nil, method: need == .ready ? method(pr) : nil)
    }

    /// The combined result of the last commit's checks, or nil when it has none.
    private static func checks(_ pr: [String: Any]) -> String? {
        let commit = ((pr["commits"] as? [String: Any])?["nodes"] as? [[String: Any]])?.first?["commit"] as? [String: Any]
        return (commit?["statusCheckRollup"] as? [String: Any])?["state"] as? String
    }

    /// What one of your own pull requests needs from you, or nil when it's waiting on someone else.
    static func need(_ any: Any) -> Need? {
        guard let pr = any as? [String: Any], (pr["state"] as? String) == "OPEN", (pr["isDraft"] as? Bool) == false else { return nil }
        let checks = checks(pr), decision = pr["reviewDecision"] as? String
        let votes = ((pr["latestOpinionatedReviews"] as? [String: Any])?["nodes"] as? [[String: Any]] ?? []).compactMap { $0["state"] as? String }
        // Repositories that don't require reviews report no decision, so count the reviews there.
        let refused = decision == "CHANGES_REQUESTED" || (decision == nil && votes.contains("CHANGES_REQUESTED"))
        let approved = decision == "APPROVED" || (decision == nil && votes.contains("APPROVED") && !refused)

        if checks == "FAILURE" || checks == "ERROR" { return .failing }
        if refused { return .changes }
        let mergeable = pr["mergeable"] as? String, state = pr["mergeStateStatus"] as? String
        if mergeable == "CONFLICTING" { return .conflict }
        // Already on its way in without you.
        if (pr["isInMergeQueue"] as? Bool) == true || pr["autoMergeRequest"] is [String: Any] { return nil }
        // Many repositories have no checks at all. One that requires some isn't CLEAN without them.
        guard checks == "SUCCESS" || checks == nil, approved || decision == nil else { return nil }
        if mergeable == "UNKNOWN" || state == "UNKNOWN" { return .checking }
        guard mergeable == "MERGEABLE" else { return nil }
        if approved, state == "BEHIND" { return .behind }
        guard state == "CLEAN" || state == "HAS_HOOKS" else { return nil }
        return approved ? .ready : .unreviewed
    }

    /// The way this repository merges, or nil when you can't merge it from here. Right after a push
    /// checks can be missing because they haven't begun, so without any there's no merging from here.
    static func method(_ pr: [String: Any]) -> String? {
        guard checks(pr) != nil, let repo = pr["repository"] as? [String: Any], (pr["isMergeQueueEnabled"] as? Bool) == false,
              ["ADMIN", "MAINTAIN", "WRITE"].contains(repo["viewerPermission"] as? String ?? "") else { return nil }
        let allowed = [("SQUASH", "squashMergeAllowed"), ("MERGE", "mergeCommitAllowed"), ("REBASE", "rebaseMergeAllowed")]
            .filter { (repo[$0.1] as? Bool) == true }.map(\.0)
        if let usual = repo["viewerDefaultMergeMethod"] as? String, allowed.contains(usual) { return usual }
        return allowed.first
    }

    // MARK: Merging

    /// Whether a fresh look at the pull request still shows exactly what the person agreed to merge.
    static func stillSafe(_ node: Any?, as item: Item) -> Bool {
        guard let pr = node as? [String: Any], !item.head.isEmpty, (pr["headRefOid"] as? String) == item.head,
              let wanted = item.method else { return false }
        return need(pr) == .ready && method(pr) == wanted
    }

    func merge(_ item: Item) {
        guard !isSample, item.need == .ready, let method = item.method, !merging.contains(item.id) else { return }
        merging.insert(item.id)
        Task.detached(priority: .userInitiated) {
            let outcome = await Self.merge(item, method)
            self.say(outcome)
            self.publish { self.merging.remove(item.id) }
            self.refreshNow()
        }
    }

    private static func merge(_ item: Item, _ method: String) async -> String {
        var node: Any?
        for attempt in 0..<4 {
            if attempt > 0 { try? await Task.sleep(for: .seconds(2)) }
            guard case .success(let r) = await GitHubOps.graphql(oneQuery, ["id": item.id]) else {
                return "Couldn't check #\(item.number) again, so it wasn't merged."
            }
            node = r.data["node"]
            if need(node as Any) != .checking { break }
        }
        guard stillSafe(node, as: item) else { return "#\(item.number) changed since you looked, so it wasn't merged." }
        let merge = """
            mutation($id: ID!, $head: GitObjectID!, $method: PullRequestMergeMethod!) {
              mergePullRequest(input: { pullRequestId: $id, expectedHeadOid: $head, mergeMethod: $method }) { pullRequest { merged } }
            }
            """
        switch await GitHubOps.graphql(merge, ["id": item.id, "head": item.head, "method": method]) {
        case .success(let r):
            let merged = ((r.data["mergePullRequest"] as? [String: Any])?["pullRequest"] as? [String: Any])?["merged"] as? Bool
            return merged == true ? "Merged #\(item.number) in \(OpsText.repo(item.repo))." : "GitHub didn't confirm the merge. Open #\(item.number) to check."
        case .failure(let p):
            if p.kind == .offline { return "Lost touch with GitHub. Open #\(item.number) before you try again." }
            return "Not merged. " + (p.reason ?? p.text)
        }
    }

    // MARK: Showing

    func count(_ need: Need) -> Int { need == .review ? reviews : items.filter { $0.need == need }.count }
    var total: Int { reviews + items.filter { $0.need != .review && $0.need.open }.count }

    /// Up to `n` rows: the newest of each kind first, so ten review requests can't hide a failed check.
    func top(_ n: Int) -> [Item] {
        var picked: [Item] = [], seen: Set<Need> = []
        for item in items where picked.count < n && seen.insert(item.need).inserted { picked.append(item) }
        for item in items where picked.count < n && !picked.contains(item) { picked.append(item) }
        return items.filter(picked.contains)
    }

    var summary: String {
        var parts: [String] = []
        func add(_ n: Int, _ words: String) { if n > 0 { parts.append("\(n) \(words)") } }
        add(count(.review), "to review")
        add(count(.failing), "failing")
        add(count(.changes) + count(.conflict) + count(.behind), "to fix")
        add(count(.ready), "ready to merge")
        if parts.count < 4 { add(count(.unreviewed), "not reviewed") }
        if parts.count < 4 { add(count(.checking), "being checked") }
        return parts.joined(separator: "  ·  ")
    }

    override func loadSample() {
        let now = Date()
        checkedAt = now
        reviews = 2
        items = [
            Item(id: "1", number: 482, title: "Retry webhooks that time out", repo: "acme/api", url: "", updated: now - 2_400, need: .review),
            Item(id: "2", number: 479, title: "Move billing to the new ledger", repo: "acme/billing", url: "", updated: now - 9_000, need: .review),
            Item(id: "3", number: 311, title: "Faster search on the orders page", repo: "acme/web", url: "", updated: now - 1_200, need: .failing),
            Item(id: "4", number: 476, title: "Drop the old session table", repo: "acme/api", url: "", updated: now - 14_000, need: .ready, method: "SQUASH"),
        ]
    }

    override func glance(at now: Date) -> Glance {
        if let g = placeholder() { return g }
        guard total > 0 else {
            if count(.checking) > 0 { return aged(Glance(value: "", caption: "checking a merge", art: .symbol("ellipsis")), at: now) }
            return aged(Glance(value: "", caption: partial ? "clear, some hidden" : "nothing needs you", art: .symbol("checkmark")), at: now)
        }
        let kinds = Need.allCases.filter { $0.open && count($0) > 0 }
        let fixes = count(.failing) + count(.changes) + count(.conflict)
        let caption: String
        if fixes > 0 { caption = fixes == total ? (fixes == 1 ? "PR to fix" : "PRs to fix") : "PRs, \(fixes) to fix" }
        else if kinds == [.review] { caption = total == 1 ? "PR to review" : "PRs to review" }
        else if kinds == [.ready] { caption = total == 1 ? "PR to merge" : "PRs to merge" }
        else { caption = total == 1 ? "PR needs you" : "PRs need you" }
        return aged(Glance(value: "\(total)", caption: caption, art: .dots(on: total, of: max(5, min(total, 12))), alert: fixes > 0), at: now)
    }
}

struct PullRequestsWidget: FeatureWidget {
    static let shared = PullRequestsStore.shared
    static let sample = PullRequestsStore.sample
    static var options: AnyView? { AnyView(PullRequestsOptions(store: shared)) }
    @ObservedObject var store: PullRequestsStore

    var body: some View {
        TimelineView(.periodic(from: .now, by: 60)) { context in
            VStack(alignment: .leading, spacing: 0) {
                let rows = store.top(4)
                OpsHeader(title: "PRs That Need You", symbol: "arrow.triangle.pull", note: note(rows.count),
                          problem: store.problem, checkedAt: store.checkedAt, now: context.date)
                if store.checkedAt == nil {
                    OpsHint(problem: store.problem) { store.refreshNow() }
                } else if rows.isEmpty, store.notice == nil {
                    OpsCalm(symbol: "checkmark", title: "Nothing needs you",
                            detail: store.partial ? "But GitHub hid some repositories. An organization may want you to sign in again."
                                : "No reviews waiting, no failed checks, nothing to merge.")
                } else {
                    Text(store.notice ?? store.summary).font(G.caption).foregroundStyle(store.notice == nil ? G.secondary : G.primary)
                        .lineLimit(1).frame(height: 14).padding(.top, 7).padding(.bottom, 5)
                        .help(store.notice ?? store.summary)
                    ForEach(rows) { PullRequestRow(store: store, item: $0, now: context.date) }
                    Spacer(minLength: 0)
                }
            }
        }
    }

    private func note(_ shown: Int) -> String {
        if store.partial { return "Some are hidden" }
        let all = store.reviews + store.items.filter { $0.need != .review }.count
        return all > shown ? "+\(all - shown) more" : ""
    }
}

private struct PullRequestRow: View {
    @ObservedObject var store: PullRequestsStore
    let item: PullRequestsStore.Item
    let now: Date

    var body: some View {
        HStack(spacing: 7) {
            Button { OpenIn.url(URL(string: item.url)) } label: {
                HStack(spacing: 7) {
                    OpsMark(symbol: item.need.symbol, alert: item.need.alert)
                    Text(item.title).font(G.bodyStrong).lineLimit(1).frame(maxWidth: .infinity, alignment: .leading)
                    Text(OpsText.clip(OpsText.repo(item.repo), 14)).font(G.caption).foregroundStyle(G.secondary).fixedSize()
                    if !merges {
                        Text(item.need == .review ? DateText.short(item.updated, from: now) : item.reason)
                            .font(G.caption).foregroundStyle(item.need.alert ? G.alert : G.secondary).fixedSize()
                    }
                }
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .help("\(item.repo) #\(item.number): \(item.title)\n\(item.help)")
            if store.merging.contains(item.id) {
                Text("Merging").font(G.caption).foregroundStyle(G.secondary)
            } else if merges {
                ConfirmChip("Merge", confirm: confirm) { store.merge(item) }
            }
        }
        .frame(height: 20)
    }

    // Merging needs a fresh view of the pull request, so it's offered only while GitHub answers.
    private var merges: Bool { item.method != nil && (store.problem == nil || store.merging.contains(item.id)) }

    private var confirm: String {
        switch item.method {
        case "SQUASH": return "Squash and merge?"
        case "REBASE": return "Rebase and merge?"
        default: return "Merge now?"
        }
    }
}

private struct PullRequestsOptions: View {
    @ObservedObject var store: PullRequestsStore

    var body: some View {
        Toggle("Include reviews asked of your team", isOn: Binding(get: { store.teamReviews }, set: { store.setTeamReviews($0) }))
            .onAppear { store.restore() }
    }
}
