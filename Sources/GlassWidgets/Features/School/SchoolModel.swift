import CryptoKit
import Foundation

/// One piece of schoolwork, from any source.
struct SchoolItem: Codable, Equatable, Identifiable {
    enum Source: String, Codable { case homeAccess, classroom, calendar }
    enum State: String, Codable {
        /// Not graded and not marked missing. Past its due date that only means "not graded yet".
        case open
        case missing, incomplete
        /// Graded, turned in or excused. Kept so the other source's copy can be dropped.
        case done
    }

    var title: String
    var course: String
    var due: Date?
    /// Whether `due` is a moment or just a day.
    var hasTime = false
    var state: State
    var source: Source
    /// The assignment's page on Classroom, or its class's. Home Access items open the Classwork page.
    var link: String?
    /// Fingerprints of this item and the copies merged into it.
    var keys: [String] = []
    /// What ticking it off remembers. Work that was ticked off and is then marked missing comes back.
    var ticks: [String] { needsYou ? keys.map { $0 + "!" } : keys }

    var id: String { keys.first ?? "\(source.rawValue)|\(course)|\(title)|\(due?.timeIntervalSince1970 ?? 0)" }
    var needsYou: Bool { state == .missing || state == .incomplete }

    init(_ title: String, course: String, due: Date?, hasTime: Bool = false, state: State = .open, source: Source, link: String? = nil) {
        self.title = title; self.course = course; self.due = due; self.hasTime = hasTime
        self.state = state; self.source = source; self.link = link
        let day = due.map { String(Int(Calendar.current.startOfDay(for: $0).timeIntervalSince1970)) } ?? "-"
        keys = [SchoolText.fingerprint("\(source == .homeAccess ? "h" : "c")|\(course)|\(title)|\(day)")]
    }
}

struct SchoolGrade: Codable, Equatable, Identifiable {
    var course: String
    /// As the school shows it ("93.5", "B+"), or nil before there's an average.
    var average: String?
    var id: String { course }
    var number: Double? { average.flatMap(Double.init) }
}

/// Whose work Home Access shows.
struct SchoolStudent: Codable, Equatable {
    /// Fingerprint of the student's number there.
    var mark: String
    var name: String
}

/// What was last read, kept in one small file only this account can open.
struct SchoolSnapshot: Codable, Equatable {
    var grades: [SchoolGrade] = []
    var homeItems: [SchoolItem] = []
    var homeReadAt: Date?
    var student: SchoolStudent?
    var calendarItems: [SchoolItem] = []
    var calendarReadAt: Date?
    var classroomItems: [SchoolItem] = []
    var classroomReadAt: Date?
    /// The Google account it was read from, its number in the browser profile, and the others there.
    var classroomEmail: String?
    var classroomAccount: Int?
    var classroomAccounts: [String] = []
    /// Fingerprint → when it was ticked off.
    var hidden: [String: Date] = [:]
}

extension SchoolSnapshot {
    /// Files from before Classroom was read directly lack its part.
    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        self.init()
        grades = try c.decode([SchoolGrade].self, forKey: .grades)
        homeItems = try c.decode([SchoolItem].self, forKey: .homeItems)
        homeReadAt = try c.decodeIfPresent(Date.self, forKey: .homeReadAt)
        student = try c.decodeIfPresent(SchoolStudent.self, forKey: .student)
        calendarItems = try c.decode([SchoolItem].self, forKey: .calendarItems)
        calendarReadAt = try c.decodeIfPresent(Date.self, forKey: .calendarReadAt)
        classroomItems = try c.decodeIfPresent([SchoolItem].self, forKey: .classroomItems) ?? []
        classroomReadAt = try c.decodeIfPresent(Date.self, forKey: .classroomReadAt)
        classroomEmail = try c.decodeIfPresent(String.self, forKey: .classroomEmail)
        classroomAccount = try c.decodeIfPresent(Int.self, forKey: .classroomAccount)
        classroomAccounts = try c.decodeIfPresent([String].self, forKey: .classroomAccounts) ?? []
        hidden = try c.decode([String: Date].self, forKey: .hidden)
    }
}

enum SchoolText {
    /// Short and one way, so settings never hold a class or assignment name.
    static func fingerprint(_ s: String) -> String {
        SHA256.hash(data: Data(s.utf8)).prefix(8).map { String(format: "%02x", $0) }.joined()
    }

