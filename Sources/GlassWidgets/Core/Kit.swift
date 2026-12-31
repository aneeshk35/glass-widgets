import SwiftUI

// Small pieces every feature widget is built from, so 63 widgets look like one family.
// A detailed widget has 132 pt of height (326 wide for medium, 132 for small): a header and up to
// four rows. Everything is white on glass; `G.alert` is the one accent, for "this needs you".

extension G {
    static let alert = Color(red: 1.0, green: 0.72, blue: 0.42)
}

/// The widget's name, with room for one or two controls on the right.
struct WidgetHeader<Trailing: View>: View {
    let title: String
    let symbol: String
    let trailing: Trailing

    init(_ title: String, _ symbol: String, @ViewBuilder trailing: () -> Trailing) {
        self.title = title; self.symbol = symbol; self.trailing = trailing()
    }

    var body: some View {
        HStack(spacing: 6) {
            WidgetLabel(title, symbol).lineLimit(1)
            Spacer(minLength: 4)
            trailing
        }
        .frame(height: 16)
    }
}

extension WidgetHeader where Trailing == EmptyView {
    init(_ title: String, _ symbol: String) { self.init(title, symbol) { EmptyView() } }
}

/// One line of a list: a dot or symbol, a title, a quiet detail, then a value or buttons.
struct WidgetRow<Trailing: View>: View {
    enum Mark { case none, dot(Color), pulse, symbol(String) }
    var mark: Mark
    var title: String
    var detail: String?
    var strong: Bool
    var action: (() -> Void)?
    let trailing: Trailing

    init(_ title: String, detail: String? = nil, mark: Mark = .none, strong: Bool = true, action: (() -> Void)? = nil,
         @ViewBuilder trailing: () -> Trailing) {
        self.title = title; self.detail = detail; self.mark = mark; self.strong = strong; self.action = action
        self.trailing = trailing()
    }

    var body: some View {
        HStack(spacing: 7) {
            if let action {
                Button(action: action) { label.contentShape(Rectangle()) }.buttonStyle(.plain)
            } else {
                label
            }
            trailing.layoutPriority(2)
        }
        .frame(height: 20)
    }

    private var label: some View {
        HStack(spacing: 7) {
            switch mark {
            case .none: EmptyView()
            case .dot(let color): Circle().fill(color).frame(width: 6, height: 6)
            case .pulse: PulsingDot(active: true)
            case .symbol(let name): Image(systemName: name).font(.system(size: 10.5, weight: .medium)).foregroundStyle(G.secondary).frame(width: 15)
            }
            Text(title).font(strong ? G.bodyStrong : G.body).lineLimit(1).truncationMode(.tail).layoutPriority(1)
            if let detail { Text(detail).font(G.caption).foregroundStyle(G.secondary).lineLimit(1) }
            Spacer(minLength: 0)
        }
    }
}

extension WidgetRow where Trailing == Text {
    /// A row that ends in a short value, such as "2h" or ":3000".
    init(_ title: String, detail: String? = nil, mark: Mark = .none, strong: Bool = true, value: String,
         alert: Bool = false, action: (() -> Void)? = nil) {
        self.init(title, detail: detail, mark: mark, strong: strong, action: action) {
            Text(value).font(G.number(10.5, weight: .medium)).foregroundStyle(alert ? G.alert : G.secondary)
        }
    }
}

/// A small capsule button.
struct ActionChip: View {
    let title: String
    var symbol: String?
    var prominent = false
    let action: () -> Void

    init(_ title: String, symbol: String? = nil, prominent: Bool = false, action: @escaping () -> Void) {
        self.title = title; self.symbol = symbol; self.prominent = prominent; self.action = action
    }

    var body: some View {
        Button(action: action) {
            HStack(spacing: 3) {
                if let symbol { Image(systemName: symbol).font(.system(size: 8.5, weight: .bold)) }
                Text(title).lineLimit(1)
            }
            .font(.system(size: 10.5, weight: .semibold))
            .foregroundStyle(prominent ? Color.black.opacity(0.85) : G.primary)
            .padding(.horizontal, 8)
            .frame(height: 18)
            .background(Capsule().fill(prominent ? Color.white.opacity(0.9) : G.chip))
            .contentShape(Capsule())
            .fixedSize()
        }
        .buttonStyle(.plain)
    }
}

/// For anything that can't be undone: the first click asks, a second one within a few seconds does it.
struct ConfirmChip: View {
    let title: String
    var confirm = "Sure?"
    var symbol: String?
    let action: () -> Void
    @State private var armedAt: Date?
    /// Longer than a double-click, whose second half isn't an answer to a question nobody has read yet.
    static let pause = max(0.6, NSEvent.doubleClickInterval + 0.1)

    init(_ title: String, confirm: String = "Sure?", symbol: String? = nil, action: @escaping () -> Void) {
        self.title = title; self.confirm = confirm; self.symbol = symbol; self.action = action
    }

    var body: some View {
        let armed = armedAt != nil
        ActionChip(armed ? confirm : title, symbol: armed ? nil : symbol, prominent: armed) {
            if let since = armedAt {
                guard Date().timeIntervalSince(since) >= Self.pause else { return }
                armedAt = nil
                action()
                return
            }
            let now = Date()
            armedAt = now
            DispatchQueue.main.asyncAfter(deadline: .now() + 3.5) { if armedAt == now { armedAt = nil } }
        }
    }
}

