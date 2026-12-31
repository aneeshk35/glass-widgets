import AppKit
import WebKit

enum AccountState: Equatable {
    case signedOut
    case checking
    /// Signed in. `detail` is a short non-identifying label such as "Pro plan", or nil.
    case signedIn(detail: String?)
    /// Was signed in but the session stopped working, e.g. "Sign in again".
    case needsAttention(String)
    /// This service can't be signed in to here, with the reason (Gemini).
    case unsupported(String)
}

/// Sign-ins to AI services, used only to read usage limits.
///
/// Each service gets its own persistent WebKit data store, so its cookies live apart from
/// everything else and signing out deletes them. Usage is read by a hidden web view that opens a
/// tiny page on the service's own site and calls the endpoints the site's own settings page uses.
/// Only the numbers are kept; response bodies, cookies and tokens stay in memory and are never
/// logged or saved. Call from the main thread; everything publishes on the main thread.
final class AIAccounts: ObservableObject {
    @Published private(set) var states: [AISite: AccountState] = [:]
    /// Set while signed in but the last check couldn't read the numbers ("Couldn't read usage").
    @Published private(set) var problems: [AISite: String] = [:]
    /// When each service was last checked, successfully or not.
    @Published private(set) var lastChecked: [AISite: Date] = [:]

    /// Services that can be signed in to here.
    static let supported: [AISite] = [.claude, .chatgpt, .grok]
    static let geminiReason = "Gemini has no usage meter. Glass Widgets shows when Gemini says you've hit a limit."
    static let interval: TimeInterval = 5 * 60

    private let defaults = AppEnv.defaults
    private var started = false
    private var timer: Timer?
    private var visibilityObserver: NSObjectProtocol?
    private var nextDue: [AISite: Date] = [:]
    private var failures: [AISite: Int] = [:]
    private var inFlight: Set<AISite> = []
    /// Bumped on sign-out so a check that was already running can't sign the service back in.
    private var generation: [AISite: Int] = [:]
    private var engineStorage: AccountEngine?

    init() {
        for site in AISite.allCases { states[site] = savedState(site) }
    }

    func state(_ site: AISite) -> AccountState { states[site] ?? .signedOut }

    #if DEBUG
    /// `--window-preview` with sample usage: shows a state in memory only, nothing is saved or checked.
    func previewState(_ site: AISite, _ state: AccountState, problem: String? = nil) {
        states[site] = state
        problems[site] = problem
    }
    #endif

    /// Opens a window with the service's real sign-in page.
    func signIn(_ site: AISite) {
        onMain {
            guard Self.supported.contains(site) else { return }
            MainActor.assumeIsolated {
                self.engine().openSignIn(site) { [weak self = self] outcome in self?.signInWindowClosed(site, outcome) }
            }
        }
    }

    /// Deletes everything stored for that service.
    func signOut(_ site: AISite) {
        onMain {
            self.generation[site, default: 0] += 1
            self.inFlight.remove(site)
            MainActor.assumeIsolated {
                let engine = self.engine()
                engine.closeSignIn(site)
                engine.cancel(site)
                engine.removeStore(site)
            }
            for suffix in ["status", "detail"] { self.defaults.removeObject(forKey: self.key(site, suffix)) }
            self.nextDue[site] = nil
            self.failures[site] = nil
            self.problems[site] = nil
            self.lastChecked[site] = nil
            Services.shared.limits.clear(site: site, source: .account)
            self.setState(site, self.savedState(site))
            self.updateTimer()
        }
    }

    /// Checks usage now, whether or not the widget is showing.
    func refresh(_ site: AISite) {
        onMain {
            guard Self.supported.contains(site), self.savedStatus(site) != nil else { return }
            if case .needsAttention = self.state(site) { self.setState(site, .checking) }
            self.fetch(site)
        }
    }

    /// Starts periodic checks for signed-in services. Cheap when nothing is signed in.
    func start() {
        onMain {
            guard !self.started else { return }
            self.started = true
            self.visibilityObserver = NotificationCenter.default.addObserver(
                forName: .widgetsVisibilityChanged, object: nil, queue: .main
            ) { [weak self = self] _ in self?.tick() }
            self.updateTimer()
            // Services start just before the widget's panel is shown, so check on the next turn.
            DispatchQueue.main.async { self.tick() }
        }
    }

    // MARK: Checks

    private var signedInSites: [AISite] {
        Self.supported.filter { if case .signedIn = state($0) { return true } else { return false } }
    }

    /// Polls only while the AI limits widget could be seen.
    private func tick() {
        guard started, WidgetManager.shared.anyVisible, WidgetManager.shared.isEnabled(.aiLimits) else { return }
        let now = Date()
        for site in signedInSites where (nextDue[site] ?? .distantPast) <= now { fetch(site) }
    }

    private func updateTimer() {
        let needed = started && !signedInSites.isEmpty
        if needed, timer == nil {
            timer = Timer.scheduledTimer(withTimeInterval: 60, repeats: true) { [weak self] _ in self?.tick() }
            timer?.tolerance = 15
        } else if !needed {
            timer?.invalidate()
            timer = nil
        }
    }

    private func fetch(_ site: AISite) {
        guard !inFlight.contains(site) else { return }
        inFlight.insert(site)
        let gen = generation[site, default: 0]
        MainActor.assumeIsolated {
            engine().fetch(site) { [weak self] outcome in
                guard let self, self.generation[site, default: 0] == gen else { return }
                self.inFlight.remove(site)
                self.apply(site, outcome)
            }
        }
    }

