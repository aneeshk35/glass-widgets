import AppKit
import SwiftUI

final class FocusSessionStore: FeatureStore {
    static let shared = FocusSessionStore(.focusSession)
    static let sample = FocusSessionStore(.focusSession, sample: true)

    enum Phase: String, Codable { case idle, focus, rest }

    struct Session: Codable, Equatable {
        var phase = Phase.idle
        var task = ""
        var length: TimeInterval = 0
        var breakLength: TimeInterval = 0
        /// When the current part ends. An end time rather than a count, so sleep and quitting don't matter.
        var end: Date?
        /// Seconds left while paused.
        var left: TimeInterval?

        var paused: Bool { phase != .idle && end == nil }
        /// How long the part that's on now is in full.
        var span: TimeInterval { phase == .rest ? breakLength : length }

        enum Finish: Equatable { case focus(Date), rest(Date) }

        /// Moves past every end that has gone by, in order, and says which.
        mutating func settle(at now: Date) -> [Finish] {
            var done: [Finish] = []
            while let end, end <= now {
                if phase == .focus {
                    done.append(.focus(end))
                    if breakLength > 0 { phase = .rest; self.end = end.addingTimeInterval(breakLength); continue }
                } else if phase == .rest {
                    done.append(.rest(end))
                }
                self = Session(task: task)
            }
            return done
        }

        func secondsLeft(at now: Date) -> TimeInterval { end.map { max(0, $0.timeIntervalSince(now)) } ?? left ?? 0 }
    }

    struct Shortcut: Codable, Hashable, Identifiable {
        var id: String
        var name: String
    }

    struct Choices: Codable, Equatable {
        var minutes = 25
        var custom = 15
        var takesBreak = true
        var sound = true
        var onStart: Shortcut?
        var onEnd: Shortcut?
    }

    struct Tally: Codable, Equatable {
        var day = ""
        var count = 0
    }

    @Published private(set) var session = Session()
    @Published private(set) var tally = Tally()
    @Published private(set) var shortcuts: [Shortcut]?
    /// The Shortcut that failed last, until the next one works.
    @Published private(set) var shortcutProblem: String?
    @Published var choices = Choices() { didSet { if choices != oldValue { save(choices, "choices") } } }

