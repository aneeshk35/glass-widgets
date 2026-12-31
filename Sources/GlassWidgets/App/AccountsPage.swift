import SwiftUI

struct AccountsPage: View {
    var body: some View {
        Page("Accounts", subtitle: "Click Sign in and the site opens in \(Services.shared.browser.browserName). If you're already signed in there, your limits show up a few seconds later.") {
            BrowserCard()
            VStack(spacing: 12) {
                ForEach(AISite.allCases) { AccountCard(site: $0) }
            }
            VStack(alignment: .leading, spacing: 9) {
                NoteLine("switch.2", "Don't use one of these? Switch it off and it disappears from the AI widgets.")
                NoteLine("hand.raised.fill", "The first time, macOS asks to let Glass Widgets use \(Services.shared.browser.browserName)'s saved sign-ins. Choose Always Allow and it won't ask again.")
                NoteLine("lock.fill", "For your AI limits, only claude.ai, chatgpt.com, grok.com and cursor.com (for Grok Bot) sign-ins are used, and only to ask those sites for your usage. If you connect a school below, its Home Access and Google Classroom sign-ins are read too, only for those sites. Sign-ins are never saved or sent anywhere else.")
            }
            .padding(.horizontal, 4)
            VStack(alignment: .leading, spacing: 12) {
                SectionTitle("School")
                SchoolAccountCard()
            }
            VStack(alignment: .leading, spacing: 12) {
                SectionTitle("Keys")
                ForEach(ServiceKey.allCases) { KeyCard(key: $0) }
                NoteLine("key.fill", "Keys stay in this Mac's keychain and go only to the service they belong to. Create read-only ones where the service lets you.")
            }
        }
        .onAppear {
            guard !WindowPreview.active else { return }
            Services.shared.accounts.start()
            Services.shared.browser.start()
            Services.shared.browser.refresh()
        }
    }
}

/// One service whose key the user pastes, for the widgets that need it.
struct KeyCard: View {
    let key: ServiceKey
    @ObservedObject private var secrets = Secrets.shared
    @State private var editing = false
    @State private var values: [String: String] = [:]
    @State private var problem: String?

    private var saved: Bool { secrets.saved.contains(key) }
    private var locked: Bool { saved && secrets.locked.contains(key) }
    private var complete: Bool {
        key.fields.allSatisfy { $0.optional || !(values[$0.id] ?? "").trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
    }

    var body: some View {
        GlassCard(padding: 14) {
            VStack(alignment: .leading, spacing: 12) {
                SettingRow(symbol: "key.fill", title: key.title, detail: key.detail) {
                    HStack(spacing: 10) {
                        if locked { StatusPill(text: "Locked", tone: .warn) } else if saved { StatusPill(text: "Saved", tone: .good) }
                        if locked, !editing { Button("Unlock") { secrets.unlock(key) } }
                        if saved, !editing { Button("Remove") { secrets.remove(key) } }
                        Button(editing ? "Cancel" : (saved ? "Replace" : "Add key")) {
                            values = [:]
                            problem = nil
                            editing.toggle()
                        }
                    }
                }
                if editing {
                    VStack(alignment: .leading, spacing: 8) {
                        ForEach(key.fields) { field in
                            let text = Binding(get: { values[field.id] ?? "" }, set: { values[field.id] = $0 })
                            HStack {
                                Text(field.optional ? "\(field.label) (optional)" : field.label).font(.system(size: 12)).foregroundStyle(.secondary)
                                    .frame(width: 130, alignment: .leading)
                                if field.secret { SecureField(field.placeholder, text: text) } else { TextField(field.placeholder, text: text) }
                            }
                        }
                        HStack {
                            Button("Get one from \(key.page.host ?? key.title)") { NSWorkspace.shared.open(key.page) }.buttonStyle(.link)
                            Spacer()
                            if let problem { Text(problem).font(.system(size: 11.5)).foregroundStyle(UI.warn) }
                            Button("Save") {
                                if Secrets.server(values["host"], fallback: "example.com") == nil {
                                    problem = "Check the server address. It has to use https."
                                } else if secrets.set(key, values) {
                                    editing = false
                                    values = [:]
                                    problem = nil
                                } else { problem = "The keychain didn't accept it." }
                            }
                            .buttonStyle(.borderedProminent).disabled(!complete)
                        }
                    }
                    .textFieldStyle(.roundedBorder)
                    .padding(.leading, 48)
                }
            }
        }
    }
}

extension AISite {
    /// What the app window says this service can show.
    var limitsSummary: String {
        switch self {
        case .claude: return "Session and weekly usage"
        case .chatgpt: return "Codex 5-hour and weekly usage. Chat has no usage meter."
        case .grok: return "Queries left"
        case .grokBot: return "Weekly usage of the Grok Bot app"
        case .gemini: return "Gemini doesn't share usage limits"
        }
    }

