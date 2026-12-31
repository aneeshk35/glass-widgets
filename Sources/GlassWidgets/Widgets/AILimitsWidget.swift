import SwiftUI

/// One row per AI service: how close it is to its tightest usage limit, and when that resets.
struct AILimitsWidget: View {
    @ObservedObject private var limits = Services.shared.limits
    @ObservedObject private var accounts = Services.shared.accounts
    @ObservedObject private var browser = Services.shared.browser
    @ObservedObject private var settings = Settings.shared

    /// Account numbers this old aren't shown once a check has failed.
    private let staleAfter: TimeInterval = 30 * 60

    var body: some View {
        // Ticks once a minute so reset times and expired windows stay right between checks.
        TimelineView(.periodic(from: .now, by: 60)) { context in
            VStack(alignment: .leading, spacing: 0) {
                WidgetLabel("AI limits", "gauge.with.needle")
                Spacer(minLength: 8)
                VStack(spacing: settings.shownAISites.count > 4 ? 4 : 9) {
                    ForEach(settings.shownAISites) { site in row(site, info(site, at: context.date)) }
                    if settings.shownAISites.isEmpty { NoServicesHint() }
                }
                Spacer(minLength: 0)
            }
        }
    }

    // MARK: Row

    private enum Tone { case strong, normal, faint }

    private enum Trailing {
        case text(String, Tone)
        case button(String, AISite)
    }

    private struct RowInfo {
        var fraction: Double?
        var trailing: Trailing
    }

    private func row(_ site: AISite, _ info: RowInfo) -> some View {
        HStack(spacing: 10) {
            Text(site.title)
                .font(G.body)
                .foregroundStyle(info.fraction == nil ? G.secondary : G.primary)
                .lineLimit(1)
                .frame(width: 58, alignment: .leading)
            Group {
                if let f = info.fraction { MeterBar(value: f, height: 3) } else { Color.clear.frame(height: 3) }
            }
            .frame(maxWidth: .infinity)
            trailing(info.trailing)
                .frame(width: 150, alignment: .trailing)
        }
        .frame(height: 18)
        .accessibilityElement(children: .combine)
    }

    @ViewBuilder
    private func trailing(_ t: Trailing) -> some View {
        switch t {
        case .text(let text, let tone):
            Text(text)
                .font(G.caption)
                .foregroundStyle(tone == .strong ? G.primary : tone == .normal ? G.secondary : G.tertiary)
                .lineLimit(1)
                .minimumScaleFactor(0.85)
        case .button(let title, let site):
            Button { open(site) } label: {
                Text(title)
                    .font(G.caption)
                    .foregroundStyle(G.primary)
                    .padding(.horizontal, 8)
                    .padding(.vertical, 2)
                    .background(Capsule().fill(G.chip))
                    .contentShape(Capsule())
            }
            .buttonStyle(.plain)
        }
    }

    // MARK: What to show

    private func info(_ site: AISite, at now: Date) -> RowInfo {
        let status = limits.status[site] ?? AILimitStatus()
        let account = accounts.state(site)

        // A limit notice on screen is the most direct evidence, so it wins while it's recent.
        if limits.noticeActive(site, at: now) {
            let text = status.noticeResetText.map { "Limit hit · until \($0)" } ?? "Limit hit"
            return RowInfo(fraction: 1, trailing: .text(text, .strong))
        }

        if showsWindows(site, status, account, now), let w = status.mostConstrained(at: now) {
            let used = w.fractionUsed(at: now) ?? 0
            // Every ChatGPT number comes from Codex; ChatGPT chat itself has no meter.
            let prefix = site == .chatgpt ? "Codex " : ""
            return RowInfo(fraction: used,
                           trailing: .text(prefix + LimitText.describe(w, updated: status.updated, at: now), used >= 0.999 ? .strong : .normal))
        }

        if case .unsupported = account { return RowInfo(fraction: nil, trailing: .text("No usage meter", .faint)) }

        // Signed in to this service in the browser: read from there every few minutes.
        if let b = browser.account(site, at: now), b.signedIn {
            if b.blocked { return RowInfo(fraction: nil, trailing: .text("Blocked · VPN?", .faint)) }
            if b.problem { return RowInfo(fraction: nil, trailing: .text("Couldn't read usage", .faint)) }
            return RowInfo(fraction: nil, trailing: .text(site == .chatgpt ? "No usage meter" : "No usage yet", .faint))
        }

        switch account {
        case .unsupported: return RowInfo(fraction: nil, trailing: .text("No usage meter", .faint))
        case .signedOut, .needsAttention:
            return RowInfo(fraction: nil, trailing: .button("Sign in", site))
        case .checking: return RowInfo(fraction: nil, trailing: .text("Checking…", .faint))
        case .signedIn:
            if accounts.problems[site] != nil { return RowInfo(fraction: nil, trailing: .text("Couldn't read usage", .faint)) }
            if status.updated == nil { return RowInfo(fraction: nil, trailing: .text("Checking…", .faint)) }
            return RowInfo(fraction: nil, trailing: .text(site == .chatgpt ? "No usage meter" : "No usage yet", .faint))
        }
    }

    /// Opens the service in the person's own browser, and reads the usage from there.
    private func open(_ site: AISite) {
        if browser.available { browser.signIn(site) } else { MainWindowController.shared.show(.accounts) }
    }

    private func showsWindows(_ site: AISite, _ status: AILimitStatus, _ account: AccountState, _ now: Date) -> Bool {
        guard !status.windows.isEmpty else { return false }
        switch status.source {
        case .codexLogs: return true
        case .browser:
            guard let b = browser.account(site, at: now), b.signedIn else { return false }
            // A failing check keeps the account fresh, but not its numbers.
            return !LimitText.isOld(status.updated, at: now) || !b.problem
        case .account:
            switch account {
            case .signedIn, .checking: break
            default: return false
            }
            let age = status.updated.map { now.timeIntervalSince($0) } ?? .infinity
            return accounts.problems[site] == nil || age < staleAfter
        case nil: return false
        }
    }
}
