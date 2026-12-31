import AppKit
import CoreAudio
import CoreMediaIO
import Darwin
import SwiftUI

/// Knows only whether the mic and cameras are in use, never what they pick up, so macOS asks for
/// no permission.
final class OnAirStore: FeatureStore, @unchecked Sendable {
    static let shared = OnAirStore(.onAir)
    static let sample = OnAirStore(.onAir, sample: true)

    struct Use: Equatable {
        /// The app using it, or the camera's name. macOS doesn't tell which app has a camera.
        var name: String?
        /// nil when it was already on before this widget started looking.
        var since: Date?
    }

    @Published private(set) var mic: Use?
    @Published private(set) var camera: Use?
    /// A headset is running, and this macOS can't tell whether it's listening or only playing.
    @Published private(set) var headset = false
    @Published private(set) var loaded = false
    @Published private(set) var startShortcut = ""
    @Published private(set) var endShortcut = ""
    @Published private(set) var shortcuts: [String]?
    @Published private(set) var shortcutProblem: String?

    private let queue = DispatchQueue(label: "GlassWidgets.onAir", qos: .utility)
    // Used on `queue` only.
    private var listening = false
    private var listeners: [DeskAudioListener] = []
    private var deviceListeners: [AudioObjectID: DeskAudioListener] = [:]
    private var processListeners: [AudioObjectID: DeskAudioListener] = [:]
    private var cameraList: OnAirCameraListener?
    private var cameraListeners: [CMIOObjectID: OnAirCameraListener] = [:]
    // Main thread only.
    private var micRunning = false
    private var announced = false { didSet { if announced != oldValue { save(announced, "announced") } } }
    private var announcement: DispatchWorkItem?

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        guard !sample else { return }
        startShortcut = load("start") ?? ""
        endShortcut = load("end") ?? ""
    }

    /// Listeners do the work. The slow check catches an app taking over a headset that was already
    /// running, and is a safety net otherwise.
    override var interval: TimeInterval { micRunning ? 5 : 60 }
    /// So "how long" is right, and Shortcuts run, when windows cover the desktop.
    override var runsWhenCovered: Bool { true }

    var live: Bool { mic != nil || camera != nil }

    /// For listeners, which mustn't keep the store alive.
    private var refresher: () -> Void { { [weak self] in self?.refreshNow() } }

    override func activeChanged(_ active: Bool) {
        queue.async {
            self.listening = active
            if active {
                let changed = self.refresher
                var selectors = [kAudioHardwarePropertyDevices]
                if #available(macOS 14.2, *) { selectors.append(kAudioHardwarePropertyProcessObjectList) }
                self.listeners = selectors.compactMap { DeskAudioListener(DeskAudio.system, $0, changed: changed) }
                self.cameraList = OnAirCameraListener(CMIOObjectID(kCMIOObjectSystemObject), CMIOObjectPropertySelector(kCMIOHardwarePropertyDevices), changed: changed)
            } else {
                self.listeners = []; self.deviceListeners = [:]; self.processListeners = [:]
                self.cameraList = nil; self.cameraListeners = [:]
            }
        }
        if active {
            refreshNow()
        } else {
            announcement?.cancel()
            // The widget was removed during a call: nothing would turn the light off later.
            if announced { run(endShortcut) }
            announced = false
            headset = false
            mic = nil; camera = nil; loaded = false; micRunning = false
        }
    }

    private struct Snapshot {
        var micRunning = false
        var mic: String??
        var camera: String??
        var headset = false
    }

    override func refresh() async {
        let now = await withCheckedContinuation { done in queue.async { done.resume(returning: self.look()) } }
        publish {
            guard self.active else { return }
            let known = self.loaded
            func next(_ old: Use?, _ found: String??) -> Use? {
                guard let name = found else { return nil }
                return Use(name: name, since: old != nil ? old?.since : known ? Date() : nil)
            }
            let mic = next(self.mic, now.mic), camera = next(self.camera, now.camera)
            if mic != self.mic { self.mic = mic }
            if camera != self.camera { self.camera = camera }
            if self.headset != now.headset { self.headset = now.headset }
            // A call that was on when the app quit may be over by now.
            if !known { self.loaded = true; self.announced = self.live || self.load("announced") == true }
            if now.micRunning != self.micRunning { self.micRunning = now.micRunning; self.updateActive() }
            self.announceLater()
        }
    }

    // MARK: Looking (on `queue`)

    private func look() -> Snapshot {
        var found = Snapshot()
        let changed = self.refresher

        let inputs = DeskAudio.objects(DeskAudio.system, kAudioHardwarePropertyDevices)
            .filter { !DeskAudio.objects($0, kAudioDevicePropertyStreams, kAudioObjectPropertyScopeInput).isEmpty }
        let running = inputs.filter { DeskAudio.flag($0, kAudioDevicePropertyDeviceIsRunningSomewhere) == true }
        found.micRunning = !running.isEmpty
        if listening {
            deviceListeners = deviceListeners.filter { inputs.contains($0.key) }
            for id in inputs where deviceListeners[id] == nil {
                deviceListeners[id] = DeskAudioListener(id, kAudioDevicePropertyDeviceIsRunningSomewhere, changed: changed)
            }
        }

        // A headset that plays music counts as running too, so running alone doesn't mean its mic is on.
        let micOnly = running.contains { DeskAudio.objects($0, kAudioDevicePropertyStreams, kAudioObjectPropertyScopeOutput).isEmpty }
        if #available(macOS 14.2, *) {
            let processes = DeskAudio.objects(DeskAudio.system, kAudioHardwarePropertyProcessObjectList)
            if listening {
                processListeners = processListeners.filter { processes.contains($0.key) }
                for id in processes where processListeners[id] == nil {
                    processListeners[id] = DeskAudioListener(id, kAudioProcessPropertyIsRunningInput, changed: changed)
                }
            }
            let users = processes.filter { DeskAudio.flag($0, kAudioProcessPropertyIsRunningInput) == true }
            if !running.isEmpty, !users.isEmpty {
                let names = users.compactMap { id in
                    Self.appName(pid: DeskAudio.value(id, kAudioProcessPropertyPID, as: pid_t.self) ?? 0, bundleID: DeskAudio.text(id, kAudioProcessPropertyBundleID))
                }
                found.mic = .some(Self.joined(names))
            } else if micOnly {
                found.mic = .some(nil)
            }
        } else if micOnly {
            found.mic = .some(nil)
        } else if !running.isEmpty {
            // Before 14.2 there's no telling whether a headset is listening or only playing.
            found.headset = true
        }

        let cameras = OnAirCamera.all()
        if listening {
            cameraListeners = cameraListeners.filter { cameras.contains($0.key) }
            for id in cameras where cameraListeners[id] == nil {
                cameraListeners[id] = OnAirCameraListener(id, CMIOObjectPropertySelector(kCMIODevicePropertyDeviceIsRunningSomewhere), changed: changed)
            }
        }
        if let on = cameras.first(where: OnAirCamera.isRunning) { found.camera = .some(OnAirCamera.name(on)) }
        return found
    }

    /// "Zoom", or "Zoom +1" when several apps listen.
    static func joined(_ names: [String]) -> String? {
        var unique: [String] = []
        for n in names where !unique.contains(n) { unique.append(n) }
        guard let first = unique.first else { return nil }
        return unique.count > 1 ? "\(first) +\(unique.count - 1)" : first
    }

    /// The name a person would use. Calls and browsers use the mic from helper processes.
    static func appName(pid: pid_t, bundleID: String?) -> String? {
        switch bundleID {
        case "com.apple.avconferenced", "com.apple.TelephonyUtilities": return "FaceTime"
        case "com.apple.CoreSpeech", "com.apple.assistantd", "com.apple.Siri": return "Siri"
        case "com.apple.WebKit.GPU": return "Web page"
        default: break
        }
        var current = pid
        for _ in 0..<8 where current > 1 {
            if let app = NSRunningApplication(processIdentifier: current), app.activationPolicy != .prohibited, let name = app.localizedName { return name }
            guard let parent = OpenIn.parentPID(current) else { break }
            current = parent
        }
        if let id = bundleID.flatMap(mainBundleID), let app = NSRunningApplication.runningApplications(withBundleIdentifier: id).first { return app.localizedName }
        var buffer = [CChar](repeating: 0, count: 256)
        guard proc_name(pid, &buffer, UInt32(buffer.count)) > 0 else { return nil }
        return String(cString: buffer)
    }

    /// com.google.Chrome.helper.renderer → com.google.Chrome
    static func mainBundleID(_ id: String) -> String? {
        guard let r = id.range(of: ".helper", options: .caseInsensitive) else { return nil }
        return String(id[..<r.lowerBound])
    }

    // MARK: Shortcuts

    /// Apps try the mic for a moment (opening their sound settings, joining a call), so a change has
    /// to last before a Shortcut runs. Main thread.
    private func announceLater() {
        announcement?.cancel()
        guard live != announced else { return }
        let work = DispatchWorkItem { [weak self] in
            guard let self, self.live != self.announced else { return }
            self.announced = self.live
            self.run(self.live ? self.startShortcut : self.endShortcut)
        }
        announcement = work
        DispatchQueue.main.asyncAfter(deadline: .now() + (live ? 1.5 : 4), execute: work)
    }

    private func run(_ shortcut: String) {
        guard !shortcut.isEmpty else { return }
        Task.detached(priority: .utility) {
            let reply = await Shell.run("/usr/bin/shortcuts", ["run", "--", shortcut], timeout: 60)
            self.publish { self.shortcutProblem = reply?.ok == true ? nil : "The Shortcut \u{201C}\(shortcut)\u{201D} didn't finish the last time it ran." }
        }
    }

    func setShortcut(_ name: String, start: Bool) {
        if start { startShortcut = name; save(name, "start") } else { endShortcut = name; save(name, "end") }
        shortcutProblem = nil
    }

    func listShortcuts() {
        guard !isSample else { return }
        Task.detached(priority: .userInitiated) {
            let reply = await Shell.run("/usr/bin/shortcuts", ["list"], timeout: 15)
            let names = (reply?.out ?? "").split(separator: "\n").map(String.init).sorted { $0.localizedStandardCompare($1) == .orderedAscending }
            self.publish { self.shortcuts = names }
        }
    }

    // MARK: Words

    static func elapsed(_ since: Date?, at now: Date) -> String? {
        guard let since else { return nil }
        let minutes = Int(now.timeIntervalSince(since) / 60)
        if minutes < 1 { return "just now" }
        return minutes < 60 ? "\(minutes) min" : "\(minutes / 60)h \(minutes % 60)m"
    }

    override func glance(at now: Date) -> Glance {
        let sign = AnyView(OnAirSign(live: live, width: 112))
        guard loaded else { return Glance(value: "", caption: "one moment", art: .view(sign)) }
        guard live else { return Glance(value: "", caption: headset ? "headset in use" : "mic and camera off", art: .view(sign)) }
        let who = mic?.name ?? (mic != nil && camera != nil ? "mic and camera" : mic != nil ? "microphone" : "camera")
        let time = Self.elapsed([mic?.since, camera?.since].compactMap { $0 }.min(), at: now)
        return Glance(value: "", caption: [who, time].compactMap { $0 }.joined(separator: ", "), art: .view(sign), alert: true)
    }

    override func loadSample() {
        loaded = true
        mic = Use(name: "Zoom", since: Date().addingTimeInterval(-12 * 60 - 20))
        camera = Use(name: "FaceTime HD Camera", since: Date().addingTimeInterval(-11 * 60 - 40))
    }
}

