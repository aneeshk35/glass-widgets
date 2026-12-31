import Foundation

struct AccessoryBattery: Identifiable, Equatable {
    var id: String { name }
    var name: String
    var level: Double
    var symbol: String
}

/// Battery levels of connected Bluetooth accessories (AirPods, Magic Keyboard, mice, Beats...).
/// macOS only reports these through System Information, so this refreshes once a minute, and only
/// while widgets are on screen (each refresh launches system_profiler).
final class BluetoothBatteries: ObservableObject {
    @Published private(set) var devices: [AccessoryBattery] = []
    private var timer: Timer?
    private var started = false
    private var reading = false
    private let queue = DispatchQueue(label: "bluetooth-batteries", qos: .utility)

    func start() {
        guard !started else { return }
        started = true
        NotificationCenter.default.addObserver(forName: .widgetsVisibilityChanged, object: nil, queue: .main) { [weak self] _ in
            self?.updateTimer()
        }
        updateTimer()
    }

    private func updateTimer() {
        if WidgetManager.shared.anyVisible {
            guard timer == nil else { return }
            refresh()
            timer = Timer.scheduledTimer(withTimeInterval: 60, repeats: true) { [weak self] _ in self?.refresh() }
            timer?.tolerance = 10
        } else {
            timer?.invalidate()
            timer = nil
        }
    }

    func refresh() {
        guard !reading else { return }
        reading = true
        queue.async {
            let found = Self.read()
            DispatchQueue.main.async {
                self.reading = false
                if found != self.devices { self.devices = found }
            }
        }
    }

    private static func read() -> [AccessoryBattery] {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/sbin/system_profiler")
        p.arguments = ["SPBluetoothDataType", "-json", "-detailLevel", "basic"]
        let pipe = Pipe()
        p.standardOutput = pipe
        p.standardError = FileHandle.nullDevice
        do { try p.run() } catch { return [] }
        let data = pipe.fileHandleForReading.readDataToEndOfFile()
        p.waitUntilExit()

        guard let root = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let sections = root["SPBluetoothDataType"] as? [[String: Any]],
              let connected = sections.first?["device_connected"] as? [[String: Any]] else { return [] }

        var out: [AccessoryBattery] = []
        for entry in connected {
            for (name, value) in entry {
                guard let info = value as? [String: Any] else { continue }
                let levels = ["device_batteryLevelMain", "device_batteryLevelLeft", "device_batteryLevelRight"]
                    .compactMap { info[$0] as? String }
                    .compactMap { Double($0.replacingOccurrences(of: "%", with: "")) }
                guard let level = levels.min() else { continue }
                out.append(AccessoryBattery(
                    name: shortName(name),
                    level: level / 100,
                    symbol: symbol(for: name, type: info["device_minorType"] as? String)
                ))
            }
        }
        return out.sorted { $0.name < $1.name }
    }

    private static func shortName(_ name: String) -> String {
        name.replacingOccurrences(of: " - Find My", with: "")
    }

    private static func symbol(for name: String, type: String?) -> String {
        let n = name.lowercased()
        if n.contains("airpods max") { return "airpodsmax" }
        if n.contains("airpods pro") { return "airpodspro" }
        if n.contains("airpods") { return "airpods" }
        if n.contains("keyboard") || type == "Keyboard" { return "keyboard" }
        if n.contains("mouse") || type == "Mouse" { return "magicmouse" }
        if n.contains("trackpad") || type == "Trackpad" { return "rectangle.and.hand.point.up.left" }
        if type == "Headphones" || type == "Headset" { return "headphones" }
        if type == "Gamepad" { return "gamecontroller" }
        return "dot.radiowaves.left.and.right"
    }
}