    /// `outcome` is nil when the window was closed before sign-in was detected. The person may
    /// have finished in the last moment, so check once more in the background.
    private func signInWindowClosed(_ site: AISite, _ outcome: FetchOutcome?) {
        if let outcome {
            generation[site, default: 0] += 1   // supersedes any background check still running
            inFlight.remove(site)
            apply(site, outcome)
        } else {
            fetch(site)
        }
    }

    private func apply(_ site: AISite, _ outcome: FetchOutcome) {
        let now = Date()
        lastChecked[site] = now
        switch outcome {
        case .ok(let windows, let plan):
            markSignedIn(site, plan: plan)
            problems[site] = nil
            failures[site] = 0
            nextDue[site] = now.addingTimeInterval(Self.interval)
            Services.shared.limits.update(site: site, windows: windows, source: .account)
        case .unreadable(let plan):
            markSignedIn(site, plan: plan)
            problems[site] = "Couldn't read usage"
            backOff(site)
        case .signedOut:
            problems[site] = nil
            nextDue[site] = nil
            Services.shared.limits.clear(site: site, source: .account)
            if savedStatus(site) != nil {
                defaults.set("attention", forKey: key(site, "status"))
                setState(site, .needsAttention("Sign in again"))
            } else {
                // Never finished signing in: don't keep the half-made session around.
                setState(site, .signedOut)
                MainActor.assumeIsolated {
                    if !engine().isSigningIn(site) { engine().removeStore(site) }
                }
            }
        case .failed, .challenged, .throttled:
            if savedStatus(site) != nil { problems[site] = "Couldn't read usage" }
            if case .checking = state(site) { setState(site, savedState(site)) }
            backOff(site)
        }
        updateTimer()
    }

    /// 2, 4, 8 … minutes, at most an hour.
    private func backOff(_ site: AISite) {
        let n = min((failures[site] ?? 0) + 1, 6)
        failures[site] = n
        nextDue[site] = Date().addingTimeInterval(min(60 * pow(2, Double(n)), 3600))
    }

    /// A plan the check couldn't read keeps the saved label; one it read replaces it, and no paid plan
    /// (after a downgrade, say) removes it.
    private func markSignedIn(_ site: AISite, plan: PlanLabel) {
        let detail: String?
        switch plan {
        case .unknown: detail = defaults.string(forKey: key(site, "detail"))
        case .known(let label): detail = label
        }
        defaults.set("signedIn", forKey: key(site, "status"))
        if let detail { defaults.set(detail, forKey: key(site, "detail")) } else { defaults.removeObject(forKey: key(site, "detail")) }
        setState(site, .signedIn(detail: detail))
    }

    // MARK: Saved state

    private func key(_ site: AISite, _ suffix: String) -> String { "aiAccounts.\(site.rawValue).\(suffix)" }

    /// "signedIn" or "attention", or nil if never signed in.
    private func savedStatus(_ site: AISite) -> String? { defaults.string(forKey: key(site, "status")) }

    private func savedState(_ site: AISite) -> AccountState {
        // Only ever read through the browser, so there's no in-app sign-in to restore.
        if site == .grokBot { return .signedOut }
        guard Self.supported.contains(site) else { return .unsupported(Self.geminiReason) }
        switch savedStatus(site) {
        case "signedIn": return .signedIn(detail: defaults.string(forKey: key(site, "detail")))
        case "attention": return .needsAttention("Sign in again")
        default: return .signedOut
        }
    }

    private func setState(_ site: AISite, _ state: AccountState) {
        if states[site] != state { states[site] = state }
    }

    @MainActor private func engine() -> AccountEngine {
        if let e = engineStorage { return e }
        let e = AccountEngine()
        engineStorage = e
        return e
    }

    private func onMain(_ work: @escaping () -> Void) {
        if Thread.isMainThread { work() } else { DispatchQueue.main.async(execute: work) }
    }
}

// MARK: - Engine

/// The plan a check found: a label such as "Pro plan", none (the account has no paid plan), or
/// unknown (the check couldn't tell, so the saved label stays).
enum PlanLabel: Equatable {
    case unknown
    case known(String?)
}

enum FetchOutcome {
    case ok([UsageWindow], plan: PlanLabel)
    /// Signed in, but the numbers weren't in a shape we know, or the usage call failed.
    case unreadable(plan: PlanLabel)
    case signedOut
    /// Network trouble, timeouts, or a response that doesn't say either way.
    case failed
    /// A bot check page came back instead of data.
    case challenged
    /// The service said to slow down (429).
    case throttled
}

/// Per-service things worth remembering between checks, in memory only.
@MainActor
final class UsageMemory {
    var claudeOrg: String?
    var grokModels: [String]?
    var grokModelsChecked: Date?
}

/// Owns the sign-in windows, the hidden fetchers and the data stores.
@MainActor
final class AccountEngine {
    private var windows: [AISite: SignInWindow] = [:]
    private var fetches: [AISite: HiddenUsageFetch] = [:]
    private var memory: [AISite: UsageMemory] = [:]
    private let defaults = AppEnv.defaults

