import AppKit
import SwiftUI

final class ColorPickerStore: FeatureStore, @unchecked Sendable {
    static let shared = ColorPickerStore(.colorPicker)
    static let sample = ColorPickerStore(.colorPicker, sample: true)
    static let limit = 8

    /// sRGB, 0...1. Colors only a wide-gamut screen can show go past those ends.
    struct Swatch: Codable, Equatable {
        var red: Double
        var green: Double
        var blue: Double

        var color: Color { Color(.sRGB, red: red, green: green, blue: blue) }
        fileprivate var clamped: (Double, Double, Double) { (min(max(red, 0), 1), min(max(green, 0), 1), min(max(blue, 0), 1)) }
    }

    enum Form: String, Codable, CaseIterable {
        case hex, rgb, hsl, oklch, swiftUI
        var title: String {
            switch self {
            case .hex: return "HEX"
            case .rgb: return "RGB"
            case .hsl: return "HSL"
            case .oklch: return "OKLCH"
            case .swiftUI: return "SwiftUI"
            }
        }
    }

    @Published private(set) var swatches: [Swatch] = []
    @Published private(set) var selected = 0
    @Published private(set) var form: Form = .hex
    /// Set for a moment after copying.
    @Published private(set) var copied = false
    private var sampler: NSColorSampler?
    private var copies = 0

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        guard !sample else { return }
        swatches = load("swatches") ?? []
        form = load("form") ?? .hex
    }

    override var interval: TimeInterval { .infinity }

    var current: Swatch? { swatches.indices.contains(selected) ? swatches[selected] : swatches.first }

    // MARK: Actions (main thread)

    func pick() {
        guard sampler == nil else { return }
        let s = NSColorSampler()
        sampler = s
        s.show { [weak self] color in
            DispatchQueue.main.async {
                self?.sampler = nil
                // No color means Escape was pressed.
                guard let self, let c = color?.usingColorSpace(.extendedSRGB) else { return }
                self.add(Swatch(red: c.redComponent, green: c.greenComponent, blue: c.blueComponent))
            }
        }
    }

    private func add(_ swatch: Swatch) {
        let hex = Self.text(swatch, as: .hex)
        swatches = Array(([swatch] + swatches.filter { Self.text($0, as: .hex) != hex }).prefix(Self.limit))
        save(swatches, "swatches")
        copy(0)
    }

    func copy(_ index: Int) {
        guard swatches.indices.contains(index) else { return }
        selected = index
        Clip.copy(Self.text(swatches[index], as: form))
        copies += 1
        copied = true
        let mine = copies
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { if self.copies == mine { self.copied = false } }
    }

    func setForm(_ new: Form) { form = new; save(new, "form") }

    func clear() { swatches = []; selected = 0; save(swatches, "swatches") }

    // MARK: Color math

    static func text(_ s: Swatch, as form: Form) -> String {
        let (r, g, b) = s.clamped
        func byte(_ v: Double) -> Int { Int((v * 255).rounded()) }
        switch form {
        case .hex: return String(format: "#%02X%02X%02X", byte(r), byte(g), byte(b))
        case .rgb: return "rgb(\(byte(r)), \(byte(g)), \(byte(b)))"
        case .hsl:
            let (h, sat, l) = hsl(r, g, b)
            return "hsl(\(Int(h.rounded()) % 360), \(Int((sat * 100).rounded()))%, \(Int((l * 100).rounded()))%)"
        case .oklch:
            let (l, c, h) = oklch(s)
            let gray = c < 0.0005
            return String(format: "oklch(%.1f%% %.3f %.1f)", l * 100, gray ? 0 : c, gray ? 0 : h)
        case .swiftUI: return String(format: "Color(red: %.3f, green: %.3f, blue: %.3f)", r, g, b)
        }
    }

    static func hsl(_ r: Double, _ g: Double, _ b: Double) -> (Double, Double, Double) {
        let high = max(r, g, b), low = min(r, g, b), d = high - low, l = (high + low) / 2
        guard d > 0 else { return (0, 0, l) }
        var h: Double
        if high == r { h = (g - b) / d } else if high == g { h = (b - r) / d + 2 } else { h = (r - g) / d + 4 }
        h *= 60
        return (h < 0 ? h + 360 : h, d / (1 - abs(2 * l - 1)), l)
    }

    /// sRGB's curve undone, mirrored below zero for colors outside sRGB.
    private static func linear(_ v: Double) -> Double {
        let a = abs(v)
        return (v < 0 ? -1 : 1) * (a <= 0.04045 ? a / 12.92 : pow((a + 0.055) / 1.055, 2.4))
    }

    /// Lightness 0...1, chroma, hue in degrees. The matrices are Björn Ottosson's, which CSS uses.
    static func oklch(_ s: Swatch) -> (Double, Double, Double) {
        let r = linear(s.red), g = linear(s.green), b = linear(s.blue)
        let l = cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b)
        let m = cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b)
        let n = cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b)
        let light = 0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * n
        let x = 1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * n
        let y = 0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * n
        let hue = atan2(y, x) * 180 / .pi
        return (light, (x * x + y * y).squareRoot(), hue < 0 ? hue + 360 : hue)
    }

    /// WCAG 2 contrast against white and against black, 1...21.
    static func contrast(_ s: Swatch) -> (white: Double, black: Double) {
        let (r, g, b) = s.clamped
        let light = 0.2126 * linear(r) + 0.7152 * linear(g) + 0.0722 * linear(b)
        return (1.05 / (light + 0.05), (light + 0.05) / 0.05)
    }

    /// Cut down, never rounded up, so 4.49 doesn't read as a pass.
    static func ratio(_ v: Double) -> String { String(format: "%.1f", (v * 10).rounded(.down) / 10) }

    // MARK: Simple look

    override func glance(at now: Date) -> Glance {
        guard let first = swatches.first else { return Glance(value: "", caption: "pick a color", art: .symbol("eyedropper")) }
        return Glance(value: "", caption: Self.text(first, as: .hex), art: .swatches(swatches.map(\.color)))
    }

    override func loadSample() {
        swatches = [(0x2F, 0x6F, 0xED), (0xF2, 0x6B, 0x4E), (0xF6, 0xC4, 0x53), (0x3F, 0xA7, 0x7A),
                    (0x7A, 0x5C, 0xC9), (0xE9, 0xE3, 0xD5), (0x1F, 0x2A, 0x37), (0xD9, 0x4F, 0x8A)]
            .map { Swatch(red: Double($0.0) / 255, green: Double($0.1) / 255, blue: Double($0.2) / 255) }
    }
}