/// CoreMediaIO's camera list. Reading it needs no camera permission.
private enum OnAirCamera {
    static func address(_ selector: CMIOObjectPropertySelector) -> CMIOObjectPropertyAddress {
        CMIOObjectPropertyAddress(mSelector: selector, mScope: CMIOObjectPropertyScope(kCMIOObjectPropertyScopeGlobal),
                                  mElement: CMIOObjectPropertyElement(kCMIOObjectPropertyElementMain))
    }

    static func all() -> [CMIOObjectID] {
        var a = address(CMIOObjectPropertySelector(kCMIOHardwarePropertyDevices)), size: UInt32 = 0, used: UInt32 = 0
        let system = CMIOObjectID(kCMIOObjectSystemObject)
        guard CMIOObjectGetPropertyDataSize(system, &a, 0, nil, &size) == noErr, size > 0 else { return [] }
        var ids = [CMIOObjectID](repeating: 0, count: Int(size) / MemoryLayout<CMIOObjectID>.size)
        guard CMIOObjectGetPropertyData(system, &a, 0, nil, size, &used, &ids) == noErr else { return [] }
        return Array(ids.prefix(Int(used) / MemoryLayout<CMIOObjectID>.size)).filter { $0 != 0 }
    }

    static func isRunning(_ id: CMIOObjectID) -> Bool {
        var a = address(CMIOObjectPropertySelector(kCMIODevicePropertyDeviceIsRunningSomewhere)), used: UInt32 = 0, on: UInt32 = 0
        return CMIOObjectGetPropertyData(id, &a, 0, nil, UInt32(MemoryLayout<UInt32>.size), &used, &on) == noErr && on != 0
    }

