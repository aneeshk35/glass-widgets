import SwiftUI

final class CIRadarStore: OpsStore {
    static let shared = CIRadarStore(.ciRadar)
    static let sample = CIRadarStore(.ciRadar, sample: true)

    enum Phase: Int { case failed, approval, running, queued, passed }

    struct Run: Identifiable, Equatable {
        var id: Int
        var attempt: Int
        var workflowID: Int
        var workflow: String
        var repo: String
        var branch: String
        var event: String
        var phase: Phase
        /// GitHub counts these as failed, but there are no failed jobs to run again.
        var brokenFile = false
        var started: Date
        var updated: Date
        var url: String
        /// How long this workflow usually takes, from its recent passes.
        var typical: TimeInterval?
        /// "test / Run unit tests": the job and step that failed.
        var failedAt: String?

        var live: Bool { phase == .running || phase == .queued }

        /// 0...1 of the usual time. Never full: a run that takes longer than usual isn't done.
        func progress(at now: Date) -> Double? {
            guard phase == .running, let typical, typical > 0 else { return nil }
            return min(max(now.timeIntervalSince(started) / typical, 0.02), 0.96)
        }
    }

    @Published private(set) var runs: [Run] = []
    /// Repositories GitHub wouldn't show, so "all passed" is never claimed for them.
    @Published private(set) var hidden = 0
    /// Some repository had more builds today than were fetched.
    @Published private(set) var cut = false
    @Published private(set) var watched = 0
    @Published private(set) var rerunning: Set<Int> = []

    // Only touched by `refresh`, which never overlaps itself.
    private var repos: [String] = []
    private var reposAt = Date.distantPast
    private var owner = ""
    private var byRepo: [String: [Run]] = [:]
    private var refused: Set<String> = []
    private var overfull: Set<String> = []
    private var fullAt = Date.distantPast
    private var usual: [String: (seconds: TimeInterval?, at: Date)] = [:]
    private var failures: [String: String] = [:]
    // Main thread only. Set by a rerun, so the next refresh looks everywhere.
    private var wantsFull = false

    override var usualPace: TimeInterval { 180 }
    private static let recent: TimeInterval = 24 * 3600
    private static let livePace: TimeInterval = 30

    override var glanceInterval: TimeInterval { runs.contains { $0.phase == .running } ? 5 : 30 }

    // MARK: Reading

    override func refresh() async {
        let login: String
        switch await GitHubOps.shared.viewer() {
        case .failure(let p): return fail(p)
        case .success(let name): login = name
        }
        if login != owner {
            owner = login; reposAt = .distantPast; byRepo = [:]; refused = []; overfull = []; fullAt = .distantPast
        }
        let now = Date()
        let asked = await MainActor.run { () -> Bool in let w = wantsFull; if w { wantsFull = false }; return w }
        let full = asked || now.timeIntervalSince(fullAt) >= usualPace - 5
        if now.timeIntervalSince(reposAt) > 900 {
            switch await Self.pushedRepos(login) {
            case .failure(let p): return fail(p)
            case .success(let found):
                repos = found
                reposAt = now
                byRepo = byRepo.filter { found.contains($0.key) }
                refused.formIntersection(found)
                overfull.formIntersection(found)
            }
        }
        // Between full looks, only ask about repositories where something is still going.
        let targets = full ? repos : repos.filter { byRepo[$0]?.contains(where: \.live) == true }
        var trouble: OpsProblem?
        await withTaskGroup(of: (String, Result<(runs: [Run], whole: Bool), OpsProblem>).self) { group in
            var waiting = targets[...]
            func next() {
                guard let repo = waiting.popFirst() else { return }
                group.addTask { (repo, await Self.runs(in: repo, login: login)) }
            }
            for _ in 0..<3 { next() }
            for await (repo, result) in group {
                switch result {
                case .success(let found):
                    byRepo[repo] = found.runs
                    refused.remove(repo)
                    if found.whole { overfull.remove(repo) } else { overfull.insert(repo) }
                // Actions turned off, or an organization that wants single sign-on again.
                case .failure(let p) where p.http == 403 || p.http == 404: byRepo[repo] = nil; overfull.remove(repo); refused.insert(repo)
                case .failure(let p): trouble = p
                }
                if trouble == nil { next() }
            }
        }
        if let trouble { return fail(trouble) }
        if full { fullAt = now }

        var shown = Self.ranked(byRepo.values.flatMap { $0 }, now: now)
        await addDetails(&shown)
        let hiddenCount = refused.count, watchedCount = repos.count, more = !overfull.isEmpty
        let result = shown
        publish {
            if self.runs != result { self.runs = result }
            if self.hidden != hiddenCount { self.hidden = hiddenCount }
            if self.cut != more { self.cut = more }
            if self.watched != watchedCount { self.watched = watchedCount }
            self.succeed(pace: result.contains(where: \.live) ? Self.livePace : nil)
        }
    }

