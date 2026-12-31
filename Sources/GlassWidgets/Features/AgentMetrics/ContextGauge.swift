import SwiftUI

/// Context window sizes in Claude Code, from code.claude.com/docs/en/model-config (December 2026):
/// Fable, Mythos, Sonnet 5 and later, Haiku 5.5 and later and Opus 4.7 and later run with 1M.
/// Everything else has 200K, except the "[1m]" variants of Opus 4.6 and Sonnet 4.6, which only show
/// themselves once a session goes past 200K.
enum AgentWindow {
    static let compact = 400_000, alert = 0.85

    static func size(_ d: AgentDetail) -> Int {
        if let w = d.loggedWindow, w > 0 { return w }
        if d.session.site == .chatgpt { return 272_000 }
        return (d.contextTokens ?? 0) > 200_000 ? 1_000_000 : claude(d.model ?? "")
    }

    static func claude(_ model: String) -> Int {
        let m = model.lowercased()
        if m.contains("[1m]") { return 1_000_000 }
        guard let r = m.range(of: #"(fable|mythos|opus|sonnet|haiku)(-\d{1,2}){1,2}(?!\d)"#, options: .regularExpression) else {
            // Claude Code takes a Claude it doesn't know to have 1M; the old "claude-3-5-…" names have 200K.
            return m.isEmpty || m.contains("claude-3") || m.contains("claude-2") ? 200_000 : 1_000_000
        }
        let parts = m[r].split(separator: "-")
        let version = Double(parts[1])! + (parts.count > 2 ? Double(parts[2])! / 10 : 0)
        switch parts[0] {
        case "opus": return version >= 4.7 ? 1_000_000 : 200_000
        case "sonnet": return version >= 5 ? 1_000_000 : 200_000
        case "haiku": return version >= 5.5 ? 1_000_000 : 200_000
        default: return 1_000_000
        }
    }
}

final class ContextGaugeStore: AgentFeedStore {
    static let shared = ContextGaugeStore(.contextGauge)
    static let sample = ContextGaugeStore(.contextGauge, sample: true)

    /// Measure 1M sessions against the point where Claude Code compacts by itself, not the full window.
    @Published var toCompact = false { didSet { save(toCompact, "toCompact") } }

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        if !sample, let on: Bool = load("toCompact") { toCompact = on }
    }

    struct Row: Identifiable {
        var detail: AgentDetail
        var used: Int
        var limit: Int
        var id: String { detail.id }
        var fraction: Double { min(1, Double(used) / Double(max(limit, 1))) }
        var full: Bool { fraction > AgentWindow.alert }
    }

    /// Fullest first. Sessions whose log doesn't say how much they hold are left out, not shown as empty.
    var rows: [Row] {
        details.compactMap { d in
            guard let used = d.contextTokens, used > 0 else { return nil }
            var limit = AgentWindow.size(d)
            if toCompact, d.session.site == .claude, limit == 1_000_000, used <= AgentWindow.compact { limit = AgentWindow.compact }
            return Row(detail: d, used: used, limit: limit)
        }
        .sorted { $0.fraction > $1.fraction }
    }

    override func glance(at now: Date) -> Glance {
        guard let top = rows.first else {
            return Glance(value: "", caption: loaded ? "no sessions open" : "looking for agents", art: .symbol("gauge.with.needle"))
        }
        return Glance(value: "\(Int((top.fraction * 100).rounded()))", unit: "%", caption: top.detail.name, art: .ring(top.fraction), alert: top.full)
    }
}

struct ContextGaugeWidget: FeatureWidget {
    static let shared = ContextGaugeStore.shared
    static let sample = ContextGaugeStore.sample
    static var options: AnyView? { AnyView(ContextGaugeOptions(store: shared)) }
    @ObservedObject var store: ContextGaugeStore

    var body: some View {
        let rows = store.rows
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Context Gauge", "gauge.with.needle") {
                if rows.contains(where: { $0.detail.session.site == .claude }) { CopyChip("Copy /compact", text: "/compact") }
            }
            if let top = rows.first {
                HStack(spacing: 16) {
                    Button { AgentOpen.focus(top.detail.session) } label: {
                        ZStack {
                            RingGauge(value: top.fraction, lineWidth: 7, color: top.full ? G.alert : .white)
                            VStack(spacing: -1) {
                                Text(Format.percent(top.fraction)).font(G.number(20))
                                Text(Format.compact(top.used)).font(G.number(10, weight: .medium)).foregroundStyle(G.secondary)
                            }
                        }
                        .frame(width: 94, height: 94).contentShape(Circle())
                    }
                    .buttonStyle(.plain).help("Go to \(top.detail.name)")
                    VStack(alignment: .leading, spacing: rows.count > 3 ? 5 : 9) {
                        ForEach(rows.prefix(rows.count > 4 ? 3 : 4)) { row in line(row) }
                        if rows.count > 4 { Text("+\(rows.count - 3) more").font(G.caption).foregroundStyle(G.secondary) }
                    }
                }
                .frame(maxHeight: .infinity)
                .padding(.top, 8)
            } else if !store.loaded {
                AgentQuiet(symbol: "gauge.with.needle", title: "Looking for agents")
            } else if store.details.isEmpty {
                AgentQuiet(symbol: "gauge.with.needle", title: "No sessions open", detail: "Each open Claude Code or Codex session shows how full it is.")
            } else {
                AgentQuiet(symbol: "gauge.with.needle", title: "Nothing to measure yet", detail: "The open sessions haven't logged how full they are.")
            }
        }
    }

    private func line(_ row: ContextGaugeStore.Row) -> some View {
        Button { AgentOpen.focus(row.detail.session) } label: {
            VStack(alignment: .leading, spacing: 4) {
                HStack(spacing: 6) {
                    Text(row.detail.name).font(G.body).lineLimit(1)
                    Spacer(minLength: 4)
                    Text("\(Format.percent(row.fraction)) of \(Self.size(row.limit))").font(G.number(10.5, weight: .medium))
                        .foregroundStyle(row.full ? G.alert : G.secondary).fixedSize()
                }
                GeometryReader { geo in
                    ZStack(alignment: .leading) {
                        Capsule().fill(G.track)
                        Capsule().fill(row.full ? G.alert : Color.white.opacity(0.88)).frame(width: max(3, geo.size.width * row.fraction))
                    }
                }
                .frame(height: 3)
            }
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain).help("Go to this session")
    }

    static func size(_ n: Int) -> String { n >= 1_000_000 ? "\(n / 1_000_000)M" : "\(n / 1000)k" }
}

private struct ContextGaugeOptions: View {
    @ObservedObject var store: ContextGaugeStore

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            Toggle("Measure up to auto-compact", isOn: $store.toCompact).font(.system(size: 13))
            Text("Claude Code normally compacts sessions with a 1M window near 400k tokens. Turn this on to see how close they are to that, instead of to the full window.")
                .font(.system(size: 11.5)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        }
    }
}
