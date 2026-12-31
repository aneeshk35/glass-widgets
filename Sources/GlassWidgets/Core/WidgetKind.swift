import CSystem
import SwiftUI

enum WidgetSize {
    case small, medium

    static let unit: CGFloat = 164
    static let gap: CGFloat = 30

    /// Grid cells across.
    var columns: Int { self == .small ? 1 : 2 }

    var contentSize: CGSize {
        switch self {
        case .small: return CGSize(width: Self.unit, height: Self.unit)
        case .medium: return CGSize(width: Self.unit * 2 + Self.gap, height: Self.unit)
        }
    }
}

/// Something a widget needs before it can show everything.
enum WidgetRequirement: Hashable {
    case accessibility, signIn, pairedComputer, browserExtension, musicAccess
    case calendar, reminders, location, agentHook, school
    case tool(CommandTool), key(ServiceKey)

    var title: String {
        switch self {
        case .accessibility: return "Needs Accessibility"
        case .signIn: return "Sign in for limits"
        case .pairedComputer: return "Needs a paired computer"
        case .browserExtension: return "Browser extension optional"
        case .musicAccess: return "Asks to control Music"
        case .calendar: return "Needs Calendar"
        case .reminders: return "Needs Reminders"
        case .location: return "Location optional"
        case .agentHook: return "Needs a one-time hook"
        case .school: return "Connect your school"
        case .tool(let t): return "Needs \(t.title)"
        case .key(let k): return "Needs a \(k.title) key"
        }
    }
}

enum WidgetCategory: String, CaseIterable {
    case ai, models, code, school, mac, everyday, otherComputer

    var title: String {
        switch self {
        case .ai: return "AI agents"
        case .models: return "Models and money"
        case .code: return "Code and shipping"
        case .school: return "School"
        case .mac: return "This Mac"
        case .everyday: return "Everyday"
        case .otherComputer: return "Your other computer"
        }
    }

    var kinds: [WidgetKind] { WidgetKind.allCases.filter { $0.category == self } }
}

/// What the gallery, the menus and the layout need to know about a widget.
struct WidgetSpec {
    let title: String
    let summary: String          // one line for the gallery
    let symbol: String
    let category: WidgetCategory
    let size: WidgetSize
    let requirements: [WidgetRequirement]

    init(_ title: String, _ summary: String, _ symbol: String, _ category: WidgetCategory, _ size: WidgetSize,
         _ requirements: [WidgetRequirement]) {
        self.title = title; self.summary = summary; self.symbol = symbol
        self.category = category; self.size = size; self.requirements = requirements
    }
}

/// Raw values are saved in settings and window positions, so never rename one.
enum WidgetKind: String, CaseIterable {
    case aiMonitor, tasks, fan, vitals, network, batteries, clipboard, dropShelf, peerStatus, nowPlaying, quickCapture, aiLimits
    case approvalInbox, doneNeedsReview, agentPlan, contextGauge, cacheCountdown, aiSpend
    case runawayAlarm, quickLaunch, promptQueue, promptShelf, sessionFinder, agentKeepAwake
    case mcpHealth, agentJanitor, liveDiff, processKiller, pullRequests, ciRadar
    case nextTicket, deployBoard, errorPulse, localhost, worktrees, unpushed
    case containers, myCommand, actionButtons, aiStatus, providerBills, creditsLeft
    case modelBoard, tokenCounter, localModels, llmPulse, nextMeeting, reminders
    case focusSession, multiTimer, timeZones, clock, screenshots, clipHistory
    case colorPicker, audioSwitcher, onAir, weather, cloudContext, remoteBox
    case connection, diskRescue
    case schoolWork

