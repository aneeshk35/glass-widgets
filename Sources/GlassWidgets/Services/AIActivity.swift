import AppKit
import CSystem
import Foundation

enum AISite: String, CaseIterable, Identifiable {
    case claude, chatgpt, gemini, grok, grokBot
    var id: String { rawValue }

    var title: String {
        switch self {
        case .claude: return "Claude"
        case .chatgpt: return "ChatGPT"
        case .gemini: return "Gemini"
        case .grok: return "Grok"
        case .grokBot: return "Grok Bot"
        }
    }

    var cliName: String? {
        switch self {
        case .claude: return "Claude Code"
        case .chatgpt: return "Codex"
        case .gemini: return "Gemini CLI"
        case .grok, .grokBot: return nil
        }
    }
}

/// A chat tab reported by the browser extension.
struct AITab: Equatable {
    var site: AISite
    var generating: Bool
    var limited: Bool
    var resetText: String?
    var seen: Date
}

/// Where one AI service is in use right now, and how many replies it's writing.
struct AISummary: Equatable {
    var site: AISite
    /// Desktop-app windows writing a reply.
    var appWriting = 0
    /// Browser tabs writing a reply.
    var webWriting = 0
    /// Claude Code / Codex sessions working on a prompt.
    var cliWorking = 0
    var appWindows = 0
    var webTabs = 0
    /// CLI sessions open, working or not.
    var cliSessions = 0
    var limited = false
    var resetText: String?

    var running: Int { appWriting + webWriting + cliWorking }
    var writing: Int { appWriting + webWriting }
    var openTabs: Int { webTabs + appWindows }
    var present: Bool { appWindows + webTabs + cliSessions > 0 }
}

/// Counts AI prompts running on this Mac, from three sources:
/// - the screen, through Accessibility: AI desktop apps and browser tabs showing a stop button
///   (`AIScreenReader`),
/// - Claude Code and Codex session logs, which say exactly whether a session is working (`AISessionLogs`),
/// - the optional browser extension, which reports Chrome tabs.
///
/// Work happens every 2 seconds on a background queue, and only while widgets are on screen.
final class AIActivity: ObservableObject {
    @Published private(set) var summaries: [AISite: AISummary] = [:]
    /// Claude Code and Codex sessions, working ones first.
    @Published private(set) var sessions: [CodeSession] = []
    @Published private(set) var extensionLastSeen: Date?
    /// Accessibility access, re-checked every tick so the widget updates once it's allowed.
    @Published private(set) var screenAccess = AccessibilityAccess.isGranted

    private var tabs: [Int: AITab] = [:]
    private var timer: Timer?
    private var started = false
    private var scanning = false
    private var tickCount = 0
    private let scanQueue = DispatchQueue(label: "ai-scan", qos: .utility)
    private let reader = AIScreenReader()
    private let logs = AISessionLogs()
    /// True while the reader may have switched on other apps' accessibility trees.
    private var readerActive = false

    private var lastScreen: AXScanResult?
    private var lastLogs = SessionLogSnapshot()
    /// Last limit notice seen on screen per service and when, kept until a scan sees that service
    /// again or it's older than the store's notice lifetime.
    private var screenNotice: [AISite: (limited: Bool, reset: String?, seen: Date)] = [:]
    private var reportedNotice: [AISite: (limited: Bool, reset: String?, at: Date)] = [:]
    /// A notice that's still showing is reported again this often, so the store keeps it.
    private static let noticeRefresh: TimeInterval = 60
    /// At most this many browser tabs are tracked, so a stream of made-up tab ids can't grow memory.
    private static let maxTabs = 64
    private var reportedCodexAt: Date?

    var extensionConnected: Bool {
        guard let seen = extensionLastSeen else { return false }
        return Date().timeIntervalSince(seen) < 120
    }

