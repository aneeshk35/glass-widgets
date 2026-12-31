import SwiftUI

final class DeployBoardStore: OpsStore {
    static let shared = DeployBoardStore(.deployBoard)
    static let sample = DeployBoardStore(.deployBoard, sample: true)

    enum Phase: Int { case building, failed, blocked, staged, live, canceled }

    /// The latest production deployment of one project.
    struct Deploy: Identifiable, Equatable {
        /// The project's.
        var id: String
        var project: String
        var phase: Phase
        var queued = false
        var branch: String?
        var who: String?
        var message: String?
        var created: Date
        /// When building began.
        var building: Date?
        var url: String

        var alert: Bool { phase == .failed || phase == .blocked }
    }

    @Published private(set) var deploys: [Deploy] = []
    /// Teams this key can see but not read.
    @Published private(set) var closedTeams = 0

    // Only touched by `refresh`, which never overlaps itself.
    private var key: String?
    private var teams: (ids: [String], closed: Int, at: Date)?
    private var projects: [String: (list: [Deploy], names: [String: String], at: Date)] = [:]

    private static let teamLimit = 12
    override var usualPace: TimeInterval { 90 }
    override func activeChanged(_ active: Bool) { followKeys() }

    // MARK: Reading

    override func refresh() async {
        guard let saved = Secrets.shared.values(.vercel)?["key"] else {
            forget(nil)
            return fail(await Self.isLocked(.vercel) ? OpsProblem(.locked, "Vercel") : OpsProblem(.needsKey, "Vercel", "Add a Vercel key to see the latest production deploy of each project."))
        }
        if saved != key { forget(saved) }

        // Teams rarely change. A key made for one team may not list them, but still works without naming one.
        if teams.map({ Date().timeIntervalSince($0.at) > 3600 }) ?? true {
            switch await Self.get("v2/teams", ["limit": "50"], saved) {
            case .success(let root):
                let found = Self.teams(root)
                teams = (found.ids, found.closed, Date())
            case .failure(let p) where p.http == 403 || p.http == 404: teams = ([], 0, Date())
            case .failure(let p): return fail(p)
            }
        }
        guard let teams else { return }
        // "" is the account the key belongs to: a personal one, or its default team.
        var latest: [String: Deploy] = [:], answered = false, refused: OpsProblem?, closed = teams.closed + max(0, teams.ids.count - Self.teamLimit)
        for team in teams.ids.prefix(Self.teamLimit) + [""] {
            switch await read(team, saved) {
            case .success(let found):
                answered = true
                for d in found where (latest[d.id].map { $0.created < d.created } ?? true) { latest[d.id] = d }
            case .failure(let p) where p.http == 403 || p.http == 404:
                refused = p
                if !team.isEmpty { closed += 1 }
            case .failure(let p): return fail(p)
            }
        }
        guard answered else { return fail(OpsProblem(.badKey, "Vercel", refused?.reason.map { "Vercel turned the key down: \($0)" } ?? "This Vercel key can't read deployments. Add one with access to your team.")) }
        let list = Self.ranked(Array(latest.values)), left = closed
        publish {
            if self.deploys != list { self.deploys = list }
            if self.closedTeams != left { self.closedTeams = left }
            self.succeed(pace: list.contains { $0.phase == .building } ? 20 : nil)
        }
    }

    /// Starts over for another key, so one account's projects never show under another.
    private func forget(_ new: String?) {
        guard key != new || new == nil else { return }
        key = new; teams = nil; projects = [:]
        publish {
            if !self.deploys.isEmpty { self.deploys = [] }
            if self.checkedAt != nil { self.checkedAt = nil }
        }
    }

    private func read(_ team: String, _ key: String) async -> Result<[Deploy], OpsProblem> {
        let scope = team.isEmpty ? [:] : ["teamId": team]
        // The project list names each project and what serves production, which covers the ones whose
        // last deploy is older than the newest hundred. It's a large reply that changes slowly.
        if projects[team].map({ Date().timeIntervalSince($0.at) > 1800 }) ?? true {
            switch await Self.get("v10/projects", scope.merging(["limit": "100"]) { a, _ in a }, key) {
            case .failure(let p): return .failure(p)
            case .success(let root):
                guard let found = Self.projects(root) else { return .failure(OpsProblem(.failed, "Vercel")) }
                projects[team] = (found.list, found.names, Date())
            }
        }
        switch await Self.get("v7/deployments", scope.merging(["target": "production", "limit": "100"]) { a, _ in a }, key) {
        case .failure(let p): return .failure(p)
        case .success(let root):
            guard let found = Self.deployments(root, names: projects[team]?.names ?? [:]) else { return .failure(OpsProblem(.failed, "Vercel")) }
            return .success(Self.joined(found, projects[team]?.list ?? []))
        }
    }