    func openSignIn(_ site: AISite, onClose: @escaping (FetchOutcome?) -> Void) {
        if let existing = windows[site] { existing.show(); return }
        let w = SignInWindow(site: site, store: store(site), memory: memo(site))
        w.onDone = { [weak self] outcome in
            self?.windows[site] = nil
            onClose(outcome)
        }
        windows[site] = w
        w.show()
    }

    func isSigningIn(_ site: AISite) -> Bool { windows[site] != nil }

    /// Closes without reporting back.
    func closeSignIn(_ site: AISite) { windows.removeValue(forKey: site)?.dismiss() }

    func fetch(_ site: AISite, completion: @escaping (FetchOutcome) -> Void) {
        let f = HiddenUsageFetch(site: site, store: store(site), memory: memo(site))
        fetches[site]?.cancel()
        fetches[site] = f
        Task { @MainActor in
            let outcome = await f.run()
            if self.fetches[site] === f { self.fetches[site] = nil }
            completion(outcome)
        }
    }

    func cancel(_ site: AISite) { fetches.removeValue(forKey: site)?.cancel() }

    private func memo(_ site: AISite) -> UsageMemory {
        if let m = memory[site] { return m }
        let m = UsageMemory()
        memory[site] = m
        return m
    }

    private func storeKey(_ site: AISite) -> String { "aiAccounts.\(site.rawValue).store" }

    func store(_ site: AISite) -> WKWebsiteDataStore {
        if let raw = defaults.string(forKey: storeKey(site)), let id = UUID(uuidString: raw) {
            return WKWebsiteDataStore(forIdentifier: id)
        }
        let id = UUID()
        defaults.set(id.uuidString, forKey: storeKey(site))
        return WKWebsiteDataStore(forIdentifier: id)
    }

    /// Wipes the service's cookies and site data, then deletes the store once no web view uses it.
    func removeStore(_ site: AISite) {
        memory[site] = nil
        guard let raw = defaults.string(forKey: storeKey(site)), let id = UUID(uuidString: raw) else { return }
        defaults.removeObject(forKey: storeKey(site))
        Task { @MainActor in
            await Self.wipe(id)
            // Deleting fails while anything still holds the store, so retry as web views wind down.
            for delay in [1.0, 2.0, 5.0, 30.0] {
                try? await Task.sleep(for: .seconds(delay))
                if (try? await WKWebsiteDataStore.remove(forIdentifier: id)) != nil { return }
            }
        }
    }

    /// Kept separate so the store object is released before the delete is attempted.
    private static func wipe(_ id: UUID) async {
        let store = WKWebsiteDataStore(forIdentifier: id)
        await store.removeData(ofTypes: WKWebsiteDataStore.allWebsiteDataTypes(), modifiedSince: .distantPast)
    }
}

// MARK: - Talking to the services

struct ScriptReply {
    var tag: String
    var status: Int
    var body: Data
    var html: Bool
}

@MainActor
enum UsageClient {
    typealias Runner = @MainActor (_ script: String, _ args: [String: Any]) async -> [ScriptReply]?

    static let grokModels = ChromeUsageClient.grokModes

    static func host(_ site: AISite) -> String {
        switch site {
        case .claude: return "claude.ai"
        case .chatgpt: return "chatgpt.com"
        case .grok: return "grok.com"
        case .gemini: return "gemini.google.com"
        case .grokBot: return "cursor.com"
        }
    }

    static func origin(_ site: AISite) -> URL { URL(string: "https://\(host(site))/")! }

    static func signInURL(_ site: AISite) -> URL {
        switch site {
        case .claude: return URL(string: "https://claude.ai/login")!
        case .chatgpt: return URL(string: "https://chatgpt.com/auth/login")!
        case .grok: return URL(string: "https://accounts.x.ai/sign-in?redirect=grok-com")!
        case .gemini: return URL(string: "https://gemini.google.com/")!
        case .grokBot: return URL(string: "https://cursor.com/dashboard")!
        }
    }

    static func isServiceHost(_ host: String?, _ site: AISite) -> Bool {
        guard let host = host?.lowercased() else { return false }
        let h = Self.host(site)
        return host == h || host.hasSuffix("." + h)
    }

    /// Asks the service for usage, running scripts in a page on its own site. `store` is the service's
    /// cookie store, used only to see whether a sign-in cookie exists (never its value).
    static func check(_ site: AISite, run: Runner, memory: UsageMemory, store: WKWebsiteDataStore) async -> FetchOutcome {
        switch site {
        case .claude: return await claude(run, memory)
        case .chatgpt: return await chatgpt(run)
        case .grok: return await grok(run, memory, hasSession: { await hasSessionCookie(store, site: .grok) })
        case .gemini, .grokBot: return .failed
        }
    }

    /// Cookies a service sets once you're signed in. Only their names are looked at.
    private static let sessionCookies: [AISite: Set<String>] = [.grok: ["sso", "sso-rw"]]

