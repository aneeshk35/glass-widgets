import AppKit
import SwiftUI

struct FanWidget: View {
    @ObservedObject private var sys = Services.shared.system

    var body: some View {
        VStack(spacing: 8) {
            HStack { WidgetLabel("Fan", "fan"); Spacer() }
            FanBlades(rpm: sys.fanRPM ?? 0)
                .frame(width: 78, height: 78)
            readout
        }
        .frame(maxWidth: .infinity)
    }

    @ViewBuilder private var readout: some View {
        HStack(alignment: .firstTextBaseline, spacing: 4) {
            if !sys.hasFan {
                Text("Fanless").font(G.number(14))
            } else if let rpm = sys.fanRPM, rpm >= 50 {
                Text(Int(rpm).formatted()).font(G.number(15))
                Text("RPM").font(G.caption).foregroundStyle(G.secondary)
            } else {
                Text("Idle").font(G.number(14))
                Text("0 RPM").font(G.caption).foregroundStyle(G.secondary)
            }
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 4)
        .background(RoundedRectangle(cornerRadius: 8, style: .continuous).fill(G.chip))
    }
}

/// Fan blades drawn with Core Animation so spinning costs almost no CPU.
/// One real revolution per second at 600 RPM would alias into a strobe, so the
/// on-screen speed is scaled down while staying proportional to the real RPM.
struct FanBlades: NSViewRepresentable {
    var rpm: Double
    func makeNSView(context: Context) -> FanView { FanView() }
    func updateNSView(_ view: FanView, context: Context) { view.setRPM(rpm) }
}

final class FanView: NSView {
    private let ring = CAShapeLayer()
    private let rotor = CALayer()
    private let blades = CAShapeLayer()
    private let hub = CAShapeLayer()
    private var currentSpeed: Float = 0

    override init(frame: NSRect) {
        super.init(frame: frame)
        wantsLayer = true
        layer?.addSublayer(ring)
        layer?.addSublayer(rotor)
        rotor.addSublayer(blades)
        layer?.addSublayer(hub)

        ring.fillColor = nil
        ring.strokeColor = NSColor.white.withAlphaComponent(0.22).cgColor
        ring.lineWidth = 1.5
        blades.fillColor = NSColor.white.withAlphaComponent(0.9).cgColor
        hub.fillColor = NSColor.black.withAlphaComponent(0.85).cgColor
        hub.strokeColor = NSColor.white.withAlphaComponent(0.5).cgColor
        hub.lineWidth = 1

        let spin = CABasicAnimation(keyPath: "transform.rotation.z")
        spin.fromValue = 0
        spin.toValue = -2 * Double.pi
        spin.duration = 1
        spin.repeatCount = .infinity
        spin.isRemovedOnCompletion = false
        rotor.speed = 0
        rotor.add(spin, forKey: "spin")
    }

    required init?(coder: NSCoder) { fatalError("not used") }

    override func layout() {
        super.layout()
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        let b = bounds
        let r = min(b.width, b.height) / 2
        let c = CGPoint(x: b.midX, y: b.midY)
        ring.frame = b
        hub.frame = b
        ring.path = CGPath(ellipseIn: CGRect(x: c.x - r + 1, y: c.y - r + 1, width: 2 * r - 2, height: 2 * r - 2), transform: nil)
        hub.path = CGPath(ellipseIn: CGRect(x: c.x - r * 0.16, y: c.y - r * 0.16, width: r * 0.32, height: r * 0.32), transform: nil)

        // Rotate around the centre, so the rotor layer must keep its anchor at the centre.
        rotor.bounds = b
        rotor.position = c
        blades.frame = b
        let path = CGMutablePath()
        let s = r / 44
        for i in 0..<5 {
            let t = CGAffineTransform(translationX: c.x, y: c.y)
                .rotated(by: CGFloat(i) * 2 * .pi / 5)
                .scaledBy(x: s, y: s)
            path.move(to: CGPoint(x: 0, y: 7), transform: t)
            path.addCurve(to: CGPoint(x: 31, y: 21), control1: CGPoint(x: 9, y: 30), control2: CGPoint(x: 27, y: 33), transform: t)
            path.addCurve(to: CGPoint(x: 0, y: 0), control1: CGPoint(x: 25, y: 14), control2: CGPoint(x: 12, y: 7), transform: t)
            path.closeSubpath()
        }
        blades.path = path
        CATransaction.commit()
    }

    func setRPM(_ rpm: Double) {
        var revsPerSecond = Float(rpm / 700)
        if NSWorkspace.shared.accessibilityDisplayShouldReduceMotion { revsPerSecond /= 4 }
        guard abs(revsPerSecond - currentSpeed) > 0.01 else { return }
        currentSpeed = revsPerSecond
        // Change speed without the blades jumping: freeze the current angle, then resume at the new rate.
        let now = CACurrentMediaTime()
        let local = rotor.convertTime(now, from: nil)
        rotor.timeOffset = local
        rotor.beginTime = now
        rotor.speed = revsPerSecond
    }
}
