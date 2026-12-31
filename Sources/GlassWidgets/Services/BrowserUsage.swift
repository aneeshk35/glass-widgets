import AppKit

/// What the last check found for one service in the browser.
struct BrowserAccount: Equatable {
    var signedIn: Bool
    /// "Max plan", or nil.
    var plan: String?
    /// "Chrome", "Comet", …
    var browser: String
    var at: Date
    /// Signed in, but the last check couldn't read the numbers (the service changed, or was down).
    var problem = false
    /// The site's bot check turned the request away (often a VPN). Not a sign-in problem.
    var blocked = false
}

/// Usage read with the sign-ins already in the person's browser (Chrome, Comet, Brave, Arc or
/// Edge), so nobody has to sign in again. Turning it on shows macOS's own prompt to let Glass
/// Widgets use the browser's "Safe Storage" key; after that, every few minutes while AI limits is
/// on, the browser's cookies for claude.ai, chatgpt.com, grok.com and cursor.com are read and sent only to
/// that same site to ask for the usage numbers. Nothing is saved except whether this is turned on.
final class BrowserUsage: ObservableObject {
    @Published private(set) var accounts: [AISite: BrowserAccount] = [:]
    @Published private(set) var linked: Bool
    @Published private(set) var linking = false
    /// Why turning it on didn't work, shown on the Accounts page.
    @Published private(set) var linkError: String?
    @Published private(set) var checking: Set<AISite> = []

    static let sites: [AISite] = [.claude, .chatgpt, .grok, .grokBot]
    static let interval: TimeInterval = 5 * 60
    /// Numbers this old aren't shown.
    static let staleAfter: TimeInterval = 30 * 60

    private let defaults = AppEnv.defaults
    private let queue = DispatchQueue(label: "browser-usage", qos: .utility)
    /// The cookie key, in memory only, so macOS asks at most once per launch. Only touched on `queue`.
    private var queueKey: Data?
    /// Bumped by link and unlink, so a check that started before can't bring old results (or the key) back.
    private var generation = 0
    /// macOS said no. Nothing asks again until the person clicks the button.
    @Published private(set) var denied = false
    /// The key macOS gave doesn't decrypt the sign-ins any more; Sign in asks for it again.
    @Published private(set) var keyBroken = false
    /// macOS won't let Glass Widgets read the browser's folder at all (privacy protection).
    @Published private(set) var folderBlocked = false
    private var timer: Timer?
    private var started = false
    private var lastRun: [AISite: Date] = [:]
    private var followUps: [AISite: [DispatchWorkItem]] = [:]

    init() {
        linked = AppEnv.defaults.bool(forKey: "browserUsage.linked")
    }

    /// The browser in use: the one turned on, else the one that would be.
    var browser: ChromiumBrowser? {
        ChromiumBrowser.with(bundleID: defaults.string(forKey: "browserUsage.browser")).flatMap { $0.isInstalled ? $0 : nil }
            ?? ChromiumBrowser.preferred()
    }

    var browserName: String { browser?.name ?? "Chrome" }
    var available: Bool { browser != nil }
    var connected: Bool { linked }

    /// A recent result for this service, if any.
    func account(_ site: AISite, at now: Date = Date()) -> BrowserAccount? {
        guard linked, let a = accounts[site], now.timeIntervalSince(a.at) < Self.staleAfter else { return nil }
        return a
    }

    // MARK: Turning it on and off

    /// The Sign in button: opens the service in the person's own browser, where they're usually
    /// already signed in, and reads the usage from there. The first time, macOS asks once to let
    /// Glass Widgets use the browser's saved sign-ins.
    func signIn(_ site: AISite) {
        openInBrowser(site)
        if !linked || denied || keyBroken { link(then: site) } else { check([site], force: true) }
    }