/// Copies text and says so for a moment.
struct CopyChip: View {
    let title: String
    let text: () -> String
    @State private var copied = false

    init(_ title: String = "Copy", text: @escaping @autoclosure () -> String) { self.title = title; self.text = text }

    var body: some View {
        ActionChip(copied ? "Copied" : title) {
            Clip.copy(text())
            copied = true
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { copied = false }
        }
    }
}

struct IconButton: View {
    let symbol: String
    let help: String
    var size: CGFloat = 10.5
    let action: () -> Void

    init(_ symbol: String, _ help: String, size: CGFloat = 10.5, action: @escaping () -> Void) {
        self.symbol = symbol; self.help = help; self.size = size; self.action = action
    }

    var body: some View {
        Button(action: action) {
            Image(systemName: symbol).font(.system(size: size, weight: .semibold)).foregroundStyle(G.secondary)
                .frame(width: 18, height: 18).contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(help)
        .accessibilityLabel(help)
    }
}

/// What a widget shows when it has nothing to show yet: one sentence, and a button if there's a next step.
struct SetupHint: View {
    let text: String
    var button: String?
    var action: () -> Void = {}

    init(_ text: String, button: String? = nil, action: @escaping () -> Void = {}) {
        self.text = text; self.button = button; self.action = action
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 9) {
            Text(text).font(G.body).foregroundStyle(G.secondary).lineLimit(3).fixedSize(horizontal: false, vertical: true)
            if let button { ActionChip(button, prominent: true, action: action) }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
    }
}

struct RingGauge: View {
    var value: Double
    var lineWidth: CGFloat = 5
    var color: Color = .white

    var body: some View {
        ZStack {
            Circle().stroke(G.track, lineWidth: lineWidth)
            Circle().trim(from: 0, to: min(max(value, 0), 1))
                .stroke(color.opacity(0.92), style: StrokeStyle(lineWidth: lineWidth, lineCap: .round))
                .rotationEffect(.degrees(-90))
        }
        .padding(lineWidth / 2)
        .animation(.easeOut(duration: 0.6), value: value)
    }
}

/// A filled line of recent values, scaled to its own range from zero.
struct SparkLine: View {
    var values: [Double]
    var lineWidth: CGFloat = 1.5

    var body: some View {
        Canvas { ctx, size in
            guard values.count > 1 else { return }
            let peak = max(values.max() ?? 0, .leastNonzeroMagnitude)
            let step = size.width / CGFloat(values.count - 1)
            var line = Path()
            for (i, v) in values.enumerated() {
                let p = CGPoint(x: CGFloat(i) * step, y: size.height - CGFloat(max(v, 0) / peak) * (size.height - lineWidth * 2) - lineWidth)
                i == 0 ? line.move(to: p) : line.addLine(to: p)
            }
            var fill = line
            fill.addLine(to: CGPoint(x: size.width, y: size.height))
            fill.addLine(to: CGPoint(x: 0, y: size.height))
            fill.closeSubpath()
            ctx.fill(fill, with: .linearGradient(Gradient(colors: [.white.opacity(0.22), .white.opacity(0)]),
                                                 startPoint: .zero, endPoint: CGPoint(x: 0, y: size.height)))
            ctx.stroke(line, with: .color(.white.opacity(0.9)), style: StrokeStyle(lineWidth: lineWidth, lineJoin: .round))
        }
        .accessibilityHidden(true)
    }
}

/// Slim bars, the last one brightest.
struct SparkBars: View {
    var values: [Double]

    var body: some View {
        GeometryReader { geo in
            let peak = max(values.max() ?? 0, .leastNonzeroMagnitude)
            HStack(alignment: .bottom, spacing: 2) {
                ForEach(Array(values.enumerated()), id: \.offset) { i, v in
                    Capsule().fill(Color.white.opacity(i == values.count - 1 ? 0.92 : 0.34))
                        .frame(height: max(2, geo.size.height * max(v, 0) / peak))
                }
            }
            .frame(maxHeight: .infinity, alignment: .bottom)
        }
        .accessibilityHidden(true)
    }
}

extension View {
    /// The underlined text field used inside widgets.
    func widgetField(focused: Bool = false) -> some View {
        textFieldStyle(.plain)
            .font(.system(size: 12.5))
            .padding(.vertical, 4)
            .overlay(alignment: .bottom) { Rectangle().fill(focused ? .white.opacity(0.4) : G.track).frame(height: 1) }
    }
}

extension Format {
    static func money(_ v: Double, currency: String = "$") -> String {
        if v >= 10_000 { return currency + String(format: "%.1fk", v / 1000) }
        return currency + String(format: v >= 100 ? "%.0f" : "%.2f", v)
    }

    /// 950, 12.4k, 1.2M
    static func compact(_ n: Int) -> String {
        let v = Double(n)
        if v >= 1_000_000 { return String(format: v >= 10_000_000 ? "%.0fM" : "%.1fM", v / 1_000_000) }
        if v >= 1_000 { return String(format: v >= 100_000 ? "%.0fk" : "%.1fk", v / 1_000) }
        return "\(n)"
    }

    static func size(_ bytes: Int64) -> String {
        let gb = Double(bytes) / 1_000_000_000
        if gb >= 1000 { return String(format: "%.1f TB", gb / 1000) }
        if gb >= 100 { return String(format: "%.0f GB", gb) }
        if gb >= 1 { return String(format: "%.1f GB", gb) }
        return String(format: "%.0f MB", Double(bytes) / 1_000_000)
    }
}
