import SwiftUI

enum G {
    static let primary = Color.white
    static let secondary = Color.white.opacity(0.58)
    static let tertiary = Color.white.opacity(0.32)
    static let track = Color.white.opacity(0.14)
    static let chip = Color.white.opacity(0.12)

    static func number(_ size: CGFloat, weight: Font.Weight = .semibold) -> Font {
        .system(size: size, weight: weight, design: .rounded).monospacedDigit()
    }
    static let label = Font.system(size: 11, weight: .medium)
    static let body = Font.system(size: 12, weight: .regular)
    static let bodyStrong = Font.system(size: 12, weight: .semibold)
    static let caption = Font.system(size: 10.5, weight: .regular)
}

/// Common frame for every widget: padding, dark scheme, drag-to-move, right-click menu.
struct WidgetChrome<Content: View>: View {
    @ObservedObject var context: WidgetContext
    var simple = false
    @ViewBuilder var content: () -> Content

    var body: some View {
        content()
            .padding(simple ? 0 : 16)
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
            .foregroundStyle(G.primary)
            .environment(\.colorScheme, .dark)
            .contentShape(Rectangle())
            .onTapGesture { if simple { WidgetPeek.shared.toggle(context.kind, beside: context.panel) } }
            .gesture(
                DragGesture(minimumDistance: 3, coordinateSpace: .global)
                    .onChanged { _ in context.dragChanged() }
                    .onEnded { _ in context.dragEnded() }
            )
            .contextMenu { WidgetMenu(context: context) }
    }
}

/// The right-click menu of a widget on the desktop.
private struct WidgetMenu: View {
    let context: WidgetContext

    var body: some View {
        let settings = Settings.shared, kind = context.kind, simple = settings.isSimple(kind)
        if kind.feature?.options() != nil {
            Button("\(kind.title) options…") { WidgetOptions.show(kind) }
            Divider()
        }
        Button(simple ? "Show details" : "Make this one simple") { WidgetManager.shared.setSimple(kind, !simple) }
        Button(settings.simpleLook ? "Detailed look for all" : "Simple look for all") {
            WidgetManager.shared.setSimpleLook(!settings.simpleLook)
        }
        Divider()
        Button("Clean Up") { WidgetManager.shared.arrange(.nearest) }
        Menu("Arrange") {
            ForEach(Arrangement.allCases.filter { $0 != .nearest }, id: \.self) { a in
                Button(a.title) { WidgetManager.shared.arrange(a) }
            }
        }
        if WidgetManager.shared.canUndoArrange { Button("Undo Clean Up") { WidgetManager.shared.undoArrange() } }
        Button(settings.locked ? "Unlock positions" : "Lock positions") { settings.locked.toggle() }
        Divider()
        Button("Remove \(kind.title)") { context.remove() }
    }
}

struct WidgetLabel: View {
    let title: String
    let symbol: String
    init(_ title: String, _ symbol: String) { self.title = title; self.symbol = symbol }

    var body: some View {
        HStack(spacing: 5) {
            Image(systemName: symbol).font(.system(size: 10, weight: .semibold))
            Text(title)
        }
        .font(G.label)
        .foregroundStyle(G.secondary)
    }
}

struct MeterBar: View {
    var value: Double
    var height: CGFloat = 4

    var body: some View {
        GeometryReader { geo in
            ZStack(alignment: .leading) {
                Capsule().fill(G.track)
                Capsule().fill(Color.white.opacity(0.88))
                    .frame(width: max(height, geo.size.width * min(max(value, 0), 1)))
                    .opacity(value > 0.001 ? 1 : 0)
            }
        }
        .frame(height: height)
        .animation(.easeOut(duration: 0.6), value: value)
    }
}

struct PulsingDot: View {
    var active: Bool
    @State private var dim = false

    var body: some View {
        Circle()
            .fill(active ? Color.white : G.tertiary)
            .frame(width: 7, height: 7)
            .opacity(active && dim ? 0.25 : 1)
            .onAppear { dim = true }
            .animation(active ? .easeInOut(duration: 0.8).repeatForever(autoreverses: true) : .default, value: dim)
    }
}

struct EmptyHint: View {
    let text: String
    var body: some View {
        Text(text)
            .font(G.caption)
            .foregroundStyle(G.tertiary)
            .fixedSize(horizontal: false, vertical: true)
    }
}

enum Format {
    static func percent(_ v: Double) -> String { "\(Int((v * 100).rounded()))%" }

    static func bits(perSecond bytes: Double) -> (String, String) {
        let bits = bytes * 8
        if bits >= 1_000_000_000 { return (String(format: "%.1f", bits / 1_000_000_000), "Gb/s") }
        if bits >= 1_000_000 { return (String(format: bits >= 100_000_000 ? "%.0f" : "%.1f", bits / 1_000_000), "Mb/s") }
        return (String(format: "%.0f", bits / 1_000), "Kb/s")
    }

    static func gigabytes(_ bytes: UInt64) -> String { String(format: "%.1f GB", Double(bytes) / 1_073_741_824) }

    static func duration(_ seconds: TimeInterval) -> String {
        let s = max(0, Int(seconds))
        if s >= 3600 { return "\(s / 3600)h \((s % 3600) / 60)m" }
        if s >= 60 { return "\(s / 60)m \(String(format: "%02d", s % 60))s" }
        return "\(s)s"
    }

    static func clock(_ seconds: Double) -> String {
        let s = max(0, Int(seconds))
        return "\(s / 60):\(String(format: "%02d", s % 60))"
    }
}
