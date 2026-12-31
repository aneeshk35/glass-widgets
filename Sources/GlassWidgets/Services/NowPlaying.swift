import AppKit

struct Track: Equatable {
    var title: String
    var artist: String
    var album: String
    var duration: Double
    var position: Double
    var playing: Bool
    var sampledAt: Date

    var livePosition: Double {
        playing ? min(duration, position + Date().timeIntervalSince(sampledAt)) : position
    }
}

enum MediaApp: String {
    case music = "com.apple.Music"
    case spotify = "com.spotify.client"

    var name: String { self == .music ? "Music" : "Spotify" }
}

/// Reads and controls Apple Music and Spotify through AppleScript.
/// macOS asks the user once per app for permission to control it.
final class NowPlaying: ObservableObject {
    @Published private(set) var track: Track?
    @Published private(set) var artwork: NSImage?
    @Published private(set) var app: MediaApp?

    private var timer: Timer?
    private let queue = DispatchQueue(label: "now-playing", qos: .userInitiated)
    private var lastKey = ""

    func start() {
        poll()
        // Both players announce track and play/pause changes, so polling can be rare.
        let dnc = DistributedNotificationCenter.default()
        for name in ["com.spotify.client.PlaybackStateChanged", "com.apple.Music.playerInfo"] {
            dnc.addObserver(forName: Notification.Name(name), object: nil, queue: .main) { [weak self] _ in self?.poll() }
        }
        NotificationCenter.default.addObserver(forName: .widgetsVisibilityChanged, object: nil, queue: .main) { [weak self] _ in
            if WidgetManager.shared.anyVisible { self?.poll() }
        }
        timer = Timer.scheduledTimer(withTimeInterval: 15, repeats: true) { [weak self] _ in self?.poll() }
        timer?.tolerance = 3
    }

    func playPause() { command("playpause") }
    func next() { command("next track") }
    func previous() { command("previous track") }

    private func runningApps() -> [MediaApp] {
        let ids = Set(NSWorkspace.shared.runningApplications.compactMap(\.bundleIdentifier))
        return [MediaApp.spotify, .music].filter { ids.contains($0.rawValue) }
    }

    private func poll() {
        guard WidgetManager.shared.anyVisible else { return }
        // Never launch a player just to ask what it's playing.
        let apps = runningApps()
        guard !apps.isEmpty else {
            if track != nil { track = nil; artwork = nil; app = nil; lastKey = "" }
            return
        }
        queue.async {
            var best: (MediaApp, Track)?
            for a in apps {
                guard let t = Self.read(a) else { continue }
                if best == nil || (t.playing && !(best!.1.playing)) { best = (a, t) }
            }
            var newArt: NSImage??
            if let (a, t) = best {
                let key = "\(a.rawValue)|\(t.title)|\(t.artist)|\(t.album)"
                if key != self.lastKey {
                    self.lastKey = key
                    newArt = .some(Self.artwork(a))
                }
            }
            DispatchQueue.main.async {
                self.app = best?.0
                self.track = best?.1
                if let newArt { self.artwork = newArt }
                if best == nil { self.artwork = nil; self.lastKey = "" }
            }
        }
    }

    private func command(_ verb: String) {
        guard let a = app ?? runningApps().first else { return }
        queue.async {
            _ = Self.run("tell application id \"\(a.rawValue)\" to \(verb)")
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.3) { self.poll() }
        }
    }

    private static let separator = "\u{1F}"

    private static func read(_ app: MediaApp) -> Track? {
        let durationExpr = app == .spotify ? "((duration of t) / 1000)" : "(duration of t)"
        let script = """
        tell application id "\(app.rawValue)"
            if player state is stopped then return ""
            set t to current track
            set s to ASCII character 31
            return (name of t) & s & (artist of t) & s & (album of t) & s & \(durationExpr) & s & player position & s & (player state as text)
        end tell
        """
        guard let out = run(script)?.stringValue, !out.isEmpty else { return nil }
        let parts = out.components(separatedBy: separator)
        guard parts.count >= 6 else { return nil }
        func num(_ s: String) -> Double { Double(s.replacingOccurrences(of: ",", with: ".")) ?? 0 }
        return Track(
            title: parts[0], artist: parts[1], album: parts[2],
            duration: num(parts[3]), position: num(parts[4]),
            playing: parts[5].lowercased().contains("playing"), sampledAt: Date()
        )
    }

    private static func artwork(_ app: MediaApp) -> NSImage? {
        switch app {
        case .music:
            let script = "tell application id \"\(app.rawValue)\" to get raw data of artwork 1 of current track"
            guard let data = run(script)?.data, !data.isEmpty else { return nil }
            return NSImage(data: data)
        case .spotify:
            let script = "tell application id \"\(app.rawValue)\" to get artwork url of current track"
            guard let s = run(script)?.stringValue, let url = URL(string: s),
                  let data = try? Data(contentsOf: url) else { return nil }
            return NSImage(data: data)
        }
    }

    @discardableResult
    private static func run(_ source: String) -> NSAppleEventDescriptor? {
        var error: NSDictionary?
        let result = NSAppleScript(source: source)?.executeAndReturnError(&error)
        return error == nil ? result : nil
    }
}