    /// Asks macOS for the browser's key (the person sees macOS's prompt), then checks every service.
    func link(then site: AISite? = nil) {
        guard !linking else { return }
        guard let browser else {
            linkError = "Install Chrome, Comet, Brave, Arc or Edge, and sign in to your AI accounts there."
            return
        }
        linking = true
        linkError = nil
        generation += 1
        let gen = generation
        queue.async {
            self.queueKey = nil
            let result = ChromeCookies.key(for: browser, ask: true)
            if case .success(let key) = result { self.queueKey = key }
            DispatchQueue.main.async {
                guard gen == self.generation else { return }
                self.linking = false
                switch result {
                case .success:
                    self.denied = false
                    self.keyBroken = false
                    self.linked = true
                    self.defaults.set(true, forKey: "browserUsage.linked")
                    self.defaults.set(browser.bundleID, forKey: "browserUsage.browser")
                    self.lastRun = [:]
                    self.start()
                    self.checkAll(force: true)
                    if let site { self.followUp(site) }
                case .failure(let failure):
                    self.linkError = Self.message(failure, browser: browser)
                }
            }
        }
    }

    /// Stops using the browser's sign-ins and forgets the key and every number read with it.
    func unlink() {
        generation += 1
        queue.async { self.queueKey = nil }
        linked = false
        linking = false
        denied = false
        keyBroken = false
        linkError = nil
        accounts = [:]
        checking = []
        lastRun = [:]
        followUps.values.flatMap { $0 }.forEach { $0.cancel() }
        followUps = [:]
        defaults.removeObject(forKey: "browserUsage.linked")
        defaults.removeObject(forKey: "browserUsage.browser")
        for site in Self.sites { Services.shared.limits.clear(site: site, source: .browser) }
        updateTimer()
    }

    static func message(_ failure: ChromeCookies.Failure, browser: ChromiumBrowser) -> String {
        switch failure {
        case .denied: return "macOS didn't allow it. Click Sign in again and choose Always Allow."
        case .missing: return "\(browser.name) hasn't set up its sign-in storage yet. Open \(browser.name) once, then try again."
        case .locked: return "Your Mac's keychain is locked. Unlock your Mac and try again."
        case .notInstalled: return "\(browser.name) isn't installed."
        case .unreadable: return "Couldn't read \(browser.name)'s sign-ins."
        }
    }

    // MARK: Checking

    /// Called when AI limits is shown or the Accounts page opens. Cheap while not turned on.
    func start() {
        if !started {
            started = true
            NotificationCenter.default.addObserver(forName: .widgetsVisibilityChanged, object: nil, queue: .main) { [weak self] _ in
                self?.tick()
            }
        }
        updateTimer()
        DispatchQueue.main.async { self.tick() }
    }

    /// Opens the service in the browser (to sign in there), then checks again a few times.
    func openInBrowser(_ site: AISite) {
        let url = Self.url(site)
        if let browser, let app = NSWorkspace.shared.urlForApplication(withBundleIdentifier: browser.bundleID) {
            NSWorkspace.shared.open([url], withApplicationAt: app, configuration: NSWorkspace.OpenConfiguration())
        } else {
            NSWorkspace.shared.open(url)
        }
        guard linked else { return }
        followUp(site)
    }

    /// Checks again while the person may still be signing in.
    private func followUp(_ site: AISite) {
        followUps[site]?.forEach { $0.cancel() }
        followUps[site] = [20.0, 60.0, 180.0].map { delay in
            let work = DispatchWorkItem { [weak self] in self?.check([site], force: true) }
            DispatchQueue.main.asyncAfter(deadline: .now() + delay, execute: work)
            return work
        }
    }

    func refresh() { checkAll(force: true) }

    private func updateTimer() {
        let needed = started && linked
        if needed, timer == nil {
            timer = Timer.scheduledTimer(withTimeInterval: 60, repeats: true) { [weak self] _ in self?.tick() }
            timer?.tolerance = 15
        } else if !needed {
            timer?.invalidate()
            timer = nil
        }
    }

    /// Only while AI limits could be seen.
    private func tick() {
        guard linked, WidgetManager.shared.anyVisible, WidgetManager.shared.isEnabled(.aiLimits) else { return }
        checkAll(force: false)
    }