    static func name(_ id: CMIOObjectID) -> String? {
        var a = address(CMIOObjectPropertySelector(kCMIOObjectPropertyName)), used: UInt32 = 0
        var s: Unmanaged<CFString>?
        guard CMIOObjectGetPropertyData(id, &a, 0, nil, UInt32(MemoryLayout<Unmanaged<CFString>?>.size), &used, &s) == noErr else { return nil }
        return s?.takeRetainedValue() as String?
    }
}

private let onAirCameraChanged: CMIOObjectPropertyListenerProc = { _, _, _, pointer in
    DeskCallback.call(pointer)
    return OSStatus(noErr)
}

/// `DeskAudioListener` for cameras.
private final class OnAirCameraListener {
    private let object: CMIOObjectID
    private var address: CMIOObjectPropertyAddress
    private let pointer: UnsafeMutableRawPointer
    private var added = true

    init?(_ object: CMIOObjectID, _ selector: CMIOObjectPropertySelector, changed: @escaping () -> Void) {
        self.object = object
        address = OnAirCamera.address(selector)
        pointer = DeskCallback(changed).retained()
        if CMIOObjectAddPropertyListener(object, &address, onAirCameraChanged, pointer) != noErr {
            DeskCallback.releaseLater(pointer)
            added = false
            return nil
        }
    }