    private static func get(_ path: String, _ query: [String: String], _ key: String) async -> Result<Any?, OpsProblem> {
        var parts = URLComponents(string: "https://api.vercel.com/\(path)")!
        parts.queryItems = query.sorted { $0.key < $1.key }.map { URLQueryItem(name: $0.key, value: $0.value) }
        guard let r = await Net.send(parts.url!, headers: ["Authorization": "Bearer \(key)"]) else { return .failure(OpsProblem(.offline, "Vercel")) }
        if let p = problem(r) { return .failure(p) }
        return .success(r.json)
    }

    static func problem(_ r: Net.Reply) -> OpsProblem? {
        if r.ok { return nil }
        let error = r.object?["error"] as? [String: Any]
        if r.status == 401 || (error?["invalidToken"] as? Bool) == true { return OpsProblem(.badKey, "Vercel") }
        if r.status == 429 {
            let until = DateText.parse(r.headers["x-ratelimit-reset"].flatMap(Double.init).map { NSNumber(value: $0) })
            return OpsProblem(.limited, "Vercel", until: until.flatMap { $0 > Date() ? $0 : nil })
        }
        var p = OpsProblem(.failed, "Vercel", r.status >= 500 ? "Vercel is having trouble. It will try again by itself." : nil)
        p.http = r.status
        p.reason = OpsText.string(error?["message"])
        return p
    }

    // MARK: Parsing

    static func teams(_ root: Any?) -> (ids: [String], closed: Int) {
        let list = (root as? [String: Any])?["teams"] as? [[String: Any]] ?? []
        // "limited" means the team wants the person to sign in again before it shows anything.
        let open = list.filter { ($0["limited"] as? Bool) != true }.compactMap { $0["id"] as? String }
        return (open, list.count - open.count)
    }

    /// The reply is either a plain list or a page with a list in it.
    static func projects(_ root: Any?) -> (list: [Deploy], names: [String: String])? {
        guard let list = root as? [[String: Any]] ?? (root as? [String: Any])?["projects"] as? [[String: Any]] else { return nil }
        var names: [String: String] = [:], deploys: [Deploy] = []
        for p in list {
            guard let id = p["id"] as? String, let name = p["name"] as? String else { continue }
            names[id] = name
            if let live = (p["targets"] as? [String: Any])?["production"] as? [String: Any], let d = deploy(live, id: id, name: name) { deploys.append(d) }
        }
        return (deploys, names)
    }

    /// The latest production deployment of each project in the list.
    static func deployments(_ root: Any?, names: [String: String]) -> [Deploy]? {
        guard let list = (root as? [String: Any])?["deployments"] as? [[String: Any]] else { return nil }
        var latest: [String: Deploy] = [:]
        for d in list {
            guard let id = d["projectId"] as? String ?? d["name"] as? String,
                  let found = deploy(d, id: id, name: names[id] ?? d["name"] as? String ?? "Project") else { continue }
            guard let old = latest[id] else { latest[id] = found; continue }
            // Projects that skip builds for untouched folders cancel most deployments, so a
            // cancelled one never hides the one before it.
            let better = (old.phase == .canceled) == (found.phase == .canceled) ? found.created > old.created : old.phase == .canceled
            if better { latest[id] = found }
        }
        return Array(latest.values)
    }

    /// The newest deployments, plus what's serving production for projects without one among them, or with
    /// only cancelled ones: those don't hide the live one here either.
    static func joined(_ newest: [Deploy], _ serving: [Deploy]) -> [Deploy] {
        let seen = Set(newest.filter { $0.phase != .canceled }.map(\.id))
        let older = serving.filter { !seen.contains($0.id) }, known = Set(older.map(\.id))
        return newest.filter { !known.contains($0.id) } + older
    }

