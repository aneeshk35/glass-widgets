import AppKit
import Combine
import EventKit
import SwiftUI

final class NextMeetingStore: FeatureStore {
    static let shared = NextMeetingStore(.nextMeeting)
    static let sample = NextMeetingStore(.nextMeeting, sample: true)

    struct Meeting: Identifiable, Equatable {
        var id: String
        var title: String
        var start: Date
        var end: Date
        var people = 0
        var link: MeetingLink?

        func running(at now: Date) -> Bool { start <= now && now < end }
        /// Something with others in it, rather than a block of your own time.
        var shared: Bool { link != nil || people > 1 }
    }

    /// nil until the first look at the calendar.
    @Published private(set) var access: DayEventKit.Access?
    @Published private(set) var meetings: [Meeting] = []
    @Published private(set) var calendars: [DayCalendar] = []
    @Published private(set) var joined: String?
    @Published var hidden: Set<String> = [] { didSet { if hidden != oldValue { save(hidden, "hidden"); refreshNow() } } }
    @Published var callsOnly = false { didSet { if callsOnly != oldValue { save(callsOnly, "callsOnly"); refreshNow() } } }

    static let daysAhead = 7
    /// The gallery's picture stands still at this moment.
    private(set) var still: Date?
    private var observer: NSObjectProtocol?
    private var permission: AnyCancellable?

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        guard !sample else { return }
        // Set this way so restoring a choice doesn't count as changing it.
        _hidden = Published(initialValue: load("hidden") ?? [])
        _callsOnly = Published(initialValue: load("callsOnly") ?? false)
    }

    /// Changes arrive by notification; the slow timer only moves the seven-day window along. While
    /// access is missing it looks more often, since granting it in System Settings sends nothing.
    override var interval: TimeInterval { access == .ready ? 300 : 20 }

    override func activeChanged(_ active: Bool) {
        if active {
            observer = NotificationCenter.default.addObserver(forName: .EKEventStoreChanged, object: nil, queue: .main) { [weak self] _ in
                self?.refreshNow()
            }
            permission = PermissionWatcher.shared.$calendar.dropFirst().removeDuplicates().sink { [weak self] _ in self?.refreshNow() }
            // Nothing was heard while it was covered.
            refreshNow()
        } else {
            if let observer { NotificationCenter.default.removeObserver(observer) }
            observer = nil
            permission = nil
        }
    }

    override func refresh() async {
        let access = DayEventKit.access(.event)
        guard access == .ready else {
            DayEventKit.noteMissing(.event)
            publish { self.apply(access, meetings: [], calendars: []) }
            return
        }
        let hidden: Set<String> = load("hidden") ?? [], callsOnly: Bool = load("callsOnly") ?? false
        let (found, calendars) = await DayEventKit.run(.event) { store -> ([Meeting], [DayCalendar]) in
            let all = store.calendars(for: .event).filter { $0.type != .birthday }
            let shown = all.filter { !hidden.contains($0.calendarIdentifier) }
            guard !shown.isEmpty else { return ([], DayCalendar.sorted(all)) }
            let now = Date(), until = now.addingTimeInterval(Double(Self.daysAhead) * 86_400)
            let events = store.events(matching: store.predicateForEvents(withStart: now, end: until, calendars: shown))
            return (Self.tidy(events.compactMap(Self.meeting), callsOnly: callsOnly), DayCalendar.sorted(all))
        }
        publish { self.apply(.ready, meetings: found, calendars: calendars) }
    }

    func apply(_ access: DayEventKit.Access, meetings: [Meeting], calendars: [DayCalendar]) {
        let was = self.access
        if meetings != self.meetings { self.meetings = meetings }
        if calendars != self.calendars { self.calendars = calendars }
        if access != was {
            self.access = access
            updateActive()
        }
    }

    /// nil for events that aren't something to turn up to.
    private static func meeting(_ e: EKEvent) -> Meeting? {
        guard !e.isAllDay, e.status != .canceled, let start = e.startDate, let end = e.endDate else { return nil }
        // A trip or a rota that lasts for days is an all-day event in all but name.
        guard end.timeIntervalSince(start) < 86_400 else { return nil }
        let guests = e.hasAttendees ? e.attendees ?? [] : []
        if guests.contains(where: { $0.isCurrentUser && $0.participantStatus == .declined }) { return nil }
        let people = guests.filter { $0.participantType != .room && $0.participantType != .resource }.count
        let title = (e.title ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        return Meeting(id: "\(e.eventIdentifier ?? title)|\(start.timeIntervalSince1970)", title: title.isEmpty ? "Untitled event" : title,
                       start: start, end: end, people: people, link: MeetingLink.find(url: e.url, location: e.location, notes: e.notes))
    }

    /// Sorted, with a meeting that sits on two calendars shown once.
    static func tidy(_ list: [Meeting], callsOnly: Bool) -> [Meeting] {
        var out: [Meeting] = []
        for m in list.sorted(by: { ($0.start, $0.end, $0.title) < ($1.start, $1.end, $1.title) }) {
            if callsOnly, !m.shared { continue }
            if let i = out.firstIndex(where: { $0.title == m.title && $0.start == m.start && $0.end == m.end }) {
                if out[i].link == nil { out[i].link = m.link }
                out[i].people = max(out[i].people, m.people)
            } else {
                out.append(m)
            }
        }
        return out
    }

    /// The one to show big, then what follows. A running meeting gives way five minutes before the
    /// next. "On call" or "Focus time" gives way to anything that starts during it or later today.
    static func pick(_ all: [Meeting], at now: Date) -> (hero: Meeting?, rest: [Meeting]) {
        let live = all.filter { $0.end > now || $0.start > now }
        let running = live.filter { $0.running(at: now) }.max { ($0.shared ? 1 : 0, $0.start) < ($1.shared ? 1 : 0, $1.start) }
        let next = live.filter { $0.start > now }.min { $0.start < $1.start }
        let soon = next.map { $0.start.timeIntervalSince(now) <= 300 } ?? false
        let block = running.map { r in !r.shared && next.map { $0.start < r.end || Calendar.autoupdatingCurrent.isDate($0.start, inSameDayAs: now) } == true } ?? false
        let hero = soon || block ? next : (running ?? next)
        return (hero, live.filter { $0.id != hero?.id }.sorted { $0.start < $1.start })
    }

    /// From five minutes before until five minutes in, unless you've joined.
    func needsYou(_ m: Meeting, at now: Date) -> Bool {
        let s = m.start.timeIntervalSince(now)
        return s <= 300 && s > -300 && now < max(m.end, m.start.addingTimeInterval(1)) && joined != m.id
    }

    /// What the big number says: whole minutes, rounded up like a clock counting down.
    static func countdown(_ m: Meeting, at now: Date) -> (value: String, unit: String) {
        let running = m.running(at: now)
        let minutes = Int(((running ? m.end : m.start).timeIntervalSince(now) / 60).rounded(.up))
        if minutes <= 0 { return ("Now", "starting") }
        if minutes < 60 { return ("\(minutes)", running ? "min left" : (minutes == 1 ? "minute" : "minutes")) }
        if running { return ("\(minutes / 60)h \(minutes % 60)m", "left") }
        if Calendar.autoupdatingCurrent.isDate(m.start, inSameDayAs: now) || minutes < 6 * 60 { return ("\(minutes / 60)h \(minutes % 60)m", "to go") }
        let tomorrow = Calendar.autoupdatingCurrent.date(byAdding: .day, value: 1, to: now).map { Calendar.autoupdatingCurrent.isDate(m.start, inSameDayAs: $0) }
        return (DayClock.time(m.start), [DayClock.suffix(m.start), tomorrow == true ? "tomorrow" : DayClock.date(m.start, "EEEE")].filter { !$0.isEmpty }.joined(separator: " "))
    }

    func join(_ m: Meeting) {
        // Checked again here, so nothing but a call page can ever be opened.
        guard !isSample, let link = m.link.flatMap({ MeetingLink.check($0.url) }) else { return }
        joined = m.id
        OpenIn.url(link.url)
    }

    func askForAccess() {
        guard !isSample else { return }
        PermissionWatcher.shared.request(.event) { [weak self] _ in self?.refreshNow() }
    }

    /// Every calendar is turned off for this widget.
    var noCalendars: Bool { !calendars.isEmpty && calendars.allSatisfy { hidden.contains($0.id) } }

    override func glance(at now: Date) -> Glance {
        switch access {
        case nil: return Glance(value: "", caption: "checking", art: .symbol("calendar"))
        case .notAsked, .off: return Glance(value: "", caption: "allow Calendar", art: .symbol("calendar.badge.exclamationmark"))
        case .ready: break
        }
        if noCalendars { return Glance(value: "", caption: "no calendars chosen", art: .symbol("calendar")) }
        let now = still ?? now
        guard let m = Self.pick(meetings, at: now).hero else { return Glance(value: "", caption: "no meetings ahead", art: .symbol("calendar")) }
        let alert = needsYou(m, at: now)
        if m.running(at: now) {
            let left = m.end.timeIntervalSince(now)
            let minutes = Int((left / 60).rounded(.up))
            return Glance(value: minutes < 60 ? "\(minutes)" : "\(minutes / 60)h \(minutes % 60)m", unit: minutes < 60 ? "min" : nil, caption: "left in \(m.title)",
                          art: .ring(left / m.end.timeIntervalSince(m.start)), alert: alert)
        }
        let s = m.start.timeIntervalSince(now)
        if s <= 3600 {
            let minutes = Int((s / 60).rounded(.up))
            return Glance(value: minutes <= 0 ? "Now" : "\(minutes)", unit: minutes <= 0 ? nil : "min", caption: m.title, art: .ring(s / 3600), alert: alert)
        }
        let today = Calendar.autoupdatingCurrent.isDate(m.start, inSameDayAs: now)
        return Glance(value: DayClock.time(m.start), unit: DayClock.suffix(m.start), caption: today ? m.title : "\(DayClock.date(m.start, "EEE")), \(m.title)")
    }

    override func loadSample() {
        let now = Date(), minute = (now.timeIntervalSince1970 / 60).rounded(.down) * 60
        func at(_ m: Double) -> Date { Date(timeIntervalSince1970: minute + m * 60) }
        let zoom = MeetingLink(url: URL(string: "https://zoom.us/j/0000000000")!, service: "Zoom")
        still = at(0)
        access = .ready
        meetings = [
            Meeting(id: "1", title: "Design review", start: at(12), end: at(42), people: 5, link: zoom),
            Meeting(id: "2", title: "Lunch with Maya", start: at(75), end: at(135)),
            Meeting(id: "3", title: "Weekly planning", start: at(210), end: at(240), people: 8, link: zoom),
        ]
    }
}

