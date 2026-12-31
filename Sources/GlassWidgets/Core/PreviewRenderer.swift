import AppKit
import CoreImage
import ImageIO

/// Debug/marketing helper: draws the widgets over a blurred copy of the current wallpaper
/// without needing them on screen. Used by `GlassWidgets --preview out.png`.
/// The real app uses the system's live blur; this approximates it closely enough to judge layout and contrast.
enum PreviewRenderer {
    static func render(panels: [(NSPanel, GlassHostView)], to url: URL) {
        guard let screen = NSScreen.main else { return }
        let sf = screen.frame
        let scale: CGFloat = 2
        guard let ctx = CGContext(data: nil, width: Int(sf.width * scale), height: Int(sf.height * scale),
                                  bitsPerComponent: 8, bytesPerRow: 0, space: CGColorSpaceCreateDeviceRGB(),
                                  bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return }
        ctx.scaleBy(x: scale, y: scale)
        ctx.setFillColor(.black)
        ctx.fill(CGRect(origin: .zero, size: sf.size))

        if let wpURL = NSWorkspace.shared.desktopImageURL(for: screen),
           let wp = NSImage(contentsOf: wpURL)?.cgImage(forProposedRect: nil, context: nil, hints: nil) {
            let iw = CGFloat(wp.width), ih = CGFloat(wp.height)
            let fill = max(sf.width / iw, sf.height / ih)
            let dw = iw * fill, dh = ih * fill
            ctx.draw(wp, in: CGRect(x: (sf.width - dw) / 2, y: (sf.height - dh) / 2, width: dw, height: dh))
        }
        guard let base = ctx.makeImage() else { return }
        let ci = CIImage(cgImage: base).clampedToExtent()
            .applyingGaussianBlur(sigma: 24 * scale)
            .cropped(to: CGRect(x: 0, y: 0, width: base.width, height: base.height))
        guard let blurred = CIContext().createCGImage(ci, from: ci.extent) else { return }

        var union = CGRect.null
        let m = GlassHostView.margin
        for (panel, host) in panels {
            let f = panel.frame.offsetBy(dx: -sf.minX, dy: -sf.minY)
            union = union.union(f)
            let local = CGRect(origin: .zero, size: f.size)
            let mask = Feather.mask(size: f.size, solid: local.insetBy(dx: m + 4, dy: m + 4),
                                    radius: GlassHostView.cornerRadius - 6, gray: true)
            ctx.saveGState()
            ctx.clip(to: f, mask: mask)
            ctx.draw(blurred, in: CGRect(origin: .zero, size: sf.size))
            ctx.setFillColor(CGColor(gray: 0, alpha: min(0.9, Settings.shared.tint + 0.18)))
            ctx.fill(f)
            ctx.restoreGState()

            let hv = host.hosting
            if let rep = hv.bitmapImageRepForCachingDisplay(in: hv.bounds) {
                hv.cacheDisplay(in: hv.bounds, to: rep)
                if let img = rep.cgImage {
                    ctx.draw(img, in: CGRect(x: f.minX + m, y: f.minY + m, width: hv.bounds.width, height: hv.bounds.height))
                }
            }
        }
        guard let full = ctx.makeImage(), !union.isNull else { return }
        let crop = union.insetBy(dx: -40, dy: -40).intersection(CGRect(origin: .zero, size: sf.size))
        let px = CGRect(x: crop.minX * scale, y: (sf.height - crop.maxY) * scale, width: crop.width * scale, height: crop.height * scale)
        guard let out = full.cropping(to: px),
              let dest = CGImageDestinationCreateWithURL(url as CFURL, "public.png" as CFString, 1, nil) else { return }
        CGImageDestinationAddImage(dest, out, nil)
        CGImageDestinationFinalize(dest)
    }
}
