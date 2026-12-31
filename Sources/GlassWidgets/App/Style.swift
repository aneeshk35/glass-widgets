import AppKit
import CoreImage
import ImageIO
import SwiftUI

// Shared look for the app window: dark glass cards over a dim wash of the user's wallpaper,
// so the window feels like it belongs with the widgets.

enum UI {
    static let pageMaxWidth: CGFloat = 900
    static let cardRadius: CGFloat = 16
    static let cardFill = Color.white.opacity(0.055)
    static let hairline = Color.white.opacity(0.09)
    static let good = Color(red: 0.42, green: 0.85, blue: 0.56)
    static let warn = Color(red: 1.0, green: 0.72, blue: 0.32)
}

// MARK: Wallpaper

/// The current wallpaper, downscaled and pre-blurred once so previews cost nothing per frame.
/// Loaded when the app window opens and dropped when it closes.
final class Wallpaper: ObservableObject {
    static let shared = Wallpaper()

    /// Lightly softened, for the "desktop" behind widget previews.
    @Published private(set) var scene: NSImage?
    /// Blurred like the system blur behind a widget.
    @Published private(set) var frost: NSImage?
    /// Very blurred, for the window background.
    @Published private(set) var wash: NSImage?
    private var loaded: URL?

    /// The main screen's size in points; previews show the wallpaper at the widgets' scale.
    var screenSize: CGSize { NSScreen.main?.frame.size ?? CGSize(width: 1512, height: 982) }

    func load() {
        guard let screen = NSScreen.main, let url = NSWorkspace.shared.desktopImageURL(for: screen) else { return }
        if url == loaded { return }
        loaded = url
        let screenWidth = screen.frame.width
        DispatchQueue.global(qos: .userInitiated).async {
            let images = Self.render(url: url, screenWidth: screenWidth)
            DispatchQueue.main.async {
                guard self.loaded == url else { return }
                self.scene = images.scene
                self.frost = images.frost
                self.wash = images.wash
            }
        }
    }

    func unload() {
        loaded = nil
        scene = nil; frost = nil; wash = nil
    }

    private static func render(url: URL, screenWidth: CGFloat) -> (scene: NSImage?, frost: NSImage?, wash: NSImage?) {
        guard let source = CGImageSourceCreateWithURL(url as CFURL, nil) else { return (nil, nil, nil) }
        func thumbnail(_ px: Int) -> CGImage? {
            CGImageSourceCreateThumbnailAtIndex(source, 0, [
                kCGImageSourceCreateThumbnailFromImageAlways: true,
                kCGImageSourceCreateThumbnailWithTransform: true,
                kCGImageSourceThumbnailMaxPixelSize: px,
            ] as CFDictionary)
        }
        let ctx = CIContext(options: [.cacheIntermediates: false])
        func blurred(_ image: CGImage?, pointsSigma: CGFloat) -> NSImage? {
            guard let image else { return nil }
            // Blur in screen points, so it matches the real widgets whatever the image size.
            let sigma = pointsSigma * CGFloat(image.width) / max(screenWidth, 1)
            let extent = CGRect(x: 0, y: 0, width: image.width, height: image.height)
            let ci = CIImage(cgImage: image).clampedToExtent().applyingGaussianBlur(sigma: sigma).cropped(to: extent)
            guard let out = ctx.createCGImage(ci, from: extent) else { return nil }
            return NSImage(cgImage: out, size: NSSize(width: out.width, height: out.height))
        }
        let scene = thumbnail(1800)
        return (
            blurred(scene, pointsSigma: 1.5),
            blurred(thumbnail(900), pointsSigma: 24),
            blurred(thumbnail(360), pointsSigma: 70)
        )
    }
}

/// A stretch of "desktop": the wallpaper shown at the widgets' scale, looking at the part at
/// `focus` (0...1 each way). Glass previews inside it line their blur up with it.
struct DesktopSurface<Content: View>: View {
    var scale: CGFloat
    var focus = CGPoint(x: 0.5, y: 0.5)
    @ViewBuilder var content: Content
    @ObservedObject private var wallpaper = Wallpaper.shared

    var body: some View {
        GeometryReader { geo in
            let surface = DesktopGeometry(size: geo.size, scale: scale, focus: focus)
            ZStack {
                DesktopImage(image: wallpaper.scene, rect: surface.imageRect)
                content.environment(\.desktopGeometry, surface)
            }
            .frame(width: geo.size.width, height: geo.size.height)
            .coordinateSpace(name: DesktopGeometry.space)
        }
        .clipped()
    }
}

struct DesktopGeometry {
    static let space = "desktop"
    var size: CGSize
    var scale: CGFloat
    var focus: CGPoint

    /// Where the whole wallpaper sits, in the surface's coordinates.
    var imageRect: CGRect {
        let screen = Wallpaper.shared.screenSize
        let w = max(screen.width * scale, size.width), h = max(screen.height * scale, size.height)
        return CGRect(x: (size.width - w) * focus.x, y: (size.height - h) * focus.y, width: w, height: h)
    }
}

