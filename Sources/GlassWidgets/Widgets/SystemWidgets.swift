import SwiftUI

struct VitalsWidget: View {
    @ObservedObject private var sys = Services.shared.system

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetLabel("Vitals", "cpu")
            Spacer(minLength: 8)
            VStack(spacing: 10) {
                row("CPU", sys.cpu, Format.percent(sys.cpu))
                row("GPU", sys.gpu ?? 0, sys.gpu.map(Format.percent) ?? "–")
                let mem = Double(sys.memoryUsed) / Double(max(sys.memoryTotal, 1))
                row("RAM", mem, String(format: "%.1fG", Double(sys.memoryUsed) / 1_073_741_824))
                if let t = sys.temperature {
                    row("Temp", (t - 30) / 70, "\(Int(t.rounded()))°")
                }
            }
        }
    }

    private func row(_ name: String, _ value: Double, _ text: String) -> some View {
        HStack(spacing: 8) {
            Text(name).font(G.caption).foregroundStyle(G.secondary).frame(width: 30, alignment: .leading)
            MeterBar(value: value)
            Text(text).font(G.number(11, weight: .medium)).frame(width: 36, alignment: .trailing)
        }
    }
}

struct NetworkWidget: View {
    @ObservedObject private var sys = Services.shared.system

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            WidgetLabel("Network", "wifi")
            speed("arrow.down", sys.netDown, size: 22).foregroundStyle(G.primary).padding(.top, 2)
            speed("arrow.up", sys.netUp, size: 13).foregroundStyle(G.secondary)
            Spacer(minLength: 4)
            Sparkline(history: sys.netHistory)
                .frame(height: 42)
        }
    }

    private func speed(_ symbol: String, _ bytes: Double, size: CGFloat) -> some View {
        let (value, unit) = Format.bits(perSecond: bytes)
        return HStack(alignment: .firstTextBaseline, spacing: 3) {
            Image(systemName: symbol).font(.system(size: size * 0.5, weight: .bold))
            Text(value).font(G.number(size))
            Text(unit).font(G.caption).foregroundStyle(G.secondary)
        }
        .lineLimit(1)
        .fixedSize()
    }
}

struct Sparkline: View {
    var history: [(down: Double, up: Double)]

    var body: some View {
        Canvas { ctx, size in
            let peak = max(history.map { max($0.down, $0.up) }.max() ?? 1, 64_000)
            func line(_ values: [Double]) -> Path {
                var p = Path()
                guard values.count > 1 else { return p }
                let step = size.width / CGFloat(values.count - 1)
                for (i, v) in values.enumerated() {
                    let pt = CGPoint(x: CGFloat(i) * step, y: size.height - CGFloat(v / peak) * (size.height - 3) - 1.5)
                    i == 0 ? p.move(to: pt) : p.addLine(to: pt)
                }
                return p
            }
            let down = line(history.map(\.down))
            var fill = down
            fill.addLine(to: CGPoint(x: size.width, y: size.height))
            fill.addLine(to: CGPoint(x: 0, y: size.height))
            fill.closeSubpath()
            ctx.fill(fill, with: .linearGradient(Gradient(colors: [.white.opacity(0.22), .white.opacity(0)]),
                                                 startPoint: .zero, endPoint: CGPoint(x: 0, y: size.height)))
            ctx.stroke(line(history.map(\.up)), with: .color(.white.opacity(0.35)), lineWidth: 1.2)
            ctx.stroke(down, with: .color(.white.opacity(0.9)), style: StrokeStyle(lineWidth: 1.5, lineJoin: .round))
        }
    }
}

struct BatteriesWidget: View {
    @ObservedObject private var sys = Services.shared.system
    @ObservedObject private var bt = Services.shared.bluetooth

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetLabel("Batteries", "battery.75percent")
            Spacer(minLength: 8)
            VStack(spacing: 9) {
                if let b = sys.battery {
                    row(symbol: "laptopcomputer", level: b.level, charging: b.charging || b.pluggedIn)
                }
                ForEach(bt.devices.prefix(sys.battery == nil ? 4 : 3)) { d in
                    row(symbol: d.symbol, level: d.level, charging: false)
                }
                if sys.battery == nil && bt.devices.isEmpty {
                    EmptyHint(text: "No batteries connected")
                }
            }
            Spacer(minLength: 0)
        }
    }

    private func row(symbol: String, level: Double, charging: Bool) -> some View {
        HStack(spacing: 8) {
            Image(systemName: symbol)
                .font(.system(size: 12))
                .frame(width: 20)
            MeterBar(value: level)
            HStack(spacing: 2) {
                if charging { Image(systemName: "bolt.fill").font(.system(size: 8)) }
                Text(Format.percent(level)).font(G.number(11, weight: .medium))
            }
            .frame(width: 42, alignment: .trailing)
        }
    }
}
