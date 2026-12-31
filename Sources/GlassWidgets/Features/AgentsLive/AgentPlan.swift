import SwiftUI

final class AgentPlanStore: AgentFeedStore {
    static let shared = AgentPlanStore(.agentPlan)
    static let sample = AgentPlanStore(.agentPlan, sample: true)

    /// Plans kept with Claude Code's task tools, by session, for the ones the shared reader has no steps for.
    @Published private var tasks: [String: [AgentDetail.Step]] = [:]
    @Published private var clock = AgentTurnClock()
    /// Only touched inside `refresh`, which never overlaps.
    private var readers: [String: (cursor: AgentLogCursor, list: AgentTaskList)] = [:]
    private var lastRead = Date.distantPast

    override func changed(from old: [AgentDetail]?, to new: [AgentDetail]) {
        clock.update(new)
        // A plan changes far less often than the log it's in.
        if new.contains(where: Self.mayHaveTasks), Date().timeIntervalSince(lastRead) > 10 {
            lastRead = Date()
            refreshNow()
        }
    }

    private static func mayHaveTasks(_ d: AgentDetail) -> Bool { d.session.site == .claude && d.session.state != .idle && d.steps.isEmpty && d.session.log != nil }

    override func refresh() async {
        let wanted = await MainActor.run { details.filter(Self.mayHaveTasks) }
        var found: [String: [AgentDetail.Step]] = [:], next: [String: (cursor: AgentLogCursor, list: AgentTaskList)] = [:]
        for d in wanted {
            guard let log = d.session.log else { continue }
            var r = readers[log.path] ?? (AgentLogCursor(), AgentTaskList())
            r.cursor.read(log.path, tail: 4 << 20) { r.list.add($0) }
            next[log.path] = r
            if !r.list.steps.isEmpty { found[d.id] = r.list.steps }
        }
        readers = next
        let done = found
        publish { if done != self.tasks { self.tasks = done } }
    }

    struct Row: Identifiable {
        var id: String
        var detail: AgentDetail
        var steps: [AgentDetail.Step]
        var started: Date?

        var done: Int { steps.filter { $0.state == .done }.count }
        /// The step being worked on, else the next one, else what the agent last did.
        var now: String {
            if let s = steps.first(where: { $0.state == .doing }) ?? steps.first(where: { $0.state == .pending }) { return s.title }
            return detail.action ?? (detail.session.helpers > 0 ? "Waiting on helpers" : "Thinking")
        }
        /// Counted from the step it's on: "2/4" while the second of four is under way.
        var position: Int { min(done + (steps.contains { $0.state != .done } ? 1 : 0), steps.count) }
    }

    var rows: [Row] {
        working.map { d in Row(id: d.id, detail: d, steps: d.steps.isEmpty ? tasks[d.id] ?? [] : d.steps, started: clock.start(d.id)) }
    }

    override func loadSample() {
        super.loadSample()
        let now = Date()
        details[1].session.state = .working
        details[1].action = "Running a command"
        details[1].turnStarted = now.addingTimeInterval(-190)
        clock.update(details)
    }

    override func glance(at now: Date) -> Glance {
        let rows = rows
        guard let first = rows.first(where: { !$0.steps.isEmpty }) ?? rows.first else {
            return Glance(value: "", caption: loaded ? "no agents working" : "looking for agents", art: .symbol(loaded ? "moon" : "list.bullet.indent"))
        }
        let caption = rows.count > 1 ? "\(first.detail.name) +\(rows.count - 1)" : first.detail.name
        if !first.steps.isEmpty {
            return Glance(value: "\(first.position)/\(first.steps.count)", caption: caption, art: .ring(Double(first.done) / Double(first.steps.count)))
        }
        return Glance(value: first.started.map { AgentWords.elapsed($0, now).split(separator: " ").first.map(String.init) ?? "" } ?? "", caption: caption)
    }
}

/// The to-do list behind `TaskCreate` and `TaskUpdate`, followed through a session's log.
struct AgentTaskList {
    private struct Entry { var call: String; var id: String?; var title: String; var state: AgentDetail.Step.State }
    private var entries: [Entry] = []

    var steps: [AgentDetail.Step] { entries.map { .init(title: $0.title, state: $0.state) } }