private struct DesktopGeometryKey: EnvironmentKey {
    static let defaultValue: DesktopGeometry? = nil
}

extension EnvironmentValues {
    var desktopGeometry: DesktopGeometry? {
        get { self[DesktopGeometryKey.self] }
        set { self[DesktopGeometryKey.self] = newValue }
    }
}

/// The wallpaper drawn at `rect` (in this view's coordinates), clipped to the view.
struct DesktopImage: View {
    var image: NSImage?
    var rect: CGRect

    var body: some View {
        Group {
            if let image {
                Image(nsImage: image).resizable().interpolation(.medium).aspectRatio(contentMode: .fill)
            } else {
                LinearGradient(colors: [Color(red: 0.17, green: 0.19, blue: 0.32), Color(red: 0.05, green: 0.06, blue: 0.10)],
                               startPoint: .topLeading, endPoint: .bottomTrailing)
            }
        }
        .frame(width: rect.width, height: rect.height)
        .clipped()
        .position(x: rect.midX, y: rect.midY)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .clipped()
        .accessibilityHidden(true)
    }
}

/// Window background: the wallpaper's colours, heavily blurred and dimmed.
struct Backdrop: View {
    @ObservedObject private var wallpaper = Wallpaper.shared

    var body: some View {
        ZStack {
            Color(red: 0.07, green: 0.07, blue: 0.085)
            if let wash = wallpaper.wash {
                Image(nsImage: wash).resizable().aspectRatio(contentMode: .fill)
                    .opacity(0.55)
                    .transition(.opacity)
            }
            LinearGradient(colors: [Color.black.opacity(0.45), Color.black.opacity(0.72)], startPoint: .top, endPoint: .bottom)
        }
        .animation(.easeOut(duration: 0.4), value: wallpaper.wash != nil)
        .ignoresSafeArea()
        .accessibilityHidden(true)
    }
}

// MARK: Page structure

struct Page<Content: View>: View {
    let title: String
    var subtitle: String?
    @ViewBuilder var content: Content
    var accessory: AnyView?
    /// Builds children only as they scroll into view (for pages of live previews).
    var lazy = false

    init(_ title: String, subtitle: String? = nil, accessory: AnyView? = nil, lazy: Bool = false, @ViewBuilder content: () -> Content) {
        self.title = title
        self.subtitle = subtitle
        self.accessory = accessory
        self.lazy = lazy
        self.content = content()
    }

    var body: some View {
        ScrollView {
            stack {
                HStack(alignment: .bottom) {
                    VStack(alignment: .leading, spacing: 5) {
                        Text(title).font(.system(size: 26, weight: .bold))
                        if let subtitle {
                            Text(subtitle).font(.system(size: 13)).foregroundStyle(.secondary)
                                .fixedSize(horizontal: false, vertical: true)
                        }
                    }
                    Spacer(minLength: 16)
                    accessory
                }
                content
            }
            .padding(.horizontal, 32)
            .padding(.top, 34)
            .padding(.bottom, 32)
            .frame(maxWidth: UI.pageMaxWidth, alignment: .leading)
            .frame(maxWidth: .infinity)
        }
        .scrollContentBackground(.hidden)
    }

    @ViewBuilder private func stack<C: View>(@ViewBuilder _ c: () -> C) -> some View {
        if lazy {
            LazyVStack(alignment: .leading, spacing: 26) { c() }
        } else {
            VStack(alignment: .leading, spacing: 26) { c() }
        }
    }
}

struct SectionTitle: View {
    let text: String
    init(_ text: String) { self.text = text }
    var body: some View {
        Text(text)
            .font(.system(size: 12, weight: .semibold))
            .foregroundStyle(.secondary)
            .textCase(.uppercase)
            .tracking(0.6)
            .padding(.leading, 2)
    }
}

/// A rounded pane of dark glass with a faint specular rim, like the widgets.
struct GlassCard<Content: View>: View {
    var padding: CGFloat = 18
    var highlighted = false
    @ViewBuilder var content: Content

    var body: some View {
        content
            .padding(padding)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(GlassCardBackground(highlighted: highlighted))
    }
}

struct GlassCardBackground: View {
    var highlighted = false
    var radius: CGFloat = UI.cardRadius

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: radius, style: .continuous)
        shape.fill(Color.white.opacity(highlighted ? 0.075 : 0.05))
            .overlay(
                shape.strokeBorder(
                    LinearGradient(colors: [Color.white.opacity(highlighted ? 0.24 : 0.15), Color.white.opacity(0.04)],
                                   startPoint: .top, endPoint: .bottom),
                    lineWidth: 1
                )
            )
            .shadow(color: .black.opacity(0.25), radius: 14, y: 6)
    }
}

/// A row inside a card: symbol tile, title and detail on the left, controls on the right.
struct SettingRow<Trailing: View>: View {
    let symbol: String
    let title: String
    var detail: String?
    var tint: Color = .white
    @ViewBuilder var trailing: Trailing