    static func deploy(_ d: [String: Any], id: String, name: String) -> Deploy? {
        guard let state = d["readyState"] as? String ?? d["state"] as? String, let created = DateText.parse(d["createdAt"] ?? d["created"]) else { return nil }
        let phase: Phase
        switch state {
        case "BUILDING", "INITIALIZING", "QUEUED": phase = .building
        case "ERROR": phase = .failed
        case "BLOCKED": phase = .blocked
        case "READY": phase = (d["readySubstate"] as? String) == "STAGED" ? .staged : .live
        case "CANCELED": phase = .canceled
        default: return nil
        }
        let meta = d["meta"] as? [String: Any] ?? [:], creator = d["creator"] as? [String: Any] ?? [:]
        func first(_ keys: String...) -> String? { keys.lazy.compactMap { OpsText.string(meta[$0]) }.first }
        let inspector = OpsText.string(d["inspectorUrl"]), host = OpsText.string(d["url"])
        return Deploy(id: id, project: name, phase: phase, queued: state == "QUEUED",
                      branch: first("githubCommitRef", "gitlabCommitRef", "bitbucketCommitRef", "gitCommitRef") ?? OpsText.string((d["gitSource"] as? [String: Any])?["ref"]),
                      who: OpsText.string(creator["username"]) ?? OpsText.string(creator["githubLogin"]) ?? OpsText.string(creator["name"])
                          ?? first("githubCommitAuthorLogin", "gitlabCommitAuthorLogin", "githubCommitAuthorName", "gitCommitAuthorName"),
                      message: first("githubCommitMessage", "gitlabCommitMessage", "bitbucketCommitMessage", "gitCommitMessage"),
                      created: created, building: DateText.parse(d["buildingAt"]),
                      url: inspector ?? host.map { $0.hasPrefix("http") ? $0 : "https://\($0)" } ?? "")
    }

    /// Building first, then failed, then the newest.
    static func ranked(_ list: [Deploy]) -> [Deploy] {
        func order(_ d: Deploy) -> Int { d.phase == .building ? 0 : d.alert ? 1 : 2 }
        return list.sorted { (order($0), $1.created, $0.project) < (order($1), $0.created, $1.project) }
    }

    // MARK: Showing

    override func loadSample() {
        let now = Date()
        checkedAt = now
        func deploy(_ name: String, _ phase: Phase, _ branch: String, _ who: String, ago: TimeInterval) -> Deploy {
            Deploy(id: name, project: name, phase: phase, branch: branch, who: who, created: now - ago, building: now - ago, url: "")
        }
        deploys = [
            deploy("storefront", .building, "main", "mira", ago: 74),
            deploy("docs", .failed, "main", "jonas", ago: 1_500),
            deploy("dashboard", .live, "main", "mira", ago: 7_800),
            deploy("api-gateway", .live, "release", "sam", ago: 90_000),
            deploy("landing", .live, "main", "jonas", ago: 260_000),
        ]
    }

    override func glance(at now: Date) -> Glance {
        if let g = placeholder() { return g }
        guard !deploys.isEmpty else { return aged(Glance(value: "", caption: closedTeams > 0 ? Self.hidden(closedTeams) : "no projects yet", art: .symbol("shippingbox")), at: now) }
        let building = deploys.filter { $0.phase == .building }, bad = deploys.filter(\.alert)
        let caption: String
        if bad.count == 1 { caption = "\(OpsText.clip(bad[0].project, 13)) \(bad[0].phase == .blocked ? "blocked" : "failed")" }
        else if bad.count > 1 { caption = bad.contains { $0.phase == .blocked } ? "\(bad.count) deploys need you" : "\(bad.count) deploys failed" }
        else if building.count == 1 { caption = "\(OpsText.clip(building[0].project, 13)) building" }
        else if building.count > 1 { caption = "\(building.count) building" }
        else if deploys.contains(where: { $0.phase == .staged }) { caption = "one waits to go live" }
        else { caption = Self.settled(deploys, hidden: closedTeams) }
        return aged(Glance(value: "", caption: caption, art: .view(AnyView(DeployBoardArt(phases: deploys.map(\.phase)))), alert: !bad.isEmpty), at: now)
    }

    static func hidden(_ teams: Int) -> String { teams == 1 ? "1 team hidden" : "\(teams) teams hidden" }

    /// What to say when nothing builds, waits or failed. "All" only when that's known.
    static func settled(_ deploys: [Deploy], hidden: Int) -> String {
        let canceled = deploys.filter { $0.phase == .canceled }.count, live = deploys.count - canceled
        if live == 0 { return canceled == 1 ? "deploy canceled" : "\(canceled) deploys canceled" }
        if canceled > 0 { return "\(live) live, \(canceled) canceled" }
        if hidden > 0 { return "deployed, \(hidden) hidden" }
        return live == 1 ? "deployed" : "all deployed"
    }
}

/// One tile per project: solid when it's live, lit when it failed, an outline while it builds.
private struct DeployBoardArt: View {
    let phases: [DeployBoardStore.Phase]