    func start() {
        guard !started else { return }
        started = true
        for name in [Notification.Name.widgetsVisibilityChanged, .widgetConsumersChanged] {
            NotificationCenter.default.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in
                self?.updateTimer()
            }
        }
        NotificationCenter.default.addObserver(forName: NSApplication.willTerminateNotification, object: nil, queue: .main) { [weak self] _ in
            guard let self else { return }
            // A scan stuck on a busy app mustn't hang quitting. If this runs out, the next launch
            // switches the flags off instead (see AIScreenReader).
            let done = DispatchSemaphore(value: 0)
            self.scanQueue.async { self.reader.reset(); done.signal() }
            _ = done.wait(timeout: .now() + 0.5)
        }
        updateTimer()
    }

    func summary(_ site: AISite) -> AISummary { summaries[site] ?? AISummary(site: site) }

    var totalRunning: Int { summaries.values.reduce(0) { $0 + $1.running } }

    // MARK: Reports from the browser extension

    func report(_ json: [String: Any]) -> Bool {
        guard let tabId = json["tabId"] as? Int,
              let siteRaw = json["site"] as? String, let site = AISite(rawValue: siteRaw) else { return false }
        extensionLastSeen = Date()
        let reset = (json["resetText"] as? String).map { String($0.prefix(40)) }
        let tab = AITab(site: site,
                        generating: json["generating"] as? Bool ?? false,
                        limited: json["limited"] as? Bool ?? false,
                        resetText: reset,
                        seen: Date())
        if tabs[tabId] != tab {
            if tabs[tabId] == nil, tabs.count >= Self.maxTabs, let oldest = tabs.min(by: { $0.value.seen < $1.value.seen })?.key {
                tabs.removeValue(forKey: oldest)
            }
            tabs[tabId] = tab
            publish()
        } else {
            tabs[tabId]?.seen = Date()
        }
        return true
    }

    func tabClosed(_ json: [String: Any]) {
        guard let tabId = json["tabId"] as? Int else { return }
        if tabs.removeValue(forKey: tabId) != nil { publish() }
    }

    func heartbeat() { extensionLastSeen = Date() }

    // MARK: Periodic work

    /// Runs the timer only while a widget that shows this is on screen (or previewed in the app
    /// window), so hidden or turned-off widgets wake nothing.
    private func updateTimer() {
        let wm = WidgetManager.shared
        let agents = Services.agentWidgets.contains(where: wm.isEnabled)
        let wanted = wm.previewing || WindowPreview.active || agents || [.aiMonitor, .aiLimits, .tasks].contains(where: wm.isEnabled)
        // Alarms and keep-awake still need to know what agents are doing behind a full-screen app, only less often.
        let covered = !wm.anyVisible && Services.watchfulAgentWidgets.contains(where: wm.isEnabled)
        if (wm.anyVisible && wanted) || covered {
            let every: TimeInterval = covered ? 6 : 2
            if covered { stopReading() }
            guard timer?.timeInterval != every else { return }
            timer?.invalidate()
            tickNow()
            timer = Timer.scheduledTimer(withTimeInterval: every, repeats: true) { [weak self] _ in self?.tickNow() }
            timer?.tolerance = every / 4
        } else {
            timer?.invalidate()
            timer = nil
            stopReading()
        }
    }

    /// Nobody is looking, so give the browsers their normal accessibility mode back.
    private func stopReading() {
        guard readerActive else { return }
        readerActive = false
        scanQueue.async { self.reader.reset() }
    }

    private func tickNow() {
        // Tabs report every couple of seconds; drop ones that went quiet (closed, crashed, navigated away).
        let cutoff = Date().addingTimeInterval(-10)
        let stale = tabs.filter { $0.value.seen < cutoff }.map(\.key)
        if !stale.isEmpty { stale.forEach { tabs.removeValue(forKey: $0) } }

        let granted = AccessibilityAccess.isGranted
        if granted != screenAccess { screenAccess = granted }

        let wm = WidgetManager.shared
        // The app window's live previews show these widgets even while they're off the desktop.
        let previewing = wm.previewing || WindowPreview.active
        let agents = Services.agentWidgets.contains(where: wm.isEnabled)
        let wantsScreen = granted && wm.anyVisible && (previewing || wm.isEnabled(.aiMonitor) || wm.isEnabled(.aiLimits))
        let wantsLogs = wantsScreen || previewing || agents || wm.isEnabled(.aiMonitor) || wm.isEnabled(.aiLimits) || wm.isEnabled(.tasks)

        if !wantsScreen && readerActive {
            readerActive = false
            scanQueue.async { self.reader.reset() }
        }
        guard wm.anyVisible || Services.watchfulAgentWidgets.contains(where: wm.isEnabled), wantsLogs, !scanning else {
            if !stale.isEmpty { publish() }
            return
        }

        scanning = true
        let checkNotices = tickCount % 5 == 0
        tickCount += 1
        if wantsScreen { readerActive = true }
        scanQueue.async {
            var buffer = [ai_proc_t](repeating: ai_proc_t(), count: 64)
            let n = Int(ai_scan(&buffer, 64))
            let processes = self.logs.processes(from: Array(buffer.prefix(n)))
            let snapshot = self.logs.read(processes)
            let screen = wantsScreen ? self.reader.scan(checkNotices: checkNotices) : nil
            DispatchQueue.main.async {
                self.scanning = false
                self.lastLogs = snapshot
                self.lastScreen = screen
                self.noteScreenNotices(screen, checked: checkNotices)
                self.publish()
            }
        }
    }

    private func noteScreenNotices(_ screen: AXScanResult?, checked: Bool) {
        guard let screen else { screenNotice.removeAll(); return }
        guard checked else { return }
        let now = Date()
        for site in AISite.allCases {
            let seen = screen.surfaces.filter { $0.site == site && $0.limited != nil }
            guard !seen.isEmpty else { continue }   // not on screen: keep what we last saw
            let hit = seen.first { $0.limited == true }
            screenNotice[site] = (hit != nil, hit?.resetText, now)
        }
    }

    // MARK: Merging

    private func publish() {
        let surfaces = lastScreen?.surfaces ?? []
        let snapshot = lastLogs
        let now = Date()
        var next: [AISite: AISummary] = [:]

        for site in AISite.allCases {
            var s = AISummary(site: site)
            let mine = surfaces.filter { $0.site == site }
            let siteSessions = snapshot.sessions.filter { $0.site == site }
            let workingInApp = siteSessions.filter { $0.working && $0.inApp }.count

            // Desktop apps. The Claude app's Code tab and the ChatGPT app's Codex threads are also in the
            // session logs, so those stop buttons only count beyond what the logs already show.
            for app in mine where !app.isBrowser {
                s.appWindows += app.views
                if app.bundleID == "com.openai.codex" {
                    s.appWriting += max(0, app.writing - workingInApp)
                } else {
                    s.appWriting += app.writing + max(0, app.codeTabWriting - workingInApp)
                }
            }

            // Browsers. The extension only runs in Chromium browsers and can't say which one, so per
            // service take the larger of it and what the screen shows in Chromium browsers.
            let web = mine.filter(\.isBrowser)
            let chromium = web.filter(\.isChromium)
            let others = web.filter { !$0.isChromium }
            let extTabs = tabs.values.filter { $0.site == site }
            s.webWriting = others.reduce(0) { $0 + $1.writing }
                + max(chromium.reduce(0) { $0 + $1.writing }, extTabs.filter(\.generating).count)
            s.webTabs = others.reduce(0) { $0 + $1.views } + max(chromium.reduce(0) { $0 + $1.views }, extTabs.count)

            // Command-line tools.
            s.cliWorking = siteSessions.filter(\.working).count
            s.cliSessions = site == .gemini ? snapshot.geminiCLI : siteSessions.count

            // Limit notices from the screen, the extension and the logs, with when each was last seen.
            // The screen is only checked every few scans, and a service that's no longer on screen keeps
            // its last notice until it's older than the store would show it.
            var notices: [(limited: Bool, reset: String?, seen: Date)] = []
            if let n = screenNotice[site], now.timeIntervalSince(n.seen) < AILimitStore.noticeLifetime {
                notices.append((n.limited, n.reset, n.seen))
            }
            if let tab = extTabs.first(where: \.limited) { notices.append((true, tab.resetText, tab.seen)) }
            if site == .claude, snapshot.claudeLimited { notices.append((true, snapshot.claudeResetText, now)) }
            if site == .chatgpt, snapshot.codexLimited { notices.append((true, nil, now)) }
            let hits = notices.filter(\.limited)
            s.limited = !hits.isEmpty
            s.resetText = hits.lazy.compactMap(\.reset).first { !$0.isEmpty }
            next[site] = s

            // Tell the limits store when a notice appears or goes away (only once something was seen),
            // and again every minute while it's still showing, with when it was last seen.
            if !notices.isEmpty || reportedNotice[site] != nil {
                let previous = reportedNotice[site]
                let changed = previous?.limited != s.limited || previous?.reset != s.resetText
                let refresh = s.limited && now.timeIntervalSince(previous?.at ?? .distantPast) >= Self.noticeRefresh
                if changed || refresh {
                    reportedNotice[site] = (s.limited, s.resetText, now)
                    let seen = hits.map(\.seen).max() ?? now
                    Services.shared.limits.reportNotice(site: site, limited: s.limited, resetText: s.resetText, seen: seen)
                }
            }
        }

        if next != summaries { summaries = next }
        if snapshot.sessions != sessions { sessions = snapshot.sessions }
        reportCodexLimits(snapshot)
    }

    /// Codex records the account's rate limits in its logs; pass new readings on. The store keeps them
    /// beside the account's own numbers and shows whichever is newer, so `asOf` is the log's time.
    private func reportCodexLimits(_ snapshot: SessionLogSnapshot) {
        guard let at = snapshot.codexWindowsAt, at != reportedCodexAt, !snapshot.codexWindows.isEmpty else { return }
        reportedCodexAt = at
        Services.shared.limits.update(site: .chatgpt, windows: snapshot.codexWindows, source: .codexLogs, asOf: at)
    }
}