    var body: some View {
        HStack(alignment: .center, spacing: 14) {
            SymbolTile(symbol: symbol, tint: tint)
            VStack(alignment: .leading, spacing: 3) {
                Text(title).font(.system(size: 13, weight: .semibold))
                if let detail {
                    Text(detail).font(.system(size: 12)).foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            Spacer(minLength: 12)
            trailing
        }
    }
}

struct SymbolTile: View {
    let symbol: String
    var tint: Color = .white
    var size: CGFloat = 34

    var body: some View {
        Image(systemName: symbol)
            .font(.system(size: size * 0.45, weight: .medium))
            .foregroundStyle(tint)
            .frame(width: size, height: size)
            .background(
                RoundedRectangle(cornerRadius: size * 0.28, style: .continuous)
                    .fill(LinearGradient(colors: [tint.opacity(0.26), tint.opacity(0.12)], startPoint: .top, endPoint: .bottom))
            )
            .overlay(
                RoundedRectangle(cornerRadius: size * 0.28, style: .continuous)
                    .strokeBorder(Color.white.opacity(0.12), lineWidth: 0.5)
            )
    }
}

struct StatusPill: View {
    enum Tone { case good, warn, neutral }
    let text: String
    var tone: Tone = .neutral

    var body: some View {
        HStack(spacing: 5) {
            Circle().fill(color).frame(width: 6, height: 6)
            Text(text).font(.system(size: 11, weight: .medium))
        }
        .padding(.horizontal, 9)
        .padding(.vertical, 4)
        .background(Capsule().fill(color.opacity(0.14)))
        .foregroundStyle(tone == .neutral ? Color.secondary : color)
        .fixedSize()
    }

    private var color: Color {
        switch tone {
        case .good: return UI.good
        case .warn: return UI.warn
        case .neutral: return .white.opacity(0.6)
        }
    }
}

/// Small explanatory line with a symbol, used for privacy and tips.
struct NoteLine: View {
    let symbol: String
    let text: String
    init(_ symbol: String, _ text: String) { self.symbol = symbol; self.text = text }

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 8) {
            Image(systemName: symbol).font(.system(size: 11, weight: .semibold)).foregroundStyle(.secondary)
                .frame(width: 14)
            Text(text).font(.system(size: 12)).foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
        }
    }
}

/// Lays children out in rows, wrapping when a row is full.
struct FlowLayout: Layout {
    var spacing: CGFloat = 6

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let rows = arrange(width: proposal.width ?? .infinity, subviews: subviews)
        let width = rows.map(\.width).max() ?? 0
        let height = rows.map(\.height).reduce(0, +) + spacing * CGFloat(max(rows.count - 1, 0))
        return CGSize(width: proposal.width ?? width, height: height)
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        var y = bounds.minY
        for row in arrange(width: bounds.width, subviews: subviews) {
            var x = bounds.minX
            for i in row.items {
                let size = subviews[i].sizeThatFits(.unspecified)
                subviews[i].place(at: CGPoint(x: x, y: y), proposal: ProposedViewSize(size))
                x += size.width + spacing
            }
            y += row.height + spacing
        }
    }

    private func arrange(width: CGFloat, subviews: Subviews) -> [(items: [Int], width: CGFloat, height: CGFloat)] {
        var rows: [(items: [Int], width: CGFloat, height: CGFloat)] = []
        var current: (items: [Int], width: CGFloat, height: CGFloat) = ([], 0, 0)
        for i in subviews.indices {
            let size = subviews[i].sizeThatFits(.unspecified)
            let needed = current.items.isEmpty ? size.width : current.width + spacing + size.width
            if needed > width, !current.items.isEmpty {
                rows.append(current)
                current = ([i], size.width, size.height)
            } else {
                current = (current.items + [i], needed, max(current.height, size.height))
            }
        }
        if !current.items.isEmpty { rows.append(current) }
        return rows
    }
}

// MARK: Live status

/// Accessibility permission, polled once a second while anything in the app window shows it.
/// macOS posts no notification when it changes.
final class AccessWatcher: ObservableObject {
    static let shared = AccessWatcher()
    @Published private(set) var granted = AccessibilityAccess.isGranted
    private var timer: Timer?
    private var users = 0

    func retain() {
        users += 1
        check()
        guard timer == nil else { return }
        let t = Timer(timeInterval: 1, repeats: true) { [weak self] _ in self?.check() }
        t.tolerance = 0.3
        RunLoop.main.add(t, forMode: .common)
        timer = t
    }

    func release() {
        users = max(0, users - 1)
        if users == 0 { timer?.invalidate(); timer = nil }
    }

    /// The window closed; whatever didn't get its onDisappear stops here.
    func stopAll() {
        users = 0
        timer?.invalidate()
        timer = nil
    }

    func check() {
        let now = AccessibilityAccess.isGranted
        if now != granted { granted = now }
    }
}

extension View {
    /// Keeps `AccessWatcher` polling while this view is on screen.
    func watchesAccessibility() -> some View {
        onAppear { AccessWatcher.shared.retain() }
            .onDisappear { AccessWatcher.shared.release() }
    }
}