    private static func hasSessionCookie(_ store: WKWebsiteDataStore, site: AISite) async -> Bool {
        guard let names = sessionCookies[site] else { return false }
        let h = host(site)
        return await store.httpCookieStore.allCookies().contains { cookie in
            let domain = cookie.domain.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: "."))
            return names.contains(cookie.name) && (domain == h || domain.hasSuffix("." + h))
        }
    }

    /// Hosts a sign-in may pass through, besides the service's own: other parts of the service, the
    /// sign-in providers it offers, and bot checks. Links to anywhere else open in the default browser.
    static func signInHosts(_ site: AISite) -> [String] {
        let common = ["challenges.cloudflare.com", "appleid.apple.com", "accounts.google.com"]
        switch site {
        case .claude: return common + ["claude.ai", "claude.com", "anthropic.com"]
        case .chatgpt: return common + ["chatgpt.com", "openai.com", "login.microsoftonline.com", "login.microsoft.com",
                                        "login.live.com", "account.live.com"]
        case .grok: return common + ["grok.com", "x.ai", "x.com", "twitter.com"]
        case .gemini: return common + ["gemini.google.com"]
        case .grokBot: return common + ["cursor.com", "cursor.sh"]
        }
    }

    static func isSignInHost(_ host: String?, _ site: AISite) -> Bool {
        guard let host = host?.lowercased() else { return false }
        return signInHosts(site).contains { host == $0 || host.hasSuffix("." + $0) }
    }

    private static func claude(_ run: Runner, _ memory: UsageMemory) async -> FetchOutcome {
        func get(_ path: String) async -> ScriptReply? {
            await run(fetchScript, ["path": path, "method": "GET", "body": ""])?.first
        }
        guard let orgsReply = await get("/api/organizations") else { return .failed }
        if orgsReply.html { return .challenged }
        switch orgsReply.status {
        case 200: break
        case 401, 403: return .signedOut
        case 429: return .throttled
        default: return .failed
        }
        guard var orgs = UsageParsers.claudeOrganizations(orgsReply.body), !orgs.isEmpty else { return .unreadable(plan: .unknown) }
        if let saved = memory.claudeOrg, let i = orgs.firstIndex(where: { $0.uuid == saved }) {
            orgs.insert(orgs.remove(at: i), at: 0)
        }
        // Team members can belong to several orgs; use the first one that reports usage.
        var emptyOrg: UsageParsers.ClaudeOrg?
        for org in orgs.prefix(4) {
            guard let r = await get("/api/organizations/\(org.uuid)/usage"), r.status == 200, !r.html,
                  let windows = UsageParsers.claudeUsage(r.body) else { continue }
            if !windows.isEmpty {
                memory.claudeOrg = org.uuid
                return .ok(windows, plan: .known(org.plan))
            }
            emptyOrg = emptyOrg ?? org
        }
        // The organizations were read, so their plan (or the lack of one) is known.
        if let org = emptyOrg { return .ok([], plan: .known(org.plan)) }
        return .unreadable(plan: .known(orgs.first?.plan))
    }

    private static func chatgpt(_ run: Runner) async -> FetchOutcome {
        let paths = ["/backend-api/wham/usage", "/backend-api/codex/rate_limits"]
        guard let r = await run(chatgptScript, ["paths": paths])?.first else { return .failed }
        if r.html { return .challenged }
        switch (r.tag, r.status) {
        case ("session", 401), ("session", 403): return .signedOut
        case ("session", 429): return .throttled
        case ("usage", 200):
            guard let parsed = UsageParsers.codexUsage(r.body) else { return .unreadable(plan: .unknown) }
            return .ok(parsed.windows, plan: parsed.plan.map { .known($0) } ?? .unknown)
        case ("usage", 403): return .ok([], plan: .unknown)   // signed in, but no Codex meter for this account
        case ("usage", _):
            // The session (with its access token) already proved the sign-in, so any other answer from
            // the usage endpoint (moved, overloaded, rate limited, refusing this account) is a reading problem.
            return .unreadable(plan: .unknown)
        default: return .failed
        }
    }

    /// Signed-out requests get a 401. Model names change, so a short list is tried and the ones
    /// that answer are remembered for a few hours.
    private static func grok(_ run: Runner, _ memory: UsageMemory, hasSession: @MainActor () async -> Bool) async -> FetchOutcome {
        if let checked = memory.grokModelsChecked, Date().timeIntervalSince(checked) > 6 * 3600 { memory.grokModels = nil }
        if memory.grokModels?.contains(where: grokModels.contains) == false { memory.grokModels = nil }
        let models = memory.grokModels ?? grokModels
        guard let replies = await run(grokScript, ["models": models]) else { return .failed }
        var windows: [UsageWindow] = []
        var answered: [String] = []
        var authFailures = 0, bodies200 = 0, challenges = 0, throttled = 0, otherErrors = 0
        for r in replies {
            if r.html { challenges += 1; continue }
            switch r.status {
            case 200:
                bodies200 += 1
                if let w = UsageParsers.grokRateLimit(r.body, model: r.tag) {
                    windows.append(w)
                    answered.append(r.tag)
                }
            case 401, 403: authFailures += 1
            case 429: throttled += 1
            case 400...599: otherErrors += 1
            default: break
            }
        }
        if !windows.isEmpty {
            memory.grokModels = answered
            memory.grokModelsChecked = Date()
            return .ok(windows, plan: .unknown)
        }
        memory.grokModels = nil
        if authFailures > 0, bodies200 == 0 { return .signedOut }
        if challenges > 0 { return .challenged }
        if bodies200 > 0 { return .unreadable(plan: .unknown) }
        // Errors that aren't about signing in (a model name that's gone, a moved endpoint): signed in
        // if the sign-in cookie is there, so the window doesn't wait forever for numbers it can't read.
        if otherErrors + throttled > 0, await hasSession() { return .unreadable(plan: .unknown) }
        return throttled > 0 ? .throttled : .failed
    }

    // MARK: Scripts
    // They run in an isolated script world, so the page's own scripts can't see or change them.
    // Each returns only status codes and the usage response; ChatGPT's access token never leaves the script.

    private static let fetchScript = """
    const ac = new AbortController();
    const timer = setTimeout(() => ac.abort(), 15000);
    try {
      const init = { method, credentials: 'include', cache: 'no-store', signal: ac.signal, headers: { 'Accept': 'application/json' } };
      if (body) { init.body = body; init.headers['Content-Type'] = 'application/json'; }
      const r = await fetch(path, init);
      const text = await r.text();
      const type = r.headers.get('content-type') || '';
      return { tag: '', status: r.status, body: text.slice(0, 262144), html: type.includes('html') || /^\\s*</.test(text) };
    } catch (e) {
      return { tag: '', status: 0, body: '', html: false };
    } finally { clearTimeout(timer); }
    """

    private static let chatgptScript = """
    const ac = new AbortController();
    const timer = setTimeout(() => ac.abort(), 20000);
    const get = async (url, headers) => {
      const r = await fetch(url, { credentials: 'include', cache: 'no-store', signal: ac.signal,
                                   headers: Object.assign({ 'Accept': 'application/json' }, headers || {}) });
      const text = await r.text();
      const type = r.headers.get('content-type') || '';
      return { status: r.status, text, html: type.includes('html') || /^\\s*</.test(text) };
    };
    try {
      const s = await get('/api/auth/session');
      if (s.status !== 200 || s.html) return { tag: 'session', status: s.status, html: s.html, body: '' };
      let token = null;
      try { token = JSON.parse(s.text).accessToken; } catch (e) { return { tag: 'session', status: 0, html: false, body: '' }; }
      if (typeof token !== 'string' || !token) return { tag: 'session', status: 401, html: false, body: '' };
      let u = null;
      for (const path of paths) {
        u = await get(path, { 'Authorization': 'Bearer ' + token });
        if (u.status !== 404) break;
      }
      token = null;
      return { tag: 'usage', status: u.status, html: u.html, body: u.text.slice(0, 262144) };
    } catch (e) {
      return { tag: 'error', status: 0, html: false, body: '' };
    } finally { clearTimeout(timer); }
    """

    private static let grokScript = """
    const out = [];
    for (const model of models) {
      const ac = new AbortController();
      const timer = setTimeout(() => ac.abort(), 12000);
      try {
        const r = await fetch('/rest/rate-limits', {
          method: 'POST', credentials: 'include', cache: 'no-store', signal: ac.signal,
          headers: { 'Content-Type': 'application/json', 'Accept': 'application/json' },
          body: JSON.stringify({ requestKind: 'DEFAULT', modelName: model })
        });
        const text = await r.text();
        const type = r.headers.get('content-type') || '';
        out.push({ tag: model, status: r.status, body: text.slice(0, 65536), html: type.includes('html') || /^\\s*</.test(text) });
      } catch (e) {
        out.push({ tag: model, status: 0, body: '', html: false });
      } finally { clearTimeout(timer); }
    }
    return out;
    """

    /// Runs a script and turns its result into plain values right away.
    static func call(_ webView: WKWebView, _ script: String, _ args: [String: Any]) async -> [ScriptReply]? {
        await withCheckedContinuation { (c: CheckedContinuation<[ScriptReply]?, Never>) in
            webView.callAsyncJavaScript(script, arguments: args, in: nil, in: .defaultClient) { result in
                guard case .success(let value) = result else { c.resume(returning: nil); return }
                c.resume(returning: replies(value))
            }
        }
    }

    private static func replies(_ value: Any?) -> [ScriptReply]? {
        let items: [Any]
        if let d = value as? [String: Any] { items = [d] } else if let a = value as? [Any] { items = a } else { return nil }
        return items.compactMap { item in
            guard let d = item as? [String: Any] else { return nil }
            return ScriptReply(tag: d["tag"] as? String ?? "",
                               status: (d["status"] as? NSNumber)?.intValue ?? 0,
                               body: Data((d["body"] as? String ?? "").utf8),
                               html: (d["html"] as? NSNumber)?.boolValue ?? false)
        }
    }
}

