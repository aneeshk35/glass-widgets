import AppKit
import ApplicationServices

/// What one scan saw for one AI service inside one app (an AI desktop app or a browser).
struct AXSurface: Equatable {
    var bundleID: String
    var appName: String
    var site: AISite
    var isBrowser: Bool
    var isChromium: Bool
    /// Windows (native apps) or web areas (pages) showing this service.
    var views = 0
    /// Views with a stop button showing, so a reply is being written. One per view at most.
    var writing = 0
    /// Stop buttons in the Claude app's Code tab. Those sessions are also in Claude Code's logs.
    var codeTabWriting = 0
    /// Whether a usage-limit notice is showing. nil when notices weren't checked this scan.
    var limited: Bool?
    var resetText: String?
}

/// Per-app numbers for `--ai-probe`. Counts and flags only, never text.
struct AXAppStats {
    var appName: String
    var bundleID: String
    var windows = 0
    var minimized = 0
    var webAreas: [String: Int] = [:]   // site (or "other") -> count
    var stopButtons = 0
    var codeTabStops = 0
    var notice = false
    var nodes = 0
    var ms = 0.0
    var flags: [String] = []
    var truncated = false
}

struct AXScanResult {
    var surfaces: [AXSurface] = []
    var stats: [AXAppStats] = []
    var ms = 0.0
}

/// Reads AI desktop apps and browser tabs through macOS Accessibility to see whether a reply is
/// being written (a stop button is showing) and whether a usage-limit notice is on screen.
///
/// Everything stays in memory. Labels are matched and dropped; the only text kept is a reset time
/// of at most 40 characters taken from a limit notice.
///
/// Web pages are searched with `AXUIElementsForSearchPredicate` (the call VoiceOver's rotor uses),
/// which runs inside the app and returns just the buttons, so a page costs one call plus one per
/// button instead of one per element. Not thread-safe: use it from one serial queue.
final class AIScreenReader {
    private struct AppSpec {
        var site: AISite?        // AI desktop apps
        var isBrowser: Bool
        var isChromium: Bool
        var isElectron: Bool
    }

    // MARK: Which apps to read

    private static let aiApps: [String: (AISite, electron: Bool)] = [
        "com.anthropic.claudefordesktop": (.claude, true),
        "com.openai.chat": (.chatgpt, false),
        "com.openai.codex": (.chatgpt, true),
        "com.google.GeminiMacOS": (.gemini, false),
        "com.anysphere.sand": (.grokBot, true),
    ]
    private static let aiAppNames: [String: AISite] = [
        "Claude": .claude, "ChatGPT": .chatgpt, "Gemini": .gemini, "Grok": .grok, "Grok Bot": .grokBot,
    ]
    private static let chromiumBrowsers: Set<String> = [
        "com.google.Chrome", "com.google.Chrome.beta", "com.google.Chrome.dev", "com.google.Chrome.canary",
        "ai.perplexity.comet", "company.thebrowser.Browser", "company.thebrowser.dia",
        "com.microsoft.edgemac", "com.microsoft.edgemac.Beta", "com.microsoft.edgemac.Dev", "com.microsoft.edgemac.Canary",
        "com.brave.Browser", "com.brave.Browser.beta", "com.brave.Browser.nightly",
        "com.openai.atlas", "com.vivaldi.Vivaldi", "com.operasoftware.Opera", "org.chromium.Chromium",
    ]
    private static let otherBrowsers: Set<String> = [
        "com.apple.Safari", "com.apple.SafariTechnologyPreview",
        "org.mozilla.firefox", "org.mozilla.firefoxdeveloperedition", "org.mozilla.nightly",
    ]

    /// The Claude app's Code tab. Its sessions are Claude Code sessions, which the logs count exactly.
    static func isClaudeCodeTab(_ url: URL?) -> Bool {
        url?.host == "claude.ai" && (url?.path.hasPrefix("/epitaxy") ?? false)
    }

    static func site(for url: URL?) -> AISite? {
        guard let url, let host = url.host?.lowercased() else { return nil }
        func on(_ domain: String) -> Bool { host == domain || host.hasSuffix("." + domain) }
        if on("claude.ai") { return .claude }
        if on("chatgpt.com") || on("chat.openai.com") { return .chatgpt }
        if host == "gemini.google.com" || host == "bard.google.com" { return .gemini }
        if on("grok.com") { return .grok }
        if (on("x.com") || on("twitter.com")) && url.path.hasPrefix("/i/grok") { return .grok }
        return nil
    }

    private func spec(for app: NSRunningApplication) -> AppSpec? {
        guard app.activationPolicy == .regular, app.processIdentifier != getpid() else { return nil }
        let id = app.bundleIdentifier ?? ""
        if let ai = Self.aiApps[id] { return AppSpec(site: ai.0, isBrowser: false, isChromium: false, isElectron: ai.electron) }
        if Self.chromiumBrowsers.contains(id) { return AppSpec(site: nil, isBrowser: true, isChromium: true, isElectron: false) }
        if Self.otherBrowsers.contains(id) { return AppSpec(site: nil, isBrowser: true, isChromium: false, isElectron: false) }
        if let name = app.localizedName, let site = Self.aiAppNames[name] {
            // Unknown builds of the AI apps; most are Electron, and asking for the tree is harmless otherwise.
            return AppSpec(site: site, isBrowser: false, isChromium: false, isElectron: true)
        }
        return nil
    }

