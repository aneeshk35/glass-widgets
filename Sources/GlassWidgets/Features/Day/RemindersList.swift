import AppKit
import Combine
import EventKit
import SwiftUI

final class RemindersListStore: FeatureStore {
    static let shared = RemindersListStore(.reminders)
    static let sample = RemindersListStore(.reminders, sample: true)

    struct Row: Identifiable, Equatable {
        var id: String
        var title: String
        var due: Date
        /// False for "sometime that day": `due` is then the start of the day.
        var hasTime: Bool
        var list: String

        func overdue(at now: Date) -> Bool {
            hasTime ? due < now : due < Calendar.autoupdatingCurrent.startOfDay(for: now)
        }
    }

    @Published private(set) var access: DayEventKit.Access?
    @Published private(set) var rows: [Row] = []
    /// The last time the list was read, and whether the latest try failed.
    @Published private(set) var loaded: Date?
    @Published private(set) var failed = false
    /// Ticked rows that can still be undone.
    @Published private(set) var ticked: Set<String> = []
    @Published private(set) var note: String?
    @Published private(set) var lists: [DayCalendar] = []
    /// Lists that new reminders can go to.
    @Published private(set) var writable: [DayCalendar] = []
    @Published var hidden: Set<String> = [] { didSet { if hidden != oldValue { save(hidden, "hidden"); refreshNow() } } }
    /// Where new ones go. nil is the default list from Reminders.
    @Published var target: String? { didSet { if target != oldValue { save(target, "target") } } }