struct NextMeetingWidget: FeatureWidget {
    static let shared = NextMeetingStore.shared
    static let sample = NextMeetingStore.sample
    static var options: AnyView? { AnyView(NextMeetingOptions(store: shared)) }
    @ObservedObject var store: NextMeetingStore

    var body: some View {
        switch store.access {
        case nil:
            page { EmptyHint(text: "Looking at your calendar").frame(maxHeight: .infinity) }
        case .notAsked:
            page { SetupHint("See a countdown to your next call and join it in one click. Your calendar stays on this Mac.", button: "Allow Calendar") { store.askForAccess() } }
        case .off:
            page { SetupHint("Calendar access is off. Turn on full access for Glass Widgets in System Settings.", button: "Open Settings") { store.askForAccess() } }
        case .ready:
            TimelineView(.everyMinute) { context in ready(at: store.still ?? max(context.date, .now)) }
        }
    }

    private func page<C: View>(_ note: String = "", @ViewBuilder content: () -> C) -> some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Next Meeting", "video") { Text(note).font(G.caption).foregroundStyle(G.tertiary) }
            content()
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
    }

    @ViewBuilder private func ready(at now: Date) -> some View {
        let (hero, rest) = NextMeetingStore.pick(store.meetings, at: now)
        if let hero {
            let today = Calendar.autoupdatingCurrent.isDate(hero.start, inSameDayAs: now) || hero.start <= now
            page(today ? "" : "Nothing else today") {
                HeroMeeting(meeting: hero, now: now, alert: store.needsYou(hero, at: now)) { store.join(hero) }
                    .frame(maxHeight: .infinity)
                ForEach(rest.prefix(2)) { m in
                    WidgetRow(m.title, mark: .symbol(m.link == nil ? "calendar" : "video"), strong: false,
                              value: m.running(at: now) ? "now" : DayClock.when(m.start, from: now))
                }
            }
        } else if store.noCalendars {
            page { SetupHint("Every calendar is turned off for this widget.", button: "Choose calendars") { WidgetOptions.show(.nextMeeting) } }
        } else {
            page {
                HStack(spacing: 12) {
                    Image(systemName: "calendar").font(.system(size: 26, weight: .light)).foregroundStyle(G.secondary)
                    VStack(alignment: .leading, spacing: 2) {
                        // Only what was looked at: all-day events, trips and the like are left out.
                        Text("No meetings coming up").font(.system(size: 14, weight: .semibold))
                        Text("No \(store.callsOnly ? "calls or meetings" : "timed events") in the next \(NextMeetingStore.daysAhead) days").font(G.caption).foregroundStyle(G.secondary)
                    }
                }
                .frame(maxHeight: .infinity)
            }
        }
    }
}