    /// A plain glyph per service. Brand logos aren't ours to ship.
    var symbol: String {
        switch self {
        case .claude: return "asterisk"
        case .chatgpt: return "circle.hexagongrid"
        case .gemini: return "sparkle"
        case .grok: return "bolt.horizontal"
        case .grokBot: return "cpu"
        }
    }

    var tint: Color {
        switch self {
        case .claude: return Color(red: 0.93, green: 0.55, blue: 0.40)
        case .chatgpt: return Color(red: 0.45, green: 0.80, blue: 0.68)
        case .gemini: return Color(red: 0.50, green: 0.62, blue: 1.0)
        case .grok: return Color(white: 0.85)
        case .grokBot: return Color(red: 0.72, green: 0.66, blue: 0.95)
        }
    }
}

struct AccountCard: View {
    let site: AISite
    var compact = false
    @ObservedObject private var accounts = Services.shared.accounts
    @ObservedObject private var limits = Services.shared.limits
    @ObservedObject private var browser = Services.shared.browser
    @ObservedObject private var settings = Settings.shared

    private var state: AccountState { accounts.state(site) }
    private var shown: Bool { settings.shows(site) }
    /// What the last check with the browser's sign-ins found, when it's recent.
    private var inBrowser: BrowserAccount? { site == .gemini ? nil : browser.account(site) }
    private var signedInHere: Bool { if case .signedIn = state { return true } else { return false } }
    private var status: AILimitStatus? { limits.status[site] }

    var body: some View {
        GlassCard(padding: compact ? 14 : 18) {
            VStack(alignment: .leading, spacing: 14) {
                SettingRow(symbol: site.symbol, title: site.title, detail: shown ? detail : "Hidden from the AI widgets, and not checked.", tint: site.tint) {
                    HStack(spacing: 10) {
                        if shown {
                            pill
                            buttons
                        }
                        Toggle("Show \(site.title)", isOn: Binding(get: { shown }, set: { settings.setShows(site, $0) }))
                            .toggleStyle(.switch).labelsHidden().controlSize(.small)
                            .help(shown ? "Hide \(site.title) from the AI widgets" : "Show \(site.title) in the AI widgets")
                    }
                }
                .opacity(shown ? 1 : 0.6)
                if shown, !compact, showsWindows, let windows = status?.windows, !windows.isEmpty {
                    usage(windows)
                } else if shown, !compact, case .signedIn = state, let problem = accounts.problems[site] {
                    footnote(problem)
                }
            }
        }
    }

    /// Account numbers only count while signed in (the AI limits widget follows the same rule);
    /// Codex-log numbers come from this Mac and show either way.
    private var showsWindows: Bool {
        if status?.source == .codexLogs { return true }
        if status?.source == .browser { return inBrowser?.signedIn == true }
        switch state {
        case .signedIn, .checking: return true
        default: return false
        }
    }