    /// Repositories you pushed to in the last two weeks, newest first, eight at most.
    private static func pushedRepos(_ login: String) async -> Result<[String], OpsProblem> {
        // Your pushes anywhere. GitHub can add these minutes late, so your own repositories come from the second list.
        let events: Any?
        switch await GitHubOps.rest("users/\(login)/events?per_page=100",
                                    jq: "[.[] | select(.type == \"PushEvent\") | {name: .repo.name, at: .created_at}]") {
        case .failure(let p): return .failure(p)
        case .success(let json): events = json
        }
        switch await GitHubOps.graphql("""
            query { viewer { repositories(first: 10, ownerAffiliations: OWNER, orderBy: { field: PUSHED_AT, direction: DESC }) {
              nodes { nameWithOwner pushedAt isArchived } } } }
            """) {
        case .failure(let p): return .failure(p)
        case .success(let r):
            let own = ((r.data["viewer"] as? [String: Any])?["repositories"] as? [String: Any])?["nodes"]
            return .success(repoList(events: events, own: own, now: Date()))
        }
    }

    static func repoList(events: Any?, own: Any?, now: Date) -> [String] {
        var latest: [String: Date] = [:]
        func add(_ name: Any?, _ at: Any?) {
            guard let name = name as? String, let date = DateText.parse(at), now.timeIntervalSince(date) < 14 * 86_400,
                  name.split(separator: "/").count == 2, name.allSatisfy({ $0.isASCII && ($0.isLetter || $0.isNumber || "-_./".contains($0)) }) else { return }
            latest[name] = max(latest[name] ?? .distantPast, date)
        }
        for e in events as? [[String: Any]] ?? [] { add(e["name"], e["at"]) }
        for r in own as? [Any] ?? [] {
            guard let r = r as? [String: Any], (r["isArchived"] as? Bool) != true else { continue }
            add(r["nameWithOwner"], r["pushedAt"])
        }
        return latest.sorted { ($0.value, $1.key) > ($1.value, $0.key) }.prefix(8).map(\.key)
    }

    private static let runFields = "{id, name, status, conclusion, run_started_at, created_at, updated_at, run_attempt, workflow_id, head_branch, event, html_url}"

    private static let firstPage = 30, dayPage = 100, dayPages = 3

    /// The latest builds. `whole` is false when there were too many in the last day to look at them all.
    private static func runs(in repo: String, login: String) async -> Result<(runs: [Run], whole: Bool), OpsProblem> {
        // In a shared repository, only what your own pushes started.
        let mine = repo.lowercased().hasPrefix(login.lowercased() + "/")
        let filter = mine ? "" : "&actor=\(login)"
        func page(_ query: String) async -> Result<[[String: Any]], OpsProblem> {
            switch await GitHubOps.rest("repos/\(repo)/actions/runs?\(query)\(filter)", jq: "[.workflow_runs[] | \(runFields)]") {
            case .failure(let p): return .failure(p)
            case .success(let json): return (json as? [[String: Any]]).map { .success($0) } ?? .failure(OpsProblem(.failed, "GitHub"))
            }
        }
        let since = Date().addingTimeInterval(-recent)
        var all: [[String: Any]], whole: Bool
        switch await page("per_page=\(firstPage)") {
        case .failure(let p): return .failure(p)
        case .success(let list): all = list; whole = covers(list, size: firstPage, since: since)
        }
        // A busy repository goes through that many in an hour, and an older failure still counts.
        var n = 1
        while !whole, n <= dayPages {
            switch await page("per_page=\(dayPage)&page=\(n)&created=%3E%3D\(since.ISO8601Format())") {
            case .failure(let p): return .failure(p)
            case .success(let list): all += list; whole = list.count < dayPage
            }
            n += 1
        }
        return .success((parse(all, repo: repo), whole))
    }