    static let specs: [WidgetKind: WidgetSpec] = [
        .aiMonitor: WidgetSpec("AI activity", "Replies being written in Claude, ChatGPT, Gemini, Grok and Grok Bot", "sparkles", .ai, .medium, [.accessibility, .browserExtension]),
        .aiLimits: WidgetSpec("AI limits", "How much of your AI usage is left, and when it resets", "gauge.with.dots.needle.33percent", .ai, .medium, [.signIn]),
        .tasks: WidgetSpec("Tasks", "Long terminal commands, downloads and Claude Code sessions", "checklist", .ai, .medium, [.browserExtension]),
        .fan: WidgetSpec("Fan", "Spins at your fan's real speed", "fan", .mac, .small, []),
        .vitals: WidgetSpec("System vitals", "CPU, GPU, memory and temperature", "cpu", .mac, .small, []),
        .network: WidgetSpec("Network", "Live download and upload speed", "network", .mac, .small, []),
        .batteries: WidgetSpec("Batteries", "Your Mac, AirPods, keyboard and mouse", "battery.75percent", .mac, .small, []),
        .nowPlaying: WidgetSpec("Now playing", "What's playing in Music or Spotify", "music.note", .everyday, .medium, [.musicAccess]),
        .quickCapture: WidgetSpec("Quick capture", "Type a thought and press return", "square.and.pencil", .everyday, .medium, []),
        .clipboard: WidgetSpec("Clipboard bridge", "Send what you copied to your other computer", "doc.on.clipboard", .otherComputer, .medium, [.pairedComputer]),
        .dropShelf: WidgetSpec("Drop shelf", "Drop files here to send them to your other computer", "tray.and.arrow.down", .otherComputer, .small, [.pairedComputer]),
        .peerStatus: WidgetSpec("Other computer", "CPU, memory and battery of your other computer", "laptopcomputer.and.arrow.down", .otherComputer, .small, [.pairedComputer]),
        .approvalInbox: WidgetSpec("Approval Inbox", "Agents waiting on you, with allow and deny", "hand.tap", .ai, .medium, [.tool(.claude), .agentHook]),
        .doneNeedsReview: WidgetSpec("Done, Needs Review", "Finished agent work you haven't looked at yet", "checkmark.bubble", .ai, .medium, []),
        .agentPlan: WidgetSpec("Agent Progress", "What step each agent is on", "list.bullet.indent", .ai, .medium, []),
        .contextGauge: WidgetSpec("Context Gauge", "How full each session's context is", "gauge.with.needle", .ai, .medium, []),
        .cacheCountdown: WidgetSpec("Cache Countdown", "Time left before a session's prompt cache goes cold", "timer", .ai, .small, []),
        .aiSpend: WidgetSpec("AI Spend Today", "What today's agent work would cost at API prices", "dollarsign.circle", .models, .medium, []),
        .runawayAlarm: WidgetSpec("Runaway Alarm", "Agents that look stuck or are burning tokens", "exclamationmark.arrow.circlepath", .ai, .small, []),
        .quickLaunch: WidgetSpec("Quick Launch Agent", "Start an agent in a recent project", "paperplane", .ai, .medium, [.tool(.claude)]),
        .promptQueue: WidgetSpec("Prompt Queue", "Prompts lined up to run one after another", "text.line.first.and.arrowtriangle.forward", .ai, .medium, [.tool(.claude)]),
        .promptShelf: WidgetSpec("Prompt Shelf", "Your saved prompts and slash commands", "text.quote", .ai, .medium, []),
        .sessionFinder: WidgetSpec("Session Finder", "Recent agent chats, ready to resume", "magnifyingglass", .ai, .medium, []),
        .agentKeepAwake: WidgetSpec("Agent Keep-Awake", "Keeps your Mac awake while agents work", "cup.and.saucer", .ai, .small, []),
        .mcpHealth: WidgetSpec("MCP Health", "Which agent tools are connected or failing", "point.3.connected.trianglepath.dotted", .ai, .small, [.tool(.claude)]),
        .agentJanitor: WidgetSpec("Agent Janitor", "Leftover processes from closed agent sessions", "trash.slash", .ai, .small, []),
        .liveDiff: WidgetSpec("Live Diff Meter", "Lines agents have added and removed", "plus.forwardslash.minus", .ai, .medium, []),
        .processKiller: WidgetSpec("Process Killer", "What's eating your CPU and memory", "flame", .mac, .medium, []),
        .pullRequests: WidgetSpec("PRs That Need You", "Reviews, failed checks and PRs ready to merge", "arrow.triangle.pull", .code, .medium, [.tool(.gh)]),
        .ciRadar: WidgetSpec("CI Radar", "Builds running on your branches", "dot.radiowaves.left.and.right", .code, .medium, [.tool(.gh)]),
        .nextTicket: WidgetSpec("Next Ticket", "Your assigned issues, most important first", "ticket", .code, .medium, [.tool(.gh)]),
        .deployBoard: WidgetSpec("Deploy Board", "Latest deploy of each project", "shippingbox", .code, .medium, [.key(.vercel)]),
        .errorPulse: WidgetSpec("Error Pulse", "New and rising errors in your live app", "waveform.path.ecg", .code, .medium, [.key(.sentry)]),
        .localhost: WidgetSpec("Localhost Board", "Dev servers running on this Mac", "server.rack", .code, .medium, []),
        .worktrees: WidgetSpec("Worktree Board", "Every git worktree and which are safe to delete", "arrow.triangle.branch", .code, .medium, []),
        .unpushed: WidgetSpec("Unpushed Work", "Projects with work you haven't pushed", "icloud.and.arrow.up", .code, .medium, []),
        .containers: WidgetSpec("Container Deck", "Docker containers and their health", "cube.box", .code, .medium, [.tool(.docker)]),
        .myCommand: WidgetSpec("My Command", "The output of any command you choose", "terminal", .code, .small, []),
        .actionButtons: WidgetSpec("Action Buttons", "Your own buttons for Shortcuts, scripts and links", "square.grid.3x2", .everyday, .medium, []),
        .aiStatus: WidgetSpec("AI Status Board", "Whether Claude, OpenAI, Cursor, Grok or GitHub is down", "checkmark.icloud", .models, .small, []),
        .providerBills: WidgetSpec("Provider Bills", "What your API keys have cost this month", "creditcard", .models, .medium, [.key(.openRouter)]),
        .creditsLeft: WidgetSpec("Credits Left", "Prepaid balance at each AI provider", "banknote", .models, .small, [.key(.openRouter)]),
        .modelBoard: WidgetSpec("Model Board", "New AI models, prices and shutdowns", "sparkles.rectangle.stack", .models, .medium, []),
        .tokenCounter: WidgetSpec("Token Counter", "Tokens and price for any text or file", "number", .models, .medium, []),
        .localModels: WidgetSpec("Local Models", "Which local models are in memory", "memorychip", .models, .small, [.tool(.ollama)]),
        .llmPulse: WidgetSpec("Production LLM Pulse", "Your live AI app's last hour", "waveform", .models, .medium, [.key(.langfuse)]),
        .nextMeeting: WidgetSpec("Next Meeting", "A countdown to your next call, with one-click join", "video", .everyday, .medium, [.calendar]),
        .reminders: WidgetSpec("Reminders", "Today's reminders, ready to tick off", "checklist.checked", .everyday, .medium, [.reminders]),
        .focusSession: WidgetSpec("Focus Session", "A timer ring for one task", "circle.dotted.circle", .everyday, .small, []),
        .multiTimer: WidgetSpec("Multi Timer", "Several named countdowns at once", "stopwatch", .everyday, .medium, []),
        .timeZones: WidgetSpec("Team Time Zones", "Your teammates' local time", "globe", .everyday, .medium, []),
        .clock: WidgetSpec("Clock and Calendar", "The time and a small month view", "clock", .everyday, .small, []),
        .screenshots: WidgetSpec("Screenshot Tray", "Recent screenshots, ready to drag", "photo.on.rectangle.angled", .everyday, .medium, []),
        .clipHistory: WidgetSpec("Clipboard History", "Recent copies, with a pinned row", "list.clipboard", .everyday, .medium, []),
        .colorPicker: WidgetSpec("Color Picker", "Pick any color on screen and copy it", "eyedropper", .everyday, .small, []),
        .audioSwitcher: WidgetSpec("Audio Switcher", "Switch speaker and mic in one click", "hifispeaker", .mac, .medium, []),
        .onAir: WidgetSpec("On Air", "A clear light when your mic or camera is live", "record.circle", .mac, .small, []),
        .weather: WidgetSpec("Weather", "Now, and when the rain starts", "cloud.sun", .everyday, .small, [.location]),
        .cloudContext: WidgetSpec("Cloud Context", "Which cloud accounts are active", "cloud", .code, .small, []),
        .remoteBox: WidgetSpec("Remote Box", "GPU, memory and disk on your servers", "externaldrive.connected.to.line.below", .code, .medium, []),
        .connection: WidgetSpec("Connection Check", "Whether your internet is really OK", "wifi.exclamationmark", .mac, .small, []),
        .diskRescue: WidgetSpec("Disk Space Rescue", "Free space, and big folders you can rebuild", "internaldrive", .mac, .medium, []),
        .schoolWork: WidgetSpec("Schoolwork", "What's due, what's missing and your grades, from Home Access Center and Google Classroom", "graduationcap", .school, .medium, [.school]),
    ]

