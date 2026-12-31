import SwiftUI

/// Why a widget of this group has nothing fresh to show, in words for the person reading it.
struct OpsProblem: Error, Equatable {
    enum Kind: Equatable {
        case noTool, signedOut, needsKey, locked, badKey, offline, limited, failed
    }
    var kind: Kind
    var service: String
    /// A sentence of its own, for problems that need more than the usual words.
    var detail: String?
    /// When a rate limit ends.
    var until: Date?
    /// The service's own words for turning something down, and the web status it came with.
    var reason: String?
    var http: Int?

    init(_ kind: Kind, _ service: String, _ detail: String? = nil, until: Date? = nil) {
        self.kind = kind; self.service = service; self.detail = detail; self.until = until
    }

    var text: String {
        if let detail { return detail }
        switch kind {
        case .noTool: return "This widget uses GitHub's own command-line tool, gh. Install it, then sign in."
        case .signedOut: return "GitHub is signed out. Run gh auth login in Terminal and this fills in by itself."
        case .needsKey: return "Add your \(service) key to see this."
        case .locked: return "Your \(service) key is locked. Unlock it under Accounts."
        case .badKey: return "\(service) no longer accepts your key. Add a new one."
        case .offline: return "Can't reach \(service). It will try again by itself."
        case .limited: return "\(service) is limiting requests from your account\(until.map { ". Back at \(OpsText.time($0))" } ?? " for a while")."
        case .failed: return "Couldn't read \(service). It will try again by itself."
        }
    }

    /// For the corner of a widget that still shows older data.
    var short: String {
        switch kind {
        case .noTool: return "gh is missing"
        case .signedOut: return "Signed out"
        case .needsKey: return "No key"
        case .locked: return "Key locked"
        case .badKey: return "Key refused"
        case .offline: return "Offline"
        case .limited: return "Rate limited"
        case .failed: return "Couldn't check"
        }
    }

    var needsYou: Bool { [.noTool, .signedOut, .needsKey, .locked, .badKey].contains(kind) }

    var glance: Glance {
        switch kind {
        case .noTool: return Glance(value: "", caption: "install gh", art: .symbol("arrow.down.circle"))
        case .signedOut: return Glance(value: "", caption: "gh is signed out", art: .symbol("person.crop.circle.badge.xmark"), alert: true)
        case .needsKey: return Glance(value: "", caption: "add a \(service) key", art: .symbol("key"))
        case .locked: return Glance(value: "", caption: "key locked", art: .symbol("lock"), alert: true)
        case .badKey: return Glance(value: "", caption: "key refused", art: .symbol("key.slash"), alert: true)
        case .offline: return Glance(value: "", caption: "offline", art: .symbol("wifi.slash"))
        case .limited: return Glance(value: "", caption: until.map { "back at \(OpsText.time($0))" } ?? "rate limited", art: .symbol("hourglass"))
        case .failed: return Glance(value: "", caption: "couldn't check", art: .symbol("exclamationmark.triangle"))
        }
    }
}

/// What the five widgets here share: a problem, the age of the last good data, and a pace that changes.
class OpsStore: FeatureStore {
    @Published var problem: OpsProblem?
    /// When the shown data was last known to be right. nil until the first good answer.
    @Published var checkedAt: Date?
    /// The outcome of something the person just did, shown for a few seconds.
    @Published private(set) var notice: String?
    private var noticeCount = 0

    var usualPace: TimeInterval { 120 }
    private lazy var pace: TimeInterval = usualPace
    override var interval: TimeInterval { pace }

    /// Changes how often this store refreshes. Main thread.
    func setPace(_ seconds: TimeInterval) {
        guard !isSample, seconds != pace else { return }
        pace = seconds
        updateActive()
    }

    /// Records a refresh that didn't work, keeping whatever is on screen.
    func fail(_ p: OpsProblem) {
        publish {
            if self.problem != p { self.problem = p }
            switch p.kind {
            // Signing in happens in a terminal, so look again soon. Neither check costs anything.
            case .signedOut, .noTool: self.setPace(30)
            case .needsKey, .locked, .badKey: self.setPace(600)
            case .limited: self.setPace(max(60, min((p.until?.timeIntervalSinceNow ?? 120) + 5, 3600)))
            case .offline, .failed: self.setPace(60)
            }
        }
    }

