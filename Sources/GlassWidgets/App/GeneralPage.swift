import AppKit
import ServiceManagement
import SwiftUI

struct GeneralPage: View {
    @ObservedObject private var settings = Settings.shared
    @State private var loginStatus = SMAppService.mainApp.status
    @State private var loginError: String?

    var body: some View {
        Page("General", subtitle: "How Glass Widgets starts and where you find it.") {
            GlassCard {
                VStack(spacing: 14) {
                    SettingRow(symbol: "power", title: "Open at login",
                               detail: loginDetail) {
                        Toggle("Open at login", isOn: Binding(get: { loginOn }, set: setLogin))
                            .toggleStyle(.switch).labelsHidden()
                    }
                    if loginStatus == .requiresApproval {
                        HStack {
                            Spacer()
                            Button("Open Login Items…") { SMAppService.openSystemSettingsLoginItems() }
                        }
                    }
                    Divider().opacity(0.5)
                    SettingRow(symbol: "dock.rectangle", title: "Keep in Dock",
                               detail: "Show Glass Widgets in the Dock even when this window is closed.") {
                        Toggle("Keep in Dock", isOn: Binding(get: { settings.keepInDock }, set: { settings.keepInDock = $0 }))
                            .toggleStyle(.switch).labelsHidden()
                    }
                    Divider().opacity(0.5)
                    SettingRow(symbol: "menubar.rectangle", title: "Show in menu bar",
                               detail: settings.showMenuBarIcon
                                   ? "Quick toggles for widgets and glass."
                                   : "Hidden. Open Glass Widgets again from Applications or Spotlight to get back here.") {
                        Toggle("Show in menu bar", isOn: Binding(get: { settings.showMenuBarIcon }, set: { settings.showMenuBarIcon = $0 }))
                            .toggleStyle(.switch).labelsHidden()
                    }
                }
            }
            about
        }
        .onAppear { loginStatus = SMAppService.mainApp.status }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in
            loginStatus = SMAppService.mainApp.status
        }
    }

    private var about: some View {
        GlassCard {
            HStack(spacing: 14) {
                Image(nsImage: NSApp.applicationIconImage)
                    .resizable().frame(width: 52, height: 52)
                VStack(alignment: .leading, spacing: 3) {
                    Text("Glass Widgets").font(.system(size: 14, weight: .semibold))
                    Text(Self.version).font(.system(size: 12)).foregroundStyle(.secondary)
                    Text("Your data stays on your devices.").font(.system(size: 12)).foregroundStyle(.tertiary)
                }
                Spacer()
                Button("Quit Glass Widgets") { NSApp.terminate(nil) }
            }
        }
    }

    static var version: String {
        let info = Bundle.main.infoDictionary
        let short = info?["CFBundleShortVersionString"] as? String ?? "dev"
        let build = info?["CFBundleVersion"] as? String
        return build.map { "Version \(short) (\($0))" } ?? "Version \(short)"
    }

    private var loginOn: Bool { loginStatus == .enabled || loginStatus == .requiresApproval }

    private var loginDetail: String {
        if let loginError { return loginError }
        switch loginStatus {
        case .requiresApproval: return "Allow Glass Widgets in System Settings › Login Items to finish."
        default: return "Your widgets come back after you restart."
        }
    }

    private func setLogin(_ on: Bool) {
        loginError = nil
        do {
            if on { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
        } catch {
            let inApplications = Bundle.main.bundleURL.path.contains("/Applications/")
            loginError = inApplications
                ? "Couldn't change this: \(error.localizedDescription)"
                : "Move Glass Widgets to your Applications folder first, then try again."
        }
        loginStatus = SMAppService.mainApp.status
    }
}
