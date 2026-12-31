import Foundation

/// What the widget says, worked out from what's known. No system access, so it can be tested.
struct SchoolBoard {
    /// Something about a source the person should know, with at most one thing to click.
    struct Notice: Equatable, Identifiable {
        enum Action: Equatable { case signIn, signInClassroom, allow, calendar, addAccount, openHome, openClassroom, account, switchStudent, fullDisk, retry }
        var text: String
        /// How old what's shown is, when it isn't fresh.
        var age: String?
        var button: String?
        var action: Action?
        var signedOut = false
        var id: String { text }
    }

    var missing: [SchoolItem] = []
    var due: [SchoolItem] = []
    var soon = 0
    var notices: [Notice] = []
    /// What's wrong with Home Access, for the grades.
    var homeNotice: Notice?
    /// Home Access was read just now, so an empty list of grades means there are none.
    var gradesKnown: Bool
    var grades: [SchoolGrade]
    var gradesAge: String?
    /// Everything connected was read a short while ago and can tell the whole story, so "nothing due"
    /// would be true. Class calendars can't: some classes may not be in them, and they are only as
    /// fresh as Calendar's last sync.
    var certain: Bool
    /// Everything connected was read, class calendars included.
    var allRead: Bool
    /// A source hasn't been looked at since the app started.
    var checking: Bool
    /// Nothing has been read or tried yet.
    var waiting: Bool
    /// Home Access or Classroom is signed out, the other isn't there or can't be read either, and
    /// there's nothing earlier to show.
    var allSignedOut: Bool
    /// The last time anything was read.
    var readAt: Date?
    /// What was read, when that isn't all there may be: "Home Access", "3 class calendars".
    var covered: String?
    var days: Int
    private let calendarCount: Int

    init(home: SchoolStatus, classroom: SchoolStatus = .off, calendars: SchoolCalendars, data: SchoolSnapshot, days: Int, back: Int? = nil, muted: Set<String>,
         browser: String, now: Date) {
        self.days = days
        calendarCount = calendars.count
        let calendarLive = calendars.count > 0 || calendars == .unchecked
        let hidden = Set(data.hidden.keys)
        // Old copies stay useful for a while, but not for ever.
        let fresh: (Date?) -> Bool = { $0.map { now.timeIntervalSince($0) < 14 * 86_400 } ?? false }
        let all = SchoolPlan.merge(home: home != .off && fresh(data.homeReadAt) ? data.homeItems : [],
                                   classroom: classroom != .off ? (fresh(data.classroomReadAt) ? data.classroomItems : [])
                                       : calendarLive && fresh(data.calendarReadAt) ? data.calendarItems : [])
        let since = classroom == .ok ? data.classroomReadAt.flatMap { now.timeIntervalSince($0) < 3_600 ? $0 : nil } : nil
        (missing, due) = SchoolPlan.list(all, hidden: hidden, muted: muted, days: days, back: back, since: since, now: now)
        soon = days == 7 ? due.count : SchoolPlan.list(all, hidden: hidden, muted: muted, days: 7, since: since, now: now).due.count
        grades = data.grades.filter { !muted.contains(SchoolText.fingerprint($0.course)) }

        func age(_ date: Date?) -> String? {
            guard let date else { return nil }
            let s = DateText.short(date, from: now)
            return s == "now" ? "just now" : "\(s) ago"
        }
        // Checks run every 10 minutes, so anything older means they've been held up.
        let recent: (Date?) -> Bool = { $0.map { now.timeIntervalSince($0) < 3_600 } ?? false }
        func lastAge(_ s: SchoolStatus, _ read: Date?) -> String? { s == .ok || s == .unchecked || s == .trouble(.partly) ? nil : age(read) }
        gradesAge = home == .ok && now.timeIntervalSince(data.homeReadAt ?? .distantPast) < 1_800 ? nil : age(data.homeReadAt)

        let classroomRead = classroom == .ok && recent(data.classroomReadAt)
        let homeRead = home == .ok && recent(data.homeReadAt), calendarsRead = calendars.count > 0 && recent(data.calendarReadAt)
        gradesKnown = (home == .ok || home == .trouble(.partly)) && recent(data.homeReadAt)
        let sitesRead = (home == .off || homeRead) && (classroom == .off || classroomRead)
        certain = sitesRead && calendars == .off && (homeRead || classroomRead)
        allRead = sitesRead && (calendars == .off || calendarsRead)
        let read = [homeRead ? "Home Access" : nil, classroomRead ? "Classroom" : nil, calendarsRead ? "\(calendars.count) class calendar\(calendars.count == 1 ? "" : "s")" : nil].compactMap { $0 }
        covered = certain || read.isEmpty ? nil : read.joined(separator: " and ")
        let sites = [home, classroom]
        let sitesWait = sites.allSatisfy { $0 == .off || $0 == .unchecked }, calendarsWait = calendars == .off || calendars == .unchecked
        waiting = data.homeReadAt == nil && data.calendarReadAt == nil && data.classroomReadAt == nil && sitesWait && calendarsWait
        checking = sites.contains(.unchecked) || calendars == .unchecked
        allSignedOut = sites.contains(.signedOut) && !homeRead && !classroomRead && !checking && calendars.count == 0 && missing.isEmpty && due.isEmpty
        readAt = [data.homeReadAt, data.calendarReadAt, data.classroomReadAt].compactMap { $0 }.max()

        if let n = Self.notice(home, "Home Access", browser: browser, age: lastAge(home, data.homeReadAt)) { notices.append(n) }
        if home == .ok, !homeRead { notices.append(Notice(text: "Showing Home Access", age: age(data.homeReadAt), button: "Check now", action: .retry)) }
        homeNotice = notices.first
        // What's wrong with the browser is said once.
        if let n = Self.notice(classroom, "Classroom", browser: browser, age: lastAge(classroom, data.classroomReadAt)), !notices.contains(where: { $0.text == n.text }) { notices.append(n) }
        if classroom == .ok, !classroomRead { notices.append(Notice(text: "Showing Classroom", age: age(data.classroomReadAt), button: "Check now", action: .retry)) }
        switch calendars {
        case .off, .unchecked: break
        case .notAllowed: notices.append(Notice(text: "Classroom due dates need Calendar", button: "Allow", action: .calendar))
        case .found(0): notices.append(Notice(text: "No class calendars on this Mac", button: "Add account", action: .addAccount))
        case .found: if !calendarsRead { notices.append(Notice(text: "Showing class calendars", age: age(data.calendarReadAt), button: "Check now", action: .retry)) }
        }
    }