    /// Whether a page of builds, newest first, goes back to `since` or is all there is.
    static func covers(_ list: [[String: Any]], size: Int, since: Date) -> Bool {
        list.count < size || (list.last.flatMap { DateText.parse($0["created_at"]) }.map { $0 < since } ?? false)
    }

    /// The latest run of each workflow on each branch, with usual durations from the passes in the same list.
    static func parse(_ list: [[String: Any]], repo: String) -> [Run] {
        var latest: [String: Run] = [:], passes: [Int: [TimeInterval]] = [:], seen: Set<Int> = []
        for r in list {
            // Pages can overlap.
            guard let id = OpsText.int(r["id"]), seen.insert(id).inserted, let workflowID = OpsText.int(r["workflow_id"]),
                  let started = DateText.parse(r["run_started_at"]) ?? DateText.parse(r["created_at"]) else { continue }
            let updated = DateText.parse(r["updated_at"]) ?? started
            let status = r["status"] as? String, conclusion = r["conclusion"] as? String, attempt = OpsText.int(r["run_attempt"]) ?? 1
            // Later attempts often run only a few jobs, so they say little about a whole run.
            if conclusion == "success", attempt == 1, updated > started { passes[workflowID, default: []].append(updated.timeIntervalSince(started)) }
            let run = phase(status: status, conclusion: conclusion).map { phase in
                Run(id: id, attempt: attempt, workflowID: workflowID, workflow: OpsText.string(r["name"]) ?? "Workflow", repo: repo,
                    branch: r["head_branch"] as? String ?? "", event: r["event"] as? String ?? "", phase: phase,
                    brokenFile: conclusion == "startup_failure", started: started, updated: updated, url: r["html_url"] as? String ?? "")
            }
            // A cancelled or skipped run says nothing, so the one before it still counts.
            guard let run else { continue }
            let key = "\(workflowID) \(run.event) \(run.branch)"
            if let old = latest[key], old.started >= run.started { continue }
            latest[key] = run
        }
        return latest.values.map { run in
            var run = run
            if let times = passes[run.workflowID], times.count >= 2 { run.typical = median(times) }
            return run
        }
    }

    static func phase(status: String?, conclusion: String?) -> Phase? {
        switch status {
        case "completed":
            switch conclusion {
            case "failure", "timed_out", "startup_failure": return .failed
            case "action_required": return .approval
            case "success": return .passed
            default: return nil
            }
        case "in_progress": return .running
        case "waiting": return .approval
        case "queued", "requested", "pending": return .queued
        default: return nil
        }
    }

    static func median(_ values: [TimeInterval]) -> TimeInterval? {
        guard !values.isEmpty else { return nil }
        let s = values.sorted()
        return s.count % 2 == 1 ? s[s.count / 2] : (s[s.count / 2 - 1] + s[s.count / 2]) / 2
    }

    /// Failed first, then what waits for you, what runs, and what passed in the last day.
    static func ranked(_ runs: [Run], now: Date) -> [Run] {
        runs.filter { $0.phase == .running || $0.phase == .queued || now.timeIntervalSince($0.updated) < recent }
            .sorted { ($0.phase.rawValue, $1.updated, $1.id) < ($1.phase.rawValue, $0.updated, $0.id) }
    }