private struct HeroMeeting: View {
    let meeting: NextMeetingStore.Meeting
    let now: Date
    let alert: Bool
    let join: () -> Void

    var body: some View {
        let (value, unit) = NextMeetingStore.countdown(meeting, at: now)
        HStack(spacing: 14) {
            VStack(alignment: .leading, spacing: -2) {
                Text(value).font(.system(size: value.count > 5 ? 22 : 32, weight: .light).monospacedDigit())
                    .contentTransition(.numericText())
                Text(unit).font(G.caption).foregroundStyle(alert ? G.alert : G.secondary)
            }
            .foregroundStyle(alert ? G.alert : G.primary)
            .fixedSize()
            .frame(minWidth: 46, alignment: .leading)
            VStack(alignment: .leading, spacing: 3) {
                Text(meeting.title).font(.system(size: 14.5, weight: .semibold)).lineLimit(1)
                ViewThatFits(in: .horizontal) {
                    Text(detail(3))
                    Text(detail(2))
                    Text(detail(1))
                }
                .font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
            }
            Spacer(minLength: 0)
            if let link = meeting.link {
                ActionChip("Join", symbol: "video.fill", prominent: meeting.start.timeIntervalSince(now) <= 600, action: join)
                    .help("Join on \(link.service)")
            }
        }
    }