    /// Services hidden from the AI widgets aren't checked at all.
    private func checkAll(force: Bool) { check(Self.sites.filter(Settings.shared.shows), force: force) }

    /// One background job per call: the key is read at most once, and the browser's cookie file
    /// once for all the services due.
    private func check(_ sites: [AISite], force: Bool) {
        guard linked, let browser else { return }
        let now = Date()
        let due = sites.filter { site in
            guard !checking.contains(site) else { return false }
            guard let last = lastRun[site] else { return true }
            return FeatureStore.isDue(last, every: force ? 10 : Self.interval - 5, now: now)
        }
        guard !due.isEmpty else { return }
        due.forEach { lastRun[$0] = now; checking.insert($0) }
        let gen = generation
        queue.async {
            // After a relaunch the key is read again. Nobody clicked, so macOS isn't allowed to ask here;
            // the Allow again button does that.
            if self.queueKey == nil {
                switch ChromeCookies.key(for: browser, ask: false) {
                case .success(let key):
                    UsageCheckLog.note("key: \(browser.name) ok")
                    self.queueKey = key
                    DispatchQueue.main.async {
                        guard gen == self.generation, self.denied else { return }
                        self.denied = false
                        self.linkError = nil
                    }
                case .failure(let failure):
                    UsageCheckLog.note("key: \(browser.name) failed \(failure)")
                    DispatchQueue.main.async {
                        guard gen == self.generation else { return }
                        due.forEach { self.checking.remove($0) }
                        if failure == .locked { return }   // try again next time
                        self.denied = failure == .denied
                        self.linkError = Self.message(failure, browser: browser)
                    }
                    return
                }
            }
            guard let key = self.queueKey else { return }
            let blocked = ChromeCookies.folderBlocked(browser)
            DispatchQueue.main.async {
                guard gen == self.generation else { return }
                self.folderBlocked = blocked
                if blocked {
                    self.linkError = "macOS is blocking Glass Widgets from reading \(browser.name)'s folder. Turn Glass Widgets on in Full Disk Access, then click Sign in again."
                } else if self.linkError?.hasPrefix("macOS is blocking") == true {
                    self.linkError = nil
                }
            }
            if blocked {
                DispatchQueue.main.async { due.forEach { self.checking.remove($0) } }
                return
            }
            let domains = due.map(Self.domain)
            let jars = ChromeCookies.jars(domains: domains,
                                          isSession: Dictionary(uniqueKeysWithValues: due.map { (Self.domain($0), Self.isSessionCookie($0)) }),
                                          browser: browser, key: key)
            if jars.values.contains(where: { if case .undecryptable = $0 { return true } else { return false } }) {
                // Ask macOS for the key again next time, and let Sign in do it now.
                self.queueKey = nil
                DispatchQueue.main.async {
                    guard gen == self.generation else { return }
                    self.keyBroken = true
                    self.linkError = "Couldn't unlock \(browser.name)'s sign-ins. Click Sign in to allow it again."
                }
            }
            for site in due {
                let jar = jars[Self.domain(site)] ?? .readFailed
                Task {
                    let result: ChromeUsageClient.Result
                    switch jar {
                    case .signedIn(let cookies): result = await ChromeUsageClient(browser: browser, cookies: cookies).check(site)
                    case .noSession: result = .signedOut
                    case .readFailed, .undecryptable: result = .failed
                    }
                    UsageCheckLog.note("result: \(site.rawValue) \(Self.describe(result))")
                    await MainActor.run {
                        guard gen == self.generation else { return }
                        self.checking.remove(site)
                        self.apply(site, result, browser: browser)
                    }
                }
            }
        }
    }