    // MARK: Budgets

    /// Elements visited per app per scan, so a huge window can't stall the scan.
    private let nodeBudget = 8000
    /// Time per app and per whole scan.
    private let appTimeBudget: TimeInterval = 0.35
    private let scanTimeBudget: TimeInterval = 1.0

    // MARK: State

    /// Apps we asked to build their accessibility tree, and ones `reset()` must switch back.
    private var manualEnabled: Set<pid_t> = []
    private var enhancedEnabled: Set<pid_t> = []
    /// Chromium browsers that showed no web page after we asked, counted per pid.
    private var chromiumMisses: [pid_t: Int] = [:]
    /// Scans since a browser with `AXEnhancedUserInterface` on last showed an AI page.
    private var enhancedIdle: [pid_t: Int] = [:]

    /// Chromium browsers only build their page tree for assistive apps. Electron apps (Claude, ChatGPT,
    /// Grok) take `AXManualAccessibility`, which has no side effects. Chrome, Comet, Arc, Edge and Brave
    /// don't support it, so as a last resort they get `AXEnhancedUserInterface`, the flag VoiceOver sets.
    /// That flag can make window managers animate those browsers' windows and costs the browser some
    /// work, so it's only set when a window shows no page at all and a window's title names an AI
    /// service, it's switched off again once no AI page has shown for `enhancedIdleScans`, and `reset()`
    /// clears it. Browsers it was set on are saved, so a crash or force quit is cleaned up on the next
    /// launch. Set the default to false to never use it.
    static var allowEnhancedUI: Bool {
        UserDefaults.standard.object(forKey: "aiChromiumEnhancedUI") as? Bool ?? true
    }
    private let enhancedIdleScans = 60
    private static let aiTitleWords = ["claude", "chatgpt", "gemini", "grok", "openai"]

    init() {
        // Applies to every element this process asks about. Without it each window, page and button
        // gets the default 6 seconds, so one busy app could stall a scan for many seconds.
        AXUIElementSetMessagingTimeout(AXUIElementCreateSystemWide(), 0.25)
        Self.clearAbandonedEnhancedUI()
    }

    // MARK: Scan

    func scan(checkNotices: Bool, collectStats: Bool = false) -> AXScanResult {
        let start = Date()
        var result = AXScanResult()
        guard AXIsProcessTrusted() else { return result }

        for app in NSWorkspace.shared.runningApplications {
            guard let spec = spec(for: app) else { continue }
            if Date().timeIntervalSince(start) > scanTimeBudget { break }
            let (surfaces, stats) = scanApp(app, spec: spec, checkNotices: checkNotices)
            result.surfaces += surfaces
            if collectStats, let stats { result.stats.append(stats) }
        }
        let alive = Set(NSWorkspace.shared.runningApplications.map(\.processIdentifier))
        manualEnabled.formIntersection(alive)
        if !enhancedEnabled.isSubset(of: alive) {
            enhancedEnabled.formIntersection(alive)
            saveEnhanced()
        }
        chromiumMisses = chromiumMisses.filter { alive.contains($0.key) }
        enhancedIdle = enhancedIdle.filter { alive.contains($0.key) }
        pagePaths = pagePaths.filter { alive.contains($0.key) }
        result.ms = Date().timeIntervalSince(start) * 1000
        return result
    }

    /// Switches off `AXEnhancedUserInterface` where `scan` switched it on, unless VoiceOver needs it.
    /// `AXManualAccessibility` is left on: it has no side effects, other assistive apps may rely on it,
    /// and an Electron app takes a moment to rebuild its tree after it's switched back on.
    func reset() {
        defer {
            enhancedEnabled.removeAll()
            saveEnhanced()
            chromiumMisses.removeAll()
            enhancedIdle.removeAll()
            pagePaths.removeAll()
        }
        guard !NSWorkspace.shared.isVoiceOverEnabled else { return }
        for pid in enhancedEnabled { Self.setEnhanced(pid, false) }
    }

    private static func setEnhanced(_ pid: pid_t, _ on: Bool) {
        AXUIElementSetAttributeValue(AXUIElementCreateApplication(pid), "AXEnhancedUserInterface" as CFString,
                                     on ? kCFBooleanTrue : kCFBooleanFalse)
    }

    // MARK: Remembering AXEnhancedUserInterface

    /// `[{owner, pid, launched}]`: browsers a copy of this app (`owner`) switched the flag on in.
    private static let enhancedKey = "aiEnhancedUIApps"

    private func saveEnhanced() {
        let me = Int(getpid())
        var entries = (AppEnv.defaults.array(forKey: Self.enhancedKey) as? [[String: Double]] ?? [])
            .filter { Int($0["owner"] ?? 0) != me }
        for pid in enhancedEnabled {
            guard let launched = NSRunningApplication(processIdentifier: pid)?.launchDate else { continue }
            entries.append(["owner": Double(me), "pid": Double(pid), "launched": launched.timeIntervalSince1970])
        }
        if entries.isEmpty { AppEnv.defaults.removeObject(forKey: Self.enhancedKey) }
        else { AppEnv.defaults.set(entries, forKey: Self.enhancedKey) }
    }