    private let alarm = DayAlarm()
    private var since = Date()
    private var lastRun: Task<Void, Never>?

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        guard !sample else { return }
        // Set this way so restoring a choice doesn't count as changing it.
        _session = Published(initialValue: load("session") ?? Session())
        _tally = Published(initialValue: load("tally") ?? Tally())
        _choices = Published(initialValue: load("choices") ?? Choices())
    }

    override var interval: TimeInterval { .infinity }
    /// A paused one too, so that taking the widget off the desktop is always noticed.
    override var runsWhenCovered: Bool { session.phase != .idle }
    override var glanceInterval: TimeInterval { session.end == nil ? 30 : 1 }

    override func activeChanged(_ active: Bool) {
        if active {
            since = Date()
            DaySound.watchSleep()
            catchUp()
        } else {
            // Taking the widget off the desktop ends the session, so nothing (a Shortcut that turned
            // Do Not Disturb on, say) is left half done.
            if !enabled, session.phase != .idle { stop() }
            alarm.set(nil) {}
        }
    }

    // MARK: Session

    func start(_ task: String) {
        guard !isSample else { return }
        let length = Double(min(max(choices.minutes, 1), 180)) * 60
        change {
            $0 = Session(phase: .focus, task: task.trimmingCharacters(in: .whitespacesAndNewlines), length: length,
                         breakLength: choices.takesBreak ? Self.breakLength(after: length) : 0, end: Date().addingTimeInterval(length))
        }
        run(choices.onStart)
    }

    /// Five minutes after the usual 25, ten after 50 or more.
    static func breakLength(after length: TimeInterval) -> TimeInterval { length >= 45 * 60 ? 600 : (length < 15 * 60 ? 120 : 300) }

    func pause() {
        guard !isSample, let end = session.end else { return }
        change { $0.left = max(1, end.timeIntervalSinceNow); $0.end = nil }
    }

    func resume() {
        guard !isSample, let left = session.left else { return }
        change { $0.end = Date().addingTimeInterval(left); $0.left = nil }
    }

    /// Ends the session early, or skips the rest of a break.
    func stop() {
        guard !isSample else { return }
        let wasFocus = session.phase == .focus
        change { $0 = Session(task: $0.task) }
        if wasFocus { run(choices.onEnd) }
    }

    func today(at now: Date) -> Int { tally.day == Self.dayKey(now) ? tally.count : 0 }

    static func dayKey(_ date: Date) -> String {
        let c = Calendar(identifier: .gregorian).dateComponents([.year, .month, .day], from: date)
        return "\(c.year ?? 0)-\(c.month ?? 0)-\(c.day ?? 0)"
    }

    private func change(_ edit: (inout Session) -> Void) {
        var s = session
        edit(&s)
        if s != session { session = s; save(s, "session") }
        arm()
        updateActive()
    }

    private func arm() { alarm.set(session.end) { [weak self] in self?.catchUp() } }

    private func catchUp() {
        let now = Date()
        var s = session
        let finished = s.settle(at: now)
        if !finished.isEmpty {
            change { $0 = s }
            var ring = false
            for f in finished {
                switch f {
                case .focus(let end):
                    let day = Self.dayKey(end)
                    tally = Tally(day: day, count: tally.day == day ? tally.count + 1 : 1)
                    save(tally, "tally")
                    run(choices.onEnd)
                    if DaySound.isFresh(end, at: now, since: since) { ring = true }
                case .rest(let end):
                    if DaySound.isFresh(end, at: now, since: since) { ring = true }
                }
            }
            if ring, choices.sound { DaySound.play() }
        } else {
            arm()
        }
    }

    // MARK: Shortcuts

    /// Only ones the person picked from their own list, by identifier, so a rename doesn't break it.
    /// One at a time: a slow "Focus on" must not finish after the "Focus off" that followed it.
    private func run(_ shortcut: Shortcut?) {
        guard !isSample, let shortcut else { return }
        let before = lastRun
        lastRun = Task.detached(priority: .userInitiated) {
            await before?.value
            let reply = await Shell.run("/usr/bin/shortcuts", ["run", shortcut.id], timeout: 120)
            self.publish { self.shortcutProblem = reply?.ok == true ? nil : shortcut.name }
        }
    }

    func loadShortcuts() {
        guard !isSample else { return }
        Task.detached(priority: .userInitiated) {
            let reply = await Shell.run("/usr/bin/shortcuts", ["list", "--show-identifiers"], timeout: 15)
            let list = Self.parseShortcuts(reply?.ok == true ? reply?.out ?? "" : "")
            self.publish { self.shortcuts = list }
        }
    }

    /// Lines such as "Start Focus (6B1C…-…)". The name can hold brackets of its own.
    static func parseShortcuts(_ text: String) -> [Shortcut] {
        text.split(separator: "\n").compactMap { line in
            guard line.hasSuffix(")"), let open = line.range(of: " (", options: .backwards) else { return nil }
            let id = String(line[open.upperBound...].dropLast()), name = String(line[..<open.lowerBound])
            return UUID(uuidString: id) != nil && !name.isEmpty ? Shortcut(id: id, name: name) : nil
        }
        .sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
    }

    // MARK: Simple look

    override func glance(at now: Date) -> Glance {
        guard session.phase != .idle else {
            let n = today(at: now)
            return Glance(value: "", caption: n == 0 ? "ready to focus" : "\(n) \(n == 1 ? "session" : "sessions") today", art: .symbol("circle.dotted.circle"))
        }
        let left = session.secondsLeft(at: now)
        let caption = session.paused ? "paused" : (session.phase == .rest ? "break" : (session.task.isEmpty ? "focus" : session.task))
        return Glance(value: DayCountdown.text(left), caption: caption,
                      art: .view(AnyView(DayHeroRing(end: session.end, left: left, length: session.span))))
    }

    override func loadSample() {
        // Paused, so the gallery's preview stands still.
        session = Session(phase: .focus, task: "Write the intro", length: 1500, breakLength: 300, end: nil, left: 1122)
        tally = Tally(day: Self.dayKey(Date()), count: 3)
    }
}

struct FocusSessionWidget: FeatureWidget {
    static let shared = FocusSessionStore.shared
    static let sample = FocusSessionStore.sample
    static var options: AnyView? { AnyView(FocusSessionOptions(store: shared)) }
    @ObservedObject var store: FocusSessionStore

    var body: some View {
        if store.session.phase == .idle { FocusSetup(store: store) } else { FocusRing(store: store) }
    }
}

private struct FocusSetup: View {
    @ObservedObject var store: FocusSessionStore
    @State private var task = ""
    @FocusState private var focused: Bool

    var body: some View {
        let c = store.choices, custom = c.minutes != 25 && c.minutes != 50
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Focus", "circle.dotted.circle") {
                TimelineView(.everyMinute) { context in
                    let n = store.today(at: context.date)
                    if n > 0 { Text("\(n) today").font(G.caption).foregroundStyle(G.secondary) }
                }
            }
            Spacer(minLength: 4)
            TextField("", text: $task, prompt: Text("Name your task").foregroundStyle(G.tertiary))
                .widgetField(focused: focused)
                .focused($focused)
                .onSubmit { store.start(task) }
            Spacer(minLength: 6)
            HStack(spacing: 5) {
                length(25)
                length(50)
                ActionChip("\(c.custom)", prominent: custom) { store.choices.minutes = c.custom }
                    .help("Your own length. Change it with the buttons below or in the options.")
                Text("min").font(G.caption).foregroundStyle(G.tertiary)
            }
            Spacer(minLength: 6)
            HStack(spacing: 2) {
                ActionChip("Start", symbol: "play.fill") { store.start(task) }
                Spacer(minLength: 0)
                if let problem = store.shortcutProblem {
                    Image(systemName: "exclamationmark.triangle").font(.system(size: 10.5)).foregroundStyle(G.alert)
                        .help("The Shortcut “\(problem)” didn't run")
                }
                if custom {
                    IconButton("minus", "Five minutes less") { step(-5) }
                    IconButton("plus", "Five minutes more") { step(5) }
                }
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .onAppear { task = store.session.task }
        .onChange(of: store.session.task) { _, new in task = new }
    }

