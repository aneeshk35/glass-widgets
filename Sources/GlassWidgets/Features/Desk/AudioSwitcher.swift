import AudioToolbox
import CoreAudio
import SwiftUI

final class AudioSwitcherStore: FeatureStore, @unchecked Sendable {
    static let shared = AudioSwitcherStore(.audioSwitcher)
    static let sample = AudioSwitcherStore(.audioSwitcher, sample: true)

    enum Side: CaseIterable {
        case output, input
        fileprivate var scope: AudioObjectPropertyScope { self == .output ? kAudioObjectPropertyScopeOutput : kAudioObjectPropertyScopeInput }
        fileprivate var selector: AudioObjectPropertySelector {
            self == .output ? kAudioHardwarePropertyDefaultOutputDevice : kAudioHardwarePropertyDefaultInputDevice
        }
        var title: String { self == .output ? "Speaker" : "Mic" }
        var symbol: String { self == .output ? "hifispeaker" : "mic" }
    }

    struct Device: Identifiable, Equatable {
        var id: AudioObjectID
        var name: String
        var symbol: String
    }

    struct State: Equatable {
        var devices: [Device] = []
        var current: AudioObjectID?
        /// nil when the device has no volume the Mac can set (HDMI, many audio interfaces).
        var volume: Double?
        /// nil when the device can't be muted by the Mac.
        var muted: Bool?
        var device: Device? { devices.first { $0.id == current } }
    }

    @Published private(set) var output = State()
    @Published private(set) var input = State()
    @Published private(set) var loaded = false
    @Published private(set) var problem: String?

    /// All CoreAudio calls: some wait for the audio system, so never on the main thread.
    private let queue = DispatchQueue(label: "GlassWidgets.audioSwitcher", qos: .userInitiated)
    // Used on `queue` only.
    private var listening = false
    private var listeners: [DeskAudioListener] = []
    private var levelListeners: [DeskAudioListener] = []
    private var levelDevices: [AudioObjectID?] = []
    // Main thread only.
    private var slid = Date.distantPast
    private var pending: [Side: Double] = [:]

    override var interval: TimeInterval { .infinity }

    subscript(side: Side) -> State {
        get { side == .output ? output : input }
        set { if side == .output { output = newValue } else { input = newValue } }
    }

    /// For listeners, which mustn't keep the store alive.
    private var refresher: () -> Void { { [weak self] in self?.refreshNow() } }

    override func activeChanged(_ active: Bool) {
        queue.async {
            self.listening = active
            if active {
                let changed = self.refresher
                self.listeners = [kAudioHardwarePropertyDevices, kAudioHardwarePropertyDefaultOutputDevice, kAudioHardwarePropertyDefaultInputDevice]
                    .compactMap { DeskAudioListener(DeskAudio.system, $0, changed: changed) }
            } else {
                self.listeners = []
                self.levelListeners = []
                self.levelDevices = []
            }
        }
        if active { refreshNow() }
    }

    override func refresh() async {
        let (out, mic) = await withCheckedContinuation { done in
            queue.async {
                let out = Self.read(.output), mic = Self.read(.input)
                self.followLevels(out.current, mic.current)
                done.resume(returning: (out, mic))
            }
        }
        publish {
            var out = out, mic = mic
            // While the person drags a slider, their finger is right and an older reading isn't.
            if Date().timeIntervalSince(self.slid) < 0.5 {
                if out.current == self.output.current, out.volume != nil { out.volume = self.output.volume }
                if mic.current == self.input.current, mic.volume != nil { mic.volume = self.input.volume }
            }
            if self.output != out { self.output = out }
            if self.input != mic { self.input = mic }
            if !self.loaded { self.loaded = true }
        }
    }