    deinit {
        guard added else { return }
        CMIOObjectRemovePropertyListener(object, &address, onAirCameraChanged, pointer)
        DeskCallback.releaseLater(pointer)
    }
}

/// The studio sign: lit when live, dark glass when not.
private struct OnAirSign: View {
    let live: Bool
    var width: CGFloat

    var body: some View {
        let height = width * 0.4, shape = RoundedRectangle(cornerRadius: height * 0.24, style: .continuous)
        ZStack {
            if live {
                shape.fill(G.alert).shadow(color: G.alert.opacity(0.55), radius: width * 0.11)
                shape.strokeBorder(Color.black.opacity(0.28), lineWidth: 1).padding(height * 0.09)
            } else {
                shape.fill(Color.white.opacity(0.05))
                shape.strokeBorder(Color.white.opacity(0.2), lineWidth: 1)
                shape.strokeBorder(Color.white.opacity(0.08), lineWidth: 1).padding(height * 0.09)
            }
            Text("ON AIR").font(.system(size: height * 0.44, weight: .bold, design: .rounded)).tracking(width * 0.015)
                .foregroundStyle(live ? Color.black.opacity(0.82) : Color.white.opacity(0.2))
                .lineLimit(1)
                .fixedSize()
        }
        .frame(width: width, height: height)
        .animation(.easeOut(duration: 0.35), value: live)
        .accessibilityElement()
        .accessibilityLabel(live ? "On air" : "Off air")
    }
}

