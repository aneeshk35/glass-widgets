import CSystem
import Foundation
import IOKit
import IOKit.ps

struct MacBattery: Equatable {
    var level: Double
    var charging: Bool
    var pluggedIn: Bool
}

/// Samples CPU, GPU, memory, temperature, fan and network once a second.
final class SystemMonitor: ObservableObject {
    @Published private(set) var cpu: Double = 0
    @Published private(set) var gpu: Double?
    @Published private(set) var memoryUsed: UInt64 = 0
    let memoryTotal: UInt64 = ProcessInfo.processInfo.physicalMemory
    @Published private(set) var temperature: Double?
    /// nil = this Mac has no fan.
    @Published private(set) var fanRPM: Double?
    @Published private(set) var fanMax: Double?
    @Published private(set) var hasFan = true
    @Published private(set) var netDown: Double = 0
    @Published private(set) var netUp: Double = 0
    @Published private(set) var netHistory: [(down: Double, up: Double)] = Array(repeating: (0, 0), count: 40)
    @Published private(set) var battery: MacBattery?

    private var timer: Timer?
    private var prevTicks: (busy: UInt64, total: UInt64)?
    private var prevNet: (net_totals_t, Date)?
    private var tempKeys: [String] = []
    private var tick = 0

    func start() {
        _ = smc_open()
        let fans = smc_read_number("FNum")
        hasFan = fans > 0
        if hasFan {
            let max = smc_read_number("F0Mx")
            fanMax = max > 0 ? max : nil
        }
        discoverTemperatureKeys()
        sample()
        timer = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { [weak self] _ in self?.sample() }
        timer?.tolerance = 0.2
        RunLoop.main.add(timer!, forMode: .common)
    }

    private func sample() {
        // Only for a widget that shows these numbers and is on screen, or a preview of one. Keep
        // sampling while a paired device is connected, since it shows this Mac's status.
        guard Self.hasViewer || LinkService.anyPeerOnline else { return }
        tick += 1
        cpu = readCPU() ?? cpu
        gpu = readGPU()
        memoryUsed = readMemory() ?? memoryUsed
        if hasFan {
            let rpm = smc_read_number("F0Ac")
            fanRPM = rpm >= 0 ? rpm : nil
        } else {
            fanRPM = nil
        }
        if !tempKeys.isEmpty && (tick % 5 == 1 || temperature == nil) {
            let values = tempKeys.map { smc_read_number($0) }.filter { $0 > 5 && $0 < 130 }
            temperature = values.isEmpty ? nil : values.reduce(0, +) / Double(values.count)
        }
        readNetwork()
        if tick % 5 == 1 { battery = readBattery() }
    }

    static let widgets: [WidgetKind] = [.fan, .vitals, .network, .batteries]

    private static var hasViewer: Bool {
        let wm = WidgetManager.shared
        guard wm.anyVisible else { return false }
        return wm.previewing || WindowPreview.active || widgets.contains(where: wm.isEnabled)
    }

    // MARK: CPU

    private func readCPU() -> Double? {
        var count: natural_t = 0
        var info: processor_info_array_t?
        var infoCount: mach_msg_type_number_t = 0
        guard host_processor_info(mach_host_self(), PROCESSOR_CPU_LOAD_INFO, &count, &info, &infoCount) == KERN_SUCCESS,
              let info else { return nil }
        defer {
            vm_deallocate(mach_task_self_, vm_address_t(UInt(bitPattern: info)),
                          vm_size_t(Int(infoCount) * MemoryLayout<integer_t>.stride))
        }
        var busy: UInt64 = 0, total: UInt64 = 0
        for cpu in 0..<Int(count) {
            let base = Int(CPU_STATE_MAX) * cpu
            let user = UInt64(UInt32(bitPattern: info[base + Int(CPU_STATE_USER)]))
            let system = UInt64(UInt32(bitPattern: info[base + Int(CPU_STATE_SYSTEM)]))
            let idle = UInt64(UInt32(bitPattern: info[base + Int(CPU_STATE_IDLE)]))
            let nice = UInt64(UInt32(bitPattern: info[base + Int(CPU_STATE_NICE)]))
            busy += user + system + nice
            total += user + system + nice + idle
        }
        defer { prevTicks = (busy, total) }
        guard let prev = prevTicks, total > prev.total, busy >= prev.busy else { return nil }
        return Double(busy - prev.busy) / Double(total - prev.total)
    }

    // MARK: Memory