    /// Switches the flag off in browsers that a copy of this app which is no longer running switched it
    /// on in (it crashed or was force quit before it could), if they're still the same launch.
    private static func clearAbandonedEnhancedUI() {
        guard let entries = AppEnv.defaults.array(forKey: enhancedKey) as? [[String: Double]], !entries.isEmpty else { return }
        func alive(_ pid: pid_t) -> Bool { kill(pid, 0) == 0 || errno != ESRCH }
        var kept: [[String: Double]] = []
        for entry in entries {
            let owner = pid_t(entry["owner"] ?? 0), pid = pid_t(entry["pid"] ?? 0)
            if owner > 0, owner != getpid(), alive(owner) { kept.append(entry); continue }
            guard pid > 0, let app = NSRunningApplication(processIdentifier: pid), let launched = app.launchDate,
                  abs(launched.timeIntervalSince1970 - (entry["launched"] ?? 0)) < 2 else { continue }
            if !NSWorkspace.shared.isVoiceOverEnabled { setEnhanced(pid, false) }
        }
        if kept.isEmpty { AppEnv.defaults.removeObject(forKey: enhancedKey) }
        else { AppEnv.defaults.set(kept, forKey: enhancedKey) }
    }

    private final class Budget {
        let deadline: Date
        var nodes = 0
        let maxNodes: Int
        init(seconds: TimeInterval, nodes: Int) { deadline = Date().addingTimeInterval(seconds); maxNodes = nodes }
        var exhausted: Bool { nodes >= maxNodes || Date() > deadline }
    }

    private func scanApp(_ app: NSRunningApplication, spec: AppSpec, checkNotices: Bool) -> ([AXSurface], AXAppStats?) {
        let pid = app.processIdentifier
        let appElement = AXUIElementCreateApplication(pid)
        // A busy app must not stall the scan (the default is 6 seconds per call).
        AXUIElementSetMessagingTimeout(appElement, 0.25)
        let bundleID = app.bundleIdentifier ?? ""
        var stats = AXAppStats(appName: app.localizedName ?? bundleID, bundleID: bundleID)
        let started = Date()

        let windows = Self.windows(of: appElement)
        guard !windows.isEmpty else { return ([], stats) }
        if (spec.isElectron || spec.isChromium), !manualEnabled.contains(pid) {
            // Asking once per launch is enough; the app keeps its tree on.
            if AXUIElementSetAttributeValue(appElement, "AXManualAccessibility" as CFString, kCFBooleanTrue) == .success {
                manualEnabled.insert(pid)
                stats.flags.append("manual")
            }
        }

        let budget = Budget(seconds: appTimeBudget, nodes: nodeBudget)
        var bySite: [AISite: AXSurface] = [:]
        func surface(_ site: AISite) -> AXSurface {
            bySite[site] ?? AXSurface(bundleID: bundleID, appName: stats.appName, site: site,
                                      isBrowser: spec.isBrowser, isChromium: spec.isChromium,
                                      limited: checkNotices ? false : nil)
        }
        var sawWebArea = false
        var sawAIPage = false
        var titleNamesAI = false
        var seenPaths: [PagePaths] = []
        defer { pagePaths[pid] = seenPaths }

        for window in windows {
            if budget.exhausted { stats.truncated = true; break }
            let w = Self.attrs(window, [kAXMinimizedAttribute, kAXTitleAttribute])
            if w[0] as? Bool == true { stats.minimized += 1; continue }
            stats.windows += 1
            if spec.isChromium, !titleNamesAI, let title = (w[1] as? String)?.lowercased() {
                // The active tab's title: matched and dropped, only to decide whether the page tree is worth asking for.
                titleNamesAI = Self.aiTitleWords.contains { title.contains($0) }
            }

            let areas = webAreas(in: window, pid: pid, seen: &seenPaths, budget: budget)
            sawWebArea = sawWebArea || !areas.isEmpty
            if areas.isEmpty {
                // Native window (or a page tree that isn't on yet): walk it, with a budget.
                guard let site = spec.site else { continue }
                let found = walkNative(window, budget: budget, checkNotices: checkNotices)
                var s = surface(site)
                s.views += 1
                if found.stop { s.writing += 1; stats.stopButtons += 1 }
                if let notice = found.notice { s.limited = true; s.resetText = s.resetText ?? notice; stats.notice = true }
                bySite[site] = s
                continue
            }
            var countedWindow = false
            for area in areas {
                if budget.exhausted { stats.truncated = true; break }
                let url = Self.url(of: area)
                let pageSite = Self.site(for: url)
                guard let site = pageSite ?? spec.site else {
                    stats.webAreas["other", default: 0] += 1
                    continue
                }
                stats.webAreas[site.rawValue, default: 0] += 1
                sawAIPage = true
                let codeTab = bundleID == "com.anthropic.claudefordesktop" && Self.isClaudeCodeTab(url)
                var s = surface(site)
                // A browser tab is one view; an AI app window is one view however many pages it hosts.
                if spec.isBrowser { s.views += 1 } else if !countedWindow { s.views += 1; countedWindow = true }
                if hasStopButton(in: area, budget: budget) {
                    if codeTab { s.codeTabWriting += 1; stats.codeTabStops += 1 }
                    else { s.writing += 1; stats.stopButtons += 1 }
                }
                if checkNotices, !codeTab, let notice = limitNotice(in: area, budget: budget) {
                    s.limited = true
                    if s.resetText == nil, !notice.isEmpty { s.resetText = notice }
                    stats.notice = true
                }
                bySite[site] = s
            }
        }
        stats.nodes = budget.nodes

        if spec.isChromium, enhancedEnabled.contains(pid) {
            // Switch the flag off again once the browser has gone a while without showing an AI page.
            let idle = sawAIPage ? 0 : (enhancedIdle[pid] ?? 0) + 1
            enhancedIdle[pid] = idle
            if idle >= enhancedIdleScans, !NSWorkspace.shared.isVoiceOverEnabled {
                Self.setEnhanced(pid, false)
                enhancedEnabled.remove(pid)
                enhancedIdle[pid] = nil
                chromiumMisses[pid] = nil
                saveEnhanced()
                stats.flags.append("enhanced off")
            }
        } else if spec.isChromium, stats.windows > 0, !sawWebArea {
            let misses = (chromiumMisses[pid] ?? 0) + 1
            chromiumMisses[pid] = misses
            // Give the browser one scan to switch its tree on by itself before setting the flag.
            if misses >= 2, titleNamesAI, Self.allowEnhancedUI, !manualEnabled.contains(pid),
               Self.attr(appElement, "AXEnhancedUserInterface") as? Bool != true {
                if AXUIElementSetAttributeValue(appElement, "AXEnhancedUserInterface" as CFString, kCFBooleanTrue) == .success {
                    enhancedEnabled.insert(pid)
                    enhancedIdle[pid] = 0
                    saveEnhanced()
                    stats.flags.append("enhanced")
                }
            }
        }
        stats.ms = Date().timeIntervalSince(started) * 1000
        return (Array(bySite.values), stats)
    }

