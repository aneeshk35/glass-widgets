import SwiftUI

/// Every service is hidden: say where to bring them back.
struct NoServicesHint: View {
    var body: some View {
        Button { MainWindowController.shared.show(.accounts) } label: {
            Text("No services shown. Choose them in Accounts.")
                .font(G.caption).foregroundStyle(G.secondary).frame(maxWidth: .infinity, alignment: .leading)
        }
        .buttonStyle(.plain)
    }
}

struct AIMonitorWidget: View {
    @ObservedObject private var ai = Services.shared.ai
    @ObservedObject private var settings = Settings.shared

    /// Only the services this widget lists count toward the big number.
    private var running: Int { settings.shownAISites.reduce(0) { $0 + ai.summary($1).running } }

    var body: some View {
        HStack(alignment: .top, spacing: 14) {
            VStack(alignment: .leading, spacing: 2) {
                WidgetLabel("AI activity", "sparkles")
                Spacer(minLength: 0)
                Text("\(running)").font(G.number(46))
                    .contentTransition(.numericText())
                    .animation(.snappy, value: running)
                Text(running == 1 ? "prompt running" : "prompts running")
                    .font(G.caption).foregroundStyle(G.secondary)
            }
            .frame(width: 86, alignment: .leading)

            VStack(alignment: .leading, spacing: settings.shownAISites.count > 4 ? (ai.screenAccess ? 5 : 3) : (ai.screenAccess ? 7 : 5)) {
                ForEach(settings.shownAISites) { site in row(ai.summary(site)) }
                if settings.shownAISites.isEmpty { NoServicesHint() }
                Spacer(minLength: 0)
                if !ai.screenAccess { accessHint }
            }
        }
    }

    private func row(_ s: AISummary) -> some View {
        HStack(spacing: 8) {
            PulsingDot(active: s.running > 0)
            Text(s.site.title).font(G.bodyStrong).foregroundStyle(s.present || s.running > 0 ? G.primary : G.secondary)
            Spacer(minLength: 4)
            Text(detail(s)).font(G.caption).foregroundStyle(s.running > 0 ? G.primary : G.secondary)
                .lineLimit(1).minimumScaleFactor(0.85)
        }
    }

    /// Without Accessibility only the logs (Claude Code, Codex) and the extension can be read.
    private var accessHint: some View {
        HStack(spacing: 6) {
            Text("Allow access to see apps and tabs")
                .font(G.caption).foregroundStyle(G.tertiary)
                .lineLimit(1).minimumScaleFactor(0.8)
            Spacer(minLength: 2)
            Button { MainWindowController.shared.show(.permissions) } label: {
                Text("Allow").font(.system(size: 10.5, weight: .semibold))
                    .padding(.horizontal, 9).padding(.vertical, 3)
                    .background(Capsule().fill(G.chip))
            }
            .buttonStyle(.plain)
        }
    }

    private func detail(_ s: AISummary) -> String {
        var parts: [String] = []
        if s.writing > 0 { parts.append("\(s.writing) writing") }
        if s.cliWorking > 0, let cli = s.site.cliName { parts.append("\(s.cliWorking) \(cli)") }
        if !parts.isEmpty { return parts.joined(separator: " · ") }
        if s.cliSessions > 0, let cli = s.site.cliName { return s.site == .gemini ? "\(cli) open" : "\(cli) idle" }
        if s.appWindows > 0 { return "open" }
        if s.webTabs > 0 { return s.webTabs == 1 ? "1 tab" : "\(s.webTabs) tabs" }
        return "–"
    }
}

struct TasksWidget: View {
    @ObservedObject private var store = Services.shared.tasks
    @ObservedObject private var ai = Services.shared.ai

    var body: some View {
        TimelineView(.periodic(from: .now, by: store.tasks.values.contains(where: \.running) ? 1 : 30)) { context in
            let tasks = store.visible(at: context.date)
            let sessions = Array(ai.sessions.filter { $0.site == .claude }.prefix(tasks.isEmpty ? 4 : 2))
            VStack(alignment: .leading, spacing: 7) {
                HStack {
                    WidgetLabel("Tasks", "checklist")
                    Spacer()
                    if tasks.contains(where: { !$0.running }) {
                        Button("Clear") { store.dismissFinished() }
                            .buttonStyle(.plain).font(G.caption).foregroundStyle(G.tertiary)
                    }
                }
                ForEach(sessions) { s in
                    line(symbol: "sparkles", title: s.project.isEmpty ? "Claude Code" : s.project,
                         trailing: trailing(s), live: s.working, mono: false)
                }
                ForEach(tasks.prefix(max(0, 4 - sessions.count))) { t in
                    line(symbol: symbol(t), title: t.title, trailing: trailing(t, now: context.date), live: t.running, progress: t.running ? t.progress : nil, mono: t.source == .shell)
                }
                if tasks.isEmpty && sessions.isEmpty {
                    Spacer(minLength: 0)
                    EmptyHint(text: "Terminal commands over 3 seconds, downloads and Claude Code sessions show up here.")
                    Spacer(minLength: 0)
                }
            }
        }
    }

    private func line(symbol: String, title: String, trailing: String, live: Bool, progress: Double? = nil, mono: Bool) -> some View {
        VStack(spacing: 3) {
            HStack(spacing: 8) {
                Image(systemName: symbol).font(.system(size: 11)).frame(width: 16).foregroundStyle(live ? G.primary : G.secondary)
                Text(title).font(mono ? .system(size: 11.5, design: .monospaced) : G.bodyStrong).lineLimit(1).truncationMode(.middle)
                Spacer(minLength: 6)
                Text(trailing).font(G.number(10.5, weight: .medium)).foregroundStyle(G.secondary)
            }
            if let progress { MeterBar(value: progress, height: 2.5).padding(.leading, 24) }
        }
    }

    private func trailing(_ s: CodeSession) -> String {
        switch s.state {
        case .working: return s.helpers > 0 ? "working · \(s.helpers) \(s.helpers == 1 ? "agent" : "agents")" : "working"
        case .waiting: return "needs you"
        case .idle: return "idle"
        }
    }

    private func symbol(_ t: TrackedTask) -> String {
        if t.running { return t.source == .download ? "arrow.down.circle" : "terminal" }
        return t.failed ? "xmark.circle" : "checkmark.circle"
    }

    private func trailing(_ t: TrackedTask, now: Date) -> String {
        if t.running {
            if let p = t.progress { return Format.percent(p) }
            return Format.duration(now.timeIntervalSince(t.started))
        }
        let took = Format.duration((t.ended ?? now).timeIntervalSince(t.started))
        return t.failed ? "failed · \(took)" : "done · \(took)"
    }
}