    /// "today", "today 3 PM", "tomorrow", "Fri", "Jan 12".
    static func due(_ item: SchoolItem, at now: Date, calendar: Calendar = .current) -> String {
        switch item.state {
        case .missing: return "missing"
        case .incomplete: return "incomplete"
        case .open, .done: break
        }
        guard let due = item.due else { return "no date" }
        let days = calendar.dateComponents([.day], from: calendar.startOfDay(for: now), to: calendar.startOfDay(for: due)).day ?? 0
        switch days {
        case 0:
            let c = calendar.dateComponents([.hour, .minute], from: due)
            // Classroom fills in 11:59 PM when the teacher sets no time.
            guard item.hasTime, !(c.hour == 23 && c.minute == 59), !(c.hour == 0 && c.minute == 0) else { return "today" }
            return "today " + due.formatted(c.minute == 0 ? .dateTime.hour() : .dateTime.hour().minute())
        case 1: return "tomorrow"
        case 2...6: return due.formatted(.dateTime.weekday(.abbreviated))
        default: return due.formatted(.dateTime.month(.abbreviated).day())
        }
    }

    static func full(_ item: SchoolItem) -> String {
        var parts = [item.title, item.course]
        if let due = item.due {
            parts.append("Due " + due.formatted(item.hasTime ? .dateTime.weekday(.wide).month().day().hour().minute() : .dateTime.weekday(.wide).month().day()))
        }
        return parts.filter { !$0.isEmpty }.joined(separator: "\n")
    }
}

/// Turns what the sources said into the short list the widget shows.
enum SchoolPlan {
    private static let generic: Set<String> = ["homework", "hw", "quiz", "test", "worksheet", "notes", "reading", "chapter", "ch", "unit", "lesson",
                                               "classwork", "cw", "lab", "essay", "review", "daily", "assignment", "warm", "up", "bell", "ringer",
                                               "exam", "project", "the", "a", "an", "of", "and", "for", "to", "on", "in", "day", "week", "part"]
    /// "Unit 5 test" and "Unit 5 test review" are two things.
    private static let kinds: Set<String> = ["test", "quiz", "exam", "midterm", "final", "review", "notes", "project", "essay", "lab", "report", "homework", "hw",
                                             "classwork", "cw", "worksheet", "reading", "outline", "draft", "rough", "packet", "study", "guide", "practice",
                                             "corrections", "retake", "makeup", "presentation", "poster", "reflection", "questions", "part"]
    private static let courseNoise: Set<String> = ["ap", "honors", "hon", "pre", "adv", "advanced", "period", "per", "p", "block", "sem", "s1", "s2",
                                                   "a", "b", "i", "ii", "iii", "iv", "the", "of", "and", "class", "room", "fall", "spring"]

    static func words(_ s: String) -> [String] {
        s.lowercased().folding(options: .diacriticInsensitive, locale: nil).split { !$0.isLetter && !$0.isNumber }.map(String.init)
    }

    /// "AP Biology" and "Bio P3 (Smith)" can be the same class; "Physics" and "Algebra II" can't.
    static func sameCourse(_ a: String, _ b: String) -> Bool {
        let keep: (String) -> [String] = { words($0).filter { $0.count > 1 && !courseNoise.contains($0) && Int($0) == nil } }
        let x = keep(a), y = keep(b)
        return x.contains { p in y.contains { q in p == q || (min(p.count, q.count) >= 3 && (p.hasPrefix(q) || q.hasPrefix(p))) } }
    }