    private func followLevels(_ devices: AudioObjectID?...) {
        guard listening, devices != levelDevices else { return }
        levelDevices = devices
        let changed = self.refresher
        levelListeners = zip(Side.allCases, devices).flatMap { side, device -> [DeskAudioListener] in
            guard let device else { return [] }
            return [kAudioHardwareServiceDeviceProperty_VirtualMainVolume, kAudioDevicePropertyMute]
                .compactMap { DeskAudioListener(device, $0, side.scope, changed: changed) }
        }
    }

    private static func read(_ side: Side) -> State {
        var state = State()
        for id in DeskAudio.objects(DeskAudio.system, kAudioHardwarePropertyDevices) {
            // The same list System Settings shows: devices with streams that may become the default.
            guard !DeskAudio.objects(id, kAudioDevicePropertyStreams, side.scope).isEmpty,
                  DeskAudio.flag(id, kAudioDevicePropertyDeviceCanBeDefaultDevice, side.scope) == true,
                  DeskAudio.flag(id, kAudioDevicePropertyIsHidden) != true,
                  let name = DeskAudio.text(id, kAudioObjectPropertyName) else { continue }
            let transport = DeskAudio.value(id, kAudioDevicePropertyTransportType, as: UInt32.self) ?? 0
            state.devices.append(Device(id: id, name: name, symbol: symbol(name, transport: transport, side: side)))
        }
        state.devices.sort { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
        state.current = DeskAudio.value(DeskAudio.system, side.selector, as: AudioObjectID.self).flatMap { $0 == kAudioObjectUnknown ? nil : $0 }
        guard let current = state.current else { return state }
        if DeskAudio.canSet(current, kAudioHardwareServiceDeviceProperty_VirtualMainVolume, side.scope) {
            state.volume = DeskAudio.value(current, kAudioHardwareServiceDeviceProperty_VirtualMainVolume, side.scope, as: Float32.self).map(Double.init)
        }
        if DeskAudio.canSet(current, kAudioDevicePropertyMute, side.scope) {
            state.muted = DeskAudio.flag(current, kAudioDevicePropertyMute, side.scope)
        }
        return state
    }

    static func symbol(_ name: String, transport: UInt32, side: Side) -> String {
        let n = name.lowercased()
        if n.contains("airpods max") { return "airpodsmax" }
        if n.contains("airpods pro") { return "airpodspro" }
        if n.contains("airpods") { return "airpods" }
        if n.contains("homepod") { return "homepod" }
        if n.contains("iphone") { return "iphone" }
        if n.contains("headphone") || n.contains("headset") { return "headphones" }
        switch transport {
        case kAudioDeviceTransportTypeBuiltIn: return side == .output ? "laptopcomputer" : "mic"
        case kAudioDeviceTransportTypeBluetooth, kAudioDeviceTransportTypeBluetoothLE: return "headphones"
        case kAudioDeviceTransportTypeHDMI, kAudioDeviceTransportTypeDisplayPort: return "display"
        case kAudioDeviceTransportTypeAirPlay: return "airplayaudio"
        case kAudioDeviceTransportTypeVirtual, kAudioDeviceTransportTypeAggregate: return "waveform"
        default: return side == .output ? "hifispeaker" : "mic"
        }
    }

    /// The current device is always on the first page.
    static func ordered(_ state: State, first size: Int) -> [Device] {
        guard let i = state.devices.firstIndex(where: { $0.id == state.current }), i >= size else { return state.devices }
        var all = state.devices
        all.insert(all.remove(at: i), at: size - 1)
        return all
    }

    // MARK: Actions (main thread)

    func use(_ device: Device, for side: Side) {
        guard !isSample, self[side].current != device.id else { return }
        queue.async {
            // The list may be older than the device's unplugging, and ids can be handed out again.
            let ok = DeskAudio.text(device.id, kAudioObjectPropertyName) == device.name
                && DeskAudio.set(DeskAudio.system, side.selector, to: device.id)
            self.publish { self.tell(ok ? nil : "Couldn't switch to \(device.name)") }
            self.refreshNow()
        }
    }

    private func tell(_ text: String?) {
        problem = text
        guard text != nil else { return }
        DispatchQueue.main.asyncAfter(deadline: .now() + 4) { if self.problem == text { self.problem = nil } }
    }

    func setVolume(_ volume: Double, for side: Side) {
        guard !isSample, let device = self[side].current, self[side].volume != nil else { return }
        slid = Date()
        self[side].volume = volume
        let unmute = self[side].muted == true && volume > 0
        if unmute { self[side].muted = false }
        // Dragging asks many times a second: only the newest value is worth sending.
        let waiting = pending[side] != nil
        pending[side] = volume
        guard !waiting else { return }
        queue.async {
            guard let newest = DispatchQueue.main.sync(execute: { self.pending.removeValue(forKey: side) }) else { return }
            if unmute { DeskAudio.set(device, kAudioDevicePropertyMute, side.scope, to: UInt32(0)) }
            DeskAudio.set(device, kAudioHardwareServiceDeviceProperty_VirtualMainVolume, side.scope, to: Float32(newest))
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.6) { self.refreshNow() }
    }

    func toggleMute(_ side: Side) {
        guard !isSample, let device = self[side].current, let muted = self[side].muted else { return }
        self[side].muted = !muted
        queue.async {
            DeskAudio.set(device, kAudioDevicePropertyMute, side.scope, to: UInt32(muted ? 0 : 1))
            self.refreshNow()
        }
    }

    // MARK: Simple look

    override func glance(at now: Date) -> Glance {
        guard loaded else { return Glance(value: "", caption: "one moment", art: .symbol("hifispeaker")) }
        guard let device = output.device else { return Glance(value: "", caption: "no speaker", art: .symbol("speaker.slash")) }
        return Glance(value: "", caption: device.name, art: .view(AnyView(AudioSwitcherDial(state: output))))
    }

    override func loadSample() {
        loaded = true
        output = State(devices: [Device(id: 1, name: "AirPods Pro", symbol: "airpodspro"),
                                 Device(id: 2, name: "MacBook Pro Speakers", symbol: "laptopcomputer"),
                                 Device(id: 3, name: "Studio Display Speakers", symbol: "display")],
                       current: 1, volume: 0.62, muted: false)
        input = State(devices: [Device(id: 1, name: "AirPods Pro", symbol: "airpodspro"),
                                Device(id: 4, name: "MacBook Pro Microphone", symbol: "mic"),
                                Device(id: 5, name: "Shure MV7", symbol: "mic")],
                      current: 5, volume: 0.8, muted: false)
    }
}

/// The simple look: the device in use, inside a ring that shows how loud it is.
private struct AudioSwitcherDial: View {
    let state: AudioSwitcherStore.State