    /// Fills in what the list doesn't say, for the few runs on screen: the failed step, and a usual
    /// duration when the list had too few passes. Both are remembered, so each is asked for once.
    private func addDetails(_ shown: inout [Run]) async {
        for i in shown.indices.prefix(6) {
            let run = shown[i]
            if run.phase == .failed, !run.brokenFile {
                let key = "\(run.id) \(run.attempt)"
                if failures[key] == nil, case .success(let json) = await GitHubOps.rest(
                    "repos/\(run.repo)/actions/runs/\(run.id)/jobs?filter=latest&per_page=100",
                    jq: "[.jobs[] | select(.conclusion == \"failure\" or .conclusion == \"timed_out\") | {name, steps: [.steps[]? | select(.conclusion == \"failure\" or .conclusion == \"timed_out\") | .name]}]") {
                    if failures.count > 200 { failures = [:] }
                    failures[key] = Self.failedStep(json) ?? ""
                }
                shown[i].failedAt = failures[key].flatMap { $0.isEmpty ? nil : $0 }
            }
            if run.phase == .running, run.typical == nil {
                let key = "\(run.repo) \(run.workflowID)"
                if usual[key].map({ Date().timeIntervalSince($0.at) > 6 * 3600 }) ?? true, case .success(let json) = await GitHubOps.rest(
                    "repos/\(run.repo)/actions/workflows/\(run.workflowID)/runs?status=success&per_page=10",
                    jq: "[.workflow_runs[] | \(Self.runFields)]") {
                    let times = (json as? [[String: Any]] ?? []).compactMap { r -> TimeInterval? in
                        guard let a = DateText.parse(r["run_started_at"]), let b = DateText.parse(r["updated_at"]), b > a,
                              OpsText.int(r["run_attempt"]) ?? 1 == 1 else { return nil }
                        return b.timeIntervalSince(a)
                    }
                    usual[key] = (Self.median(times), Date())
                }
                shown[i].typical = usual[key]?.seconds
            }
        }
    }

    static func failedStep(_ json: Any?) -> String? {
        guard let jobs = json as? [[String: Any]], let job = jobs.first, let name = job["name"] as? String else { return nil }
        let step = (job["steps"] as? [String])?.first
        let more = jobs.count > 1 ? " +\(jobs.count - 1)" : ""
        return (step.map { "\(name) / \($0)" } ?? name) + more
    }

    // MARK: Running again

    func rerun(_ run: Run) {
        guard !isSample, run.phase == .failed, !run.brokenFile, !rerunning.contains(run.id) else { return }
        rerunning.insert(run.id)
        Task.detached(priority: .userInitiated) {
            let (text, started) = await Self.rerun(run)
            self.say(text)
            // GitHub takes a moment to show the new attempt.
            if started { try? await Task.sleep(for: .seconds(3)) }
            self.publish { self.wantsFull = true; self.rerunning.remove(run.id); self.refreshNow() }
        }
    }

    private static func rerun(_ run: Run) async -> (String, Bool) {
        let path = "repos/\(run.repo)/actions/runs/\(run.id)"
        guard case .success(let json) = await GitHubOps.rest(path, jq: runFields) else {
            return ("Couldn't check \(run.workflow) again, so it wasn't started.", false)
        }
        guard stillFailed(json, run) else { return ("\(run.workflow) changed since you looked, so it wasn't started.", false) }
        switch await GitHubOps.rest(path + "/rerun-failed-jobs", method: "POST") {
        case .success: return ("Started the failed jobs of \(run.workflow) again.", true)
        case .failure(let p):
            if p.kind == .offline { return ("Lost touch with GitHub. Open the run before you try again.", true) }
            if p.http == 403 { return (p.reason ?? "You don't have permission to run that again.", false) }
            return ("Not started. " + (p.reason ?? p.text), false)
        }
    }

    static func stillFailed(_ json: Any?, _ run: Run) -> Bool {
        guard let r = json as? [String: Any], OpsText.int(r["id"]) == run.id, OpsText.int(r["run_attempt"]) == run.attempt else { return false }
        return phase(status: r["status"] as? String, conclusion: r["conclusion"] as? String) == .failed
    }