    var body: some View {
        let shown = Array(phases.prefix(9)), columns = shown.count <= 1 ? 1 : shown.count <= 4 ? 2 : 3
        let size: CGFloat = columns == 1 ? 44 : columns == 2 ? 30 : 21
        VStack(alignment: .leading, spacing: 7) {
            ForEach(Array(stride(from: 0, to: shown.count, by: columns)), id: \.self) { start in
                HStack(spacing: 7) {
                    ForEach(start..<min(start + columns, shown.count), id: \.self) { tile(shown[$0], size) }
                }
            }
        }
    }

    @ViewBuilder private func tile(_ phase: DeployBoardStore.Phase, _ size: CGFloat) -> some View {
        let shape = RoundedRectangle(cornerRadius: size * 0.27, style: .continuous)
        switch phase {
        case .building: shape.strokeBorder(.white.opacity(0.9), style: StrokeStyle(lineWidth: 1.4, dash: [3, 2.5])).frame(width: size, height: size)
        case .failed, .blocked: shape.fill(G.alert).frame(width: size, height: size)
        case .live: shape.fill(.white.opacity(0.88)).frame(width: size, height: size)
        case .staged, .canceled: shape.fill(.white.opacity(0.3)).frame(width: size, height: size)
        }
    }
}

struct DeployBoardWidget: FeatureWidget {
    static let shared = DeployBoardStore.shared
    static let sample = DeployBoardStore.sample
    @ObservedObject var store: DeployBoardStore

    var body: some View {
        TimelineView(.periodic(from: .now, by: store.deploys.contains { $0.phase == .building } ? 10 : 60)) { context in
            VStack(alignment: .leading, spacing: 0) {
                OpsHeader(title: "Deploy Board", symbol: "shippingbox", note: note,
                          problem: store.problem, checkedAt: store.checkedAt, now: context.date)
                if store.checkedAt == nil {
                    OpsHint(problem: store.problem) { store.refreshNow() }
                } else if store.deploys.isEmpty {
                    OpsCalm(symbol: "shippingbox", title: "No production deploys yet", detail: store.closedTeams > 0
                        ? "One of your teams wants you to sign in to Vercel again." : "Projects show up here after their first one.")
                } else {
                    Spacer(minLength: 0).frame(maxHeight: 8)
                    VStack(spacing: 1) {
                        ForEach(store.deploys.prefix(5)) { row($0, now: context.date) }
                    }
                    Spacer(minLength: 0)
                }
            }
        }
    }

    private var note: String {
        if store.closedTeams > 0 { return DeployBoardStore.hidden(store.closedTeams) }
        return store.deploys.count > 5 ? "+\(store.deploys.count - 5) more" : ""
    }

    private func row(_ d: DeployBoardStore.Deploy, now: Date) -> some View {
        Button { OpenIn.url(URL(string: d.url)) } label: {
            HStack(spacing: 7) {
                mark(d)
                Text(OpsText.clip(d.project, 20)).font(G.bodyStrong).fixedSize()
                Text([d.branch, d.who].compactMap { $0 }.joined(separator: ", ")).font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
                    .frame(maxWidth: .infinity, alignment: .leading)
                Text(state(d, now: now)).font(G.number(10.5, weight: .medium)).foregroundStyle(d.alert ? G.alert : G.secondary).fixedSize()
            }
            .frame(height: 20)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(([d.project, d.message.map { OpsText.clip($0.components(separatedBy: .newlines)[0], 90) },
                "Deployed \(d.created.formatted(date: .abbreviated, time: .shortened))"] as [String?]).compactMap { $0 }.joined(separator: "\n"))
    }

    @ViewBuilder private func mark(_ d: DeployBoardStore.Deploy) -> some View {
        switch d.phase {
        case .building: PulsingDot(active: true).frame(width: 14)
        case .failed: OpsMark(symbol: "xmark", alert: true)
        case .blocked: OpsMark(symbol: "hand.raised", alert: true)
        case .staged: OpsMark(symbol: "pause")
        case .live: OpsMark(symbol: "checkmark")
        case .canceled: OpsMark(symbol: "minus")
        }
    }

    private func state(_ d: DeployBoardStore.Deploy, now: Date) -> String {
        let age = DateText.short(d.created, from: now)
        switch d.phase {
        case .building: return d.queued ? "Queued" : "Building \(OpsText.minutes(store.clock(now).timeIntervalSince(d.building ?? d.created)))"
        case .failed: return "Failed \(age)"
        case .blocked: return "Blocked \(age)"
        case .staged: return "Not live \(age)"
        case .canceled: return "Canceled \(age)"
        case .live: return age
        }
    }
}