    private var detail: String {
        if case .unsupported(let reason) = state {
            return compact ? "No sign-in or usage meter. AI limits shows when Gemini says you've hit a limit." : reason
        }
        if compact { return site.limitsSummary }
        if site == .chatgpt, status?.source == .codexLogs, case .signedOut = state {
            return "Codex usage is read from Codex on this Mac. Sign in to check it from your account."
        }
        return site.limitsSummary
    }

    @ViewBuilder private var pill: some View {
        if site != .gemini, inBrowser == nil, !signedInHere, browser.linked, browser.denied || browser.keyBroken || browser.folderBlocked {
            StatusPill(text: "Needs Allow", tone: .warn)
        } else if let b = inBrowser, !signedInHere {
            if b.blocked {
                StatusPill(text: "Blocked by \(BrowserUsage.domain(site)) · VPN on?", tone: .warn)
                    .help("The site turned the request away with a bot check. This usually happens on a VPN. Turn it off, then check again.")
            } else if b.signedIn {
                StatusPill(text: b.plan.map { "\($0) · \(b.browser)" } ?? "Signed in · \(b.browser)", tone: .good)
            } else if !compact {
                StatusPill(text: "Not signed in to \(b.browser)", tone: .neutral)
            }
        } else {
            appPill
        }
    }

    @ViewBuilder private var appPill: some View {
        switch state {
        case .signedOut: if !compact { StatusPill(text: "Not signed in") }
        case .checking: ProgressView().controlSize(.small)
        case .signedIn(let detail): StatusPill(text: detail ?? "Signed in", tone: .good)
        case .needsAttention(let text): StatusPill(text: text, tone: .warn)
        case .unsupported: StatusPill(text: "Not available")
        }
    }

    private var busy: Bool {
        if browser.checking.contains(site) || browser.linking { return true }
        if case .checking = state { return true } else { return false }
    }

    /// One way in: Sign in opens the service in the person's own browser.
    @ViewBuilder private var buttons: some View {
        if site == .gemini {
            EmptyView()
        } else if busy {
            ProgressView().controlSize(.small)
        } else if inBrowser?.signedIn == true {
            if !compact {
                Button { browser.refresh() } label: { Image(systemName: "arrow.clockwise") }
                    .help("Check usage now")
                Button("Open") { browser.openInBrowser(site) }
            }
        } else if signedInHere {
            // Signed in with an older version of the app.
            if !compact {
                Button { accounts.refresh(site) } label: { Image(systemName: "arrow.clockwise") }
                    .help("Check usage now")
                Button("Sign out") { accounts.signOut(site) }
            }
        } else {
            Button("Sign in") { browser.signIn(site) }
                .buttonStyle(.borderedProminent)
                .disabled(!browser.available)
                .help("Opens \(site.title) in \(browser.browserName). AI limits picks up your usage from there.")
        }
    }

    private func footnote(_ text: String) -> some View {
        Text(text).font(.system(size: 11)).foregroundStyle(.tertiary).padding(.leading, 48)
    }

    /// "Updated 5 min ago", plus where the numbers came from and whether the last check failed.
    private var updatedLine: String? {
        guard let updated = status?.updated else { return nil }
        var parts = ["Updated \(Self.relative(updated))"]
        if status?.source == .codexLogs { parts.insert("From Codex on this Mac", at: 0) }
        if status?.source == .browser, let b = inBrowser {
            parts.insert("From \(b.browser)", at: 0)
            if b.blocked { parts.append("Blocked by the site's bot check") } else if b.problem { parts.append("Couldn't read usage") }
        }
        if case .signedIn = state, let problem = accounts.problems[site] { parts.append(problem) }
        return parts.joined(separator: " · ")
    }