    // MARK: Showing

    override func loadSample() {
        let now = Date()
        checkedAt = now
        watched = 5
        func run(_ id: Int, _ repo: String, _ workflow: String, _ branch: String, _ phase: Phase, ago: TimeInterval,
                 typical: TimeInterval? = nil, failedAt: String? = nil) -> Run {
            Run(id: id, attempt: 1, workflowID: id, workflow: workflow, repo: "acme/\(repo)", branch: branch, event: "push", phase: phase,
                started: now - ago, updated: now - ago, url: "", typical: typical, failedAt: failedAt)
        }
        runs = [
            run(1, "web", "Tests", "orders-search", .failed, ago: 540, failedAt: "e2e / Checkout flow"),
            run(2, "api", "Tests", "webhook-retry", .running, ago: 190, typical: 305),
            run(3, "api", "Docker image", "main", .running, ago: 65, typical: 420),
            run(4, "billing", "Deploy", "main", .passed, ago: 1_500),
        ]
    }

    override func glance(at now: Date) -> Glance {
        if let g = placeholder() { return g }
        let failed = runs.filter { $0.phase == .failed }, approvals = runs.filter { $0.phase == .approval }
        let running = runs.filter { $0.phase == .running }, clock = clock(now)
        let g: Glance
        if let run = failed.first, running.isEmpty || failed.count > 1 {
            g = Glance(value: "", caption: failed.count == 1 ? "\(OpsText.clip(OpsText.repo(run.repo), 14)) failed" : "\(failed.count) builds failed",
                       art: .symbol("xmark"), alert: true)
        } else if let run = running.max(by: { ($0.progress(at: clock) ?? 0) < ($1.progress(at: clock) ?? 0) }) {
            // One failed while another runs: the ring keeps moving, and the caption lights up.
            let caption = failed.isEmpty ? "\(OpsText.clip(OpsText.repo(run.repo), 12)) \(run.workflow.lowercased())" : "\(OpsText.clip(OpsText.repo(failed[0].repo), 14)) failed"
            if let p = run.progress(at: clock) {
                g = Glance(value: "\(Int((p * 100).rounded()))", unit: "%", caption: OpsText.clip(caption, 22), art: .ring(p), alert: !failed.isEmpty)
            } else {
                g = Glance(value: OpsText.minutes(clock.timeIntervalSince(run.started)), caption: OpsText.clip(caption, 22), alert: !failed.isEmpty)
            }
        } else if !approvals.isEmpty {
            g = Glance(value: "", caption: "waiting for approval", art: .symbol("hand.raised"), alert: true)
        } else if runs.contains(where: { $0.phase == .queued }) {
            g = Glance(value: "", caption: "build queued", art: .symbol("clock"))
        } else if runs.isEmpty {
            g = Glance(value: "", caption: hidden > 0 ? "\(hidden) repos hidden" : "no builds today", art: .symbol("moon.zzz"))
        } else {
            g = Glance(value: "", caption: hidden > 0 ? "passed, \(hidden) hidden" : cut ? "latest builds passed" : "builds passed", art: .symbol("checkmark"))
        }
        return aged(g, at: now)
    }
}

struct CIRadarWidget: FeatureWidget {
    static let shared = CIRadarStore.shared
    static let sample = CIRadarStore.sample
    @ObservedObject var store: CIRadarStore

    var body: some View {
        // Bars creep forward while something runs. Otherwise only the ages change.
        TimelineView(.periodic(from: .now, by: store.runs.contains { $0.phase == .running } ? 5 : 60)) { context in
            VStack(alignment: .leading, spacing: 0) {
                OpsHeader(title: "CI Radar", symbol: "dot.radiowaves.left.and.right", note: note,
                          problem: store.problem, checkedAt: store.checkedAt, now: context.date)
                if store.checkedAt == nil {
                    OpsHint(problem: store.problem) { store.refreshNow() }
                } else if store.runs.isEmpty {
                    OpsCalm(symbol: "moon.zzz", title: "No builds today", detail: quiet)
                } else {
                    Spacer(minLength: 0).frame(maxHeight: 8)
                    VStack(spacing: 5) {
                        ForEach(store.runs.prefix(store.notice == nil ? 4 : 3)) { CIRunRow(store: store, run: $0, now: context.date) }
                    }
                    if let notice = store.notice {
                        Text(notice).font(G.caption).lineLimit(1).frame(height: 20).padding(.top, 5).help(notice)
                    }
                    Spacer(minLength: 0)
                }
            }
        }
    }