    /// Widgets built on `FeatureStore`. Each lives in its own file under Features.
    static let features: [WidgetKind: Feature] = [
        .approvalInbox: Feature(ApprovalInboxWidget.self),
        .doneNeedsReview: Feature(DoneNeedsReviewWidget.self),
        .agentPlan: Feature(AgentPlanWidget.self),
        .contextGauge: Feature(ContextGaugeWidget.self),
        .cacheCountdown: Feature(CacheCountdownWidget.self),
        .aiSpend: Feature(AISpendWidget.self),
        .runawayAlarm: Feature(RunawayAlarmWidget.self),
        .quickLaunch: Feature(QuickLaunchWidget.self),
        .promptQueue: Feature(PromptQueueWidget.self),
        .promptShelf: Feature(PromptShelfWidget.self),
        .sessionFinder: Feature(SessionFinderWidget.self),
        .agentKeepAwake: Feature(AgentKeepAwakeWidget.self),
        .mcpHealth: Feature(MCPHealthWidget.self),
        .agentJanitor: Feature(AgentJanitorWidget.self),
        .liveDiff: Feature(LiveDiffWidget.self),
        .processKiller: Feature(ProcessKillerWidget.self),
        .pullRequests: Feature(PullRequestsWidget.self),
        .ciRadar: Feature(CIRadarWidget.self),
        .nextTicket: Feature(NextTicketWidget.self),
        .deployBoard: Feature(DeployBoardWidget.self),
        .errorPulse: Feature(ErrorPulseWidget.self),
        .localhost: Feature(LocalhostWidget.self),
        .worktrees: Feature(WorktreesWidget.self),
        .unpushed: Feature(UnpushedWidget.self),
        .containers: Feature(ContainersWidget.self),
        .myCommand: Feature(MyCommandWidget.self),
        .actionButtons: Feature(ActionButtonsWidget.self),
        .aiStatus: Feature(AIStatusWidget.self),
        .providerBills: Feature(ProviderBillsWidget.self),
        .creditsLeft: Feature(CreditsLeftWidget.self),
        .modelBoard: Feature(ModelBoardWidget.self),
        .tokenCounter: Feature(TokenCounterWidget.self),
        .localModels: Feature(LocalModelsWidget.self),
        .llmPulse: Feature(LLMPulseWidget.self),
        .nextMeeting: Feature(NextMeetingWidget.self),
        .reminders: Feature(RemindersListWidget.self),
        .focusSession: Feature(FocusSessionWidget.self),
        .multiTimer: Feature(MultiTimerWidget.self),
        .timeZones: Feature(TimeZonesWidget.self),
        .clock: Feature(ClockCalendarWidget.self),
        .screenshots: Feature(ScreenshotsWidget.self),
        .clipHistory: Feature(ClipHistoryWidget.self),
        .colorPicker: Feature(ColorPickerWidget.self),
        .audioSwitcher: Feature(AudioSwitcherWidget.self),
        .onAir: Feature(OnAirWidget.self),
        .weather: Feature(WeatherWidget.self),
        .cloudContext: Feature(CloudContextWidget.self),
        .remoteBox: Feature(RemoteBoxWidget.self),
        .connection: Feature(ConnectionWidget.self),
        .diskRescue: Feature(DiskRescueWidget.self),
        .schoolWork: Feature(SchoolWorkWidget.self),
    ]