    static let undoSeconds: TimeInterval = 3
    private var observers: [NSObjectProtocol] = []
    private var permission: AnyCancellable?
    /// The ones among them that aren't being saved yet.
    @Published private var pending: [String: (row: Row, work: DispatchWorkItem)] = [:]
    private var adding = false
    private var quitObserver: NSObjectProtocol?
    private var noteID = 0

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        guard !sample else { return }
        // Set this way so restoring a choice doesn't count as changing it.
        _hidden = Published(initialValue: load("hidden") ?? [])
        _target = Published(initialValue: load("target") ?? nil)
    }

    override var interval: TimeInterval { access == .ready ? 600 : 20 }

    override func activeChanged(_ active: Bool) {
        if active {
            for name in [Notification.Name.EKEventStoreChanged, .NSCalendarDayChanged, .NSSystemTimeZoneDidChange] {
                observers.append(NotificationCenter.default.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in self?.refreshNow() })
            }
            permission = PermissionWatcher.shared.$reminders.dropFirst().removeDuplicates().sink { [weak self] _ in self?.refreshNow() }
            refreshNow()
        } else {
            observers.forEach(NotificationCenter.default.removeObserver)
            observers = []
            permission = nil
        }
    }

    // MARK: Reading

    override func refresh() async {
        let access = DayEventKit.access(.reminder)
        guard access == .ready else {
            DayEventKit.noteMissing(.reminder)
            publish { self.apply(access, rows: nil) }
            return
        }
        let hidden: Set<String> = load("hidden") ?? []
        let (all, writable) = await DayEventKit.run(.reminder) { store in
            let c = store.calendars(for: .reminder)
            return (DayCalendar.sorted(c), DayCalendar.sorted(c.filter(\.allowsContentModifications)))
        }
        let found = await Self.fetch(hidden: hidden, now: Date())
        publish {
            if all != self.lists { self.lists = all }
            if writable != self.writable { self.writable = writable }
            self.apply(.ready, rows: found)
        }
    }

    /// `rows` is nil when Reminders didn't answer; what was there before stays.
    func apply(_ access: DayEventKit.Access, rows: [Row]?) {
        if let rows {
            if rows != self.rows { self.rows = rows }
            loaded = Date()
        } else if access != .ready {
            if !self.rows.isEmpty { self.rows = [] }
            loaded = nil
        }
        let failed = access == .ready && rows == nil
        if failed != self.failed { self.failed = failed }
        if access != self.access {
            self.access = access
            updateActive()
        }
    }

    private static func fetch(hidden: Set<String>, now: Date) async -> [Row]? {
        await withCheckedContinuation { done in
            // Reminders answers on a thread of its own, and after a reset it may never answer.
            let once = Once(done)
            DispatchQueue.global().asyncAfter(deadline: .now() + 20) { once.finish(nil) }
            DayEventKit.queue.async {
                let store = DayEventKit.ready(.reminder)
                let shown = store.calendars(for: .reminder).filter { !hidden.contains($0.calendarIdentifier) }
                let day = Calendar.autoupdatingCurrent
                guard let tomorrow = day.date(byAdding: .day, value: 1, to: day.startOfDay(for: now)) else { once.finish(nil); return }
                // No lists would mean every list to this call.
                guard !shown.isEmpty else { once.finish([]); return }
                let due = store.predicateForIncompleteReminders(withDueDateStarting: nil, ending: tomorrow, calendars: shown)
                store.fetchReminders(matching: due) { found in
                    once.finish(found.map { sorted($0.compactMap(row).filter { $0.due < tomorrow }) })
                }
            }
        }
    }

    private final class Once: @unchecked Sendable {
        private var done: CheckedContinuation<[Row]?, Never>?
        private let lock = NSLock()
        init(_ done: CheckedContinuation<[Row]?, Never>) { self.done = done }
        func finish(_ rows: [Row]?) {
            lock.lock(); defer { lock.unlock() }
            done?.resume(returning: rows)
            done = nil
        }
    }

    private static func row(_ r: EKReminder) -> Row? {
        guard !r.isCompleted, let parts = r.dueDateComponents, let (due, hasTime) = dueDate(parts) else { return nil }
        let title = (r.title ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        return Row(id: r.calendarItemIdentifier, title: title.isEmpty ? "Untitled" : title, due: due, hasTime: hasTime, list: r.calendar?.title ?? "")
    }

    static func dueDate(_ parts: DateComponents) -> (Date, Bool)? {
        let calendar = parts.calendar ?? Calendar(identifier: .gregorian)
        guard let date = calendar.date(from: parts) else { return nil }
        return parts.hour == nil ? (Calendar.autoupdatingCurrent.startOfDay(for: date), false) : (date, true)
    }

    /// Oldest first, and within a day the ones with a time before the ones without.
    static func sorted(_ rows: [Row]) -> [Row] {
        let day = Calendar.autoupdatingCurrent
        return rows.sorted {
            let a = day.startOfDay(for: $0.due), b = day.startOfDay(for: $1.due)
            if a != b { return a < b }
            if $0.hasTime != $1.hasTime { return $0.hasTime }
            if $0.due != $1.due { return $0.due < $1.due }
            return $0.title.localizedStandardCompare($1.title) == .orderedAscending
        }
    }

    // MARK: Changing

    /// Nothing is written until the three seconds are up. Undoing afterwards would leave a repeating
    /// reminder with an extra copy.
    func tick(_ row: Row) {
        guard !ticked.contains(row.id) else { undo(row); return }
        ticked.insert(row.id)
        guard !isSample else { return }
        let work = DispatchWorkItem { [weak self] in self?.commit(row) }
        pending[row.id] = (row, work)
        if quitObserver == nil {
            quitObserver = NotificationCenter.default.addObserver(forName: NSApplication.willTerminateNotification, object: nil, queue: .main) { [weak self] _ in
                guard let self else { return }
                let rows = self.pending.values.filter { !$0.work.isCancelled }.map(\.row)
                self.pending = [:]
                DayEventKit.queue.sync { for row in rows { _ = Self.complete(row) } }
            }
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + Self.undoSeconds, execute: work)
    }

    func canUndo(_ row: Row) -> Bool { isSample || pending[row.id] != nil }

    func undo(_ row: Row) {
        guard canUndo(row) else { return }
        pending.removeValue(forKey: row.id)?.work.cancel()
        ticked.remove(row.id)
    }

    private func commit(_ row: Row) {
        pending[row.id] = nil
        DayEventKit.queue.async {
            let result = Self.complete(row)
            DispatchQueue.main.async {
                self.ticked.remove(row.id)
                switch result {
                case .done: self.rows.removeAll { $0 == row }
                case .changed: self.say("That one changed in Reminders")
                case .failed: self.say("Couldn't tick that off")
                }
                self.refreshNow()
            }
        }
    }

    private enum Completion { case done, changed, failed }

    /// Call on `DayEventKit.queue`.
    private static func complete(_ row: Row) -> Completion {
        let store = DayEventKit.ready(.reminder)
        guard let r = store.calendarItem(withIdentifier: row.id) as? EKReminder else { return .failed }
        if r.isCompleted { return .done }
        // Ticked off on another device meanwhile, a repeating one has already moved to its next date.
        guard let parts = r.dueDateComponents, let (due, _) = dueDate(parts), due == row.due else { return .changed }
        r.isCompleted = true
        do { try store.save(r, commit: true); return .done } catch { store.reset(); return .failed }
    }

    /// Adds one for today. `done` says whether it was saved, so a failed one stays in the field.
    /// Pressing Return again before then does nothing, or there would be two.
    func add(_ text: String, done: @escaping (Bool) -> Void) {
        let title = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !title.isEmpty, !isSample, !adding else { return }
        adding = true
        let target = target, hidden = hidden
        DayEventKit.queue.async {
            let store = DayEventKit.ready(.reminder)
            let writable = store.calendars(for: .reminder).filter(\.allowsContentModifications)
            let list = target.flatMap { id in writable.first { $0.calendarIdentifier == id } }
                ?? store.defaultCalendarForNewReminders() ?? writable.first
            let r = EKReminder(eventStore: store)
            r.title = title
            r.calendar = list
            r.dueDateComponents = Calendar(identifier: .gregorian).dateComponents([.year, .month, .day], from: Date())
            var ok = list != nil
            if ok { do { try store.save(r, commit: true) } catch { ok = false } }
            let hiddenList = list.flatMap { hidden.contains($0.calendarIdentifier) ? $0.title : nil }
            DispatchQueue.main.async {
                self.adding = false
                done(ok)
                if !ok { self.say("Couldn't save that") } else if let hiddenList { self.say("Added to \(hiddenList)") }
                self.refreshNow()
            }
        }
    }

    private func say(_ text: String) {
        noteID += 1
        let id = noteID
        note = text
        DispatchQueue.main.asyncAfter(deadline: .now() + 4) { if self.noteID == id { self.note = nil } }
    }

    func askForAccess() {
        guard !isSample else { return }
        PermissionWatcher.shared.request(.reminder) { [weak self] _ in self?.refreshNow() }
    }

    /// Every list is turned off for this widget.
    var noLists: Bool { !lists.isEmpty && lists.allSatisfy { hidden.contains($0.id) } }

    override func glance(at now: Date) -> Glance {
        switch access {
        case nil: return Glance(value: "", caption: "checking", art: .symbol("checklist"))
        case .notAsked, .off: return Glance(value: "", caption: "allow Reminders", art: .symbol("checklist"))
        case .ready: break
        }
        if noLists { return Glance(value: "", caption: "no lists chosen", art: .symbol("checklist")) }
        // Never "done" when it couldn't look.
        if loaded == nil || (failed && rows.isEmpty) { return Glance(value: "", caption: "couldn't check", art: .symbol("exclamationmark.triangle")) }
        let open = rows.filter { !ticked.contains($0.id) }
        guard !open.isEmpty else { return Glance(value: "", caption: "done for today", art: .symbol("checkmark")) }
        let late = open.filter { $0.overdue(at: now) }.count
        if failed, let loaded { return Glance(value: "\(open.count)", caption: "due, as of \(DayClock.full(loaded))") }
        return Glance(value: "\(open.count)", caption: late == 0 ? "due today" : (late == open.count ? "overdue" : "to do, \(late) overdue"), alert: late > 0)
    }

    override func loadSample() {
        let day = Calendar.autoupdatingCurrent, today = day.startOfDay(for: Date())
        func at(_ h: Int) -> Date { day.date(bySettingHour: h, minute: 0, second: 0, of: today) ?? today }
        access = .ready
        loaded = Date()
        rows = [
            Row(id: "1", title: "Send the invoice", due: day.date(byAdding: .day, value: -1, to: today) ?? today, hasTime: false, list: "Work"),
            Row(id: "2", title: "Call the dentist", due: at(23), hasTime: true, list: "Personal"),
            Row(id: "3", title: "Water the plants", due: today, hasTime: false, list: "Home"),
        ]
    }
}