    /// `AXWindows` leaves out windows on other Spaces (a full-screen Claude window, say), but the
    /// app's children and main window still include them.
    private static func windows(of app: AXUIElement) -> [AXUIElement] {
        var list = attr(app, kAXWindowsAttribute) as? [AXUIElement] ?? []
        func add(_ window: AXUIElement) {
            if !list.contains(where: { CFEqual($0, window) }) { list.append(window) }
        }
        for kid in attr(app, kAXChildrenAttribute) as? [AXUIElement] ?? []
        where attr(kid, kAXRoleAttribute) as? String == kAXWindowRole {
            add(kid)
        }
        if let main = attr(app, kAXMainWindowAttribute) { add(main as! AXUIElement) }
        return list
    }

    // MARK: Finding pages

    /// Roles whose children never hold a page, so the walk doesn't descend into them.
    private static let leafRoles: Set<String> = [
        "AXButton", "AXRadioButton", "AXCheckBox", "AXPopUpButton", "AXMenuButton", "AXMenuBar", "AXMenu",
        "AXStaticText", "AXTextField", "AXTextArea", "AXImage", "AXLink", "AXSlider", "AXScrollBar",
        "AXToolbar", "AXValueIndicator", "AXIncrementor", "AXComboBox", "AXDisclosureTriangle",
    ]

    /// Where each window's pages sit in its tree, so later scans follow a few links instead of walking
    /// the whole window (a browser's tab strip alone can be hundreds of elements).
    private struct PagePaths {
        let window: AXUIElement
        var paths: [[Int]]
        var uses = 0
    }
    private var pagePaths: [pid_t: [PagePaths]] = [:]

    private func webAreas(in window: AXUIElement, pid: pid_t, seen: inout [PagePaths], budget: Budget) -> [AXUIElement] {
        // Windows without pages aren't cached: an Electron app may still be building its tree.
        if let cached = pagePaths[pid]?.first(where: { CFEqual($0.window, window) }),
           !cached.paths.isEmpty, cached.uses < 15 {
            var resolved: [AXUIElement] = []
            for path in cached.paths {
                guard let element = resolve(path, from: window, budget: budget) else { break }
                resolved.append(element)
            }
            if resolved.count == cached.paths.count {
                var next = cached
                next.uses += 1
                seen.append(next)
                return resolved
            }
        }
        let (found, paths) = walkForPages(window, budget: budget)
        seen.append(PagePaths(window: window, paths: paths))
        return found
    }

    private func resolve(_ path: [Int], from window: AXUIElement, budget: Budget) -> AXUIElement? {
        var current = window
        for index in path {
            budget.nodes += 1
            guard let kids = Self.attr(current, kAXChildrenAttribute) as? [AXUIElement], index < kids.count else { return nil }
            current = kids[index]
        }
        return Self.attr(current, kAXRoleAttribute) as? String == "AXWebArea" ? current : nil
    }

    private func walkForPages(_ window: AXUIElement, budget: Budget) -> ([AXUIElement], [[Int]]) {
        var found: [AXUIElement] = []
        var paths: [[Int]] = []
        var stack: [(AXUIElement, [Int])] = [(window, [])]
        var visited = 0
        while let (element, path) = stack.popLast() {
            visited += 1
            budget.nodes += 1
            if visited > 1500 || budget.exhausted { break }
            let v = Self.attrs(element, [kAXRoleAttribute, kAXChildrenAttribute])
            let role = v[0] as? String ?? ""
            if role == "AXWebArea" { found.append(element); paths.append(path); continue }
            if Self.leafRoles.contains(role) || path.count > 40 { continue }
            if let kids = v[1] as? [AXUIElement] {
                for (i, kid) in kids.enumerated().reversed() { stack.append((kid, path + [i])) }
            }
        }
        return (found, paths)
    }

