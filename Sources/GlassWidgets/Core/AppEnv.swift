import Foundation

/// Process-wide configuration. `GLASS_PROFILE=b` runs a second, fully separate copy of the app
/// (own settings, own identity, own ports), which is how two "devices" are tested on one Mac.
enum AppEnv {
    private static let env = ProcessInfo.processInfo.environment

    static let profile: String? = env["GLASS_PROFILE"].flatMap { $0.isEmpty ? nil : $0 }

    /// No widget windows or menu bar icon. Used for automated tests.
    static let headless = env["GLASS_HEADLESS"] == "1"

    static let localAPIPort: UInt16 = env["GLASS_API_PORT"].flatMap(UInt16.init) ?? (profile == nil ? 47811 : 47821)
    static let linkPort: UInt16 = env["GLASS_LINK_PORT"].flatMap(UInt16.init) ?? (profile == nil ? 47812 : 47822)
    static let beaconPort: UInt16 = 47813

    /// Ports the local API tries, first free one wins. Two people logged in to one Mac each run
    /// their own copy, so one port isn't enough. Skips the link and discovery ports. The browser
    /// extension's manifest and background.js list the default range, so keep them in step.
    static let localAPIPorts: [UInt16] = {
        let first = Int(localAPIPort)
        let last = min(first + 7, Int(UInt16.max))
        let skip: Set<Int> = [Int(linkPort), Int(beaconPort)]
        return (first...last).filter { !skip.contains($0) }.map { UInt16($0) }
    }()

    static let defaults: UserDefaults = profile.flatMap { UserDefaults(suiteName: "app.glasswidgets.mac.\($0)") } ?? .standard

    static let supportDirectory: URL = {
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
        let dir = base.appendingPathComponent(profile.map { "GlassWidgets-\($0)" } ?? "GlassWidgets", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir
    }()

    /// Where files from other devices are saved.
    static let receivedFilesDirectory: URL = {
        if let override = env["GLASS_DOWNLOADS"] { return URL(fileURLWithPath: override, isDirectory: true) }
        let downloads = FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask)[0]
        return downloads.appendingPathComponent("Glass Widgets", isDirectory: true)
    }()

    #if DEBUG
    /// Test hooks, compiled into debug builds only.
    static let autoAcceptPairing = env["GLASS_TEST_AUTOPAIR"] == "1"
    static let pairOnLaunch: String? = env["GLASS_TEST_PAIR_WITH"]
    static let testClip: String? = env["GLASS_TEST_SEND_CLIP"]
    static let testFile: String? = env["GLASS_TEST_SEND_FILE"]
    #else
    static let autoAcceptPairing = false
    static let pairOnLaunch: String? = nil
    #endif
}
