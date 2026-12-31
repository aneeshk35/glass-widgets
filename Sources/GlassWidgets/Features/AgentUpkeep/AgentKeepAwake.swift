import Combine
import IOKit.ps
import IOKit.pwr_mgt
import SwiftUI

/// Stops the Mac from sleeping on its own while agents work, or for an hour or two. The screen can
/// still turn off, and closing the lid still puts it to sleep.
final class AgentKeepAwakeStore: FeatureStore {
    static let shared = AgentKeepAwakeStore(.agentKeepAwake)
    static let sample = AgentKeepAwakeStore(.agentKeepAwake, sample: true)

    enum Mode: String, Codable, CaseIterable {
        case off, agents, oneHour, twoHours
        var title: String {
            switch self {
            case .off: return "Off"
            case .agents: return "Agents"
            case .oneHour: return "1 h"
            case .twoHours: return "2 h"
            }
        }
        var help: String {
            switch self {
            case .off: return "Sleep as usual"
            case .agents: return "Stay awake while an agent works"
            case .oneHour: return "Stay awake for 1 hour"
            case .twoHours: return "Stay awake for 2 hours"
            }
        }
        var length: TimeInterval? { self == .oneHour ? 3600 : self == .twoHours ? 7200 : nil }
    }
    enum Why: Equatable { case off, noAgents, working(Int), timed, lowBattery, failed }

    static let batteryFloor = 0.15

    @Published private(set) var mode = Mode.off
    @Published private(set) var until: Date?
    @Published private(set) var why = Why.off
    private var working = 0
    private var assertion: IOPMAssertionID?
    private var sessions: AnyCancellable?
    private var end: Timer?

    var awake: Bool { isSample ? true : assertion != nil }

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        guard !sample else { return }
        mode = load("mode") ?? .off
        until = load("until")
        if mode.length != nil, until.map({ $0 <= Date() }) ?? true { mode = .off; until = nil }
    }

    /// Only the battery needs a look now and then. Agents and the timer report by themselves.
    override var interval: TimeInterval { mode == .off ? .infinity : 60 }
    override var runsWhenCovered: Bool { mode != .off }
    override var glanceInterval: TimeInterval { 20 }

    override func activeChanged(_ active: Bool) {
        if active {
            sessions = Services.shared.ai.$sessions.receive(on: DispatchQueue.main).sink { [weak self] list in
                guard let self else { return }
                let n = list.filter(\.working).count
                if n != self.working { self.working = n; self.update() }
            }
        } else {
            sessions = nil
            working = 0
        }
        update()
    }

    override func refresh() async { publish { self.update() } }

    func set(_ mode: Mode) {
        guard !isSample else { return }
        self.mode = mode
        until = mode.length.map { Date().addingTimeInterval($0) }
        save(mode, "mode")
        save(until, "until")
        updateActive()
        update()
    }

    static func decide(mode: Mode, working: Int, until: Date?, now: Date, battery: Double?) -> Why {
        switch mode {
        case .off: return .off
        case .agents: if working == 0 { return .noAgents }
        case .oneHour, .twoHours: if until.map({ $0 <= now }) ?? true { return .off }
        }
        if let battery, battery < batteryFloor { return .lowBattery }
        return mode == .agents ? .working(working) : .timed
    }

    /// Takes or drops the assertion to match. Main thread.
    private func update() {
        guard !isSample else { return }
        let now = Date()
        if mode.length != nil, until.map({ $0 <= now }) ?? true {
            mode = .off
            until = nil
            save(mode, "mode")
            save(until, "until")
            // Not from inside `updateActive`, which may be what called this.
            DispatchQueue.main.async { self.updateActive() }
        }
        var next = enabled ? Self.decide(mode: mode, working: working, until: until, now: now, battery: Self.batteryLevel()) : .off
        switch next {
        case .working, .timed: if !hold() { next = .failed }
        default: release()
        }
        end?.invalidate()
        end = nil
        if let until {
            let t = Timer(fire: until, interval: 0, repeats: false) { [weak self] _ in self?.update() }
            RunLoop.main.add(t, forMode: .common)
            end = t
        }
        if next != why { why = next }
    }

    private func hold() -> Bool {
        if assertion != nil { return true }
        var id: IOPMAssertionID = 0
        guard IOPMAssertionCreateWithName(kIOPMAssertionTypePreventUserIdleSystemSleep as CFString, IOPMAssertionLevel(kIOPMAssertionLevelOn),
                                          "Glass Widgets: keeping your Mac awake" as CFString, &id) == kIOReturnSuccess else { return false }
        assertion = id
        return true
    }

    private func release() {
        guard let id = assertion else { return }
        IOPMAssertionRelease(id)
        assertion = nil
    }

    /// 0...1 while running on the battery, nil when plugged in or without one.
    static func batteryLevel() -> Double? {
        guard let blob = IOPSCopyPowerSourcesInfo()?.takeRetainedValue(),
              let list = IOPSCopyPowerSourcesList(blob)?.takeRetainedValue() as? [CFTypeRef] else { return nil }
        for source in list {
            guard let d = IOPSGetPowerSourceDescription(blob, source)?.takeUnretainedValue() as? [String: Any],
                  d[kIOPSTypeKey] as? String == kIOPSInternalBatteryType, d[kIOPSPowerSourceStateKey] as? String == kIOPSBatteryPowerValue,
                  let current = d[kIOPSCurrentCapacityKey] as? Int, let full = d[kIOPSMaxCapacityKey] as? Int, full > 0 else { continue }
            return Double(current) / Double(full)
        }
        return nil
    }

    override func loadSample() { mode = .agents; why = .working(2) }

    var headline: String {
        switch why {
        case .working, .timed: return "Awake"
        case .off, .noAgents: return "Sleeps as usual"
        case .lowBattery: return "Battery low"
        case .failed: return "Didn't work"
        }
    }

    var detail: String {
        switch why {
        case .off: return "Pick when to stay awake"
        case .noAgents: return "No agent is working"
        case .working(let n): return n == 1 ? "1 agent is working" : "\(n) agents are working"
        case .timed: return until.map { "Until \($0.formatted(date: .omitted, time: .shortened))" } ?? ""
        case .lowBattery: return "Can sleep below 15%"
        case .failed: return "macOS said no"
        }
    }

    override func glance(at now: Date) -> Glance {
        switch why {
        case .working(let n): return Glance(value: "", caption: n == 1 ? "awake for 1 agent" : "awake for \(n) agents", art: .symbol("cup.and.saucer.fill"))
        case .timed:
            let left = max(0, until?.timeIntervalSince(now) ?? 0)
            let minutes = Int((left / 60).rounded(.up))
            return Glance(value: minutes >= 60 ? "\(minutes / 60):\(String(format: "%02d", minutes % 60))" : "\(minutes)", unit: minutes >= 60 ? nil : "m",
                          caption: "staying awake", art: .ring(left / (mode.length ?? 3600)))
        case .noAgents: return Glance(value: "", caption: "waiting for agents", art: .symbol("cup.and.saucer"))
        case .off: return Glance(value: "", caption: "sleeps as usual", art: .symbol("moon.zzz"))
        case .lowBattery: return Glance(value: "", caption: "battery low, can sleep", art: .symbol("battery.25percent"), alert: true)
        case .failed: return Glance(value: "", caption: "couldn't keep awake", art: .symbol("exclamationmark"), alert: true)
        }
    }
}

