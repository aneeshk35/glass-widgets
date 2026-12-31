import AppKit
import SwiftUI

final class MultiTimerStore: FeatureStore {
    static let shared = MultiTimerStore(.multiTimer)
    static let sample = MultiTimerStore(.multiTimer, sample: true)

    struct Item: Codable, Identifiable, Equatable {
        var id = UUID()
        var name: String
        var length: TimeInterval
        /// Set while it runs. Counting to an end time keeps it right through sleep and relaunches.
        var end: Date?
        /// Seconds left while paused.
        var left: TimeInterval?
        var finished: Date?

        var title: String { name.isEmpty ? TimerText.describe(Int(length)) : name }
        func secondsLeft(at now: Date) -> TimeInterval { end.map { max(0, $0.timeIntervalSince(now)) } ?? left ?? 0 }
    }

    @Published private(set) var items: [Item] = []
    @Published var sound = true { didSet { if sound != oldValue { save(sound, "sound") } } }

    /// The gallery's picture stands still at this moment.
    private(set) var still: Date?
    private let alarm = DayAlarm()
    private var since = Date()

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        guard !sample else { return }
        // Set this way so restoring a choice doesn't count as changing it.
        _items = Published(initialValue: load("items") ?? [])
        _sound = Published(initialValue: load("sound") ?? true)
    }

    override var interval: TimeInterval { .infinity }
    override var runsWhenCovered: Bool { items.contains { $0.end != nil } }
    override var glanceInterval: TimeInterval { runsWhenCovered ? 1 : 30 }

    override func activeChanged(_ active: Bool) {
        guard active else { alarm.set(nil) {}; return }
        since = Date()
        DaySound.watchSleep()
        catchUp()
    }

    /// Adds a timer from typed text. False when there's no length in it.
    func add(_ text: String) -> Bool {
        guard !isSample, let t = TimerText.parse(text) else { return false }
        change { $0.append(Item(name: t.name, length: Double(t.seconds), end: Date().addingTimeInterval(Double(t.seconds)))) }
        return true
    }

    func pauseOrResume(_ id: UUID) {
        edit(id) {
            if let end = $0.end { $0.left = max(1, end.timeIntervalSinceNow); $0.end = nil }
            else if let left = $0.left { $0.end = Date().addingTimeInterval(left); $0.left = nil }
        }
    }

    func restart(_ id: UUID) {
        edit(id) { $0.finished = nil; $0.left = nil; $0.end = Date().addingTimeInterval($0.length) }
    }

    func remove(_ id: UUID) { change { $0.removeAll { $0.id == id } } }

    private func edit(_ id: UUID, _ work: (inout Item) -> Void) {
        change { items in
            if let i = items.firstIndex(where: { $0.id == id }) { work(&items[i]) }
        }
    }

    private func change(_ work: (inout [Item]) -> Void) {
        guard !isSample else { return }
        var new = items
        work(&new)
        new = Self.sorted(new)
        if new != items { items = new; save(new, "items") }
        arm()
        updateActive()
    }

    /// One wake-up, for whichever ends next.
    private func arm() {
        alarm.set(items.compactMap(\.end).min()) { [weak self] in self?.catchUp() }
    }

    private func catchUp() {
        let now = Date()
        var new = items
        let done = Self.settle(&new, at: now)
        guard !done.isEmpty else { arm(); return }
        change { $0 = new }
        if sound, done.contains(where: { DaySound.isFresh($0, at: now, since: since) }) { DaySound.play() }
    }

    /// Marks what has run out, and returns when each did.
    static func settle(_ items: inout [Item], at now: Date) -> [Date] {
        var done: [Date] = []
        for i in items.indices {
            guard let end = items[i].end, end <= now else { continue }
            items[i].end = nil
            items[i].finished = end
            done.append(end)
        }
        return done
    }

    /// Finished ones on top until they're cleared, then the next to finish, then paused ones.
    static func sorted(_ items: [Item]) -> [Item] {
        func rank(_ i: Item) -> (Int, TimeInterval) {
            if let f = i.finished { return (0, -f.timeIntervalSince1970) }
            if let e = i.end { return (1, e.timeIntervalSince1970) }
            return (2, i.left ?? 0)
        }
        return items.sorted { rank($0) < rank($1) }
    }

    /// The ones with room in the widget. Finished ones come first, but leave two lines for what's still going.
    static func shown(_ items: [Item], most: Int) -> [Item] {
        let done = items.filter { $0.finished != nil }, going = items.filter { $0.finished == nil }
        return Array((done.prefix(max(most - going.count, most - 2)) + going).prefix(most))
    }

    override func glance(at now: Date) -> Glance {
        if let done = items.first(where: { $0.finished != nil }) { return Glance(value: "", caption: "\(done.title) is done", art: .symbol("bell"), alert: true) }
        guard let next = items.first else { return Glance(value: "", caption: "no timers", art: .symbol("stopwatch")) }
        let left = next.secondsLeft(at: still ?? now), more = items.count - 1
        return Glance(value: DayCountdown.text(left), caption: next.end == nil ? "\(next.title), paused" : (more > 0 ? "\(next.title), +\(more) more" : next.title),
                      art: .view(AnyView(DayHeroRing(end: still == nil ? next.end : nil, left: left, length: next.length))))
    }

    override func loadSample() {
        let now = Date()
        still = now
        items = [
            Item(name: "Tea", length: 240, end: now.addingTimeInterval(163)),
            Item(name: "Laundry", length: 2700, end: now.addingTimeInterval(1504)),
            Item(name: "Deploy window", length: 4800, left: 3125),
        ]
    }
}

