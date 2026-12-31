import Foundation

/// Owns every data source. Each one starts only when a widget that needs it is shown (or
/// previewed in the app window), and works only while one of those is on screen, so hidden and
/// turned-off widgets cost nothing.
final class Services {
    static let shared = Services()

    let system = SystemMonitor()
    let bluetooth = BluetoothBatteries()
    let media = NowPlaying()
    let notes = NotesStore()
    let ai = AIActivity()
    let tasks = TaskStore()
    let server = LocalServer()
    let link = LinkService()
    let limits = AILimitStore()
    let accounts = AIAccounts()
    let browser = BrowserUsage()

    private var started = Set<String>()

    func ensureStarted(for kinds: [WidgetKind]) {
        for kind in kinds {
            if let feature = kind.feature {
                if Self.agentWidgets.contains(kind) { ensureAgentsStarted() }
                feature.start()
                continue
            }
            switch kind {
            case .fan, .vitals, .network: once("system") { system.start() }
            case .batteries:
                once("system") { system.start() }
                once("bluetooth") { bluetooth.start() }
            case .nowPlaying: once("media") { media.start() }
            case .quickCapture: break
            case .clipboard, .dropShelf, .peerStatus: ensureLinkStarted()
            case .aiMonitor:
                once("ai") { ai.start() }
                once("server") { startServer() }
            case .aiLimits:
                once("ai") { ai.start() }
                once("server") { startServer() }
                once("accounts") { accounts.start() }
                once("browser") { browser.start() }
            case .tasks:
                once("ai") { ai.start() }
                once("server") { startServer() }
            default: break
            }
        }
    }

    /// Widgets built on the running Claude Code and Codex sessions (see `AgentSessions`).
    static let agentWidgets: Set<WidgetKind> = [.approvalInbox, .doneNeedsReview, .agentPlan, .contextGauge, .cacheCountdown, .runawayAlarm,
                                                .promptQueue, .agentKeepAwake, .liveDiff, .worktrees, .agentJanitor]
    /// Of those, the ones that have a job to do while every widget is covered.
    static let watchfulAgentWidgets: Set<WidgetKind> = [.approvalInbox, .doneNeedsReview, .runawayAlarm, .promptQueue, .agentKeepAwake]

    func ensureAgentsStarted() {
        once("ai") { ai.start() }
        once("agents") { AgentSessions.shared.start() }
    }

    /// The local server, for a widget whose hook reports to it.
    func ensureServerStarted() { once("server") { startServer() } }

    /// The link also needs the system monitor, since it sends this Mac's status to paired devices.
    func ensureLinkStarted() {
        once("system") { system.start() }
        once("link") { link.start() }
    }

    /// Widgets that report to the local server: the browser extension's tabs and downloads, and
    /// the terminal hook's commands.
    private static let serverWidgets: Set<WidgetKind> = [.aiMonitor, .aiLimits, .tasks, .approvalInbox]

    /// Stops what only the app window's previews were using. While the local server runs, the
    /// terminal hook posts every command to it, so it stops when no widget on the desktop needs it.
    /// Call when the window closes or a widget is turned off.
    func stopUnused(windowOpen: Bool) {
        guard !windowOpen, started.contains("server"),
              Self.serverWidgets.isDisjoint(with: Settings.shared.enabled) else { return }
        server.stop()
        started.remove("server")
    }

    private func once(_ key: String, _ work: () -> Void) {
        guard !started.contains(key) else { return }
        started.insert(key)
        work()
    }

    private func startServer() {
        server.handler = { [weak self] request in
            guard let self else { return .notFound }
            switch (request.method, request.path) {
            case ("GET", "/v1/ping"):
                return .ok(["ok": true, "app": "GlassWidgets", "api": 1])
            case ("POST", "/v1/hello"):
                self.ai.heartbeat()
                return .ok()
            case ("POST", "/v1/ai/tab"):
                guard let json = request.json, self.ai.report(json) else { return .badRequest }
                return .ok()
            case ("POST", "/v1/ai/tab-closed"):
                guard let json = request.json else { return .badRequest }
                self.ai.tabClosed(json)
                return .ok()
            case ("POST", "/v1/tasks"):
                guard let json = request.json else { return .badRequest }
                // Terminal commands only come from the zsh hook, which has the token. The extension
                // (or anything else that only sends the header) can report downloads.
                if !request.trusted, (json["source"] as? String ?? "shell") != "download" { return .forbidden }
                // Nothing shows tasks, so nothing is kept. The sender needn't know.
                let wm = WidgetManager.shared
                guard wm.isEnabled(.tasks) || wm.previewing || WindowPreview.active else { return .ok() }
                guard self.tasks.handle(json) else { return .badRequest }
                return .ok()
            default:
                return .notFound
            }
        }
        server.start()
    }
}
