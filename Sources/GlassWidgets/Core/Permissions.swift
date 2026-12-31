import AppKit
import ApplicationServices
import CoreLocation
import CoreServices
import EventKit

/// macOS Accessibility access, used to see whether AI apps and browser tabs are writing a reply.
enum AccessibilityAccess {
    static var isGranted: Bool { AXIsProcessTrusted() }

    /// Shows the system prompt the first time, and opens the right System Settings page after that.
    static func request() {
        let options = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary
        if !AXIsProcessTrustedWithOptions(options) {
            openSettings()
        }
    }

    static func openSettings() {
        PrivacyPane.open("Privacy_Accessibility")
    }
}

/// Permission to send Apple Events to Music and Spotify (the Now playing widget).
enum AutomationAccess {
    enum Status { case allowed, denied, notAsked, notRunning }

    /// Never prompts. Can block while the target app is busy, so call it off the main thread.
    static func status(bundleID: String) -> Status {
        var target = AEAddressDesc()
        let bytes = Array(bundleID.utf8)
        let made = bytes.withUnsafeBytes { AECreateDesc(typeApplicationBundleID, $0.baseAddress, bytes.count, &target) }
        guard made == noErr else { return .notAsked }
        defer { AEDisposeDesc(&target) }
        switch AEDeterminePermissionToAutomateTarget(&target, typeWildCard, typeWildCard, false) {
        case noErr: return .allowed
        case OSStatus(errAEEventNotPermitted): return .denied
        case OSStatus(procNotFound): return .notRunning
        default: return .notAsked
        }
    }

    static func openSettings() { PrivacyPane.open("Privacy_Automation") }
}

enum LocalNetworkAccess {
    /// macOS has no API to read this setting, so the app can only point to it.
    static func openSettings() { PrivacyPane.open("Privacy_LocalNetwork") }
}

enum PrivacyPane {
    static func open(_ anchor: String) {
        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?\(anchor)") {
            NSWorkspace.shared.open(url)
        }
    }
}

/// Permissions the newer widgets ask for, as last checked. Checking never prompts.
final class PermissionWatcher: NSObject, ObservableObject, CLLocationManagerDelegate {
    static let shared = PermissionWatcher()
    @Published private(set) var calendar = false
    @Published private(set) var reminders = false
    @Published private(set) var location = false
    /// Set by the Approval Inbox and Schoolwork widgets.
    @Published var agentHook = false
    @Published var school = AppEnv.defaults.data(forKey: "feature.schoolWork.connection") != nil
    let events = EKEventStore()
    private lazy var locationManager: CLLocationManager = {
        let m = CLLocationManager()
        m.delegate = self
        return m
    }()

    static let hookCheck = Notification.Name("GlassWidgets.checkAgentHook")

    func check() {
        let c = EKEventStore.authorizationStatus(for: .event) == .fullAccess
        let r = EKEventStore.authorizationStatus(for: .reminder) == .fullAccess
        if c != calendar { calendar = c }
        if r != reminders { reminders = r }
        updateLocation()
        NotificationCenter.default.post(name: Self.hookCheck, object: nil)
    }

    /// macOS asks once; after a no, the button opens System Settings instead.
    func request(_ type: EKEntityType, then done: @escaping (Bool) -> Void = { _ in }) {
        let status = EKEventStore.authorizationStatus(for: type)
        if status == .denied || status == .writeOnly || status == .restricted {
            PrivacyPane.open(type == .event ? "Privacy_Calendars" : "Privacy_Reminders")
            done(false)
            return
        }
        NSApp.activate(ignoringOtherApps: true)
        let finish: (Bool, Error?) -> Void = { ok, _ in DispatchQueue.main.async { self.check(); done(ok) } }
        if type == .event { events.requestFullAccessToEvents(completion: finish) } else { events.requestFullAccessToReminders(completion: finish) }
    }

    func requestLocation() {
        if [.denied, .restricted].contains(locationManager.authorizationStatus) { PrivacyPane.open("Privacy_LocationServices"); return }
        NSApp.activate(ignoringOtherApps: true)
        locationManager.requestWhenInUseAuthorization()
    }

    private func updateLocation() {
        let ok = [.authorizedAlways, .authorized].contains(locationManager.authorizationStatus)
        if ok != location { location = ok }
    }

    func locationManagerDidChangeAuthorization(_ manager: CLLocationManager) { updateLocation() }
}