    mutating func add(_ line: UnsafeRawBufferPointer) {
        guard AgentLogCursor.contains(line, "\"TaskCreate\"") || AgentLogCursor.contains(line, "\"TaskUpdate\"")
                || (entries.contains { $0.id == nil } && AgentLogCursor.contains(line, "\"tool_result\"")),
              let e = AgentLogCursor.object(line), e["isSidechain"] as? Bool != true,
              let blocks = (e["message"] as? [String: Any])?["content"] as? [[String: Any]] else { return }
        for b in blocks {
            let input = b["input"] as? [String: Any] ?? [:]
            switch (b["type"] as? String, b["name"] as? String) {
            case ("tool_use", "TaskCreate"):
                guard let title = input["subject"] as? String, let call = b["id"] as? String else { continue }
                // Everything before is done, so this is the start of another plan.
                if !entries.isEmpty, entries.allSatisfy({ $0.state == .done }) { entries = [] }
                entries.append(Entry(call: call, id: nil, title: String(title.prefix(80)), state: .pending))
            case ("tool_use", "TaskUpdate"):
                guard let id = input["taskId"] as? String, let i = entries.firstIndex(where: { $0.id == id }) else { continue }
                if let title = input["subject"] as? String { entries[i].title = String(title.prefix(80)) }
                switch input["status"] as? String {
                case "completed": entries[i].state = .done
                case "in_progress": entries[i].state = .doing
                case "pending": entries[i].state = .pending
                case "deleted": entries.remove(at: i)
                default: break
                }
            case ("tool_result", _):
                // The task's number comes back with the result.
                guard let call = b["tool_use_id"] as? String, let i = entries.firstIndex(where: { $0.call == call }) else { continue }
                if let task = (e["toolUseResult"] as? [String: Any])?["task"] as? [String: Any], let id = task["id"] as? String { entries[i].id = id }
                else { entries.remove(at: i) }
            default: continue
            }
        }
    }
}

struct AgentPlanWidget: FeatureWidget {
    static let shared = AgentPlanStore.shared
    static let sample = AgentPlanStore.sample
    @ObservedObject var store: AgentPlanStore

    var body: some View {
        TimelineView(.periodic(from: .now, by: 15)) { context in
            let rows = store.rows, shown = rows.prefix(4)
            VStack(alignment: .leading, spacing: 0) {
                WidgetHeader("Agent Progress", "list.bullet.indent") {
                    if rows.count > 4 { Text("+\(rows.count - 4) more").font(G.caption).foregroundStyle(G.secondary) }
                }
                if rows.isEmpty { quiet } else {
                    VStack(spacing: rows.count > 2 ? 6 : 12) {
                        ForEach(shown) { row in
                            Button { AgentOpen.focus(row.detail.session) } label: {
                                (rows.count > 2 ? AnyView(slim(row, context.date)) : AnyView(roomy(row, context.date))).contentShape(Rectangle())
                            }
                            .buttonStyle(.plain).help("Go to this session")
                        }
                    }
                    .padding(.top, rows.count > 2 ? 6 : 10)
                    Spacer(minLength: 0)
                }
            }
        }
    }

    @ViewBuilder private var quiet: some View {
        if store.loaded {
            let n = store.details.count
            AgentQuiet(symbol: "moon", title: "No agents working", detail: n > 0 ? "\(AgentWords.count(n, "session is", "sessions are")) open and idle." : "Start Claude Code or Codex and its steps show up here.")
        } else {
            AgentQuiet(symbol: "list.bullet.indent", title: "Looking for agents")
        }
    }

    private func roomy(_ row: AgentPlanStore.Row, _ now: Date) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack(spacing: 7) {
                PulsingDot(active: true)
                Text(row.detail.name).font(G.bodyStrong).lineLimit(1)
                Spacer(minLength: 4)
                figures(row, now)
            }
            Text(row.now).font(G.caption).foregroundStyle(G.secondary).lineLimit(1).padding(.leading, 14)
            if !row.steps.isEmpty { segments(row).padding(.leading, 14).padding(.top, 2) }
        }
    }

    private func slim(_ row: AgentPlanStore.Row, _ now: Date) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack(spacing: 7) {
                PulsingDot(active: true)
                Text(AgentWords.cut(row.detail.name, 20)).font(G.bodyStrong).lineLimit(1).layoutPriority(1)
                Text(row.now).font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
                Spacer(minLength: 4)
                figures(row, now)
            }
            .frame(height: 15)
            if !row.steps.isEmpty { segments(row).padding(.leading, 14) }
        }
    }

    private func figures(_ row: AgentPlanStore.Row, _ now: Date) -> some View {
        HStack(spacing: 7) {
            if let s = row.started { Text(AgentWords.elapsed(s, now)).foregroundStyle(G.secondary) }
            if !row.steps.isEmpty { Text("\(row.position)/\(row.steps.count)") }
        }
        .font(G.number(10.5, weight: .medium)).lineLimit(1).fixedSize()
    }

    /// One piece per step; long plans become a plain bar.
    @ViewBuilder private func segments(_ row: AgentPlanStore.Row) -> some View {
        if row.steps.count > 16 {
            MeterBar(value: Double(row.done) / Double(row.steps.count), height: 3)
        } else {
            HStack(spacing: 3) {
                ForEach(Array(row.steps.enumerated()), id: \.offset) { _, step in
                    Capsule().fill(step.state == .done ? Color.white.opacity(0.88) : step.state == .doing ? Color.white.opacity(0.45) : G.track).frame(height: 3)
                }
            }
        }
    }
}