    private func apply(_ site: AISite, _ result: ChromeUsageClient.Result, browser: ChromiumBrowser) {
        guard linked else { return }
        let now = Date()
        switch result {
        case .ok(let windows, let plan):
            linkError = nil
            accounts[site] = BrowserAccount(signedIn: true, plan: plan, browser: browser.name, at: now)
            Services.shared.limits.update(site: site, windows: windows, source: .browser, asOf: now)
        case .signedOut:
            linkError = nil
            accounts[site] = BrowserAccount(signedIn: false, plan: nil, browser: browser.name, at: now)
            Services.shared.limits.clear(site: site, source: .browser)
        case .failed, .blocked:
            // Still signed in as far as anyone knows: keep the account fresh and say the check
            // failed. The numbers themselves age out in the widget on their own.
            var a = accounts[site] ?? BrowserAccount(signedIn: true, plan: nil, browser: browser.name, at: now)
            if !a.signedIn { a.signedIn = true }
            a.at = now
            a.problem = true
            a.blocked = result == .blocked
            accounts[site] = a
        }
    }

    static func describe(_ result: ChromeUsageClient.Result) -> String {
        switch result {
        case .ok(let windows, let plan): return "ok \(windows.count) windows [\(windows.map(\.id).joined(separator: ","))]\(plan.map { ", " + $0 } ?? "")"
        case .signedOut: return "signed out"
        case .failed: return "failed"
        case .blocked: return "blocked by the site's bot check"
        }
    }

    // MARK: Per service

    static func domain(_ site: AISite) -> String {
        switch site {
        case .claude: return "claude.ai"
        case .chatgpt: return "chatgpt.com"
        case .grok: return "grok.com"
        case .gemini: return "gemini.google.com"
        // Grok Bot is made by the Cursor team, and its usage is metered on the Cursor account.
        case .grokBot: return "cursor.com"
        }
    }

    /// The cookie each site sets once you're signed in. Without it there's nothing to ask.
    static func isSessionCookie(_ site: AISite) -> (String) -> Bool {
        switch site {
        case .claude: return { $0 == "sessionKey" }
        case .chatgpt: return { $0.hasPrefix("__Secure-next-auth.session-token") }
        case .grok: return { $0 == "sso" || $0 == "sso-rw" }
        case .gemini: return { _ in false }
        case .grokBot: return { $0 == "WorkosCursorSessionToken" }
        }
    }

    /// Where "Open" goes: the page that shows usage when the site has one, else the home page.
    static func url(_ site: AISite) -> URL {
        switch site {
        case .claude: return URL(string: "https://claude.ai/settings/usage")!
        case .chatgpt: return URL(string: "https://chatgpt.com/")!
        case .grok: return URL(string: "https://grok.com/")!
        case .gemini: return URL(string: "https://gemini.google.com/")!
        case .grokBot: return URL(string: "https://cursor.com/dashboard")!
        }
    }
}

/// Asks one service for its usage numbers with the browser's cookies, the way the service's own
/// settings page does. Requests go only to that service's own site.
struct ChromeUsageClient {
    enum Result: Equatable {
        case ok([UsageWindow], plan: String?)
        case signedOut
        case failed
        /// Turned away by the site's bot check or a region block, not by the sign-in.
        case blocked
    }

    let browser: ChromiumBrowser
    let cookies: [String: String]

    private static let session: URLSession = {
        let c = URLSessionConfiguration.ephemeral
        c.httpCookieStorage = nil
        c.httpShouldSetCookies = false
        c.urlCache = nil
        c.timeoutIntervalForRequest = 15
        return URLSession(configuration: c)
    }()

    func check(_ site: AISite) async -> Result {
        switch site {
        case .claude: return await claude()
        case .chatgpt: return await chatgpt()
        case .grok: return await grok()
        case .grokBot: return await grokBot()
        case .gemini: return .failed
        }
    }

    private struct Reply {
        var status: Int
        var json: Bool
        var body: Data
        /// A Cloudflare challenge or region block page.
        var blocked: Bool
    }

