import AppKit
import SwiftUI

/// Hosts one widget's SwiftUI content on top of a dark glass background.
///
/// The window is larger than the widget by `margin` on every side. In the feathered style the
/// glass fills the whole window and fades to fully transparent at the window edge, so the widget
/// dissolves into whatever wallpaper is behind it instead of ending in a hard border.
final class GlassHostView: NSView {
    static let margin: CGFloat = 22
    static let cornerRadius: CGFloat = 26

    let hosting: NSHostingView<AnyView>
    private var backgroundViews: [NSView] = []

    init(content: AnyView, contentSize: CGSize) {
        hosting = NSHostingView(rootView: content)
        let m = Self.margin
        super.init(frame: NSRect(x: 0, y: 0, width: contentSize.width + m * 2, height: contentSize.height + m * 2))
        wantsLayer = true
        hosting.sizingOptions = []
        hosting.frame = bounds.insetBy(dx: m, dy: m)
        addSubview(hosting)
        apply(style: Settings.shared.glassStyle, tint: Settings.shared.tint)
    }

    required init?(coder: NSCoder) { fatalError("not used") }

    func apply(style: GlassStyle, tint: Double) {
        backgroundViews.forEach { $0.removeFromSuperview() }
        backgroundViews = []

        var resolved = style
        if style == .liquid, #unavailable(macOS 26) { resolved = .feathered }

        switch resolved {
        case .feathered:
            buildFeathered(tint: tint)
            if hosting.superview !== self {
                hosting.removeFromSuperview()
                hosting.frame = bounds.insetBy(dx: Self.margin, dy: Self.margin)
                addSubview(hosting)
            }
            for v in backgroundViews.reversed() {
                addSubview(v, positioned: .below, relativeTo: hosting)
            }
        case .liquid:
            // Liquid Glass hosts the content inside the glass so text gets the right vibrancy.
            buildLiquid(tint: tint)
        }
    }

    // MARK: Feathered

    private func buildFeathered(tint: Double) {
        let m = Self.margin
        let solid = bounds.insetBy(dx: m + 4, dy: m + 4)
        let mask = Feather.mask(size: bounds.size, solid: solid, radius: Self.cornerRadius - 6)

        let blur = NSVisualEffectView(frame: bounds)
        blur.material = .hudWindow
        blur.blendingMode = .behindWindow
        blur.state = .active
        blur.appearance = NSAppearance(named: .darkAqua)
        blur.maskImage = NSImage(cgImage: mask, size: bounds.size)
        blur.autoresizingMask = [.width, .height]

        let shade = NSView(frame: bounds)
        shade.wantsLayer = true
        shade.layer?.backgroundColor = NSColor.black.withAlphaComponent(tint).cgColor
        let shadeMask = CALayer()
        shadeMask.frame = bounds
        shadeMask.contents = mask
        shade.layer?.mask = shadeMask

        // A faint specular rim, brightest at the top-left like light catching glass.
        let rim = NSView(frame: bounds)
        rim.wantsLayer = true
        let gradient = CAGradientLayer()
        gradient.frame = bounds
        gradient.colors = [NSColor.white.withAlphaComponent(0.22).cgColor, NSColor.white.withAlphaComponent(0.02).cgColor]
        gradient.startPoint = CGPoint(x: 0, y: 1)
        gradient.endPoint = CGPoint(x: 0.8, y: 0)
        let stroke = CAShapeLayer()
        let rimRect = bounds.insetBy(dx: m + 1, dy: m + 1)
        stroke.path = CGPath(roundedRect: rimRect, cornerWidth: Self.cornerRadius - 2, cornerHeight: Self.cornerRadius - 2, transform: nil)
        stroke.fillColor = nil
        stroke.strokeColor = NSColor.black.cgColor
        stroke.lineWidth = 1
        gradient.mask = stroke
        rim.layer?.addSublayer(gradient)

        backgroundViews = [blur, shade, rim]
    }

    // MARK: Liquid Glass

    private func buildLiquid(tint: Double) {
        guard #available(macOS 26, *) else { return }
        let glass = NSGlassEffectView(frame: bounds.insetBy(dx: Self.margin, dy: Self.margin))
        glass.cornerRadius = Self.cornerRadius
        glass.style = .regular
        glass.tintColor = NSColor.black.withAlphaComponent(tint)
        glass.appearance = NSAppearance(named: .darkAqua)
        hosting.removeFromSuperview()
        hosting.frame = glass.bounds
        glass.contentView = hosting
        backgroundViews = [glass]
        addSubview(glass)
    }
}

enum Feather {
    /// White-with-alpha mask: fully opaque inside `solid`, easing to transparent at the image edge.
    /// `gray: true` returns a DeviceGray image (white = opaque) for use with CGContext.clip(to:mask:).
    static func mask(size: CGSize, solid: CGRect, radius: CGFloat, scale: CGFloat = 2, gray: Bool = false) -> CGImage {
        let w = Int(size.width * scale), h = Int(size.height * scale)
        let ctx = CGContext(
            data: nil, width: w, height: h, bitsPerComponent: 8, bytesPerRow: 0,
            space: gray ? CGColorSpaceCreateDeviceGray() : CGColorSpaceCreateDeviceRGB(),
            bitmapInfo: gray ? CGImageAlphaInfo.none.rawValue : CGImageAlphaInfo.premultipliedLast.rawValue
        )!
        ctx.scaleBy(x: scale, y: scale)
        ctx.setBlendMode(.copy)

        let fade = min(solid.minX, solid.minY)
        let steps = max(1, Int(fade * scale))
        for i in 0...steps {
            let t = CGFloat(i) / CGFloat(steps)          // 0 at the outer edge, 1 at the solid rect
            let grow = fade * (1 - t)
            let rect = solid.insetBy(dx: -grow, dy: -grow)
            let r = min(radius + grow, rect.width / 2, rect.height / 2)
            let eased = t * t * (3 - 2 * t)
            let alpha = pow(eased, 1.4)
            ctx.setFillColor(gray ? CGColor(gray: alpha, alpha: 1) : CGColor(red: 1, green: 1, blue: 1, alpha: alpha))
            ctx.addPath(CGPath(roundedRect: rect, cornerWidth: r, cornerHeight: r, transform: nil))
            ctx.fillPath()
        }
        return ctx.makeImage()!
    }
}