    var body: some View {
        let muted = state.muted == true
        ZStack {
            if let v = state.volume { RingGauge(value: muted ? 0 : v, lineWidth: 3) }
            Image(systemName: muted ? "speaker.slash" : state.device?.symbol ?? "hifispeaker")
                .font(.system(size: state.volume == nil ? 42 : 30, weight: .light))
                .foregroundStyle(muted ? G.secondary : G.primary)
        }
    }
}

struct AudioSwitcherWidget: FeatureWidget {
    static let shared = AudioSwitcherStore.shared
    static let sample = AudioSwitcherStore.sample
    @ObservedObject var store: AudioSwitcherStore

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .top, spacing: 16) {
                AudioSwitcherColumn(store: store, side: .output)
                AudioSwitcherColumn(store: store, side: .input)
            }
        }
        .overlay(alignment: .bottom) {
            if let problem = store.problem {
                Text(problem).font(G.caption).foregroundStyle(G.alert).lineLimit(1)
                    .padding(.horizontal, 10).frame(height: 20).background(Capsule().fill(Color.black.opacity(0.75)))
            }
        }
    }
}

private struct AudioSwitcherColumn: View {
    @ObservedObject var store: AudioSwitcherStore
    let side: AudioSwitcherStore.Side
    @State private var page = 0