struct OnAirWidget: FeatureWidget {
    static let shared = OnAirStore.shared
    static let sample = OnAirStore.sample
    static var options: AnyView? { AnyView(OnAirOptions(store: .shared)) }
    @ObservedObject var store: OnAirStore

    var body: some View {
        TimelineView(.periodic(from: .now, by: 30)) { context in
            VStack(alignment: .leading, spacing: 0) {
                WidgetHeader("On Air", "record.circle")
                Spacer(minLength: 0)
                OnAirSign(live: store.live, width: 118).frame(maxWidth: .infinity)
                Spacer(minLength: 0)
                if !store.loaded {
                    line("mic", "Checking…", nil, on: false)
                } else {
                    let unsure = store.mic == nil && store.headset
                    line(unsure ? "headphones" : store.mic == nil ? "mic.slash" : "mic.fill",
                         unsure ? "Headset in use" : store.mic.map { $0.name ?? "Microphone" } ?? "Mic off",
                         OnAirStore.elapsed(store.mic?.since, at: context.date), on: store.mic != nil)
                        .help(unsure ? "This version of macOS can't tell whether its mic is on" : "")
                    line(store.camera == nil ? "video.slash" : "video.fill", store.camera == nil ? "Camera off" : "Camera",
                         OnAirStore.elapsed(store.camera?.since, at: context.date), on: store.camera != nil)
                        .help(store.camera?.name ?? "")
                }
            }
        }
    }

    private func line(_ symbol: String, _ text: String, _ time: String?, on: Bool) -> some View {
        HStack(spacing: 5) {
            Image(systemName: symbol).font(.system(size: 10, weight: .medium)).frame(width: 15)
            Text(text).font(on ? G.bodyStrong : G.body).lineLimit(1)
            Spacer(minLength: 2)
            if let time { Text(time).font(G.number(10.5, weight: .medium)).foregroundStyle(G.secondary).lineLimit(1).fixedSize() }
        }
        .foregroundStyle(on ? G.primary : G.secondary)
        .frame(height: 18)
    }
}

private struct OnAirOptions: View {
    @ObservedObject var store: OnAirStore

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            picker("When you go live, run", store.startShortcut, start: true)
            picker("When you're done, run", store.endShortcut, start: false)
            if let problem = store.shortcutProblem { DeskNote(problem) }
            DeskNote("These are Shortcuts from the Shortcuts app, for a Focus or a desk light. They run a few seconds after your mic or camera turns on or off.")
            DeskNote("This widget only sees that a mic or camera is on, never what it picks up. macOS doesn't tell apps who is using a camera.")
        }
        .font(.system(size: 12.5))
        .onAppear { store.listShortcuts() }
    }

    private func picker(_ title: String, _ chosen: String, start: Bool) -> some View {
        Picker(title, selection: Binding(get: { chosen }, set: { store.setShortcut($0, start: start) })) {
            Text("Nothing").tag("")
            if !chosen.isEmpty, store.shortcuts?.contains(chosen) != true { Text(chosen).tag(chosen) }
            ForEach(Array(Set(store.shortcuts ?? [])).sorted(), id: \.self) { Text($0).tag($0) }
        }
    }
}
