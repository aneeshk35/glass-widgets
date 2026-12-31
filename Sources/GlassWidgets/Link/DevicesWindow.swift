import AppKit
import SwiftUI

/// The Devices page of the app window.
struct DevicesPage: View {
    var body: some View {
        Page("Devices", subtitle: "Pair your other Mac or PC to share the clipboard, files and system status. Nothing goes through a server.") {
            DevicesView()
        }
        .onAppear { if !WindowPreview.active { Services.shared.ensureLinkStarted() } }
    }
}

struct DevicesView: View {
    @ObservedObject private var link = Services.shared.link
    @State private var address = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 22) {
            if link.pairing != .idle { pairingCard }
            thisDevice
            paired
            nearbyList
            manual
        }
        .animation(.easeOut(duration: 0.2), value: link.pairing != .idle)
    }

    // MARK: Sections

    private var thisDevice: some View {
        section("This Mac") {
            HStack(spacing: 10) {
                Image(systemName: "laptopcomputer").font(.title2).frame(width: 30)
                VStack(alignment: .leading, spacing: 2) {
                    Text(link.identity.name).font(.headline)
                    Text(link.listening ? "Visible to your other computers on this network" : "Starting…")
                        .font(.caption).foregroundStyle(.secondary)
                }
            }
        }
    }

    private var paired: some View {
        section("Paired") {
            if link.devices.isEmpty {
                Text("No paired devices yet.").font(.callout).foregroundStyle(.secondary)
            }
            ForEach(link.devices) { d in
                HStack(spacing: 10) {
                    Image(systemName: symbol(d.os)).font(.title3).frame(width: 30)
                    VStack(alignment: .leading, spacing: 2) {
                        Text(d.name).font(.body.weight(.medium))
                        Text(link.online.contains(d.id) ? "Connected" : lastSeen(d.lastSeen))
                            .font(.caption).foregroundStyle(link.online.contains(d.id) ? .green : .secondary)
                    }
                    Spacer()
                    Button("Unpair", role: .destructive) { link.unpair(d.id) }
                }
            }
        }
    }

    private var nearbyList: some View {
        let unpaired = link.nearby.filter { n in !link.devices.contains { $0.id == n.id } }
        return section("Nearby") {
            if unpaired.isEmpty {
                Text("Open Glass Widgets on your other computer. It shows up here when both are on the same Wi-Fi or network.")
                    .font(.callout).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            }
            ForEach(unpaired) { n in
                HStack(spacing: 10) {
                    Image(systemName: symbol(n.os)).font(.title3).frame(width: 30)
                    VStack(alignment: .leading, spacing: 2) {
                        Text(n.name).font(.body.weight(.medium))
                        Text(n.host).font(.caption.monospaced()).foregroundStyle(.secondary)
                    }
                    Spacer()
                    Button("Pair") { link.pair(with: n) }.disabled(isBusy)
                }
            }
        }
    }

    private var manual: some View {
        section("Connect by address") {
            HStack {
                TextField("192.168.1.20", text: $address)
                    .textFieldStyle(.roundedBorder)
                    .onSubmit(pairAddress)
                Button("Pair", action: pairAddress).disabled(address.trimmingCharacters(in: .whitespaces).isEmpty || isBusy)
            }
            Text("Use this if your network blocks discovery. On Windows the address is in the tray menu.")
                .font(.caption).foregroundStyle(.secondary)
        }
    }

    // MARK: Pairing card

    @ViewBuilder private var pairingCard: some View {
        VStack(alignment: .leading, spacing: 12) {
            switch link.pairing {
            case .idle:
                EmptyView()
            case .connecting(let name):
                HStack(spacing: 10) {
                    ProgressView().controlSize(.small)
                    Text("Connecting to \(name)…")
                    Spacer()
                    Button("Cancel") { link.cancelPairing() }
                }
            case .confirm(let code, let device, let incoming):
                Text(incoming ? "\(device) wants to pair" : "Pair with \(device)?").font(.headline)
                codeView(code)
                Text("Make sure \(device) shows the same code. Only pair computers you own.")
                    .font(.callout).foregroundStyle(.secondary)
                PairButtons(incoming: incoming, code: code, link: link)
            case .waiting(let code, let device):
                codeView(code)
                HStack(spacing: 10) {
                    ProgressView().controlSize(.small)
                    Text("Waiting for you to confirm on \(device)…").font(.callout)
                    Spacer()
                    Button("Cancel") { link.cancelPairing() }
                }
            case .done(let device):
                Label("Paired with \(device)", systemImage: "checkmark.circle.fill").foregroundStyle(.green)
                HStack { Spacer(); Button("Done") { link.dismissPairingResult() }.keyboardShortcut(.defaultAction) }
            case .failed(let reason):
                Label(reason, systemImage: "exclamationmark.triangle.fill").foregroundStyle(.orange)
                HStack { Spacer(); Button("OK") { link.dismissPairingResult() } }
            }
        }
        .padding(18)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(GlassCardBackground(highlighted: true))
    }

    private func codeView(_ code: String) -> some View {
        Text(code.prefix(3) + " " + code.suffix(3))
            .font(.system(size: 40, weight: .semibold, design: .rounded).monospacedDigit())
            .tracking(4)
            .frame(maxWidth: .infinity)
            .padding(.vertical, 6)
            .textSelection(.enabled)
    }

    /// Another computer can ask to pair at any time, so its Pair button isn't bound to Return and
    /// only works after a moment: a keystroke or click meant for something else can't accept it.
    private struct PairButtons: View {
        let incoming: Bool
        let code: String
        let link: LinkService
        @State private var armed = false

        var body: some View {
            HStack {
                Spacer()
                Button("Cancel") { link.cancelPairing() }.keyboardShortcut(.cancelAction)
                Button("Pair") { link.confirmPairing() }
                    .keyboardShortcut(incoming ? nil : .defaultAction)
                    .disabled(!armed)
            }
            .task(id: code) {
                guard incoming else { armed = true; return }
                armed = false
                try? await Task.sleep(for: .seconds(1))
                armed = !Task.isCancelled
            }
        }
    }

    // MARK: Helpers

    /// An incoming request the user hasn't confirmed doesn't block their own Pair click; pairing
    /// cancels it.
    private var isBusy: Bool {
        switch link.pairing {
        case .confirm(_, _, incoming: true): return false
        case .connecting, .confirm, .waiting: return true
        default: return false
        }
    }

    private func pairAddress() {
        guard !isBusy else { return }
        link.pair(address: address)
    }

    private func section<Content: View>(_ title: String, @ViewBuilder content: () -> Content) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            SectionTitle(title)
            GlassCard(padding: 16) {
                VStack(alignment: .leading, spacing: 12) { content() }
            }
        }
    }

    private func symbol(_ os: String) -> String { os == "windows" ? "pc" : "laptopcomputer" }

    private func lastSeen(_ date: Date?) -> String {
        guard let date else { return "Not connected" }
        let f = RelativeDateTimeFormatter()
        f.unitsStyle = .short
        return "Last seen \(f.localizedString(for: date, relativeTo: Date()))"
    }
}