    private static func notice(_ status: SchoolStatus, _ site: String, browser: String, age: String?) -> Notice? {
        let home = site == "Home Access", open: Notice.Action = home ? .openHome : .openClassroom
        switch status {
        case .off, .unchecked, .ok, .trouble(.busy): return nil
        case .signedOut: return Notice(text: "\(site) signed out", age: age, button: "Sign in", action: home ? .signIn : .signInClassroom, signedOut: true)
        case .trouble(.offline): return Notice(text: "Couldn't reach \(site)", age: age, button: "Try again", action: .retry)
        case .trouble(.slowDown): return Notice(text: "\(site) asked for a pause", age: age)
        case .trouble(.failed): return Notice(text: "\(site) isn't answering", age: age, button: "Try again", action: .retry)
        case .trouble(.partly): return Notice(text: "Couldn't read all of \(site)", age: age, button: "Open", action: open)
        case .trouble(.changed): return Notice(text: "\(site) changed its page", age: age, button: "Open", action: open)
        // More likely the wrong account than no school.
        case .trouble(.empty): return home ? Notice(text: "Home Access is empty", age: age, button: "Open", action: open)
            : Notice(text: "No classes in Classroom", age: age, button: "Account", action: .account)
        case .trouble(.choose): return Notice(text: "Home Access asks for a term", age: age, button: "Open", action: .openHome)
        case .trouble(.otherStudent): return Notice(text: "Another student is open", age: age, button: "Switch", action: .switchStudent)
        case .trouble(.needsAllow): return Notice(text: "\(browser) sign-ins need your OK", age: age, button: "Allow", action: .allow)
        case .trouble(.folderBlocked): return Notice(text: "macOS is blocking \(browser)'s folder", age: age, button: "Open settings", action: .fullDisk)
        case .trouble(.unreadable): return Notice(text: "Couldn't read \(browser)'s sign-ins", age: age, button: "Try again", action: .retry)
        }
    }

    var average: Double? {
        let n = grades.compactMap(\.number)
        return n.isEmpty ? nil : n.reduce(0, +) / Double(n.count)
    }

    /// Never "nothing due" unless that's known.
    func glance(average show: Bool) -> Glance {
        if waiting { return Glance(value: "", caption: "reading your classes", art: .symbol("graduationcap")) }
        if allSignedOut { return Glance(value: "", caption: "signed out", art: .symbol("person.crop.circle.badge.exclamationmark"), alert: true) }
        let out = notices.first(where: \.signedOut)
        // Older numbers say so here too.
        let old = certain ? "" : notices.compactMap(\.age).first.map { ", as of \($0)" } ?? ""
        if !missing.isEmpty { return Glance(value: "\(missing.count)", caption: out == nil ? "missing" + old : "missing, signed out", alert: true) }
        if soon > 0 {
            if let out { return Glance(value: "\(soon)", caption: out.text.lowercased(), alert: true) }
            if !old.isEmpty { return Glance(value: "\(soon)", caption: "due" + old) }
            return Glance(value: "\(soon)", caption: allRead || checking ? "due this week" : covered.map { "due in \($0)" } ?? "due this week")
        }
        if let out { return Glance(value: "", caption: out.text.lowercased(), art: .symbol("person.crop.circle.badge.exclamationmark"), alert: true) }
        if checking { return Glance(value: "", caption: "checking", art: .symbol("graduationcap")) }
        if allRead, !certain {
            if show, let average { return Glance(value: HomeAccess.number(average), caption: "average") }
            // No tick: that would say more than the calendars can.
            return Glance(value: "", caption: covered?.hasPrefix("Home") == true ? "nothing due found" : "nothing in \(calendarCount) calendar\(calendarCount == 1 ? "" : "s")", art: .symbol("tray"))
        }
        guard certain else { return Glance(value: "", caption: covered == nil ? "couldn't check" : "couldn't check it all", art: .symbol("questionmark.circle")) }
        if show, let average { return Glance(value: HomeAccess.number(average), caption: "average, nothing due") }
        return Glance(value: "", caption: "nothing due this week", art: .symbol("checkmark"))
    }
}