    /// The first `parts` of when, how many people, and where.
    private func detail(_ count: Int) -> String {
        var parts = [meeting.running(at: now) ? "Ends \(DayClock.full(meeting.end))" : "\(DayClock.full(meeting.start)) to \(DayClock.full(meeting.end))"]
        if meeting.people > 1 { parts.append("\(meeting.people) people") }
        if let link = meeting.link { parts.append(link.service) }
        return parts.prefix(count).joined(separator: " · ")
    }
}

private struct NextMeetingOptions: View {
    @ObservedObject var store: NextMeetingStore

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            if store.access == .ready {
                DayToggle("Only meetings", "Hide events without a call link or other people", isOn: $store.callsOnly)
                Divider()
                Text("Calendars").font(.system(size: 12.5, weight: .medium))
                DayCalendarPicker(all: store.calendars, hidden: store.hidden) { id, on in
                    if on { store.hidden.remove(id) } else { store.hidden.insert(id) }
                }
            } else if store.access != nil {
                Text("Glass Widgets needs your permission to read your calendar.").font(.system(size: 12.5)).fixedSize(horizontal: false, vertical: true)
                Button(store.access == .off ? "Open System Settings" : "Allow Calendar") { store.askForAccess() }
            }
            Divider()
            NoteLine("calendar.badge.plus", "Google and Outlook calendars show up here once you add the account in System Settings, Internet Accounts.")
            Button("Open Internet Accounts") { DayEventKit.openInternetAccounts() }
        }
        .onAppear { store.refreshNow() }
    }
}