    private func length(_ minutes: Int) -> some View {
        ActionChip("\(minutes)", prominent: store.choices.minutes == minutes) { store.choices.minutes = minutes }
    }

    private func step(_ by: Int) {
        // To the next multiple of five, and never onto one of the two fixed lengths' own buttons.
        let now = store.choices.custom
        var next = by > 0 ? (now / 5 + 1) * 5 : ((now + 4) / 5 - 1) * 5
        if next == 25 || next == 50 { next += by }
        store.choices.custom = min(max(next, 5), 180)
        store.choices.minutes = store.choices.custom
    }
}

private struct FocusRing: View {
    @ObservedObject var store: FocusSessionStore

    var body: some View {
        let s = store.session
        VStack(spacing: 6) {
            if s.end != nil {
                TimelineView(.periodic(from: .now, by: 1)) { ring(s, at: $0.date) }
            } else {
                ring(s, at: .now)
            }
            Text(s.phase == .rest ? "Break" : (s.task.isEmpty ? "Focus" : s.task))
                .font(G.bodyStrong).foregroundStyle(s.paused ? G.secondary : G.primary).lineLimit(1)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .overlay(alignment: .topTrailing) {
            IconButton("xmark", s.phase == .rest ? "Skip the break" : "End this session", size: 9) { store.stop() }.offset(x: 5, y: -5)
        }
    }

    private func ring(_ s: FocusSessionStore.Session, at now: Date) -> some View {
        let left = s.secondsLeft(at: now)
        return ZStack {
            RingGauge(value: s.span > 0 ? left / s.span : 0, lineWidth: 4.5)
            VStack(spacing: 3) {
                Text(DayCountdown.text(left)).font(.system(size: 25, weight: .light).monospacedDigit())
                    .lineLimit(1).minimumScaleFactor(0.6)
                Button { s.paused ? store.resume() : store.pause() } label: {
                    Image(systemName: s.paused ? "play.fill" : "pause.fill").font(.system(size: 12, weight: .semibold)).foregroundStyle(G.secondary)
                        .frame(width: 34, height: 20).contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityLabel(s.paused ? "Resume" : "Pause")
            }
            .padding(.top, 9)
            .padding(.horizontal, 12)
        }
        .frame(width: 106, height: 106)
    }
}

private struct FocusSessionOptions: View {
    @ObservedObject var store: FocusSessionStore

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            DayOption("Your own length", "\(store.choices.custom) minutes") {
                Stepper("Your own length", value: Binding(get: { store.choices.custom }, set: { new in
                    let selected = store.choices.minutes == store.choices.custom
                    store.choices.custom = new
                    if selected { store.choices.minutes = new }
                }), in: 1...180)
                .labelsHidden()
            }
            DayToggle("Break afterwards", "5 minutes, 10 after a long session, 2 after a short one", isOn: $store.choices.takesBreak)
            DayToggle("Sound at the end", isOn: $store.choices.sound)
            Divider()
            picker("Run a Shortcut at the start", \.onStart)
            picker("Run a Shortcut at the end", \.onEnd)
            if let problem = store.shortcutProblem {
                Text("“\(problem)” didn't run. Try it in the Shortcuts app.").font(.system(size: 11.5)).foregroundStyle(G.alert)
            }
            NoteLine("moon", "macOS doesn't let apps turn on a Focus. To silence notifications, make a Shortcut with the Set Focus action and choose it here.")
        }
        .onAppear { store.loadShortcuts() }
    }

    private func picker(_ title: String, _ key: WritableKeyPath<FocusSessionStore.Choices, FocusSessionStore.Shortcut?>) -> some View {
        let chosen = store.choices[keyPath: key]
        var list = store.shortcuts ?? []
        // Keep showing the chosen one while the list loads, or after it was deleted.
        if let chosen, !list.contains(where: { $0.id == chosen.id }) { list.append(chosen) }
        return DayOption(title) {
            Picker(title, selection: Binding(get: { chosen?.id }, set: { id in store.choices[keyPath: key] = list.first { $0.id == id } })) {
                Text("None").tag(String?.none)
                ForEach(list) { Text($0.name).tag(String?.some($0.id)) }
            }
            .labelsHidden()
            .frame(maxWidth: 150)
        }
    }
}