struct RemindersListWidget: FeatureWidget {
    static let shared = RemindersListStore.shared
    static let sample = RemindersListStore.sample
    static var options: AnyView? { AnyView(RemindersListOptions(store: shared)) }
    @ObservedObject var store: RemindersListStore
    @State private var draft = ""
    @FocusState private var focused: Bool

    private static let maxRows = 4

    var body: some View {
        switch store.access {
        case nil:
            page { EmptyHint(text: "Looking at your reminders").frame(maxHeight: .infinity) }
        case .notAsked:
            page { SetupHint("See what's due today and tick it off right here.", button: "Allow Reminders") { store.askForAccess() } }
        case .off:
            page { SetupHint("Reminders access is off. Turn it on for Glass Widgets in System Settings.", button: "Open Settings") { store.askForAccess() } }
        case .ready:
            if store.noLists {
                page { SetupHint("Every list is turned off for this widget.", button: "Choose lists") { WidgetOptions.show(.reminders) } }
            } else {
                TimelineView(.everyMinute) { context in list(at: max(context.date, .now)) }
            }
        }
    }

    private func page<C: View>(_ note: String = "", alert: Bool = false, @ViewBuilder content: () -> C) -> some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Reminders", "checklist.checked") { Text(note).font(G.caption).foregroundStyle(alert ? G.alert : G.secondary).lineLimit(1) }
            content()
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
    }

    @ViewBuilder private func list(at now: Date) -> some View {
        let (note, alert) = headline(at: now)
        page(note, alert: alert) {
            if store.loaded == nil || (store.failed && store.rows.isEmpty) {
                SetupHint("Reminders didn't answer.", button: "Try again") { store.refreshNow() }
            } else {
                if store.rows.isEmpty {
                    HStack(spacing: 11) {
                        Image(systemName: "checkmark.circle").font(.system(size: 24, weight: .light)).foregroundStyle(G.secondary)
                        Text("Done for today").font(.system(size: 14, weight: .semibold))
                    }
                    .frame(maxHeight: .infinity)
                } else {
                    VStack(spacing: 0) {
                        ForEach(store.rows.prefix(Self.maxRows)) { ReminderLine(row: $0, now: now, ticked: store.ticked.contains($0.id), canUndo: store.canUndo($0), store: store) }
                    }
                    .padding(.top, 5)
                    Spacer(minLength: 0)
                }
                TextField("", text: $draft, prompt: Text("Add a reminder for today").foregroundStyle(G.tertiary))
                    .widgetField(focused: focused)
                    .focused($focused)
                    .onSubmit {
                        let text = draft
                        store.add(text) { if $0, draft == text { draft = "" } }
                    }
            }
        }
    }

    /// The most useful line that fits beside the title.
    private func headline(at now: Date) -> (String, Bool) {
        if let note = store.note { return (note, true) }
        if store.failed, let loaded = store.loaded { return ("Couldn't check since \(DayClock.when(loaded, from: now))", true) }
        let open = store.rows.filter { !store.ticked.contains($0.id) }
        let more = store.rows.count - Self.maxRows, late = open.filter { $0.overdue(at: now) }.count
        let parts = [late > 0 ? "\(late) overdue" : "", more > 0 ? "+\(more) more" : ""].filter { !$0.isEmpty }
        return (parts.joined(separator: ", "), late > 0)
    }
}