    private var note: String {
        if store.hidden > 0 { return store.hidden == 1 ? "1 repo hidden" : "\(store.hidden) repos hidden" }
        if store.cut { return "Only the latest builds" }
        return store.runs.count > 4 ? "+\(store.runs.count - 4) more" : ""
    }

    private var quiet: String {
        if store.hidden > 0 { return "GitHub wouldn't show builds for \(store.hidden == 1 ? "one repository" : "\(store.hidden) repositories")." }
        return store.watched == 0 ? "You haven't pushed anything in two weeks." : "Watching \(store.watched == 1 ? "the repository" : "\(store.watched) repositories") you pushed to lately."
    }
}

private struct CIRunRow: View {
    @ObservedObject var store: CIRadarStore
    let run: CIRadarStore.Run
    let now: Date

    var body: some View {
        HStack(spacing: 7) {
            Button { OpenIn.url(URL(string: run.url)) } label: {
                HStack(spacing: 7) {
                    mark
                    Text(OpsText.clip(OpsText.repo(run.repo), 16)).font(G.bodyStrong).fixedSize()
                    Text(detail).font(G.caption).foregroundStyle(G.secondary).lineLimit(1).frame(maxWidth: .infinity, alignment: .leading)
                    trailing
                }
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .help(help)
            if run.phase == .failed, !run.brokenFile, store.problem == nil {
                if store.rerunning.contains(run.id) {
                    Text("Starting").font(G.caption).foregroundStyle(G.secondary)
                } else {
                    ConfirmChip("Rerun", confirm: "Rerun failed?") { store.rerun(run) }
                }
            }
        }
        .frame(height: 20)
    }

    @ViewBuilder private var mark: some View {
        switch run.phase {
        case .failed: OpsMark(symbol: "xmark", alert: true)
        case .approval: OpsMark(symbol: "hand.raised", alert: true)
        case .running: PulsingDot(active: true).frame(width: 14)
        case .queued: OpsMark(symbol: "clock")
        case .passed: OpsMark(symbol: "checkmark")
        }
    }

    private var detail: String {
        if run.phase == .failed { return run.brokenFile ? "The workflow file has an error" : run.failedAt ?? run.workflow }
        return run.branch.isEmpty ? run.workflow : "\(run.workflow) on \(run.branch)"
    }

    @ViewBuilder private var trailing: some View {
        switch run.phase {
        case .running:
            let clock = store.clock(now), elapsed = clock.timeIntervalSince(run.started)
            if let p = run.progress(at: clock), let typical = run.typical {
                MeterBar(value: p).frame(width: 54)
                time(elapsed > typical ? "\(OpsText.minutes(elapsed)), slow" : "\(OpsText.minutes(elapsed)) of \(OpsText.minutes(typical))")
            } else {
                time(OpsText.minutes(elapsed))
            }
        case .queued: time("Queued")
        case .approval: Text("Needs approval").font(G.caption).foregroundStyle(G.alert).fixedSize()
        case .failed, .passed: time(DateText.short(run.updated, from: now))
        }
    }

    private func time(_ s: String) -> some View {
        Text(s).font(G.number(10.5, weight: .medium)).foregroundStyle(G.secondary).fixedSize()
    }

    private var help: String {
        var lines = ["\(run.repo): \(run.workflow)" + (run.branch.isEmpty ? "" : " on \(run.branch)")]
        if let step = run.failedAt { lines.append("Failed at \(step)") }
        if let typical = run.typical { lines.append("Usually takes \(OpsText.minutes(typical))") }
        return lines.joined(separator: "\n")
    }
}
