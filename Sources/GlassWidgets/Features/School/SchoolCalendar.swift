import EventKit
import Foundation

/// Due dates from Google Classroom's own calendars. Google keeps one per class and puts every
/// assignment that has a due date in it, so with the school account in Calendar on this Mac they
/// can be read without touching the site. They don't say whether something was turned in. This is
/// the other choice, for people who'd rather not have the site read, or whose school blocks it.
enum SchoolCalendar {
    struct Event {
        var calendar: String
        var title: String
        var start: Date
        var allDay: Bool
        var url: String?
        var notes: String?
        /// In a calendar that may come from Google: one of an online account's, but not iCloud's.
        var online = true
    }

    struct Found: Equatable {
        var calendars = 0
        var items: [SchoolItem] = []
    }

    static var allowed: Bool { EKEventStore.authorizationStatus(for: .event) == .fullAccess }

    /// Only call when `allowed`; it never asks.
    static func read(now: Date = Date()) -> Found {
        guard allowed else { return Found() }
        let store = PermissionWatcher.shared.events, c = Calendar.current
        // What this brings in is there for the next check.
        store.refreshSourcesIfNecessary()
        // Far enough either way to recognise a class calendar in a quiet week.
        guard let start = c.date(byAdding: .day, value: -45, to: now), let end = c.date(byAdding: .day, value: 45, to: now) else { return Found() }
        let events = store.events(matching: store.predicateForEvents(withStart: start, end: end, calendars: nil)).compactMap { e -> Event? in
            guard let at = e.startDate else { return nil }
            return Event(calendar: e.calendar?.title ?? "", title: e.title ?? "", start: at, allDay: e.isAllDay, url: e.url?.absoluteString, notes: e.notes,
                         online: e.calendar.map { mayBeGoogle($0.type, account: $0.source?.title ?? "") } ?? false)
        }
        return read(events, now: now)
    }

    /// iCloud's calendars are of the same type as Google's; only the account's name differs.
    static func mayBeGoogle(_ type: EKCalendarType, account: String) -> Bool {
        type == .subscription || (type == .calDAV && account.lowercased() != "icloud")
    }

    static func read(_ events: [Event], now: Date, calendar: Calendar = .current) -> Found {
        let today = calendar.startOfDay(for: now)
        // Someone's own "Question: …" doesn't make theirs a class calendar; a link to classwork in an
        // account's shared calendar does. The account's main calendar is named after its address.
        let shared = events.filter { $0.online && !$0.calendar.contains("@") }
        let classes = Set(shared.filter { classroomLink($0) != nil }.map(\.calendar))
        var seen = Set<String>(), items: [SchoolItem] = []
        for e in shared where classes.contains(e.calendar) && e.start >= today {
            let link = classroomLink(e), named = prefix(e.title)
            // A teacher's own events ("Tutoring in room 204") sit in the same calendar.
            guard link != nil || named != nil else { continue }
            let title = String(e.title.dropFirst(named?.count ?? 0)).trimmingCharacters(in: .whitespaces)
            guard !title.isEmpty else { continue }
            let item = SchoolItem(title, course: e.calendar, due: e.start, hasTime: !e.allDay, source: .calendar, link: link)
            if seen.insert(item.id).inserted { items.append(item) }
        }
        return Found(calendars: classes.count, items: items.sorted { ($0.due!, $0.title) < ($1.due!, $1.title) })
    }

    /// Google names them "Assignment: Essay 2".
    private static func prefix(_ title: String) -> String? {
        ["Assignment:", "Quiz assignment:", "Question:"].first { title.lowercased().hasPrefix($0.lowercased()) }
    }

    private static func classroomLink(_ e: Event) -> String? { classroomLink(e.url) ?? classroomLink(e.notes) }

    /// The first link in some text, if it leads to a piece of classwork.
    static func classroomLink(_ text: String?) -> String? {
        guard let text, let r = text.range(of: #"https://classroom\.google\.com/[A-Za-z0-9/_\-]+"#, options: .regularExpression) else { return nil }
        let link = String(text[r])
        return isWork(link) ? link : nil
    }

    /// Whether an address is a class's page, or one inside it.
    static func isClass(_ link: String) -> Bool {
        guard let c = URLComponents(string: link), c.scheme == "https", c.host == GoogleClassroom.host, c.user == nil else { return false }
        return c.path.split(separator: "/").contains("c")
    }

    /// Whether an address is one assignment's page: …/c/<class>/a/<item>.
    static func isWork(_ link: String) -> Bool {
        guard let c = URLComponents(string: link), c.scheme == "https", c.host == "classroom.google.com" else { return false }
        let p = c.path.split(separator: "/").map(String.init)
        guard let i = p.firstIndex(of: "c") else { return false }
        return i + 3 < p.count && ["a", "sa", "q", "mc", "qa"].contains(p[i + 2])
    }
}
