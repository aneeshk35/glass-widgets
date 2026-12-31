import SwiftUI

/// The lettering of the simple look.
enum SimpleFont: String, CaseIterable {
    case thin, rounded, serif, mono

    var title: String {
        switch self {
        case .thin: return "Thin"
        case .rounded: return "Rounded"
        case .serif: return "Serif"
        case .mono: return "Mono"
        }
    }

    func hero(_ size: CGFloat) -> Font {
        switch self {
        case .thin: return .system(size: size, weight: .thin).monospacedDigit()
        case .rounded: return .system(size: size, weight: .medium, design: .rounded).monospacedDigit()
        case .serif: return .system(size: size, weight: .regular, design: .serif)
        case .mono: return .system(size: size * 0.86, weight: .light, design: .monospaced)
        }
    }

    var caption: Font {
        switch self {
        case .thin: return .system(size: 11.5, weight: .regular)
        case .rounded: return .system(size: 11.5, weight: .medium, design: .rounded)
        case .serif: return .system(size: 12.5, design: .serif).italic()
        case .mono: return .system(size: 10.5, design: .monospaced)
        }
    }
}

/// Everything a widget says in the simple look: one big value, one short line, one shape.
struct Glance {
    enum Art {
        case none
        case ring(Double)              // 0...1 around the value
        case line([Double])            // along the bottom edge
        case bars([Double])
        case dots(on: Int, of: Int)    // up to 12
        case symbol(String)            // instead of a value
        case image(NSImage)            // fills the widget
        case swatches([Color])
        case view(AnyView)             // a drawing of its own, 80 x 80
    }

    /// The hero. At most six characters look right; longer ones shrink. Empty for symbol art.
    var value: String
    var unit: String?
    /// A few plain words, under about 22 characters.
    var caption: String
    var art: Art = .none
    /// Something needs the person: the caption lights up.
    var alert = false
}

/// The simple look of any widget. Clicking it opens the detailed one beside it.
struct SimpleWidget<Source: ObservableObject>: View {
    @ObservedObject var source: Source
    /// Read on every redraw, so a countdown can tick each second only while it runs.
    let interval: (Source) -> TimeInterval
    let glance: (Source, Date) -> Glance

    init(source: Source, interval: @escaping (Source) -> TimeInterval = { _ in 30 }, glance: @escaping (Source, Date) -> Glance) {
        self.source = source; self.interval = interval; self.glance = glance
    }

    var body: some View {
        TimelineView(.periodic(from: .now, by: max(interval(source), 0.5))) { context in
            GlanceView(glance: glance(source, context.date))
        }
    }
}

struct GlanceView: View {
    let glance: Glance
    @ObservedObject private var settings = Settings.shared

    var body: some View {
        ZStack {
            background
            VStack(spacing: 0) {
                Spacer(minLength: 0)
                hero
                Spacer(minLength: 0)
                caption
            }
            .padding(.top, 20)
            .padding(.bottom, 16)
            .padding(.horizontal, 14)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel([glance.value, glance.unit, glance.caption].compactMap { $0 }.joined(separator: " "))
    }

    private var font: SimpleFont { settings.simpleFont }

    @ViewBuilder private var hero: some View {
        switch glance.art {
        case .ring(let v):
            ZStack {
                RingGauge(value: v, lineWidth: 3, color: glance.alert ? G.alert : .white)
                value(size: 28).padding(14)
            }
            .frame(width: 92, height: 92)
        case .symbol(let name):
            Image(systemName: name).font(.system(size: 42, weight: font == .thin ? .ultraLight : .light))
                .foregroundStyle(glance.alert ? G.alert : G.primary)
        case .view(let view):
            view.frame(width: 84, height: 84)
        case .swatches(let colors):
            HStack(spacing: -10) {
                ForEach(Array(colors.prefix(4).enumerated()), id: \.offset) { _, c in
                    Circle().fill(c).frame(width: 40, height: 40).overlay(Circle().strokeBorder(.white.opacity(0.25), lineWidth: 0.5))
                }
            }
        case .dots(let on, let of):
            VStack(spacing: 10) {
                value(size: 44)
                HStack(spacing: 5) {
                    ForEach(0..<min(max(of, 0), 12), id: \.self) { i in
                        Circle().fill(i < on ? AnyShapeStyle(glance.alert ? G.alert : Color.white) : AnyShapeStyle(G.track)).frame(width: 5, height: 5)
                    }
                }
            }
        case .bars(let values):
            VStack(spacing: 8) {
                value(size: 36)
                SparkBars(values: Array(values.suffix(16))).frame(width: 84, height: 24)
            }
        case .image:
            EmptyView()
        case .line:
            value(size: 46).padding(.bottom, 26)
        case .none:
            value(size: 52)
        }
    }

    private func value(size: CGFloat) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 2) {
            Text(glance.value).font(font.hero(size))
                .contentTransition(.numericText())
                .animation(.snappy, value: glance.value)
            if let unit = glance.unit, !unit.isEmpty {
                Text(unit).font(font.hero(max(size * 0.34, 12))).foregroundStyle(G.secondary)
            }
        }
        .lineLimit(1)
        .minimumScaleFactor(0.35)
    }

    private var caption: some View {
        Text(glance.caption)
            .font(font.caption)
            .foregroundStyle(glance.alert ? G.alert : G.secondary)
            .lineLimit(1)
            .minimumScaleFactor(0.8)
    }

    @ViewBuilder private var background: some View {
        switch glance.art {
        case .line(let values):
            SparkLine(values: values, lineWidth: 1.2)
                .frame(height: 30)
                .opacity(0.6)
                // Between the value and the caption, so it never runs through the words.
                .padding(.bottom, 40)
                .frame(maxHeight: .infinity, alignment: .bottom)
                .clipShape(RoundedRectangle(cornerRadius: GlassHostView.cornerRadius - 2, style: .continuous))
        case .image(let image):
            // Inside a clear view, so a wide picture can't push the widget's edges out.
            Color.clear
                .overlay { Image(nsImage: image).resizable().aspectRatio(contentMode: .fill) }
                .overlay(LinearGradient(colors: [.clear, .black.opacity(0.65)], startPoint: .center, endPoint: .bottom))
                .clipShape(RoundedRectangle(cornerRadius: GlassHostView.cornerRadius - 2, style: .continuous))
        default:
            EmptyView()
        }
    }
}