struct MultiTimerWidget: FeatureWidget {
    static let shared = MultiTimerStore.shared
    static let sample = MultiTimerStore.sample
    static var options: AnyView? { AnyView(MultiTimerOptions(store: shared)) }
    @ObservedObject var store: MultiTimerStore
    @State private var draft = ""
    @State private var unread = false
    @FocusState private var focused: Bool

    private static let maxRows = 4

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Timers", "stopwatch") {
                let more = store.items.count - Self.maxRows
                if unread {
                    Text("Add a time, like 4m").font(G.caption).foregroundStyle(G.alert)
                } else if more > 0 {
                    Button("+\(more) more") { WidgetOptions.show(.multiTimer) }
                        .buttonStyle(.plain).font(G.caption).foregroundStyle(G.secondary).help("See them all")
                }
            }
            if store.items.isEmpty {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Start one now, or type your own").font(G.body).foregroundStyle(G.secondary)
                    HStack(spacing: 6) {
                        ForEach(["5m", "10m", "25m", "1h"], id: \.self) { t in ActionChip(t) { _ = store.add(t) } }
                    }
                }
                .frame(maxHeight: .infinity)
            } else {
                TimerLines(store: store, items: MultiTimerStore.shown(store.items, most: Self.maxRows)).padding(.top, 5)
                Spacer(minLength: 0)
            }
            TextField("", text: $draft, prompt: Text("tea 4m, 10:30, 1h 20m deploy").foregroundStyle(G.tertiary))
                .widgetField(focused: focused)
                .focused($focused)
                .onSubmit {
                    if store.add(draft) { draft = ""; unread = false } else { unread = !draft.trimmingCharacters(in: .whitespaces).isEmpty }
                }
                .onChange(of: draft) { unread = false }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
    }
}

/// Rows that count by themselves, as often as they need to.
private struct TimerLines: View {
    @ObservedObject var store: MultiTimerStore
    let items: [MultiTimerStore.Item]

    var body: some View {
        if let still = store.still {
            rows(at: still)
        } else if store.runsWhenCovered {
            TimelineView(.periodic(from: .now, by: 1)) { rows(at: $0.date) }
        } else if items.contains(where: { $0.finished != nil }) {
            // For "Done 5m ago".
            TimelineView(.everyMinute) { rows(at: max($0.date, .now)) }
        } else {
            rows(at: .now)
        }
    }

    private func rows(at now: Date) -> some View {
        VStack(spacing: 0) {
            ForEach(items) { TimerLine(item: $0, now: now, store: store) }
        }
    }
}

private struct TimerLine: View {
    let item: MultiTimerStore.Item
    let now: Date
    let store: MultiTimerStore

    var body: some View {
        let left = item.secondsLeft(at: now), done = item.finished != nil
        HStack(spacing: 8) {
            if done {
                Image(systemName: "bell.fill").font(.system(size: 10.5)).foregroundStyle(G.alert).frame(width: 14)
            } else {
                RingGauge(value: item.length > 0 ? left / item.length : 0, lineWidth: 2.5).frame(width: 14, height: 14).opacity(item.end == nil ? 0.5 : 1)
            }
            Text(item.title).font(G.bodyStrong).foregroundStyle(item.end != nil || done ? G.primary : G.secondary).lineLimit(1)
            Spacer(minLength: 4)
            Text(done ? doneText : DayCountdown.text(left)).font(G.number(12.5, weight: .medium))
                .foregroundStyle(done ? G.alert : (item.end == nil ? G.tertiary : G.primary)).fixedSize()
            HStack(spacing: 2) {
                if done {
                    IconButton("arrow.counterclockwise", "Start \(item.title) again", size: 9.5) { store.restart(item.id) }
                } else {
                    IconButton(item.end == nil ? "play.fill" : "pause.fill", item.end == nil ? "Resume \(item.title)" : "Pause \(item.title)", size: 9.5) { store.pauseOrResume(item.id) }
                }
                IconButton("xmark", done ? "Clear \(item.title)" : "Delete \(item.title)", size: 9) { store.remove(item.id) }
            }
        }
        .frame(height: 20)
    }

    private var doneText: String {
        guard let at = item.finished, now.timeIntervalSince(at) >= 60 else { return "Done" }
        return "Done \(DateText.short(at, from: now)) ago"
    }
}

private struct MultiTimerOptions: View {
    @ObservedObject var store: MultiTimerStore

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            if !store.items.isEmpty {
                let list = TimerLines(store: store, items: store.items)
                if store.items.count > 9 { ScrollView { list }.frame(height: 190) } else { list }
                Divider()
            }
            DayToggle("Sound when a timer ends", isOn: $store.sound)
            NoteLine("keyboard", "Type a name and a length in any order: tea 4m, 90s, 1h20, 10:30. A number by itself is minutes.")
            NoteLine("moon.zzz", "Timers keep time while your Mac sleeps, but can only ring once it's awake.")
        }
    }
}