private struct ReminderLine: View {
    let row: RemindersListStore.Row
    let now: Date
    let ticked: Bool
    let canUndo: Bool
    let store: RemindersListStore

    var body: some View {
        HStack(spacing: 8) {
            Button { store.tick(row) } label: {
                Image(systemName: ticked ? "checkmark.circle.fill" : "circle").font(.system(size: 13, weight: .regular))
                    .foregroundStyle(ticked ? G.primary : G.secondary)
                    .frame(width: 16, height: 20).contentShape(Rectangle())
                    .contentTransition(.symbolEffect(.replace))
            }
            .buttonStyle(.plain)
            .accessibilityLabel(ticked ? "Undo \(row.title)" : "Complete \(row.title)")
            // The list's name only when all of it fits.
            ViewThatFits(in: .horizontal) {
                if !ticked {
                    HStack(spacing: 8) {
                        title
                        Text(row.list).font(G.caption).foregroundStyle(G.tertiary).lineLimit(1)
                    }
                }
                title
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            if ticked {
                if canUndo { ActionChip("Undo") { store.undo(row) } }
            } else {
                Text(when).font(G.number(10.5, weight: .medium)).foregroundStyle(row.overdue(at: now) ? G.alert : G.secondary).fixedSize()
            }
        }
        .frame(height: 20)
        .animation(.easeOut(duration: 0.15), value: ticked)
    }

    private var title: some View {
        Text(row.title).font(G.body).strikethrough(ticked).foregroundStyle(ticked ? G.tertiary : G.primary).lineLimit(1)
    }

    private var when: String {
        let day = Calendar.autoupdatingCurrent
        let days = day.dateComponents([.day], from: day.startOfDay(for: row.due), to: day.startOfDay(for: now)).day ?? 0
        switch days {
        case ..<1: return row.hasTime ? DayClock.full(row.due) : ""
        case 1: return "yesterday"
        case ..<7: return "\(days) days ago"
        default: return DayClock.date(row.due, "MMMd")
        }
    }
}

private struct RemindersListOptions: View {
    @ObservedObject var store: RemindersListStore

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            if store.access == .ready {
                Text("Lists").font(.system(size: 12.5, weight: .medium))
                DayCalendarPicker(all: store.lists, hidden: store.hidden) { id, on in
                    if on { store.hidden.remove(id) } else { store.hidden.insert(id) }
                }
                Divider()
                DayOption("New reminders go to") {
                    Picker("New reminders go to", selection: $store.target) {
                        Text("Default list").tag(String?.none)
                        ForEach(store.writable) { Text($0.title).tag(String?.some($0.id)) }
                    }
                    .labelsHidden()
                    .frame(maxWidth: 170)
                }
                NoteLine("checkmark.circle", "Shows what's due today and overdue. A ticked reminder waits three seconds, so you can undo it.")
            } else if store.access != nil {
                Text("Glass Widgets needs your permission to read your reminders.").font(.system(size: 12.5)).fixedSize(horizontal: false, vertical: true)
                Button(store.access == .off ? "Open System Settings" : "Allow Reminders") { store.askForAccess() }
            }
        }
        .onAppear { store.refreshNow() }
    }
}