    var spec: WidgetSpec { Self.specs[self]! }
    var feature: Feature? { Self.features[self] }
    var title: String { spec.title }
    var summary: String { spec.summary }
    var symbol: String { spec.symbol }
    var category: WidgetCategory { spec.category }
    var requirements: [WidgetRequirement] { spec.requirements }

    /// Why this widget can't work on this Mac, or nil.
    var unavailableReason: String? {
        if self == .fan && !Hardware.hasFan { return "This Mac has no fan" }
        return nil
    }

    var isAvailable: Bool { unavailableReason == nil }

    /// Whether the gallery may start this widget's data source just to show a preview.
    /// The link and the media player would trigger a permission prompt, so they only preview
    /// once the user has turned them on. Feature widgets preview with sample data instead.
    var previewStartsServices: Bool {
        if feature != nil { return false }
        switch self {
        case .clipboard, .dropShelf, .peerStatus, .nowPlaying: return false
        default: return true
        }
    }

    /// The size of the detailed widget.
    var size: WidgetSize { spec.size }

    /// The size on the desktop: every widget in the simple look is one square.
    var desktopSize: WidgetSize { Settings.shared.isSimple(self) ? .small : size }

    /// The detailed widget. `sample` fills it with made-up data (the gallery, for widgets that are off).
    func detailView(sample: Bool = false) -> AnyView {
        if let feature { return feature.view(sample) }
        switch self {
        case .aiMonitor: return AnyView(AIMonitorWidget())
        case .fan: return AnyView(FanWidget())
        case .vitals: return AnyView(VitalsWidget())
        case .network: return AnyView(NetworkWidget())
        case .tasks: return AnyView(TasksWidget())
        case .aiLimits: return AnyView(AILimitsWidget())
        case .batteries: return AnyView(BatteriesWidget())
        case .nowPlaying: return AnyView(NowPlayingWidget())
        case .quickCapture: return AnyView(QuickCaptureWidget())
        case .clipboard: return AnyView(ClipboardBridgeWidget())
        case .dropShelf: return AnyView(DropShelfWidget())
        case .peerStatus: return AnyView(PeerStatusWidget())
        default: return AnyView(EmptyView())
        }
    }

    /// The simple look: one number or shape and a few words.
    func simpleView(sample: Bool = false) -> AnyView {
        feature?.simple(sample) ?? ClassicGlances.view(self)
    }

    var view: AnyView { detailView() }
}

enum Hardware {
    /// Read once from the SMC, so the gallery knows without starting the system monitor.
    static let hasFan: Bool = {
        _ = smc_open()
        return smc_read_number("FNum") > 0
    }()
}