    // MARK: Stop buttons

    private static let buttonAttrs = [
        kAXRoleAttribute, kAXDescriptionAttribute, kAXTitleAttribute, kAXHelpAttribute,
        "AXDOMIdentifier", "AXDOMClassList", kAXEnabledAttribute, kAXIdentifierAttribute,
    ]

    /// Asks the page for buttons whose label contains a word for "stop" (the app does the matching,
    /// so this is a few calls however big the page is), then checks each one properly.
    private func hasStopButton(in area: AXUIElement, budget: Budget) -> Bool {
        let language = Self.attr(area, "AXLanguage") as? String
        for term in StopLabels.searchTerms(pageLanguage: language) {
            if budget.exhausted { return false }
            let found = Self.search(area, key: "AXButtonSearchKey", limit: 10, text: term)
            budget.nodes += 1 + found.count
            if found.count >= 10 { return hasStopButtonFullScan(in: area, budget: budget) }   // text filter ignored
            if found.contains(where: { isStopButton(Self.attrs($0, Self.buttonAttrs)) }) { return true }
        }
        // A page in a language without search terms: the label search can't find its stop button, but
        // the sites' own ids for it (ChatGPT's `stop-button`, Gemini's `stop` class) don't depend on the
        // language. Check the few buttons around the message box.
        guard !StopLabels.covers(pageLanguage: language), !budget.exhausted,
              let composer = composer(in: area, budget: budget) else { return false }
        let buttons = Self.search(composer, key: "AXButtonSearchKey", limit: 20)
        budget.nodes += 1 + buttons.count
        return buttons.contains { isStopButton(Self.attrs($0, Self.buttonAttrs)) }
    }

    private func hasStopButtonFullScan(in area: AXUIElement, budget: Budget) -> Bool {
        let buttons = Self.search(area, key: "AXButtonSearchKey", limit: 600)
        budget.nodes += 1
        for button in buttons {
            if budget.exhausted { return false }
            budget.nodes += 1
            if isStopButton(Self.attrs(button, Self.buttonAttrs)) { return true }
        }
        return false
    }

    private func isStopButton(_ v: [AnyObject?]) -> Bool {
        let match = stopMatch(v)
        return match.label || match.id
    }

    /// Whether a button's label says stop, and whether its id marks it as a stop button. `v` holds `buttonAttrs`.
    private func stopMatch(_ v: [AnyObject?]) -> (label: Bool, id: Bool) {
        guard v[0] as? String == "AXButton", v[6] as? Bool != false else { return (false, false) }
        let labels = [v[1], v[2], v[3]].compactMap { $0 as? String }.filter { !$0.isEmpty }
        let ids = ([v[4] as? String, v[7] as? String].compactMap { $0 }) + (v[5] as? [String] ?? [])
        return StopLabels.match(labels: labels, ids: ids)
    }

    /// Roles that hold lists of things, such as the sidebar's conversations or the messages. Their
    /// buttons are named after conversations ("How to stop procrastinating"), so they're never read.
    private static let listRoles: Set<String> = ["AXOutline", "AXList", "AXTable", "AXRow", "AXCell", "AXBrowser", "AXGrid"]
    /// Alerts, dialogs and status messages, where a limit notice can show.
    private static let noticeSubroles: Set<String> = [
        "AXApplicationAlert", "AXApplicationAlertDialog", "AXApplicationStatus", "AXDialog", "AXSystemDialog",
    ]