    private func usage(_ windows: [UsageWindow]) -> some View {
        let now = Date()
        return VStack(alignment: .leading, spacing: 10) {
            ForEach(windows) { w in
                HStack(spacing: 12) {
                    Text(w.label).font(.system(size: 12, weight: .medium)).lineLimit(1).frame(width: 96, alignment: .leading)
                    if w.usedFraction != nil, let used = w.fractionUsed(at: now) {
                        UsageBar(value: used)
                        Text("\(Format.percent(used)) used").font(.system(size: 12).monospacedDigit())
                            .foregroundStyle(.secondary).frame(width: 72, alignment: .trailing)
                    } else if let left = w.remaining {
                        if let total = w.total, total > 0 {
                            UsageBar(value: 1 - Double(left) / Double(total))
                        } else {
                            Spacer()
                        }
                        Text(w.total.map { "\(left) of \($0) left" } ?? "\(left) left")
                            .font(.system(size: 12).monospacedDigit()).foregroundStyle(.secondary)
                            .frame(minWidth: 72, alignment: .trailing)
                    }
                    Text(w.resetsAt.map(Self.resets) ?? "")
                        .font(.system(size: 11)).foregroundStyle(.tertiary).frame(width: 110, alignment: .trailing)
                }
            }
            if let line = updatedLine {
                Text(line).font(.system(size: 11)).foregroundStyle(.tertiary)
            }
        }
        .padding(.leading, 48)
    }

    static func resets(_ date: Date) -> String {
        date <= Date() ? "Resets now" : "Resets \(relative(date))"
    }

    static func relative(_ date: Date) -> String {
        let f = RelativeDateTimeFormatter()
        f.unitsStyle = .short
        return f.localizedString(for: date, relativeTo: Date())
    }
}

struct UsageBar: View {
    var value: Double
    var body: some View {
        GeometryReader { geo in
            ZStack(alignment: .leading) {
                Capsule().fill(Color.white.opacity(0.1))
                Capsule().fill(value > 0.85 ? UI.warn : Color.white.opacity(0.85))
                    .frame(width: max(5, geo.size.width * min(max(value, 0), 1)))
            }
        }
        .frame(height: 5)
    }
}

/// Shown only once the browser's sign-ins are in use (to turn it off), or when something needs
/// fixing. Turning it on happens from each service's Sign in button.
struct BrowserCard: View {
    @ObservedObject private var browser = Services.shared.browser
    var compact = false

    private var shown: Bool { browser.linked || browser.linkError != nil || !browser.available || browser.folderBlocked }

    var body: some View {
        if shown {
            GlassCard(padding: compact ? 14 : 18) {
                VStack(alignment: .leading, spacing: 12) {
                    SettingRow(symbol: "globe", title: "Reading from \(browser.browserName)",
                               detail: detail, tint: Color(red: 0.55, green: 0.75, blue: 1.0)) {
                        HStack(spacing: 10) {
                            if browser.linking {
                                ProgressView().controlSize(.small)
                            } else if browser.folderBlocked {
                                Button("Open Full Disk Access") {
                                    NSWorkspace.shared.open(URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_AllFiles")!)
                                }
                                .buttonStyle(.borderedProminent)
                                Button { browser.refresh() } label: { Image(systemName: "arrow.clockwise") }
                                    .help("Check again")
                            } else if browser.linked && browser.denied {
                                Button("Allow again") { browser.link() }
                                    .buttonStyle(.borderedProminent)
                            } else if browser.linked {
                                StatusPill(text: "On", tone: .good)
                                if !compact { Button("Turn off") { browser.unlink() } }
                            }
                        }
                    }
                    if let error = browser.linkError {
                        Text(error).font(.system(size: 11.5)).foregroundStyle(UI.warn).padding(.leading, 48)
                    }
                }
            }
        }
    }

    private var detail: String {
        if !browser.available { return "Sign in needs Chrome, Comet, Brave, Arc or Edge." }
        if browser.folderBlocked { return "macOS is keeping Glass Widgets out of \(browser.browserName)'s folder, so it can't see your sign-ins." }
        if browser.linked && browser.denied { return "macOS isn't letting Glass Widgets use \(browser.browserName)'s sign-ins." }
        if browser.linked { return "Your usage is read from the accounts signed in to \(browser.browserName), every 5 minutes while AI limits is on." }
        return "Couldn't use \(browser.browserName)'s sign-ins."
    }
}