    /// Records a refresh that worked. Main thread, inside `publish`.
    func succeed(pace: TimeInterval? = nil) {
        if problem != nil { problem = nil }
        checkedAt = Date()
        setPace(pace ?? usualPace)
    }

    func say(_ text: String) {
        publish {
            self.notice = text
            self.noticeCount += 1
            let n = self.noticeCount
            DispatchQueue.main.asyncAfter(deadline: .now() + 9) { if self.noticeCount == n { self.notice = nil } }
        }
    }

    /// The time to measure running things by: while a service can't be reached, they stand still at
    /// the last known moment instead of seeming to run on.
    func clock(_ now: Date) -> Date { problem == nil ? now : checkedAt ?? now }

    /// The simple look while there's nothing true to show, or nil when there is.
    func placeholder() -> Glance? {
        guard checkedAt == nil else { return nil }
        return problem?.glance ?? Glance(value: "", caption: "checking", art: .symbol("ellipsis"))
    }

    /// Old numbers shouldn't pass for current ones in the simple look either.
    func aged(_ g: Glance, at now: Date) -> Glance {
        guard problem != nil, let checkedAt, now.timeIntervalSince(checkedAt) > 600 else { return g }
        var g = g
        g.caption = "as of \(DateText.short(checkedAt, from: now)) ago"
        g.alert = false
        return g
    }

    // MARK: Services with a key

    private var keyObserver: NSObjectProtocol?

    /// Whether macOS wants to ask before it hands over a key that `Secrets.values` just didn't return.
    /// That's noted on the main thread, so this has to look there too.
    static func isLocked(_ key: ServiceKey) async -> Bool { await MainActor.run { Secrets.shared.locked.contains(key) } }

    /// Follows changes on the Accounts page. Main thread; safe to call again.
    func followKeys() {
        guard !isSample, keyObserver == nil else { return }
        keyObserver = NotificationCenter.default.addObserver(forName: .serviceKeysChanged, object: nil, queue: .main) { [weak self] _ in
            guard let self, self.enabled else { return }
            self.refreshNow()
        }
    }
}

enum OpsText {
    /// "3:40 PM", or the person's own clock style.
    static func time(_ date: Date) -> String { date.formatted(date: .omitted, time: .shortened) }

    /// Cuts names that would push everything else off a row.
    static func clip(_ s: String, _ n: Int) -> String { s.count <= n ? s : s.prefix(n - 1).trimmingCharacters(in: .whitespaces) + "…" }

    /// "api" from "acme/api".
    static func repo(_ full: String) -> String { full.split(separator: "/").last.map(String.init) ?? full }

    static func minutes(_ s: TimeInterval) -> String {
        if s < 60 { return "\(max(0, Int(s)))s" }
        let m = Int((s / 60).rounded(.down))
        return m >= 60 ? "\(m / 60)h \(m % 60)m" : "\(m)m"
    }

    static func string(_ any: Any?) -> String? { (any as? String).flatMap { $0.isEmpty ? nil : $0 } }
    static func int(_ any: Any?) -> Int? { (any as? NSNumber)?.intValue ?? (any as? String).flatMap { Int($0) } }
}

// MARK: - Views

/// The widget's name, and on the right either what matters or why the data is old.
struct OpsHeader: View {
    let title: String
    let symbol: String
    var note = ""
    var alert = false
    let problem: OpsProblem?
    let checkedAt: Date?
    let now: Date

    var body: some View {
        WidgetHeader(title, symbol) {
            if let problem, let checkedAt {
                Text("\(problem.short), \(age(checkedAt))")
                    .font(G.caption).foregroundStyle(problem.needsYou ? G.alert : G.secondary).lineLimit(1)
                    .help(problem.text)
            } else if checkedAt != nil, !note.isEmpty {
                Text(note).font(G.caption).foregroundStyle(alert ? G.alert : G.secondary).lineLimit(1)
            }
        }
    }