    /// Native windows (and Electron windows whose page tree isn't on yet): one walk of the window that
    /// skips lists, remembering where buttons, texts, alerts and the message box are. A stop button
    /// counts when the site marks it as one (its id), or when its label says stop and it sits next to the
    /// message box. Limit notices are read only from alerts, sheets and the area around the message box,
    /// so the conversation is never read.
    private func walkNative(_ window: AXUIElement, budget: Budget, checkNotices: Bool) -> (stop: Bool, notice: String?) {
        var elements: [AXUIElement] = []
        var parents: [Int] = []
        var buttons: [(index: Int, label: Bool, id: Bool)] = []
        var texts: [Int] = []
        var noticeRoots: [Int] = []
        var textAreas: [Int] = []
        var textFields: [Int] = []
        var stack: [(AXUIElement, Int)] = [(window, -1)]
        let attrs = [kAXRoleAttribute, kAXChildrenAttribute, kAXSubroleAttribute] + Self.buttonAttrs.dropFirst()
        walk: while let (element, parent) = stack.popLast() {
            budget.nodes += 1
            if budget.exhausted { break }
            let index = elements.count
            elements.append(element)
            parents.append(parent)
            let v = Self.attrs(element, attrs)
            let role = v[0] as? String ?? ""
            let subrole = v[2] as? String ?? ""
            if Self.listRoles.contains(role) { continue }
            switch role {
            case "AXButton":
                let match = stopMatch([v[0]] + Array(v[3...]))
                if match.label || match.id { buttons.append((index, match.label, match.id)) }
                if match.id && !checkNotices { break walk }
                continue
            case "AXTextArea":
                textAreas.append(index)
                continue   // its text is what the person is typing
            case "AXTextField":
                if subrole != "AXSearchField" && subrole != "AXSecureTextField" { textFields.append(index) }
                continue
            case "AXStaticText":
                texts.append(index)
            case "AXSheet":
                noticeRoots.append(index)
            default:
                if Self.noticeSubroles.contains(subrole) { noticeRoots.append(index) }
            }
            if let kids = v[1] as? [AXUIElement] {
                for kid in kids.reversed() { stack.append((kid, index)) }
            }
        }
        guard !elements.isEmpty else { return (false, nil) }

        // Walked depth first, so each element's subtree is the range from it to `ends[i]`.
        var ends = Array(1...elements.count)
        for i in stride(from: elements.count - 1, to: 0, by: -1) where parents[i] >= 0 {
            ends[parents[i]] = max(ends[parents[i]], ends[i])
        }
        func ancestors(_ i: Int) -> [Int] {
            var chain: [Int] = []
            var p = parents[i]
            while p >= 0 { chain.append(p); p = parents[p] }
            return chain
        }
        func textCount(in i: Int) -> Int { texts.filter { $0 >= i && $0 < ends[i] }.count }

        // The message box, and the largest box around it that still holds only a few texts (the
        // composer, with any banner above it). The window itself never counts.
        let composer = textAreas.first ?? textFields.first
        var region: Int?
        var composerAncestors = Set<Int>()
        if let composer {
            let chain = ancestors(composer).filter { $0 != 0 }
            composerAncestors = Set(chain)
            for a in chain.prefix(8) {
                if textCount(in: a) > 14 { break }
                region = a
            }
        }

        var stop = buttons.contains { $0.id }
        if !stop, !composerAncestors.isEmpty {
            // Next to the message box: the button and the box meet within a few levels, below the window.
            stop = buttons.contains { b in b.label && ancestors(b.index).prefix(5).contains(where: composerAncestors.contains) }
        }

        var notice: String?
        if checkNotices {
            let roots = noticeRoots + (region.map { [$0] } ?? [])
            let candidates = texts.filter { t in roots.contains { t >= $0 && t < ends[$0] } }
            for t in candidates.prefix(40) {
                if budget.exhausted { break }
                budget.nodes += 1
                guard let text = Self.attr(elements[t], kAXValueAttribute) as? String, text.count <= 160,
                      let match = LimitNotice.match(text) else { continue }
                notice = match
                break
            }
        }
        return (stop, notice)
    }

    // MARK: Limit notices

    /// Notices show as alerts, status messages, a footer, or next to the message box, so only those
    /// regions are read (never the conversation itself). Returns the reset text ("" when there is none).
    private func limitNotice(in area: AXUIElement, budget: Budget) -> String? {
        var regions = Self.search(area, key: "AXLiveRegionSearchKey", limit: 80)
        for landmark in Self.search(area, key: "AXLandmarkSearchKey", limit: 30)
        where Self.attr(landmark, kAXSubroleAttribute) as? String == "AXLandmarkContentInfo" {
            regions.append(landmark)
        }
        if let composer = composer(in: area, budget: budget) {
            regions.append(composer)
        }
        budget.nodes += regions.count
        for region in regions {
            if budget.exhausted { return nil }
            let texts = Self.search(region, key: "AXStaticTextSearchKey", limit: 16)
            budget.nodes += texts.count + 1
            for text in texts {
                guard let value = Self.attr(text, kAXValueAttribute) as? String, !value.isEmpty else { continue }
                if let reset = LimitNotice.match(value) { return reset }
            }
        }
        return nil
    }

    private func composer(in area: AXUIElement, budget: Budget) -> AXUIElement? {
        budget.nodes += 1
        guard let field = Self.search(area, key: "AXTextFieldSearchKey", limit: 4).first else { return nil }
        return composerRegion(around: field)
    }

    /// The largest box around the message field that still holds only a few texts (the composer,
    /// with any banner above it), found by walking up from the field.
    private func composerRegion(around field: AXUIElement) -> AXUIElement? {
        var best: AXUIElement?
        var current = field
        for _ in 0..<8 {
            guard let parent = Self.attr(current, kAXParentAttribute) else { break }
            let element = parent as! AXUIElement
            if Self.attr(element, kAXRoleAttribute) as? String == "AXWebArea" { break }
            let count = Self.count(element, key: "AXStaticTextSearchKey")
            if count < 0 || count > 14 { break }
            best = element
            current = element
        }
        return best
    }

    // MARK: AX helpers

    static func attr(_ element: AXUIElement, _ name: String) -> AnyObject? {
        var value: AnyObject?
        return AXUIElementCopyAttributeValue(element, name as CFString, &value) == .success ? value : nil
    }

    /// Several attributes in one round trip. Missing ones come back as nil.
    static func attrs(_ element: AXUIElement, _ names: [String]) -> [AnyObject?] {
        var out: CFArray?
        guard AXUIElementCopyMultipleAttributeValues(element, names as CFArray, AXCopyMultipleAttributeOptions(rawValue: 0), &out) == .success,
              let values = out as? [AnyObject], values.count == names.count else {
            return Array(repeating: nil, count: names.count)
        }
        return values.map { value in
            if CFGetTypeID(value) == AXValueGetTypeID(), AXValueGetType(value as! AXValue) == .axError { return nil }
            return value
        }
    }