// MARK: - Hidden fetcher

/// A web view in no window that lives only for one check. It first loads the service's
/// robots.txt, a tiny page on the right site, so requests carry cookies and pass bot checks the
/// way the site's own pages do. If a bot check answers anyway, it loads the home page once and retries.
@MainActor
final class HiddenUsageFetch: NSObject, WKNavigationDelegate {
    let site: AISite
    private let store: WKWebsiteDataStore
    private let memory: UsageMemory
    private var webView: WKWebView?
    private var pendingLoad: CheckedContinuation<Bool, Never>?
    private var loadToken = 0

    init(site: AISite, store: WKWebsiteDataStore, memory: UsageMemory) {
        self.site = site
        self.store = store
        self.memory = memory
    }

    func run() async -> FetchOutcome {
        let config = WKWebViewConfiguration()
        config.websiteDataStore = store
        config.mediaTypesRequiringUserActionForPlayback = .all
        let wv = WKWebView(frame: CGRect(x: 0, y: 0, width: 1024, height: 768), configuration: config)
        wv.navigationDelegate = self
        webView = wv
        defer { cancel() }

        guard await load(UsageClient.origin(site).appendingPathComponent("robots.txt")) else { return .failed }
        var outcome = await check()
        if case .challenged = outcome {
            guard await load(UsageClient.origin(site)) else { return .failed }
            try? await Task.sleep(for: .seconds(3))
            outcome = await check()
        }
        if case .challenged = outcome { return .failed }
        return outcome
    }