    private func age(_ date: Date) -> String {
        let s = DateText.short(date, from: now)
        return s == "now" ? "just now" : "\(s) old"
    }
}

/// Fills a widget that has nothing to show: still loading, or a problem with its next step.
struct OpsHint: View {
    let problem: OpsProblem?
    let retry: () -> Void

    var body: some View {
        if let problem {
            switch problem.kind {
            case .signedOut:
                VStack(alignment: .leading, spacing: 9) {
                    Text(problem.text).font(G.body).foregroundStyle(G.secondary).lineLimit(3).fixedSize(horizontal: false, vertical: true)
                    HStack(spacing: 8) {
                        Text("gh auth login").font(.system(size: 11.5, weight: .medium, design: .monospaced))
                        CopyChip("Copy", text: "gh auth login")
                    }
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
            case .noTool:
                SetupHint(problem.text, button: "Get GitHub CLI") { OpenIn.url(CommandTool.gh.website) }
            case .needsKey, .locked, .badKey:
                SetupHint(problem.text, button: "Open Accounts") { MainWindowController.shared.show(.accounts) }
            case .limited:
                // Asking again before the limit ends can't work, so there's no button.
                SetupHint(problem.text)
            case .offline, .failed:
                SetupHint(problem.text, button: "Try again", action: retry)
            }
        } else {
            HStack(spacing: 8) {
                PulsingDot(active: true)
                Text("Checking").font(G.body).foregroundStyle(G.secondary)
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
        }
    }
}

/// Nothing to do, said calmly.
struct OpsCalm: View {
    let symbol: String
    let title: String
    let detail: String

    var body: some View {
        HStack(spacing: 12) {
            Image(systemName: symbol).font(.system(size: 26, weight: .light)).foregroundStyle(G.primary)
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(G.bodyStrong)
                Text(detail).font(G.caption).foregroundStyle(G.secondary).lineLimit(2).fixedSize(horizontal: false, vertical: true)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
    }
}

/// A small symbol at the start of a row, lit when the row needs the person.
struct OpsMark: View {
    let symbol: String
    var alert = false

    var body: some View {
        Image(systemName: symbol).font(.system(size: 10, weight: .semibold))
            .foregroundStyle(alert ? G.alert : G.secondary).frame(width: 14)
    }
}

// MARK: - GitHub

/// Every GitHub request here goes through the person's own `gh`, so this app never sees a token.
/// Knows who is signed in and when a rate limit ends, so three widgets don't each find out.
actor GitHubOps {
    static let shared = GitHubOps()

    struct Reply {
        var data: [String: Any]
        /// GitHub left something out, usually an organization that wants single sign-on again.
        var partial: Bool
    }

    private var login: (name: String, at: Date)?
    private var checking: Task<Result<String, OpsProblem>, Never>?
    private var limits: [String: Date] = [:]

    /// The signed-in person's name, from one check shared by every widget here.
    func viewer() async -> Result<String, OpsProblem> {
        if let login, Date().timeIntervalSince(login.at) < 600 { return .success(login.name) }
        if let checking { return await checking.value }
        let task = Task { () -> Result<String, OpsProblem> in
            switch await Self.graphql("query { viewer { login } }") {
            case .failure(let p): return .failure(p)
            case .success(let r):
                guard let name = (r.data["viewer"] as? [String: Any])?["login"] as? String else { return .failure(OpsProblem(.failed, "GitHub")) }
                return .success(name)
            }
        }
        checking = task
        let result = await task.value
        checking = nil
        if case .success(let name) = result { login = (name, Date()) }
        return result
    }

    private func blocked(_ resource: String) -> OpsProblem? {
        guard let until = limits[resource], until > Date() else { return nil }
        return OpsProblem(.limited, "GitHub", until: until)
    }

    private func signedOut() { login = nil }
    private func limit(_ resource: String, until: Date) { limits[resource] = until }

    static func graphql(_ query: String, _ variables: [String: String] = [:]) async -> Result<Reply, OpsProblem> {
        if let p = await shared.blocked("graphql") { return .failure(p) }
        var args = ["api", "graphql", "-f", "query=\(query)"]
        for (k, v) in variables.sorted(by: { $0.key < $1.key }) { args += ["-f", "\(k)=\(v)"] }
        guard let out = await Shell.run("gh", args, env: quiet, timeout: 25) else { return .failure(OpsProblem(.noTool, "GitHub")) }
        // A reply can carry both data and errors, and then gh exits with 1.
        if !out.timedOut, let reply = reply(out.json) { return .success(reply) }
        return .failure(await settle(classify(out), "graphql"))
    }

    /// `jq` trims the reply before it reaches this app; GitHub's own are many times larger.
    static func rest(_ path: String, jq: String? = nil, method: String = "GET") async -> Result<Any?, OpsProblem> {
        if let p = await shared.blocked("core") { return .failure(p) }
        var args = ["api", path, "--method", method, "-H", "X-GitHub-Api-Version: 2022-11-28"]
        if let jq { args += ["--jq", jq] }
        guard let out = await Shell.run("gh", args, env: quiet, timeout: 25) else { return .failure(OpsProblem(.noTool, "GitHub")) }
        if out.ok { return .success(out.json) }
        return .failure(await settle(classify(out), "core"))
    }

    private static let quiet = ["GH_PROMPT_DISABLED": "1", "GH_NO_UPDATE_NOTIFIER": "1"]

    private static func settle(_ p: OpsProblem, _ resource: String) async -> OpsProblem {
        if p.kind == .signedOut { await shared.signedOut() }
        guard p.kind == .limited else { return p }
        var until = Date().addingTimeInterval(120)
        // Asking how much is left is free. With requests left it's the short, unannounced kind of limit.
        if let out = await Shell.run("gh", ["api", "rate_limit", "--jq", ".resources.\(resource)"], env: quiet),
           let r = out.json as? [String: Any], OpsText.int(r["remaining"]) == 0, let reset = DateText.parse(r["reset"]) {
            until = max(reset, Date().addingTimeInterval(30))
        }
        await shared.limit(resource, until: until)
        return OpsProblem(.limited, "GitHub", until: until)
    }

    /// The data of a GraphQL reply, or nil when it holds none worth using.
    static func reply(_ json: Any?) -> Reply? {
        guard let root = json as? [String: Any], let data = root["data"] as? [String: Any],
              data.contains(where: { !($0.value is NSNull) }) else { return nil }
        let errors = root["errors"] as? [[String: Any]] ?? []
        guard !errors.contains(where: { ($0["type"] as? String) == "RATE_LIMITED" }) else { return nil }
        return Reply(data: data, partial: !errors.isEmpty)
    }

    static func classify(_ out: Shell.Output) -> OpsProblem {
        if out.timedOut { return OpsProblem(.offline, "GitHub", "GitHub took too long to answer. It will try again by itself.") }
        // gh ends with 4 when it has no account at all.
        if out.status == 4 { return OpsProblem(.signedOut, "GitHub") }
        let err = out.err.lowercased()
        if err.contains("http 401") || err.contains("bad credentials") { return OpsProblem(.signedOut, "GitHub") }
        if err.contains("rate limit") || out.out.contains("RATE_LIMITED") { return OpsProblem(.limited, "GitHub") }
        let network = ["error connecting to", "dial tcp", "no such host", "connection refused", "connection reset", "i/o timeout",
                       "network is unreachable", "tls handshake", "proxyconnect", "context deadline exceeded"]
        if network.contains(where: err.contains) { return OpsProblem(.offline, "GitHub") }
        var p = OpsProblem(.failed, "GitHub", err.contains("http 5") ? "GitHub is having trouble. It will try again by itself." : nil)
        p.reason = refusal(out.json)
        if let r = err.range(of: "http ") { p.http = Int(err[r.upperBound...].prefix(3)) }
        return p
    }

    /// GitHub's own reason for turning an action down, or nil.
    static func refusal(_ json: Any?) -> String? {
        let root = json as? [String: Any]
        return OpsText.string((root?["errors"] as? [[String: Any]])?.first?["message"]) ?? OpsText.string(root?["message"])
    }
}