    static func url(of element: AXUIElement) -> URL? {
        guard let value = attr(element, "AXURL") else { return nil }
        if let url = value as? URL { return url }
        return (value as? String).flatMap(URL.init(string:))
    }

    static func search(_ root: AXUIElement, key: String, limit: Int, text: String? = nil) -> [AXUIElement] {
        var predicate: [String: Any] = [
            "AXSearchKey": key, "AXResultsLimit": limit, "AXDirection": "AXDirectionNext",
            "AXImmediateDescendantsOnly": false,
        ]
        if let text { predicate["AXSearchText"] = text }
        var value: AnyObject?
        guard AXUIElementCopyParameterizedAttributeValue(root, "AXUIElementsForSearchPredicate" as CFString,
                                                         predicate as CFDictionary, &value) == .success else { return [] }
        return value as? [AXUIElement] ?? []
    }

    static func count(_ root: AXUIElement, key: String) -> Int {
        let predicate: [String: Any] = ["AXSearchKey": key, "AXResultsLimit": -1, "AXDirection": "AXDirectionNext"]
        var value: AnyObject?
        guard AXUIElementCopyParameterizedAttributeValue(root, "AXUIElementCountForSearchPredicate" as CFString,
                                                         predicate as CFDictionary, &value) == .success else { return -1 }
        return value as? Int ?? -1
    }
}

/// Labels of the button an AI chat shows while it writes a reply, in the languages these apps ship in.
/// Kept in one place so a new language or label is a one-line change.
enum StopLabels {
    /// Words that mean "stop" in a button label. Matched as whole words in Latin and Cyrillic scripts.
    static let words = [
        "stop", "stopp", "stoppen", "stopping", "stoppa", "stopper",                       // en, de, nl, sv, no, da, fr
        "detener", "parar", "pare", "interromper", "interrompe",                             // es, pt
        "arrêter", "arreter", "interrompre",                                                 // fr
        "anhalten", "abbrechen",                                                             // de
        "interrompi", "ferma", "arresta",                                                    // it
        "durdur", "durdurun",                                                                // tr
        "остановить", "остановите", "стоп", "прервать",                                      // ru
        "зупинити", "zatrzymaj", "przerwij", "zastavit", "pysäytä", "lopeta",                // uk, pl, cs, fi
        "hentikan", "dừng",                                                                  // id, vi
    ]
    /// Scripts without spaces between words: matched anywhere in the label.
    static let fragments = [
        "停止", "中止", "ストップ",                                                          // ja, zh
        "중지", "정지", "멈추기", "그만",                                                    // ko
        "إيقاف", "עצור", "रोकें", "หยุด",                                                    // ar, he, hi, th
    ]
    /// Search terms per language: short stems the page filters button labels by. English is always used,
    /// plus the page's language and the user's preferred languages.
    static let stems: [String: [String]] = [
        "en": ["stop"], "nl": ["stop"], "da": ["stop"], "sv": ["stop"], "nb": ["stop"], "no": ["stop"], "de": ["stop", "anhalten", "abbrechen"],
        "es": ["detener", "parar"], "pt": ["parar", "pare", "interromp"], "fr": ["arrêt", "arret", "interromp", "stop"],
        "it": ["interromp", "ferma", "arresta", "stop"], "tr": ["durdur"], "ru": ["останов", "стоп", "прерв"],
        "uk": ["зупин"], "pl": ["zatrzymaj", "przerwij"], "cs": ["zastav"], "fi": ["pysäytä", "lopeta"],
        "id": ["hentikan"], "ms": ["hentikan"], "vi": ["dừng"],
        "ja": ["停止", "中止", "ストップ"], "ko": ["중지", "정지", "멈추", "그만"], "zh": ["停止", "中止"],
        "ar": ["إيقاف"], "he": ["עצור"], "hi": ["रोक"], "th": ["หยุด"],
    ]

    private static var termCache: [String: [String]] = [:]

    private static func base(_ code: String) -> String { String(code.lowercased().prefix { $0.isLetter }) }

    /// Whether the label search has terms for a page in this language.
    static func covers(pageLanguage: String?) -> Bool {
        guard let pageLanguage else { return false }
        return stems[base(pageLanguage)] != nil
    }

    static func searchTerms(pageLanguage: String?) -> [String] {
        let key = pageLanguage ?? ""
        if let cached = termCache[key] { return cached }
        var languages = ["en"]
        if let pageLanguage { languages.append(base(pageLanguage)) }
        languages += Locale.preferredLanguages.prefix(3).map(base)
        var terms: [String] = []
        for language in languages {
            for term in stems[language] ?? [] where !terms.contains(where: { term.contains($0) }) {
                terms.append(term)
            }
        }
        termCache[key] = terms
        return terms
    }