    /// Whether two items are the same assignment seen in two places: 0 for the same title on the same
    /// day, 1 for the same title a day apart, 2 for nearly the same title on the same day, nil for no.
    static func match(_ a: SchoolItem, _ b: SchoolItem, calendar: Calendar = .current) -> Int? {
        var sameDay = false
        if let x = a.due, let y = b.due {
            // Most pairs end here, before the slow calendar work. Neighbouring days are never 50 hours apart.
            guard abs(x.timeIntervalSince(y)) < 180_000 else { return nil }
            let days = calendar.dateComponents([.day], from: calendar.startOfDay(for: x), to: calendar.startOfDay(for: y)).day ?? 99
            guard abs(days) <= 1 else { return nil }
            sameDay = days == 0
        }
        let x = Set(words(a.title)).subtracting(["the", "a", "an"]), y = Set(words(b.title)).subtracting(["the", "a", "an"])
        guard !x.isEmpty, !y.isEmpty else { return nil }
        let shared = x.intersection(y), differing = x.symmetricDifference(y)
        // Finished work only stands for an open copy that is surely the same: "Bell ringer" comes every day.
        let finished = (a.state == .done) != (b.state == .done)
        if !differing.isEmpty {
            // "Homework 5" is never "Homework 6", nor "World War I" "World War II".
            guard sameDay, !finished, Double(shared.count) / Double(x.union(y).count) >= 0.75,
                  differing.allSatisfy({ $0.count > 2 && !kinds.contains($0) && !$0.contains(where: \.isNumber) && $0 != "iii" }) else { return nil }
        } else if finished, !sameDay {
            return nil
        }
        // Class names that don't match ("Smith 3rd" for "AP Biology") need a title that says something by itself.
        guard sameCourse(a.course, b.course) || (differing.isEmpty && shared.filter { !generic.contains($0) && Int($0) == nil }.count >= 2) else { return nil }
        return differing.isEmpty ? (sameDay ? 0 : 1) : 2
    }

    /// One list out of both sources. Home Access is the gradebook, so what it says was graded or is
    /// missing stands. Classroom knows the time and the link, and, read directly, what was turned in or
    /// is missing among the work the gradebook hasn't got to.
    static func merge(home: [SchoolItem], classroom calendar: [SchoolItem]) -> [SchoolItem] {
        var pairs: [(rank: Int, home: Int, calendar: Int)] = []
        for (h, item) in home.enumerated() {
            for (c, other) in calendar.enumerated() { if let rank = match(item, other) { pairs.append((rank, h, c)) } }
        }
        var out = home, taken = Set<Int>(), used = Set<Int>()
        // The surest matches first, so a near miss never takes the place of the real one.
        for p in pairs.sorted(by: { ($0.rank, $0.home, $0.calendar) < ($1.rank, $1.home, $1.calendar) }) where !taken.contains(p.home) && !used.contains(p.calendar) {
            taken.insert(p.home); used.insert(p.calendar)
            let other = calendar[p.calendar]
            out[p.home].keys += other.keys
            out[p.home].link = other.link
            if out[p.home].state == .open { out[p.home].state = other.state }
            if let due = other.due, other.hasTime || out[p.home].due == nil { out[p.home].due = due; out[p.home].hasTime = other.hasTime }
        }
        return out + calendar.indices.filter { !used.contains($0) }.map { calendar[$0] }
    }

    /// Missing first (newest first), then what's due from today on, soonest first. `back` is how many
    /// days missing work is shown for; nil is for ever. Work that fell due after `since`, the last check, stays
    /// even past midnight: whether it was handed in isn't known yet.
    static func list(_ items: [SchoolItem], hidden: Set<String>, muted: Set<String>, days: Int, back: Int? = nil, since: Date? = nil, now: Date,
                     calendar: Calendar = .current) -> (missing: [SchoolItem], due: [SchoolItem]) {
        let today = calendar.startOfDay(for: now)
        let end = calendar.date(byAdding: .day, value: days + 1, to: today) ?? now, from = min(today, since ?? today)
        let shown = items.filter { item in
            !item.ticks.contains(where: hidden.contains) && !muted.contains(SchoolText.fingerprint(item.course))
        }
        let start = back.flatMap { calendar.date(byAdding: .day, value: -$0, to: today) } ?? .distantPast
        let missing = shown.filter { $0.needsYou && ($0.due ?? now) >= start }.sorted { ($0.due ?? .distantPast, $1.title) > ($1.due ?? .distantPast, $0.title) }
        let due = shown.filter { $0.state == .open && ($0.due.map { $0 >= from && $0 < end } ?? false) }
            .sorted { ($0.due!, $0.title) < ($1.due!, $1.title) }
        return (missing, due)
    }

    /// Up to `rows` of them. Missing work goes first, but never pushes out everything that's due soon.
    static func top(_ missing: [SchoolItem], _ due: [SchoolItem], rows: Int) -> [SchoolItem] {
        let m = min(missing.count, max(rows / 2, rows - due.count))
        return Array((missing.prefix(m) + due).prefix(rows))
    }
}