    /// Tears the web view down so its web content process can exit.
    func cancel() {
        webView?.stopLoading()
        webView?.navigationDelegate = nil
        webView = nil
        resumeLoad(false)
    }

    private func check() async -> FetchOutcome {
        await UsageClient.check(site, run: { [weak self] script, args in
            guard let wv = self?.webView else { return nil }
            return await UsageClient.call(wv, script, args)
        }, memory: memory, store: store)
    }

    private func load(_ url: URL) async -> Bool {
        guard let wv = webView else { return false }
        resumeLoad(false)
        loadToken += 1
        let token = loadToken
        return await withCheckedContinuation { c in
            pendingLoad = c
            wv.load(URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 20))
            Task { @MainActor [weak self] in
                try? await Task.sleep(for: .seconds(25))
                if let self, self.loadToken == token { self.resumeLoad(false) }
            }
        }
    }

    private func resumeLoad(_ ok: Bool) {
        let c = pendingLoad
        pendingLoad = nil
        c?.resume(returning: ok)
    }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) { resumeLoad(true) }

    func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: Error) {
        if (error as NSError).code != NSURLErrorCancelled { resumeLoad(false) }
    }

    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) {
        if (error as NSError).code != NSURLErrorCancelled { resumeLoad(false) }
    }

    func webViewWebContentProcessDidTerminate(_ webView: WKWebView) { resumeLoad(false) }
}

// MARK: - Sign-in window

/// The service's real sign-in page in a plain window. Every 2 seconds, while the page is on the
/// service's own site, it tries the usage check; once that works the window closes by itself.
///
/// The header always shows the host of the page (with a lock for https), since the window has no
/// address bar. Links the person clicks stay in the window only when they go to the service or a
/// sign-in provider it offers; anything else opens in the default browser.
@MainActor
final class SignInWindow: NSObject, NSWindowDelegate, WKNavigationDelegate, WKUIDelegate {
    let site: AISite
    /// Called once: with the outcome when sign-in is detected, or nil if the window was closed first.
    var onDone: ((FetchOutcome?) -> Void)?

    private let memory: UsageMemory
    private let store: WKWebsiteDataStore
    private let window: NSWindow
    private let webView: WKWebView
    private let statusLabel = NSTextField(wrappingLabelWithString: "")
    private let hostLabel = NSTextField(labelWithString: "")
    private let backButton = NSButton(title: "Back", target: nil, action: nil)
    private var popups: [(window: NSWindow, view: WKWebView)] = []
    private var timer: Timer?
    private var checking = false
    private var finished = false
    /// Checks that didn't find a sign-in in a row, and when the next one may run. Signed-out pages,
    /// failing endpoints and rate limits back off instead of being asked every 2 seconds.
    private var misses = 0
    private var nextPoll = Date.distantPast