    private func readMemory() -> UInt64? {
        var stats = vm_statistics64()
        var count = mach_msg_type_number_t(MemoryLayout<vm_statistics64_data_t>.size / MemoryLayout<integer_t>.size)
        let kr = withUnsafeMutablePointer(to: &stats) {
            $0.withMemoryRebound(to: integer_t.self, capacity: Int(count)) {
                host_statistics64(mach_host_self(), HOST_VM_INFO64, $0, &count)
            }
        }
        guard kr == KERN_SUCCESS else { return nil }
        let page = UInt64(sysconf(_SC_PAGESIZE))
        // Same definition as Activity Monitor's "Memory Used": app memory + wired + compressed.
        let app = UInt64(stats.internal_page_count) &- UInt64(stats.purgeable_count)
        return (app + UInt64(stats.wire_count) + UInt64(stats.compressor_page_count)) * page
    }

    // MARK: GPU

    private func readGPU() -> Double? {
        var iterator: io_iterator_t = 0
        guard IOServiceGetMatchingServices(kIOMainPortDefault, IOServiceMatching("IOAccelerator"), &iterator) == KERN_SUCCESS else { return nil }
        defer { IOObjectRelease(iterator) }
        var best: Double?
        var entry = IOIteratorNext(iterator)
        while entry != 0 {
            if let props = IORegistryEntryCreateCFProperty(entry, "PerformanceStatistics" as CFString, kCFAllocatorDefault, 0)?
                .takeRetainedValue() as? [String: Any],
               let util = props["Device Utilization %"] as? Int {
                best = max(best ?? 0, Double(util) / 100)
            }
            IOObjectRelease(entry)
            entry = IOIteratorNext(iterator)
        }
        return best
    }

    // MARK: Temperature

    /// Key names differ on every Mac model, so find the CPU temperature sensors once at launch.
    private func discoverTemperatureKeys() {
        DispatchQueue.global(qos: .utility).async {
            let count = Int(smc_key_count())
            var cpuKeys: [String] = []
            var key = [CChar](repeating: 0, count: 5)
            var type = [CChar](repeating: 0, count: 5)
            for i in 0..<count {
                guard smc_key_at(Int32(i), &key, &type) == 0 else { continue }
                let k = String(cString: key), t = String(cString: type)
                guard t == "flt " || t == "sp78" else { continue }
                // Tp/Te = Apple Silicon performance/efficiency cores, TC = Intel CPU.
                guard k.hasPrefix("Tp") || k.hasPrefix("Te") || k.hasPrefix("TC") else { continue }
                let v = smc_read_number(k)
                if v > 5 && v < 130 { cpuKeys.append(k) }
            }
            // A dozen sensors give a stable average; reading every one wastes time.
            DispatchQueue.main.async { self.tempKeys = Array(cpuKeys.prefix(12)) }
        }
    }

    // MARK: Network

    private func readNetwork() {
        let now = Date()
        let totals = net_read_totals()
        defer { prevNet = (totals, now) }
        guard let (prev, at) = prevNet else { return }
        let dt = now.timeIntervalSince(at)
        guard dt > 0.2 else { return }
        let down = totals.ibytes >= prev.ibytes ? Double(totals.ibytes - prev.ibytes) / dt : 0
        let up = totals.obytes >= prev.obytes ? Double(totals.obytes - prev.obytes) / dt : 0
        netDown = down
        netUp = up
        netHistory.removeFirst()
        netHistory.append((down, up))
    }

    // MARK: Battery

    private func readBattery() -> MacBattery? {
        guard let blob = IOPSCopyPowerSourcesInfo()?.takeRetainedValue(),
              let list = IOPSCopyPowerSourcesList(blob)?.takeRetainedValue() as? [CFTypeRef] else { return nil }
        for source in list {
            guard let d = IOPSGetPowerSourceDescription(blob, source)?.takeUnretainedValue() as? [String: Any],
                  (d[kIOPSTypeKey] as? String) == kIOPSInternalBatteryType,
                  let current = d[kIOPSCurrentCapacityKey] as? Int,
                  let max = d[kIOPSMaxCapacityKey] as? Int, max > 0 else { continue }
            return MacBattery(
                level: Double(current) / Double(max),
                charging: d[kIOPSIsChargingKey] as? Bool ?? false,
                pluggedIn: (d[kIOPSPowerSourceStateKey] as? String) == kIOPSACPowerValue
            )
        }
        return nil
    }
}