struct AgentKeepAwakeWidget: FeatureWidget {
    static let shared = AgentKeepAwakeStore.shared
    static let sample = AgentKeepAwakeStore.sample
    static var options: AnyView? { AnyView(AgentKeepAwakeOptions()) }
    @ObservedObject var store: AgentKeepAwakeStore

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Keep-Awake", store.awake ? "cup.and.saucer.fill" : "cup.and.saucer")
            Spacer(minLength: 0)
            Text(store.headline).font(.system(size: store.awake ? 22 : 15, weight: .semibold, design: .rounded))
                .foregroundStyle(store.why == .lowBattery || store.why == .failed ? G.alert : G.primary).lineLimit(1).minimumScaleFactor(0.8)
            Text(store.detail).font(G.caption).foregroundStyle(G.secondary).lineLimit(1).padding(.top, 2)
            Spacer(minLength: 0)
            HStack(spacing: 0) {
                ForEach(AgentKeepAwakeStore.Mode.allCases, id: \.self) { m in
                    Button { store.set(m) } label: {
                        Text(m.title).font(.system(size: 10, weight: .semibold)).fixedSize()
                            .foregroundStyle(store.mode == m ? Color.black.opacity(0.85) : G.secondary)
                            .frame(width: m == .agents ? 45 : 28, height: 18)
                            .background(Capsule().fill(store.mode == m ? Color.white.opacity(0.9) : .clear))
                            .contentShape(Capsule())
                    }
                    .buttonStyle(.plain)
                    .help(m.help)
                    .accessibilityAddTraits(store.mode == m ? .isSelected : [])
                }
            }
            .background(Capsule().fill(G.chip))
        }
    }
}

private struct AgentKeepAwakeOptions: View {
    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("Leave the lid open. Closing it puts a MacBook to sleep, and this widget can't prevent that.")
                .font(G.bodyStrong)
            Text("\"Agents\" keeps your Mac awake while Claude Code or Codex is working, and lets go the moment they finish or wait for you. The screen can still turn off.")
            Text("On battery power it stops below 15%, so a long run can't drain your Mac.")
        }
        .font(G.body)
        .fixedSize(horizontal: false, vertical: true)
    }
}
