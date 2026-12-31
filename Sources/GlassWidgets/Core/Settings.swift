import Foundation

enum GlassStyle: String, CaseIterable {
    /// Dark frosted glass whose edges dissolve into the wallpaper.
    case feathered
    /// Apple's Liquid Glass material (macOS 26+), tinted dark, with a crisp edge.
    case liquid

    var title: String {
        switch self {
        case .feathered: return "Feathered glass"
        case .liquid: return "Liquid Glass"
        }
    }

    static var liquidAvailable: Bool {
        if #available(macOS 26, *) { return true }
        return false
    }
}

/// Observable so the app window updates when a setting changes anywhere (menu bar, widget menu).
/// Main thread only.
final class Settings: ObservableObject {
    static let shared = Settings()
    private let defaults = AppEnv.defaults

    static let defaultTint = 0.42
    static let tintRange = 0.15...0.8

    private init() {
        // Checked before the registered defaults below exist, so only saved values count.
        if defaults.object(forKey: "enabledWidgets") == nil {
            let kinds = Self.isEarlierInstall(defaults) ? WidgetKind.allCases.filter { $0.isAvailable && $0.feature == nil } : Self.firstWidgets
            defaults.set(kinds.map(\.rawValue), forKey: "enabledWidgets")
        }
        defaults.register(defaults: [
            "locked": false,
            "glassStyle": GlassStyle.feathered.rawValue,
            "tint": Self.defaultTint,
            "keepInDock": false,
            "showMenuBarIcon": true,
            "onboarded": false,
            "snapToGrid": true,
            "simpleLook": false,
            "simpleFont": SimpleFont.thin.rawValue,
        ])
    }

    /// What a new install starts with: widgets that ask for no permission and use no network, so
    /// nothing prompts or announces this Mac on the network before the welcome flow. It adds the rest.
    static var firstWidgets: [WidgetKind] {
        [.fan, .vitals, .network, .quickCapture].filter(\.isAvailable)
    }

    /// Versions before this setting was always saved showed every widget until the user turned
    /// some off, so a copy that has been run before keeps them. Needs to run before anything
    /// creates the link identity (AppDelegate reads `Settings.shared` first).
    private static func isEarlierInstall(_ defaults: UserDefaults) -> Bool {
        let keys = ["link.deviceId", "locked", "glassStyle", "tint", "keepInDock", "showMenuBarIcon", "onboarded"]
        if keys.contains(where: { defaults.object(forKey: $0) != nil }) { return true }
        if WidgetKind.allCases.contains(where: { UserDefaults.standard.object(forKey: WidgetManager.frameKey($0, simple: false)) != nil }) { return true }
        let files = ["identity.key", "paired-devices.json", "notes.json"]
        return files.contains { FileManager.default.fileExists(atPath: AppEnv.supportDirectory.appendingPathComponent($0).path) }
    }

    var enabled: [WidgetKind] {
        get {
            let raw = defaults.array(forKey: "enabledWidgets") as? [String] ?? []
            return raw.compactMap(WidgetKind.init(rawValue:))
        }
        set { changing { defaults.set(newValue.map(\.rawValue), forKey: "enabledWidgets") } }
    }

    var locked: Bool {
        get { defaults.bool(forKey: "locked") }
        set { changing { defaults.set(newValue, forKey: "locked") } }
    }

    var glassStyle: GlassStyle {
        get { GlassStyle(rawValue: defaults.string(forKey: "glassStyle") ?? "") ?? .feathered }
        set { changing { defaults.set(newValue.rawValue, forKey: "glassStyle") } }
    }

    /// How dark the glass is, 0...1.
    var tint: Double {
        get { defaults.double(forKey: "tint") }
        set { changing { defaults.set(newValue, forKey: "tint") } }
    }

    // MARK: Look

    /// Every widget as one big number or shape in a square. Clicking one opens the detailed version.
    var simpleLook: Bool {
        get { defaults.bool(forKey: "simpleLook") }
        set {
            changing {
                defaults.set(newValue, forKey: "simpleLook")
                // Changing the look for everything means everything, so exceptions start over.
                defaults.removeObject(forKey: "lookOverrides")
            }
        }
    }

    /// Widgets that differ from `simpleLook`.
    private var lookOverrides: [String: Bool] { defaults.dictionary(forKey: "lookOverrides") as? [String: Bool] ?? [:] }

    func isSimple(_ kind: WidgetKind) -> Bool { lookOverrides[kind.rawValue] ?? simpleLook }

    func setSimple(_ kind: WidgetKind, _ simple: Bool) {
        changing {
            var all = lookOverrides
            all[kind.rawValue] = simple == simpleLook ? nil : simple
            defaults.set(all, forKey: "lookOverrides")
        }
    }

    var simpleFont: SimpleFont {
        get { SimpleFont(rawValue: defaults.string(forKey: "simpleFont") ?? "") ?? .thin }
        set { changing { defaults.set(newValue.rawValue, forKey: "simpleFont") } }
    }

    /// A dragged widget settles into the nearest free grid spot.
    var snapToGrid: Bool {
        get { defaults.bool(forKey: "snapToGrid") }
        set { changing { defaults.set(newValue, forKey: "snapToGrid") } }
    }

    /// AI services left out of the AI widgets (one someone doesn't use or pay for). They aren't
    /// checked either.
    var hiddenAISites: Set<AISite> {
        get { Set((defaults.stringArray(forKey: "hiddenAISites") ?? []).compactMap(AISite.init(rawValue:))) }
        set { changing { defaults.set(newValue.map(\.rawValue).sorted(), forKey: "hiddenAISites") } }
    }

    func shows(_ site: AISite) -> Bool { !hiddenAISites.contains(site) }

    func setShows(_ site: AISite, _ shown: Bool) {
        var hidden = hiddenAISites
        if shown { hidden.remove(site) } else { hidden.insert(site) }
        hiddenAISites = hidden
    }

    /// The services the AI widgets list, in order.
    var shownAISites: [AISite] { AISite.allCases.filter(shows) }

    /// Stay in the Dock after the app window closes.
    var keepInDock: Bool {
        get { defaults.bool(forKey: "keepInDock") }
        set { changing { defaults.set(newValue, forKey: "keepInDock") } }
    }

    var showMenuBarIcon: Bool {
        get { defaults.bool(forKey: "showMenuBarIcon") }
        set { changing { defaults.set(newValue, forKey: "showMenuBarIcon") } }
    }

    /// The welcome flow has been shown (finished or skipped).
    var onboarded: Bool {
        get { defaults.bool(forKey: "onboarded") }
        set { changing { defaults.set(newValue, forKey: "onboarded") } }
    }

    private func changing(_ write: () -> Void) {
        objectWillChange.send()
        write()
    }
}