/// The simple look of the widgets that came before `FeatureStore`.
enum ClassicGlances {
    static func view(_ kind: WidgetKind) -> AnyView {
        let s = Services.shared
        switch kind {
        case .aiMonitor:
            return AnyView(SimpleWidget(source: s.ai) { ai, _ in
                let n = Settings.shared.shownAISites.reduce(0) { $0 + ai.summary($1).running }
                return Glance(value: "\(n)", caption: n == 1 ? "prompt running" : "prompts running", art: .dots(on: n, of: max(5, min(n, 12))))
            })
        case .aiLimits:
            return AnyView(SimpleWidget(source: s.limits) { limits, now in
                let worst = Settings.shared.shownAISites
                    .compactMap { site in limits.status[site]?.mostConstrained(at: now).map { (site, $0) } }
                    .max { ($0.1.fractionUsed(at: now) ?? 0) < ($1.1.fractionUsed(at: now) ?? 0) }
                guard let (site, window) = worst, let used = window.fractionUsed(at: now) else {
                    return Glance(value: "", caption: "Sign in for limits", art: .symbol("gauge.with.dots.needle.33percent"))
                }
                let updated = limits.status[site]?.updated
                let age = LimitText.isOld(updated, at: now) ? "· \(DateText.short(updated!, from: now)) ago" : "used"
                return Glance(value: "\(Int((used * 100).rounded()))", unit: "%", caption: "\(site.title) \(age)", art: .ring(used), alert: used >= 0.85)
            })
        case .tasks:
            return AnyView(SimpleWidget(source: s.tasks) { store, now in
                let tasks = store.visible(at: now), running = tasks.filter(\.running)
                if let p = running.first?.progress { return Glance(value: "\(Int(p * 100))", unit: "%", caption: running[0].title, art: .ring(p)) }
                if let failed = tasks.first(where: \.failed) { return Glance(value: "", caption: failed.title, art: .symbol("xmark"), alert: true) }
                return Glance(value: running.isEmpty ? "" : "\(running.count)", caption: running.isEmpty ? "All done" : "running",
                              art: running.isEmpty ? .symbol("checkmark") : .none)
            })
        case .fan:
            return AnyView(SimpleWidget(source: s.system) { sys, _ in
                let rpm = sys.fanRPM ?? 0
                return Glance(value: "", caption: rpm >= 50 ? "\(Int(rpm).formatted()) rpm" : "idle", art: .view(AnyView(FanBlades(rpm: rpm))))
            })
        case .vitals:
            return AnyView(SimpleWidget(source: s.system) { sys, _ in
                Glance(value: "\(Int((sys.cpu * 100).rounded()))", unit: "%", caption: "cpu", art: .ring(sys.cpu), alert: sys.cpu > 0.9)
            })
        case .network:
            return AnyView(SimpleWidget(source: s.system) { sys, _ in
                let (v, u) = Format.bits(perSecond: sys.netDown)
                return Glance(value: v, caption: "\(u) down", art: .line(sys.netHistory.map(\.down)))
            })
        case .batteries:
            return AnyView(SimpleWidget(source: s.system) { sys, _ in
                guard let b = sys.battery else { return Glance(value: "", caption: "Plugged in", art: .symbol("powerplug")) }
                return Glance(value: "\(Int((b.level * 100).rounded()))", unit: "%", caption: b.charging ? "charging" : "battery",
                              art: .ring(b.level), alert: b.level < 0.15 && !b.charging)
            })
        case .nowPlaying:
            return AnyView(SimpleWidget(source: s.media) { media, _ in
                guard let track = media.track else { return Glance(value: "", caption: "Nothing playing", art: .symbol("music.note")) }
                return Glance(value: "", caption: track.title, art: media.artwork.map { .image($0) } ?? .symbol("music.note"))
            })
        case .quickCapture:
            return AnyView(SimpleWidget(source: s.notes) { notes, _ in
                Glance(value: "", caption: notes.notes.first?.text ?? "Write a thought", art: .symbol("square.and.pencil"))
            })
        case .clipboard, .dropShelf, .peerStatus:
            return AnyView(SimpleWidget(source: s.link) { link, _ in
                Glance(value: "", caption: link.devices.isEmpty ? "Pair a computer" : kind.title, art: .symbol(kind.symbol))
            })
        default:
            return AnyView(EmptyView())
        }
    }
}