struct ColorPickerWidget: FeatureWidget {
    static let shared = ColorPickerStore.shared
    static let sample = ColorPickerStore.sample
    static var options: AnyView? { AnyView(ColorPickerOptions(store: .shared)) }
    @ObservedObject var store: ColorPickerStore

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Colors", "eyedropper") {
                if !store.swatches.isEmpty { ActionChip("Pick", prominent: true) { store.pick() } }
            }
            if store.swatches.isEmpty {
                SetupHint("Pick any color on your screen. It's copied for you.", button: "Pick a color") { store.pick() }
            } else {
                Spacer(minLength: 6)
                VStack(spacing: 7) {
                    row(0..<4)
                    if store.swatches.count > 4 { row(4..<8) }
                }
                Spacer(minLength: 6)
                if let now = store.current { details(now) }
            }
        }
    }

    private func row(_ range: Range<Int>) -> some View {
        HStack(spacing: 0) {
            ForEach(Array(range), id: \.self) { i in
                Group {
                    if store.swatches.indices.contains(i) { dot(i) } else { Circle().strokeBorder(G.track, lineWidth: 1) }
                }
                .frame(width: 25, height: 25)
                if i != range.last { Spacer(minLength: 0) }
            }
        }
    }

    private func dot(_ i: Int) -> some View {
        let s = store.swatches[i]
        return Button { store.copy(i) } label: {
            Circle().fill(s.color)
                .overlay(Circle().strokeBorder(.white.opacity(0.25), lineWidth: 0.5))
                .overlay { if i == store.selected { Circle().strokeBorder(.white.opacity(0.9), lineWidth: 1.5).padding(-3) } }
                .contentShape(Circle())
        }
        .buttonStyle(.plain)
        .help("Copy \(ColorPickerStore.text(s, as: store.form))")
        .accessibilityLabel(ColorPickerStore.text(s, as: .hex))
    }

    private func details(_ s: ColorPickerStore.Swatch) -> some View {
        let c = ColorPickerStore.contrast(s)
        return VStack(alignment: .leading, spacing: 3) {
            Text(store.copied ? "Copied" : ColorPickerStore.text(s, as: store.form))
                .font(G.number(12)).lineLimit(1).minimumScaleFactor(0.7).truncationMode(.tail)
            HStack(spacing: 8) {
                ratio(c.white, on: .white)
                ratio(c.black, on: .black)
            }
        }
    }

    /// 4.5 is what small text needs to be readable (WCAG AA).
    private func ratio(_ v: Double, on color: Color) -> some View {
        HStack(spacing: 4) {
            Circle().fill(color).frame(width: 8, height: 8).overlay(Circle().strokeBorder(.white.opacity(0.4), lineWidth: 0.5))
            Text(ColorPickerStore.ratio(v)).font(G.number(10.5, weight: .medium)).foregroundStyle(v >= 4.5 ? G.primary : G.tertiary)
        }
        .help("Contrast with \(color == .white ? "white" : "black"): \(ColorPickerStore.ratio(v)) to 1. \(v >= 4.5 ? "Fine for small text." : v >= 3 ? "Only fine for large text." : "Too low for text.")")
    }
}

private struct ColorPickerOptions: View {
    @ObservedObject var store: ColorPickerStore

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Picker("Copy as", selection: Binding(get: { store.form }, set: { store.setForm($0) })) {
                ForEach(ColorPickerStore.Form.allCases, id: \.self) { Text($0.title).tag($0) }
            }
            if let s = store.current {
                Text(ColorPickerStore.text(s, as: store.form)).font(.system(size: 11.5, design: .monospaced)).foregroundStyle(.secondary).textSelection(.enabled)
            }
            DeskNote("The numbers under a color are its contrast with white and with black. Small text needs 4.5 or more.")
            Button("Clear colors") { store.clear() }.disabled(store.swatches.isEmpty)
        }
        .font(.system(size: 12.5))
    }
}