    /// `only` limits which cookies go along. `asBrowser` sends the browser's user agent plus
    /// Origin and Referer, for the one endpoint (Grok's POST) that wants them; everything else goes
    /// out as a plain app request, the way the tools that work today do it.
    private func send(_ url: URL, method: String = "GET", body: Data? = nil, bearer: String? = nil,
                      only: Set<String>? = nil, asBrowser: Bool = false) async -> Reply? {
        // Never follow a redirect to another site with these cookies.
        let jar = only.map { names in cookies.filter { names.contains($0.key) } } ?? cookies
        guard let host = url.host, jar.isEmpty == false else { return nil }
        var request = URLRequest(url: url)
        request.httpMethod = method
        request.httpBody = body
        request.setValue(jar.map { "\($0.key)=\($0.value)" }.joined(separator: "; "), forHTTPHeaderField: "Cookie")
        request.setValue(method == "POST" ? "*/*" : "application/json", forHTTPHeaderField: "Accept")
        request.setValue("en-US,en;q=0.9", forHTTPHeaderField: "Accept-Language")
        if asBrowser {
            request.setValue(browser.userAgent, forHTTPHeaderField: "User-Agent")
            request.setValue("https://\(host)", forHTTPHeaderField: "Origin")
            request.setValue("https://\(host)/", forHTTPHeaderField: "Referer")
        }
        if body != nil { request.setValue("application/json", forHTTPHeaderField: "Content-Type") }
        if let bearer { request.setValue("Bearer \(bearer)", forHTTPHeaderField: "Authorization") }
        let delegate = SameHostRedirects(host: host)
        let label = "\(method) \(host)\(Self.redact(url.path))\(bearer == nil ? "" : " +token")"
        let data: Data, response: URLResponse
        do { (data, response) = try await Self.session.data(for: request, delegate: delegate) } catch {
            UsageCheckLog.note("http: \(label) error \((error as NSError).domain) \((error as NSError).code)")
            return nil
        }
        guard let http = response as? HTTPURLResponse else { return nil }
        let type = (http.value(forHTTPHeaderField: "Content-Type") ?? "").lowercased()
        let json = type.contains("json")
        let head = json ? "" : String(decoding: data.prefix(65_536), as: UTF8.self)
        let blocked = http.value(forHTTPHeaderField: "cf-mitigated")?.lowercased() == "challenge"
            || (!json && (http.statusCode == 403 || http.statusCode == 503) && (head.contains("Just a moment") || head.contains("challenge-platform")))
            || (http.url?.path.contains("app-unavailable-in-region") ?? false)
        UsageCheckLog.note("http: \(label) -> \(http.statusCode) \(json ? "json \(UsageCheckLog.shape(data))" : "\(type.isEmpty ? "?" : type) \(data.count)b")\(blocked ? " BOT-CHECK" : "")\(http.url?.path != url.path ? " redirected" : "")")
        return Reply(status: http.statusCode, json: json, body: data, blocked: blocked)
    }

    /// Paths with account ids in them are logged without the id.
    static func redact(_ path: String) -> String {
        path.split(separator: "/", omittingEmptySubsequences: false).map { part in
            part.count >= 20 && part.contains("-") ? "{id}" : String(part)
        }.joined(separator: "/")
    }

    private func claude() async -> Result {
        // claude.ai only needs the session cookie.
        let only: Set<String> = ["sessionKey"]
        guard let orgs = await send(URL(string: "https://claude.ai/api/organizations")!, only: only) else { return .failed }
        if orgs.blocked { return .blocked }
        if orgs.json, orgs.status == 401 || orgs.status == 403 { return .signedOut }
        guard orgs.status == 200, orgs.json, let list = UsageParsers.claudeOrganizations(orgs.body), !list.isEmpty else {
            return .failed
        }
        var answered = false
        for org in list.prefix(4) {
            guard let r = await send(URL(string: "https://claude.ai/api/organizations/\(org.uuid)/usage")!, only: only) else { continue }
            if r.blocked { return .blocked }
            guard r.status == 200, r.json, let windows = UsageParsers.claudeUsage(r.body) else { continue }
            answered = true
            if !windows.isEmpty { return .ok(windows, plan: org.plan) }
        }
        // "No usage yet" only when a usage reply really said so; failed requests keep the old numbers.
        return answered ? .ok([], plan: list.first?.plan) : .failed
    }

