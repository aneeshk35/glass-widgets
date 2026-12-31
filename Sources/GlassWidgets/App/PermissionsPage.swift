import AppKit
import SwiftUI

struct PermissionsPage: View {
    @ObservedObject private var access = AccessWatcher.shared
    @ObservedObject private var ai = Services.shared.ai
    @ObservedObject private var permissions = PermissionWatcher.shared
    @State private var music: [MediaPlayer: AutomationAccess.Status] = [:]
    @State private var shellHook: ShellHookState = .none
    @State private var copied = false

    var body: some View {
        Page("Permissions", subtitle: "What Glass Widgets can see, and why. Everything stays on this Mac.") {
            VStack(alignment: .leading, spacing: 12) {
                accessibility
                automation
                personal
                localNetwork
            }
            VStack(alignment: .leading, spacing: 12) {
                SectionTitle("Optional")
                if BundledFiles.isTranslocated {
                    NoteLine("exclamationmark.triangle.fill",
                             "Glass Widgets is running from a temporary copy macOS made of the download. Move it to Applications and open it from there, so Accessibility and Open at login keep working.")
                }
                browserExtension
                terminal
            }
        }
        .onAppear(perform: refresh)
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in refresh() }
    }

    // MARK: Accessibility

    private var accessibility: some View {
        GlassCard {
            VStack(alignment: .leading, spacing: 14) {
                SettingRow(symbol: "hand.raised.fill", title: "Accessibility",
                           detail: "Lets AI activity count replies being written in the Claude, ChatGPT, Gemini and Grok apps and in your browsers.",
                           tint: Color(red: 0.45, green: 0.68, blue: 1.0)) {
                    HStack(spacing: 10) {
                        StatusPill(text: access.granted ? "Allowed" : "Off", tone: access.granted ? .good : .warn)
                        if access.granted {
                            Button("Open Settings") { AccessibilityAccess.openSettings() }
                        } else {
                            Button("Allow…") { AccessibilityAccess.request() }.buttonStyle(.borderedProminent)
                        }
                    }
                }
                VStack(alignment: .leading, spacing: 7) {
                    NoteLine("eye.slash", "It never reads or saves your chats. It only checks for the Stop button and limit notices.")
                    NoteLine("arrow.triangle.2.circlepath", "After Glass Widgets updates, you may need to turn it off and on again in System Settings.")
                }
                .padding(.leading, 48)
            }
        }
    }

    // MARK: Calendar, reminders, location

    private var personal: some View {
        GlassCard {
            VStack(alignment: .leading, spacing: 14) {
                personalRow("calendar", "Calendar", "Next Meeting shows your next call and joins it.", on: permissions.calendar) { permissions.request(.event) }
                Divider().opacity(0.5)
                personalRow("checklist", "Reminders", "The Reminders widget lists today's and ticks them off.", on: permissions.reminders) { permissions.request(.reminder) }
                Divider().opacity(0.5)
                personalRow("location.fill", "Location", "Weather where you are. You can type a city instead.", on: permissions.location) { permissions.requestLocation() }
            }
        }
    }

    private func personalRow(_ symbol: String, _ title: String, _ detail: String, on: Bool, allow: @escaping () -> Void) -> some View {
        SettingRow(symbol: symbol, title: title, detail: detail, tint: Color(red: 1.0, green: 0.62, blue: 0.42)) {
            if on { StatusPill(text: "Allowed", tone: .good) } else { Button("Allow…", action: allow) }
        }
    }

    // MARK: Automation

    private var automation: some View {
        GlassCard {
            VStack(alignment: .leading, spacing: 12) {
                SettingRow(symbol: "music.note", title: "Music and Spotify",
                           detail: "Now playing asks once per app, so it can show the track and play, pause and skip.",
                           tint: Color(red: 1.0, green: 0.42, blue: 0.5)) {
                    Button("Open Settings") { AutomationAccess.openSettings() }
                }
                HStack(spacing: 8) {
                    ForEach(MediaPlayer.allCases, id: \.self) { player in
                        HStack(spacing: 6) {
                            Text(player.title).font(.system(size: 12, weight: .medium))
                            automationPill(music[player])
                        }
                        .padding(.trailing, 10)
                    }
                }
                .padding(.leading, 48)
            }
        }
    }

    @ViewBuilder private func automationPill(_ status: AutomationAccess.Status?) -> some View {
        switch status {
        case .allowed: StatusPill(text: "Allowed", tone: .good)
        case .denied: StatusPill(text: "Not allowed", tone: .warn)
        case .notRunning: StatusPill(text: "Not open")
        case .notAsked, nil: StatusPill(text: "Asks when used")
        }
    }

    // MARK: Local network

    private var localNetwork: some View {
        GlassCard {
            VStack(alignment: .leading, spacing: 12) {
                SettingRow(symbol: "wifi", title: "Local network",
                           detail: "Glass Link finds your other computers on this network and talks to them directly. Nothing goes through a server.",
                           tint: Color(red: 0.4, green: 0.85, blue: 0.9)) {
                    Button("Open Settings") { LocalNetworkAccess.openSettings() }
                }
                NoteLine("info.circle", "macOS asks the first time you open Devices or turn on a widget for your other computer.")
                    .padding(.leading, 48)
            }
        }
    }

    // MARK: Browser extension

    private var browserExtension: some View {
        GlassCard {
            VStack(alignment: .leading, spacing: 12) {
                SettingRow(symbol: "puzzlepiece.extension.fill", title: "Browser extension",
                           detail: "Sees replies in background tabs in Chrome, Arc, Edge and Brave, and shows downloads in Tasks.",
                           tint: Color(red: 0.75, green: 0.6, blue: 1.0)) {
                    HStack(spacing: 10) {
                        StatusPill(text: ai.extensionConnected ? "Connected" : "Not set up", tone: ai.extensionConnected ? .good : .neutral)
                        Button("Show extension…", action: showExtension).disabled(extensionURL == nil)
                    }
                }
                VStack(alignment: .leading, spacing: 5) {
                    step(1, "Open chrome://extensions (or arc://, edge://, brave://extensions).")
                    step(2, "Turn on Developer mode.")
                    step(3, "Click “Load unpacked”, drag the folder that Show extension… reveals into the window that opens, then click Select.")
                }
                .padding(.leading, 48)
                NoteLine("lock.fill", "Your chats are never sent anywhere, and it only talks to this Mac.")
                    .padding(.leading, 48)
            }
        }
    }

    private func step(_ n: Int, _ text: String) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 8) {
            Text("\(n)").font(.system(size: 10, weight: .bold).monospacedDigit())
                .frame(width: 16, height: 16)
                .background(Circle().fill(Color.white.opacity(0.12)))
            Text(text).font(.system(size: 12)).foregroundStyle(.secondary)
        }
    }

    /// The copy in the app's support folder, which stays put when the app moves or updates.
    private var extensionURL: URL? {
        let url = BundledFiles.extensionFolder
        return FileManager.default.fileExists(atPath: url.appendingPathComponent("manifest.json").path) ? url : nil
    }

    private func showExtension() {
        guard let url = extensionURL else { return }
        NSWorkspace.shared.activateFileViewerSelecting([url])
    }

    // MARK: Terminal

    private var shellLine: String? { BundledFiles.shellLine }

    /// Whether ~/.zshrc has our line, and whether it's an old one that points inside the app.
    enum ShellHookState { case none, current, outdated }

    private var terminal: some View {
        GlassCard {
            VStack(alignment: .leading, spacing: 12) {
                SettingRow(symbol: "terminal.fill", title: "Terminal tracking",
                           detail: "Commands that run longer than 3 seconds appear in the Tasks widget. Add this line to the end of ~/.zshrc, then open a new terminal tab.",
                           tint: Color(white: 0.85)) {
                    switch shellHook {
                    case .current: StatusPill(text: "Set up", tone: .good)
                    case .outdated: StatusPill(text: "Update the line", tone: .warn)
                    case .none: StatusPill(text: "Not set up", tone: .neutral)
                    }
                }
                HStack(spacing: 10) {
                    Text(shellLine ?? "Available in the installed app")
                        .font(.system(size: 11.5, design: .monospaced))
                        .foregroundStyle(shellLine == nil ? .tertiary : .primary)
                        .lineLimit(1)
                        .truncationMode(.middle)
                        .textSelection(.enabled)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .padding(.horizontal, 10)
                        .padding(.vertical, 8)
                        .background(RoundedRectangle(cornerRadius: 8, style: .continuous).fill(Color.black.opacity(0.35)))
                    Button(copied ? "Copied" : "Copy") { copyShellLine() }
                        .disabled(shellLine == nil)
                        .frame(minWidth: 60)
                }
                .padding(.leading, 48)
                if shellHook == .outdated {
                    NoteLine("arrow.triangle.2.circlepath", "Your ~/.zshrc points inside the app, which breaks if the app moves. Replace that line with this one.")
                        .padding(.leading, 48)
                }
            }
        }
    }

    private func copyShellLine() {
        guard let line = shellLine else { return }
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(line, forType: .string)
        copied = true
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { copied = false }
    }

    // MARK: Refresh

    private func refresh() {
        permissions.check()
        AccessWatcher.shared.check()
        DispatchQueue.global(qos: .userInitiated).async {
            var found: [MediaPlayer: AutomationAccess.Status] = [:]
            for player in MediaPlayer.allCases { found[player] = AutomationAccess.status(bundleID: player.bundleID) }
            // Only looks for our own line; nothing from the file is kept.
            let zshrc = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent(".zshrc")
            let text = (try? String(contentsOf: zshrc, encoding: .utf8)) ?? ""
            let state: ShellHookState = text.contains("Contents/Resources/shell/glass-tasks.zsh") ? .outdated
                : text.contains("glass-tasks.zsh") ? .current : .none
            DispatchQueue.main.async {
                music = found
                shellHook = state
            }
        }
    }
}

enum MediaPlayer: CaseIterable {
    case music, spotify
    var title: String { self == .music ? "Music" : "Spotify" }
    var bundleID: String { self == .music ? "com.apple.Music" : "com.spotify.client" }
}