    var body: some View {
        let state = store[side], hasLevel = state.volume != nil || state.muted != nil
        let size = hasLevel ? 4 : 5
        let shown = DeskPager.slice(AudioSwitcherStore.ordered(state, first: size), page: page, per: size)
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader(side.title, side.symbol) { DeskPager(page: $page, pages: DeskPager.pages(state.devices.count, per: size)) }
                .padding(.bottom, 5)
            if !store.loaded {
                hint("One moment…")
            } else if state.devices.isEmpty {
                hint(side == .output ? "No speakers connected" : "No microphone connected")
            }
            ForEach(shown) { device in
                let on = device.id == state.current
                WidgetRow(device.name, mark: .dot(on ? .white : G.track), strong: on, action: { store.use(device, for: side) }) { EmptyView() }
                    .opacity(on ? 1 : 0.7)
                    .help(on ? "\(device.name), in use" : "Switch to \(device.name)")
                    .accessibilityAddTraits(on ? .isSelected : [])
            }
            Spacer(minLength: 0)
            if hasLevel { level(state) }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
    }

    private func hint(_ text: String) -> some View {
        Text(text).font(G.body).foregroundStyle(G.secondary).lineLimit(2).padding(.top, 4)
    }

    private func level(_ state: AudioSwitcherStore.State) -> some View {
        let muted = state.muted == true
        let symbol = side == .output ? (muted ? "speaker.slash.fill" : "speaker.wave.2.fill") : (muted ? "mic.slash.fill" : "mic.fill")
        return HStack(spacing: 6) {
            if state.muted != nil {
                IconButton(symbol, muted ? "Turn sound back on" : "Mute", size: 9.5) { store.toggleMute(side) }
            } else {
                Image(systemName: symbol).font(.system(size: 9.5, weight: .semibold)).foregroundStyle(G.secondary).frame(width: 18)
            }
            if let volume = state.volume {
                AudioSwitcherSlider(value: volume, dimmed: muted, label: side == .output ? "Volume" : "Microphone level") { store.setVolume($0, for: side) }
                Text(muted ? "off" : "\(Int((volume * 100).rounded()))").font(G.number(10.5, weight: .medium)).foregroundStyle(G.secondary)
                    .frame(width: 22, alignment: .trailing)
            } else {
                Text(muted ? "Muted" : "On").font(G.caption).foregroundStyle(G.secondary)
            }
        }
        .frame(height: 20)
    }
}

/// A slim slider. Its drag wins over the one that moves the widget.
private struct AudioSwitcherSlider: View {
    let value: Double
    let dimmed: Bool
    let label: String
    let changed: (Double) -> Void

    var body: some View {
        GeometryReader { geo in
            let w = max(geo.size.width, 1)
            ZStack(alignment: .leading) {
                Capsule().fill(G.track).frame(height: 4)
                Capsule().fill(Color.white.opacity(dimmed ? 0.3 : 0.88)).frame(width: max(4, w * min(max(value, 0), 1)), height: 4)
                Circle().fill(Color.white.opacity(dimmed ? 0.5 : 1)).frame(width: 9, height: 9).offset(x: (w - 9) * min(max(value, 0), 1))
            }
            .frame(maxHeight: .infinity)
            .contentShape(Rectangle())
            .highPriorityGesture(DragGesture(minimumDistance: 0).onChanged { changed(min(max($0.location.x / w, 0), 1)) })
        }
        .accessibilityElement()
        .accessibilityLabel(label)
        .accessibilityValue("\(Int((value * 100).rounded())) percent")
        .accessibilityAdjustableAction { changed(min(max(value + ($0 == .increment ? 0.06 : -0.06), 0), 1)) }
    }
}
