import AppKit
import SwiftUI
import UniformTypeIdentifiers

/// Shown by the cross-device widgets until something is paired.
private struct PairPrompt: View {
    var text: String
    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            EmptyHint(text: text)
            Button { MainWindowController.shared.show(.devices) } label: {
                Text("Pair a device").font(G.bodyStrong)
                    .padding(.horizontal, 12).padding(.vertical, 5)
                    .background(Capsule().fill(Color.white.opacity(0.9)))
                    .foregroundStyle(Color.black)
            }
            .buttonStyle(.plain)
        }
    }
}

private struct DeviceChip: View {
    var name: String
    var os: String
    var online: Bool
    var body: some View {
        HStack(spacing: 5) {
            Circle().fill(online ? Color.white : G.tertiary).frame(width: 5, height: 5)
            Image(systemName: os == "windows" ? "pc" : "laptopcomputer").font(.system(size: 9))
            Text(name).lineLimit(1)
        }
        .font(G.caption)
        .foregroundStyle(online ? G.primary : G.secondary)
        .padding(.horizontal, 8).padding(.vertical, 3)
        .background(Capsule().fill(G.chip))
    }
}

// MARK: - Clipboard bridge

struct ClipboardBridgeWidget: View {
    @ObservedObject private var link = Services.shared.link
    @State private var flash: String?
    @State private var copiedId: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 6) {
                WidgetLabel("Clipboard bridge", "arrow.left.arrow.right")
                Spacer(minLength: 4)
                ForEach(link.devices.prefix(2)) { d in
                    DeviceChip(name: d.name, os: d.os, online: link.online.contains(d.id))
                }
            }
            if link.devices.isEmpty {
                PairPrompt(text: "Paste on this Mac, copy on your other computer, and the other way round.")
            } else {
                HStack(alignment: .top, spacing: 12) {
                    sendButton
                    received
                }
            }
        }
    }

    private var sendButton: some View {
        Button(action: send) {
            VStack(spacing: 6) {
                Image(systemName: flash == nil ? "doc.on.clipboard" : "checkmark")
                    .font(.system(size: 20, weight: .medium))
                Text(flash ?? "Send clipboard")
                    .font(G.caption)
                    .multilineTextAlignment(.center)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .frame(width: 92, height: 96)
            .background(
                RoundedRectangle(cornerRadius: 14, style: .continuous)
                    .strokeBorder(style: StrokeStyle(lineWidth: 1, dash: [4, 3]))
                    .foregroundStyle(Color.white.opacity(0.35))
            )
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .disabled(link.online.isEmpty)
        .opacity(link.online.isEmpty ? 0.5 : 1)
        .help(link.online.isEmpty ? "Your other computer is offline" : "Sends what you last copied on this Mac")
    }

    @ViewBuilder private var received: some View {
        if let item = link.clips.first(where: \.incoming) {
            VStack(alignment: .leading, spacing: 6) {
                Group {
                    if let png = item.png, let image = NSImage(data: png) {
                        Image(nsImage: image).resizable().aspectRatio(contentMode: .fit)
                            .frame(maxWidth: .infinity, maxHeight: 62, alignment: .leading)
                            .clipShape(RoundedRectangle(cornerRadius: 6))
                    } else {
                        Text(item.text ?? "")
                            .font(G.body)
                            .lineLimit(4)
                            .frame(maxWidth: .infinity, alignment: .topLeading)
                    }
                }
                .frame(height: 62, alignment: .topLeading)
                Spacer(minLength: 0)
                HStack(spacing: 6) {
                    Text("From \(item.device) · \(Self.ago(item.at))").font(G.caption).foregroundStyle(G.tertiary).lineLimit(1)
                    Spacer(minLength: 4)
                    Button {
                        link.copyToClipboard(item)
                        copiedId = item.id
                        DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { if copiedId == item.id { copiedId = nil } }
                    } label: {
                        Text(copiedId == item.id ? "Copied" : "Copy").font(G.bodyStrong)
                            .padding(.horizontal, 10).padding(.vertical, 3)
                            .background(Capsule().fill(Color.white.opacity(0.9)))
                            .foregroundStyle(Color.black)
                    }
                    .buttonStyle(.plain)
                }
            }
            .padding(10)
            .frame(maxWidth: .infinity, maxHeight: 96)
            .background(RoundedRectangle(cornerRadius: 14, style: .continuous).fill(G.chip))
        } else {
            VStack(alignment: .leading, spacing: 4) {
                Text("Nothing received yet").font(G.bodyStrong).foregroundStyle(G.secondary)
                EmptyHint(text: "Things you send from your other computer appear here, ready to copy.")
            }
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    private func send() {
        switch link.sendClipboard() {
        case .success: show("Sent")
        case .failure(.concealed): show("Passwords aren't sent")
        case .failure(.nothing): show("Clipboard is empty")
        case .failure(.tooLarge): show("Too large (8 MB max)")
        case .failure(.noDevice): show("Other computer is offline")
        }
    }

    private func show(_ message: String) {
        flash = message
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.6) { if flash == message { flash = nil } }
    }

    static func ago(_ date: Date) -> String {
        let s = Int(Date().timeIntervalSince(date))
        if s < 60 { return "just now" }
        if s < 3600 { return "\(s / 60)m ago" }
        return "\(s / 3600)h ago"
    }
}

// MARK: - Drop shelf

struct DropShelfWidget: View {
    @ObservedObject private var link = Services.shared.link
    @State private var targeted = false

    private var target: PairedDevice? {
        link.devices.first { link.online.contains($0.id) } ?? link.devices.first
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            WidgetLabel("Drop shelf", "tray.and.arrow.up")
            if let device = target {
                dropZone(device)
                status
            } else {
                PairPrompt(text: "Drop files here to send them to your other computer.")
            }
        }
        .onDrop(of: [.fileURL], isTargeted: $targeted) { providers in
            guard let device = target, link.online.contains(device.id) else { return false }
            load(providers) { urls in link.send(files: urls, to: device.id) }
            return true
        }
    }

    private func dropZone(_ device: PairedDevice) -> some View {
        let online = link.online.contains(device.id)
        return VStack(spacing: 5) {
            Image(systemName: targeted ? "arrow.down.circle.fill" : "arrow.down.doc").font(.system(size: 18))
            Text(online ? "Drop to send to\n\(device.name)" : "\(device.name)\nis offline")
                .font(G.caption)
                .multilineTextAlignment(.center)
                .lineLimit(2)
        }
        .foregroundStyle(online ? G.primary : G.tertiary)
        .frame(maxWidth: .infinity)
        .frame(height: 62)
        .background(
            RoundedRectangle(cornerRadius: 12, style: .continuous)
                .strokeBorder(style: StrokeStyle(lineWidth: 1, dash: [4, 3]))
                .foregroundStyle(Color.white.opacity(targeted ? 0.9 : 0.32))
        )
        .background(RoundedRectangle(cornerRadius: 12, style: .continuous).fill(Color.white.opacity(targeted ? 0.1 : 0)))
    }

    @ViewBuilder private var status: some View {
        if let t = link.transfers.first {
            VStack(alignment: .leading, spacing: 3) {
                HStack(spacing: 5) {
                    Image(systemName: icon(t)).font(.system(size: 10))
                    Text(t.name).font(G.caption).lineLimit(1).truncationMode(.middle)
                    Spacer(minLength: 2)
                    Text(detail(t)).font(G.number(9.5, weight: .medium)).foregroundStyle(G.secondary)
                }
                if t.state == .active { MeterBar(value: t.fraction, height: 2.5) }
            }
            .contentShape(Rectangle())
            .onTapGesture { link.reveal(t) }
            .help(t.incoming ? "Click to show in Finder" : "")
        }
    }

    private func icon(_ t: Transfer) -> String {
        switch t.state {
        case .waiting, .active: return t.incoming ? "arrow.down" : "arrow.up"
        case .done: return "checkmark.circle"
        case .failed: return "exclamationmark.triangle"
        }
    }

    private func detail(_ t: Transfer) -> String {
        switch t.state {
        case .waiting: return "preparing"
        case .active: return Format.percent(t.fraction)
        case .done: return t.incoming ? "received" : "sent"
        case .failed(let why): return why.count > 18 ? "failed" : why
        }
    }

    private func load(_ providers: [NSItemProvider], done: @escaping ([URL]) -> Void) {
        var urls: [URL] = []
        let group = DispatchGroup()
        for p in providers where p.hasItemConformingToTypeIdentifier(UTType.fileURL.identifier) {
            group.enter()
            _ = p.loadObject(ofClass: URL.self) { url, _ in
                DispatchQueue.main.async {
                    if let url { urls.append(url) }
                    group.leave()
                }
            }
        }
        group.notify(queue: .main) { if !urls.isEmpty { done(urls) } }
    }
}

// MARK: - Other computer status

struct PeerStatusWidget: View {
    @ObservedObject private var link = Services.shared.link

    private var device: PairedDevice? {
        link.devices.first { link.online.contains($0.id) } ?? link.devices.first
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            if let d = device {
                HStack(spacing: 6) {
                    Image(systemName: d.os == "windows" ? "pc" : "laptopcomputer").font(.system(size: 10, weight: .semibold))
                    Text(d.name).lineLimit(1)
                }
                .font(G.label).foregroundStyle(G.secondary)
                Spacer(minLength: 6)
                if link.online.contains(d.id), let s = link.statuses[d.id] {
                    rows(s)
                } else {
                    HStack(spacing: 6) {
                        PulsingDot(active: false)
                        Text("Offline").font(G.bodyStrong)
                    }
                    EmptyHint(text: d.lastSeen.map { "Last seen \(ClipboardBridgeWidget.ago($0))" } ?? "Waiting to connect")
                        .padding(.top, 4)
                }
                Spacer(minLength: 0)
            } else {
                WidgetLabel("Other computer", "pc")
                Spacer(minLength: 8)
                PairPrompt(text: "See your other computer's CPU, memory and battery here.")
                Spacer(minLength: 0)
            }
        }
    }

    private func rows(_ s: PeerStatus) -> some View {
        VStack(spacing: 8) {
            row("CPU", s.cpu, Format.percent(s.cpu))
            if s.memTotal > 0 {
                row("RAM", s.memUsed / s.memTotal, String(format: "%.1fG", s.memUsed / 1_073_741_824))
            }
            if let b = s.battery {
                row(s.charging ? "Batt ⚡︎" : "Batt", b, Format.percent(b))
            }
            if let fan = s.fan {
                row("Fan", fan / 6000, fan < 50 ? "idle" : "\(Int(fan))")
            } else if let t = s.temp {
                row("Temp", (t - 30) / 70, "\(Int(t.rounded()))°")
            } else if s.battery == nil {
                let (v, u) = Format.bits(perSecond: s.down)
                row("Net", 0, "\(v) \(u)")
            }
        }
    }

    private func row(_ name: String, _ value: Double, _ text: String) -> some View {
        HStack(spacing: 8) {
            Text(name).font(G.caption).foregroundStyle(G.secondary).frame(width: 34, alignment: .leading)
            MeterBar(value: value)
            Text(text).font(G.number(11, weight: .medium)).frame(width: 40, alignment: .trailing).lineLimit(1)
        }
    }
}
