#!/usr/bin/env swift
// Draws the app icon (a dark glass squircle holding a 2x2 grid of glass tiles) and builds
// Resources/AppIcon.icns. Run from the project root: `swift scripts/make-icon.swift`.
import AppKit

let root = URL(fileURLWithPath: FileManager.default.currentDirectoryPath)
let iconset = FileManager.default.temporaryDirectory.appendingPathComponent("AppIcon.iconset", isDirectory: true)
let output = root.appendingPathComponent("Resources/AppIcon.icns")

func color(_ r: CGFloat, _ g: CGFloat, _ b: CGFloat, _ a: CGFloat = 1) -> CGColor {
    CGColor(srgbRed: r, green: g, blue: b, alpha: a)
}

/// A superellipse ("squircle") like Apple's icon shape: corners that ease into the sides.
func squircle(_ rect: CGRect, exponent n: CGFloat = 5) -> CGPath {
    let path = CGMutablePath()
    let a = rect.width / 2, b = rect.height / 2
    let steps = 720
    for i in 0...steps {
        let t = CGFloat(i) / CGFloat(steps) * 2 * .pi
        let c = cos(t), s = sin(t)
        let x = a * pow(abs(c), 2 / n) * (c < 0 ? -1 : 1)
        let y = b * pow(abs(s), 2 / n) * (s < 0 ? -1 : 1)
        let p = CGPoint(x: rect.midX + x, y: rect.midY + y)
        if i == 0 { path.move(to: p) } else { path.addLine(to: p) }
    }
    path.closeSubpath()
    return path
}

func linear(_ ctx: CGContext, _ colors: [CGColor], from: CGPoint, to: CGPoint) {
    let g = CGGradient(colorsSpace: CGColorSpace(name: CGColorSpace.sRGB), colors: colors as CFArray, locations: nil)!
    ctx.drawLinearGradient(g, start: from, end: to, options: [.drawsBeforeStartLocation, .drawsAfterEndLocation])
}

func radial(_ ctx: CGContext, _ inner: CGColor, at center: CGPoint, radius: CGFloat) {
    let clear = inner.copy(alpha: 0)!
    let g = CGGradient(colorsSpace: CGColorSpace(name: CGColorSpace.sRGB), colors: [inner, clear] as CFArray, locations: [0, 1])!
    ctx.drawRadialGradient(g, startCenter: center, startRadius: 0, endCenter: center, endRadius: radius, options: [])
}

/// Draws the icon on a 1024-point canvas (y up).
func draw(_ ctx: CGContext) {
    let body = CGRect(x: 100, y: 100, width: 824, height: 824)
    let shape = squircle(body)

    // Drop shadow under the body, as macOS icons have.
    ctx.saveGState()
    ctx.setShadow(offset: CGSize(width: 0, height: -12), blur: 28, color: color(0, 0, 0, 0.45))
    ctx.addPath(shape)
    ctx.setFillColor(color(0.05, 0.05, 0.07))
    ctx.fillPath()
    ctx.restoreGState()

    // Body: deep graphite, with soft colour behind the glass like a wallpaper showing through.
    ctx.saveGState()
    ctx.addPath(shape)
    ctx.clip()
    linear(ctx, [color(0.17, 0.18, 0.23), color(0.04, 0.045, 0.06)], from: CGPoint(x: 512, y: 924), to: CGPoint(x: 512, y: 100))
    radial(ctx, color(0.30, 0.55, 1.0, 0.55), at: CGPoint(x: 330, y: 700), radius: 420)
    radial(ctx, color(0.75, 0.40, 1.0, 0.42), at: CGPoint(x: 720, y: 330), radius: 420)
    radial(ctx, color(0.25, 0.95, 0.85, 0.22), at: CGPoint(x: 760, y: 760), radius: 300)
    // Dim it back down so the glass reads as dark glass.
    ctx.setFillColor(color(0, 0, 0, 0.28))
    ctx.fill(body)

    // 2x2 glass tiles.
    let tile: CGFloat = 250, gap: CGFloat = 44
    let originX = 512 - tile - gap / 2, originY = 512 - tile - gap / 2
    for row in 0..<2 {
        for col in 0..<2 {
            let r = CGRect(x: originX + CGFloat(col) * (tile + gap), y: originY + CGFloat(row) * (tile + gap), width: tile, height: tile)
            let p = squircle(r, exponent: 4.2)
            // Soft shadow lifts each tile off the body.
            ctx.saveGState()
            ctx.setShadow(offset: CGSize(width: 0, height: -10), blur: 30, color: color(0, 0, 0, 0.45))
            ctx.addPath(p)
            ctx.setFillColor(color(1, 1, 1, 0.08))
            ctx.fillPath()
            ctx.restoreGState()
            // Frosted fill, brighter at the top.
            ctx.saveGState()
            ctx.addPath(p)
            ctx.clip()
            let bright: CGFloat = (row == 1 && col == 0) ? 0.30 : 0.16
            linear(ctx, [color(1, 1, 1, bright), color(1, 1, 1, 0.05)], from: CGPoint(x: r.minX, y: r.maxY), to: CGPoint(x: r.maxX, y: r.minY))
            ctx.restoreGState()
            // Specular rim, strongest top-left.
            ctx.saveGState()
            ctx.addPath(p)
            ctx.setLineWidth(5)
            ctx.replacePathWithStrokedPath()
            ctx.clip()
            linear(ctx, [color(1, 1, 1, 0.75), color(1, 1, 1, 0.06)], from: CGPoint(x: r.minX, y: r.maxY), to: CGPoint(x: r.midX + 40, y: r.minY))
            ctx.restoreGState()
        }
    }
    ctx.restoreGState()

    // Rim on the body.
    ctx.saveGState()
    ctx.addPath(squircle(body.insetBy(dx: 2, dy: 2)))
    ctx.setLineWidth(4)
    ctx.replacePathWithStrokedPath()
    ctx.clip()
    linear(ctx, [color(1, 1, 1, 0.42), color(1, 1, 1, 0.03)], from: CGPoint(x: 200, y: 924), to: CGPoint(x: 700, y: 100))
    ctx.restoreGState()
}

func png(pixels: Int) -> Data {
    let ctx = CGContext(data: nil, width: pixels, height: pixels, bitsPerComponent: 8, bytesPerRow: 0,
                        space: CGColorSpace(name: CGColorSpace.sRGB)!, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)!
    ctx.interpolationQuality = .high
    ctx.scaleBy(x: CGFloat(pixels) / 1024, y: CGFloat(pixels) / 1024)
    draw(ctx)
    let rep = NSBitmapImageRep(cgImage: ctx.makeImage()!)
    return rep.representation(using: .png, properties: [:])!
}

try? FileManager.default.removeItem(at: iconset)
try FileManager.default.createDirectory(at: iconset, withIntermediateDirectories: true)
for base in [16, 32, 128, 256, 512] {
    try png(pixels: base).write(to: iconset.appendingPathComponent("icon_\(base)x\(base).png"))
    try png(pixels: base * 2).write(to: iconset.appendingPathComponent("icon_\(base)x\(base)@2x.png"))
}

let p = Process()
p.executableURL = URL(fileURLWithPath: "/usr/bin/iconutil")
p.arguments = ["-c", "icns", iconset.path, "-o", output.path]
try p.run()
p.waitUntilExit()
guard p.terminationStatus == 0 else { fatalError("iconutil failed") }
try? FileManager.default.removeItem(at: iconset)
print("Wrote \(output.path)")