    /// Stop buttons for things other than a reply: sharing, recording, voice, dictation, read aloud, calls,
    /// and pause buttons, whose label contains the word for stop in several languages (一時停止, 일시 정지,
    /// หยุดชั่วคราว, إيقاف مؤقت, tạm dừng, hentikan sementara).
    static let excluded = [
        "pause", "pausa", "pausar", "pausier", "pauze", "пауз", "приостан", "wstrzymaj", "pozastav", "tauko",
        "duraklat", "jeda", "sementara", "tạm", "一時停止", "暂停", "暫停", "일시", "ชั่วคราว", "مؤقت", "השה",
        "shar", "record", "voice", "dictat", "listen", "aloud", "reading", "speak", "speech", "audio", "video",
        "microphone", "screen", "camera", "call", "upload", "download", "timer", "playback", "music",
        "compart", "grab", "voz", "dictad", "escuch", "leer en", "pantalla", "llamada",          // es
        "partag", "enregistr", "voix", "dictée", "écout", "ecout", "lecture", "écran", "ecran", "appel", // fr
        "teilen", "freigabe", "aufnahm", "aufzeichn", "stimm", "sprach", "diktat", "vorlesen", "bildschirm", "anruf", "wiedergabe", // de
        "condivi", "registra", "dettat", "ascolt", "lettura", "schermo", "chiamata",            // it
        "compartilh", "partilh", "grava", "ditad", "ouvir", "tela", "ecrã", "chamada",          // pt
        "delen", "opname", "dicteren", "luisteren", "voorlezen", "scherm", "gesprek",           // nl
        "paylaş", "kayd", "sesli", "dikte", "dinle", "ekran",                                   // tr
        "подел", "запис", "голос", "диктов", "слуша", "прочит", "экран", "звон",                // ru
        "共有", "録音", "録画", "音声", "読み上げ", "画面", "通話",                              // ja
        "공유", "녹음", "녹화", "음성", "받아쓰기", "화면", "통화",                              // ko
        "共享", "分享", "录音", "錄音", "录制", "語音", "语音", "听写", "聽寫", "朗读", "朗讀", "屏幕", "螢幕", "通话", // zh
    ]
    /// DOM ids and classes the sites give their stop button (ChatGPT's `stop-button`, Gemini's `stop`).
    static let ids = ["stop-button", "stop-generating", "stopbutton", "stop-streaming"]

    private static let wordPattern: NSRegularExpression = {
        let alternation = words.map(NSRegularExpression.escapedPattern(for:)).joined(separator: "|")
        return try! NSRegularExpression(pattern: "(?<![\\p{L}\\p{N}])(?:\(alternation))(?![\\p{L}\\p{N}])", options: [.caseInsensitive])
    }()

    static func isStop(labels: [String], ids: [String]) -> Bool {
        let m = match(labels: labels, ids: ids)
        return m.label || m.id
    }

    /// Whether the label says stop, and whether the id or class marks a stop button. Neither, for a
    /// label that names something other than a reply.
    static func match(labels: [String], ids: [String]) -> (label: Bool, id: Bool) {
        let lowered = labels.map { $0.lowercased() }
        if lowered.contains(where: { label in excluded.contains { label.contains($0) } }) { return (false, false) }
        let label = lowered.contains { label in
            guard label.count <= 48 else { return false }
            let range = NSRange(label.startIndex..., in: label)
            return wordPattern.firstMatch(in: label, range: range) != nil || fragments.contains(where: label.contains)
        }
        let idsLowered = ids.map { $0.lowercased() }
        // Gemini marks its send button with a plain "stop" class while it writes.
        let id = idsLowered.contains { id in Self.ids.contains { id.contains($0) } } || idsLowered.contains("stop")
        return (label, id)
    }
}

/// Usage-limit notices, ported from the browser extension. Returns only the reset time.
enum LimitNotice {
    private static let limit = try! NSRegularExpression(
        pattern: "(usage limit|message limit|rate limit|limit reached|reached (?:your|the) (?:\\w+ )?limit|hit (?:your|the) (?:\\w+ )?limit|out of (?:free )?messages)",
        options: [.caseInsensitive])
    /// The reset time must look like one ("5 PM", "17:30", "tomorrow at 9 AM", "2 hours 13 min"), so
    /// other text after "until" (in the person's own message, say) is never taken.
    private static let reset = try! NSRegularExpression(
        pattern: #"(?:until|resets?(?: at| in| on)?|try again (?:at|in|after)|available again (?:at|in))\s+((?:tomorrow|today)(?:\s+at)?(?:\s+(?:\d{1,2}(?::\d{2})?\s*[ap](?:\.m\.|m)|\d{1,2}:\d{2}))?|(?:\d{1,2}(?::\d{2})?\s*[ap](?:\.m\.|m)|\d{1,2}:\d{2})(?:\s+(?:tomorrow|today))?|\d{1,3}\s*(?:seconds?|secs?|minutes?|mins?|hours?|hrs?|days?|[hms])\b(?:,?\s*(?:and\s+)?\d{1,2}\s*(?:minutes?|mins?|[ms])\b)?)(\s*\([A-Za-z_/+-]{1,24}\))?"#,
        options: [.caseInsensitive])

    /// nil when `text` isn't a limit notice; otherwise the reset time, or "" when it doesn't say.
    static func match(_ text: String) -> String? {
        let sample = String(text.prefix(600))
        let range = NSRange(sample.startIndex..., in: sample)
        guard limit.firstMatch(in: sample, range: range) != nil else { return nil }
        guard let m = reset.firstMatch(in: sample, range: range), let r = Range(m.range(at: 1), in: sample) else { return "" }
        var text = String(sample[r])
        if let zone = Range(m.range(at: 2), in: sample) { text += sample[zone] }
        return String(text.trimmingCharacters(in: .whitespaces).prefix(40))
    }
}