    init(site: AISite, store: WKWebsiteDataStore, memory: UsageMemory) {
        self.site = site
        self.memory = memory
        self.store = store
        let config = WKWebViewConfiguration()
        config.websiteDataStore = store
        webView = WKWebView(frame: .zero, configuration: config)
        window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 500, height: 760),
                          styleMask: [.titled, .closable, .miniaturizable, .resizable],
                          backing: .buffered, defer: false)
        super.init()

        window.title = "Sign in to \(site.title)"
        window.isReleasedWhenClosed = false
        window.contentMinSize = NSSize(width: 420, height: 520)
        window.delegate = self
        webView.navigationDelegate = self
        webView.uiDelegate = self
        webView.allowsBackForwardNavigationGestures = true
        window.contentView = makeContent()
        window.center()
        showStatus(google: false)
        showHost(UsageClient.signInURL(site))
        webView.load(URLRequest(url: UsageClient.signInURL(site)))

        timer = Timer.scheduledTimer(withTimeInterval: 2, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.poll() }
        }
        timer?.tolerance = 0.5
    }

    func show() {
        NSApp.activate()
        window.makeKeyAndOrderFront(nil)
    }

    /// Closes without calling `onDone`.
    func dismiss() {
        onDone = nil
        finish(nil)
    }

    // MARK: Layout

    private var googleNote: String {
        switch site {
        case .claude: return "Use “Continue with email”. Google sign-in doesn't work inside other apps, and passkeys may not either."
        case .chatgpt: return "Use email, Apple or Microsoft. Google sign-in doesn't work inside other apps, and passkeys may not either."
        default: return "Use email or X. Google sign-in doesn't work inside other apps, and passkeys may not either."
        }
    }

    private func makeContent() -> NSView {
        let title = NSTextField(labelWithString: "Sign in to read your usage.")
        title.font = .systemFont(ofSize: 13, weight: .semibold)
        let subtitle = NSTextField(wrappingLabelWithString: "Glass Widgets only reads your usage numbers.")
        let note = NSTextField(wrappingLabelWithString: googleNote)
        for label in [subtitle, note, statusLabel] {
            label.font = .systemFont(ofSize: 11.5)
            label.textColor = .secondaryLabelColor
            label.isSelectable = false
        }
        hostLabel.font = .monospacedSystemFont(ofSize: 11, weight: .medium)
        hostLabel.lineBreakMode = .byTruncatingMiddle
        hostLabel.setAccessibilityLabel("Page address")
        let text = NSStackView(views: [title, subtitle, note, statusLabel, hostLabel])
        text.orientation = .vertical
        text.alignment = .leading
        text.spacing = 3
        text.setCustomSpacing(8, after: subtitle)
        text.setCustomSpacing(6, after: note)
        text.setCustomSpacing(8, after: statusLabel)

        backButton.target = self
        backButton.action = #selector(goBack)
        backButton.bezelStyle = .rounded
        backButton.controlSize = .small
        backButton.isEnabled = false
        let restart = NSButton(title: "Start over", target: self, action: #selector(startOver))
        restart.bezelStyle = .rounded
        restart.controlSize = .small
        let buttons = NSStackView(views: [backButton, restart])
        buttons.orientation = .horizontal
        buttons.spacing = 6

        let header = NSStackView(views: [text, buttons])
        header.orientation = .horizontal
        header.alignment = .top
        header.spacing = 12
        header.edgeInsets = NSEdgeInsets(top: 12, left: 16, bottom: 12, right: 14)
        text.setContentHuggingPriority(.defaultLow, for: .horizontal)
        text.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        buttons.setContentHuggingPriority(.required, for: .horizontal)
        buttons.setContentCompressionResistancePriority(.required, for: .horizontal)

        let separator = NSBox()
        separator.boxType = .separator

        let root = NSView()
        for v in [header, separator, webView] as [NSView] {
            v.translatesAutoresizingMaskIntoConstraints = false
            root.addSubview(v)
        }
        NSLayoutConstraint.activate([
            header.topAnchor.constraint(equalTo: root.topAnchor),
            header.leadingAnchor.constraint(equalTo: root.leadingAnchor),
            header.trailingAnchor.constraint(equalTo: root.trailingAnchor),
            separator.topAnchor.constraint(equalTo: header.bottomAnchor),
            separator.leadingAnchor.constraint(equalTo: root.leadingAnchor),
            separator.trailingAnchor.constraint(equalTo: root.trailingAnchor),
            separator.heightAnchor.constraint(equalToConstant: 1),
            webView.topAnchor.constraint(equalTo: separator.bottomAnchor),
            webView.leadingAnchor.constraint(equalTo: root.leadingAnchor),
            webView.trailingAnchor.constraint(equalTo: root.trailingAnchor),
            webView.bottomAnchor.constraint(equalTo: root.bottomAnchor),
        ])
        return root
    }

    private func showStatus(google: Bool) {
        if google {
            statusLabel.stringValue = "Google doesn't allow signing in here. Press Back and use another way to sign in."
            statusLabel.textColor = .systemOrange
        } else {
            statusLabel.stringValue = "This window closes by itself once you're signed in."
            statusLabel.textColor = .tertiaryLabelColor
        }
    }

    /// "🔒 accounts.x.ai", so the person can see which site they're typing into.
    private func showHost(_ url: URL?) {
        hostLabel.attributedStringValue = Self.hostText(url)
    }

    static func hostText(_ url: URL?) -> NSAttributedString {
        let host = url?.host?.lowercased() ?? ""
        let secure = url?.scheme?.lowercased() == "https"
        let out = NSMutableAttributedString()
        if let image = NSImage(systemSymbolName: secure ? "lock.fill" : "exclamationmark.triangle.fill",
                               accessibilityDescription: secure ? "Secure" : "Not secure") {
            let attachment = NSTextAttachment()
            attachment.image = image
            attachment.bounds = NSRect(x: 0, y: -1, width: 9, height: 11)
            out.append(NSAttributedString(attachment: attachment))
            out.append(NSAttributedString(string: " "))
        }
        let text = host.isEmpty ? "—" : (secure ? host : "Not secure · \(host)")
        out.append(NSAttributedString(string: text, attributes: [
            .foregroundColor: secure ? NSColor.secondaryLabelColor : NSColor.systemOrange,
            .font: NSFont.monospacedSystemFont(ofSize: 11, weight: .medium),
        ]))
        return out
    }

    @objc private func goBack() { webView.goBack() }
    @objc private func startOver() { webView.load(URLRequest(url: UsageClient.signInURL(site))) }

    // MARK: Detecting sign-in

    private func poll() {
        guard !finished, !checking, Date() >= nextPoll, !webView.isLoading,
              UsageClient.isServiceHost(webView.url?.host, site) else { return }
        checking = true
        Task { @MainActor in
            let outcome = await UsageClient.check(site, run: { [weak self] script, args in
                guard let self, !self.finished else { return nil }
                return await UsageClient.call(self.webView, script, args)
            }, memory: memory, store: store)
            checking = false
            switch outcome {
            case .ok, .unreadable:
                finish(outcome)
            case .throttled:
                misses += 1
                nextPoll = Date().addingTimeInterval(60)
            default:
                misses += 1
                nextPoll = Date().addingTimeInterval(misses < 5 ? 0 : 10)
            }
        }
    }

    private func finish(_ outcome: FetchOutcome?) {
        guard !finished else { return }
        finished = true
        timer?.invalidate()
        timer = nil
        let done = onDone
        onDone = nil
        webView.stopLoading()
        webView.navigationDelegate = nil
        webView.uiDelegate = nil
        for p in popups {
            p.view.stopLoading()
            p.view.navigationDelegate = nil
            p.view.uiDelegate = nil
            p.window.delegate = nil
            p.window.close()
        }
        popups = []
        window.delegate = nil
        window.close()
        window.contentView = nil
        done?(outcome)
        // With the app window already closed, this was what kept the app in the Dock.
        DispatchQueue.main.async { MainWindowController.shared.updateActivationPolicy() }
    }

    // MARK: NSWindowDelegate

    func windowWillClose(_ notification: Notification) {
        guard let closing = notification.object as? NSWindow else { return }
        if closing === window {
            finish(nil)
        } else if let i = popups.firstIndex(where: { $0.window === closing }) {
            popups[i].view.stopLoading()
            popups.remove(at: i)
        }
    }

    // MARK: WKNavigationDelegate

    /// Where a click or a page may take the window. Pages can redirect anywhere (a company's own
    /// sign-in, say), and the header shows where they went; links the person clicks to somewhere
    /// that isn't part of signing in open in the default browser instead.
    private enum Destination { case allow, external, block }

    private func destination(of action: WKNavigationAction) -> Destination {
        guard let url = action.request.url, let scheme = url.scheme?.lowercased() else { return .allow }
        switch scheme {
        case "about", "blob", "data": return .allow
        case "http", "https":
            if UsageClient.isServiceHost(url.host, site) || UsageClient.isSignInHost(url.host, site) { return .allow }
            return action.navigationType == .linkActivated ? .external : .allow
        case "mailto": return .external
        default: return .block
        }
    }

    func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction,
                 decisionHandler: @escaping @MainActor @Sendable (WKNavigationActionPolicy) -> Void) {
        // Frames inside a page (bot checks, sign-in buttons) belong to the page that's shown.
        guard navigationAction.targetFrame?.isMainFrame ?? true else { decisionHandler(.allow); return }
        switch destination(of: navigationAction) {
        case .allow:
            decisionHandler(.allow)
        case .external:
            if let url = navigationAction.request.url { NSWorkspace.shared.open(url) }
            decisionHandler(.cancel)
        case .block:
            decisionHandler(.cancel)
        }
    }

    func webView(_ webView: WKWebView, didCommit navigation: WKNavigation!) {
        if webView === self.webView {
            let host = webView.url?.host?.lowercased() ?? ""
            showStatus(google: host == "accounts.google.com" || host.hasSuffix(".accounts.google.com"))
            showHost(webView.url)
            backButton.isEnabled = webView.canGoBack
            // A new page may mean the person just signed in: check soon again.
            misses = 0
            nextPoll = .distantPast
        } else if let p = popups.first(where: { $0.view === webView }) {
            Self.title(p.window, for: webView.url, site: site)
        }
    }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
        if webView === self.webView { backButton.isEnabled = webView.canGoBack }
    }

    func webViewWebContentProcessDidTerminate(_ webView: WKWebView) {
        if webView === self.webView, !finished { webView.reload() }
    }

    /// Popups have no header, so their title shows the host instead.
    private static func title(_ window: NSWindow, for url: URL?, site: AISite) {
        let host = url?.host?.lowercased() ?? ""
        let secure = url?.scheme?.lowercased() == "https"
        window.title = host.isEmpty ? "Sign in to \(site.title)" : (secure ? host : "Not secure · \(host)")
        window.subtitle = "Sign in to \(site.title)"
    }

    // MARK: WKUIDelegate

    /// Some sign-in providers open a popup and talk back to the opener, so popups get a real window,
    /// if they go to the service or one of its sign-in providers. Other popups open in the default browser.
    func webView(_ webView: WKWebView, createWebViewWith configuration: WKWebViewConfiguration,
                 for navigationAction: WKNavigationAction, windowFeatures: WKWindowFeatures) -> WKWebView? {
        guard !finished else { return nil }
        if let url = navigationAction.request.url, let scheme = url.scheme?.lowercased(), scheme != "about" {
            let allowed = (scheme == "https" || scheme == "http")
                && (UsageClient.isServiceHost(url.host, site) || UsageClient.isSignInHost(url.host, site))
            if !allowed {
                if scheme == "https" || scheme == "http" || scheme == "mailto" { NSWorkspace.shared.open(url) }
                return nil
            }
        }
        let width = windowFeatures.width.map { CGFloat($0.doubleValue) } ?? 480
        let height = windowFeatures.height.map { CGFloat($0.doubleValue) } ?? 640
        let popup = WKWebView(frame: NSRect(x: 0, y: 0, width: width, height: height), configuration: configuration)
        popup.uiDelegate = self
        popup.navigationDelegate = self
        let w = NSWindow(contentRect: NSRect(x: 0, y: 0, width: max(width, 360), height: max(height, 420)),
                         styleMask: [.titled, .closable, .resizable], backing: .buffered, defer: false)
        Self.title(w, for: navigationAction.request.url, site: site)
        w.isReleasedWhenClosed = false
        w.contentView = popup
        w.delegate = self
        w.center()
        w.makeKeyAndOrderFront(nil)
        popups.append((w, popup))
        return popup
    }

    func webViewDidClose(_ webView: WKWebView) {
        guard let i = popups.firstIndex(where: { $0.view === webView }) else { return }
        let p = popups.remove(at: i)
        p.window.delegate = nil
        p.window.close()
    }
}
