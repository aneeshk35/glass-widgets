import AppKit
import Combine
import SwiftUI

/// Data source of one widget (or shared by a few). Subclasses override `refresh` and `glance`.
///
/// `refresh` runs off the main thread every `interval` seconds, but only while the widget is turned
/// on and on screen, so hidden and turned-off widgets do no work. Change `@Published` state only
/// inside `publish { }`. A `sample` store never refreshes: it holds made-up data for the gallery.
class FeatureStore: ObservableObject {
    let kinds: Set<WidgetKind>
    let isSample: Bool

    /// Seconds between refreshes. Return .infinity for a store that only reacts to events.
    var interval: TimeInterval { 30 }
    /// Keep refreshing while every widget is covered (alarms, keep-awake, running timers…).
    var runsWhenCovered: Bool { false }

    private var timer: Timer?
    private var observers: [NSObjectProtocol] = []
    private var started = false
    private var refreshing = false
    private var refreshAgain = false
    private var queued = false
    private var lastRefresh = Date.distantPast
    private(set) var active = false

    init(_ kind: WidgetKind, sample: Bool = false) {
        kinds = [kind]
        isSample = sample
        if sample { loadSample() }
    }

    init(kinds: Set<WidgetKind>, sample: Bool = false) {
        self.kinds = kinds
        isSample = sample
        if sample { loadSample() }
    }

    // MARK: Override these

    /// Fill in believable made-up data. Called once, from init, for sample stores.
    func loadSample() {}
    /// Fetch fresh data. Runs on a background thread; never overlaps itself.
    func refresh() async {}
    /// What the simple look shows.
    func glance(at now: Date) -> Glance { Glance(value: "–", caption: "") }
    /// How often the simple look recomputes `glance(at:)` by itself (1 for countdowns).
    var glanceInterval: TimeInterval { 30 }
    /// The widget came on screen or left it. Main thread. For file watchers and system listeners.
    func activeChanged(_ active: Bool) {}

    // MARK: Provided

    /// Whether any of this store's widgets is on the desktop. Main thread.
    var enabled: Bool { !kinds.isDisjoint(with: Settings.shared.enabled) }

    /// Starts following whether the widget is on and visible. Main thread; safe to call again.
    final func start() {
        guard !isSample, !started else { return }
        started = true
        for name in [Notification.Name.widgetsVisibilityChanged, .widgetConsumersChanged] {
            observers.append(NotificationCenter.default.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in
                self?.updateActive()
            })
        }
        updateActive()
    }

    /// Re-reads `interval` and `runsWhenCovered`. Call it when either changes.
    final func updateActive() {
        guard started else { return }
        let now = enabled && (WidgetManager.shared.anyVisible || runsWhenCovered)
        if now != active {
            active = now
            activeChanged(now)
        }
        timer?.invalidate()
        timer = nil
        guard now, interval.isFinite else {
            if now, lastRefresh == .distantPast { refreshNow() }
            return
        }
        if Self.isDue(lastRefresh, every: interval) { refreshNow() }
        let t = Timer(timeInterval: interval, repeats: true) { [weak self] _ in self?.refreshNow() }
        t.tolerance = min(interval * 0.2, 10)
        RunLoop.main.add(t, forMode: .common)
        timer = t
    }

    /// A last refresh in the future means the clock was wrong then, so that one doesn't count.
    static func isDue(_ last: Date, every interval: TimeInterval, now: Date = Date()) -> Bool {
        !(0..<max(interval, 0)).contains(now.timeIntervalSince(last))
    }

    /// Refreshes soon, whatever the timer says. Safe from any thread; one that's asked for during
    /// a refresh runs right after it.
    final func refreshNow() {
        guard !isSample else { return }
        guard Thread.isMainThread else { DispatchQueue.main.async { self.refreshNow() }; return }
        // Several requests in one go are one refresh.
        guard !queued else { return }
        queued = true
        lastRefresh = Date()
        DispatchQueue.main.async {
            self.queued = false
            if self.refreshing { self.refreshAgain = true; return }
            self.refreshing = true
            // Safe to hand over: published state only changes on main, through `publish`.
            nonisolated(unsafe) let store = self
            Task.detached(priority: .utility) {
                await store.refresh()
                DispatchQueue.main.async {
                    store.refreshing = false
                    if store.refreshAgain { store.refreshAgain = false; store.refreshNow() }
                }
            }
        }
    }

    /// Changes published state on the main thread.
    final func publish(_ work: @escaping () -> Void) {
        if Thread.isMainThread { work() } else { DispatchQueue.main.async(execute: work) }
    }

    /// This widget's own small settings, kept per test profile. Never put secrets here (see `Secrets`).
    final func load<T: Decodable>(_ key: String, as type: T.Type = T.self) -> T? {
        guard let data = AppEnv.defaults.data(forKey: prefKey(key)) else { return nil }
        return try? JSONDecoder().decode(T.self, from: data)
    }

    final func save<T: Encodable>(_ value: T, _ key: String) {
        guard !isSample, let data = try? JSONEncoder().encode(value) else { return }
        AppEnv.defaults.set(data, forKey: prefKey(key))
    }

    private func prefKey(_ key: String) -> String {
        "feature.\(kinds.map(\.rawValue).sorted().joined(separator: "+")).\(key)"
    }
}

/// The detailed view of a feature widget.
protocol FeatureWidget: View {
    associatedtype Store: FeatureStore
    static var shared: Store { get }
    static var sample: Store { get }
    /// Settings shown in the app window (gear on the widget's card) and from its right-click menu.
    static var options: AnyView? { get }
    init(store: Store)
}

extension FeatureWidget {
    static var options: AnyView? { nil }
}

/// A `FeatureWidget` with its type erased, for the registry.
struct Feature {
    let start: () -> Void
    let view: (_ sample: Bool) -> AnyView
    let simple: (_ sample: Bool) -> AnyView
    let options: () -> AnyView?

    init<W: FeatureWidget>(_ type: W.Type) {
        start = { W.shared.start() }
        view = { AnyView(W(store: $0 ? W.sample : W.shared)) }
        simple = { sample in
            let store = sample ? W.sample : W.shared
            return AnyView(SimpleWidget(source: store, interval: { $0.glanceInterval }) { $0.glance(at: $1) })
        }
        options = { W.options }
    }
}