    private func chatgpt() async -> Result {
        let usage = URL(string: "https://chatgpt.com/backend-api/wham/usage")!
        // The usage page answers with the cookies alone for most accounts.
        if let r = await send(usage) {
            if r.blocked { return .blocked }
            if r.status == 200, r.json, let parsed = UsageParsers.codexUsage(r.body) { return .ok(parsed.windows, plan: parsed.plan) }
            // A JSON 403 means this account has no Codex meter.
            if r.status == 403, r.json { return .ok([], plan: nil) }
        }
        // Otherwise with the session's access token, which stays in this function.
        guard let s = await send(URL(string: "https://chatgpt.com/api/auth/session")!) else { return .failed }
        if s.blocked { return .blocked }
        guard s.status == 200, s.json else { return s.json && (s.status == 401 || s.status == 403) ? .signedOut : .failed }
        guard let session = (try? JSONSerialization.jsonObject(with: s.body)) as? [String: Any],
              let token = session["accessToken"] as? String, !token.isEmpty,
              token.unicodeScalars.allSatisfy({ $0.value > 0x20 && $0.value < 0x7F }) else { return .signedOut }
        guard let r = await send(usage, bearer: token) else { return .failed }
        if r.blocked { return .blocked }
        if r.status == 200, r.json, let parsed = UsageParsers.codexUsage(r.body) { return .ok(parsed.windows, plan: parsed.plan) }
        if r.status == 403, r.json { return .ok([], plan: nil) }
        if r.status == 401, r.json { return .signedOut }
        return .failed
    }

    /// Grok Bot's weekly allowance, from the same status call its own Usage & billing page makes.
    private func grokBot() async -> Result {
        let only: Set<String> = ["WorkosCursorSessionToken"]
        let url = URL(string: "https://cursor.com/api/dashboard/get-sand-usage-status")!
        guard let r = await send(url, method: "POST", body: Data("{}".utf8), only: only, asBrowser: true) else { return .failed }
        if r.blocked { return .blocked }
        if r.json, r.status == 401 || r.status == 403 { return .signedOut }
        guard r.status == 200, r.json, let parsed = UsageParsers.grokBotUsage(r.body) else { return .failed }
        return .ok(parsed.windows, plan: parsed.plan)
    }

    /// Grok's chat modes, each with its own allowance.
    static let grokModes = ["auto", "fast", "expert", "heavy"]

    private func grok() async -> Result {
        var windows: [UsageWindow] = []
        var signedOut = 0
        var blocked = 0
        for mode in Self.grokModes {
            let body = try? JSONSerialization.data(withJSONObject: ["requestKind": "DEFAULT", "modelName": mode])
            guard let r = await send(URL(string: "https://grok.com/rest/rate-limits")!, method: "POST", body: body, asBrowser: true) else { continue }
            if r.blocked { blocked += 1; continue }
            if r.status == 401 { signedOut += 1; continue }
            if r.status == 403 {
                // Only a reply that names the account means signed out; anything else is the bot check.
                let text = String(decoding: r.body.prefix(4096), as: UTF8.self).lowercased()
                let account = ["blocked-user", "user is blocked", "invalid-credentials", "bad-credentials", "unauthenticated", "session not found"]
                if account.contains(where: text.contains) { signedOut += 1 } else { blocked += 1 }
                continue
            }
            guard r.status == 200, r.json, let w = UsageParsers.grokRateLimit(r.body, model: mode) else { continue }
            windows.append(w)
        }
        if !windows.isEmpty { return .ok(windows, plan: nil) }
        if signedOut > 0 { return .signedOut }
        return blocked > 0 ? .blocked : .failed
    }
}

/// Lets a request follow redirects only on its own host, so the cookies never go anywhere else.
private final class SameHostRedirects: NSObject, URLSessionTaskDelegate {
    let host: String
    init(host: String) { self.host = host }

    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest) async -> URLRequest? {
        request.url?.host == host && request.url?.scheme == "https" ? request : nil
    }
}
