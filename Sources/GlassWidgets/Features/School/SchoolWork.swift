import AppKit
import SwiftUI

/// Schoolwork from Home Access Center and Google Classroom, read with the sign-ins already in the
/// person's school browser profile (or, for Classroom, from its class calendars in Calendar). Nothing
/// is read before they connect it on the Accounts page.
/// Checked every 10 minutes while the widget is on, which usually keeps Home Access from signing
/// the person out (most do so after about 20 quiet minutes).
final class SchoolWorkStore: FeatureStore {
    static let shared = SchoolWorkStore(.schoolWork)
    static let sample = SchoolWorkStore(.schoolWork, sample: true)

    @Published fileprivate(set) var connection: SchoolConnection?
    @Published fileprivate(set) var home: SchoolStatus = .off
    @Published fileprivate(set) var classroom: SchoolStatus = .off
    @Published fileprivate(set) var calendars: SchoolCalendars = .off
    @Published fileprivate(set) var data = SchoolSnapshot()
    /// Waiting for macOS's own question.
    @Published private(set) var connecting = false
    /// The browser macOS is asking about.
    private(set) var askedBrowser = "Chrome"
    @Published private(set) var connectError: String?
    @Published private(set) var checking = false

    @Published fileprivate(set) var showingGrades = false
    @Published private(set) var showGrades = true
    @Published private(set) var gradesInSimple = false
    @Published private(set) var days = 7
    /// How far back missing work is shown, in days; 0 is all of it, like Classroom's own list.
    @Published private(set) var back = 0
    @Published private(set) var muted: Set<String> = []

    private let vault = Vault()
    private let madeAt = Date()
    private var followUps: [DispatchWorkItem] = []
    /// When Classroom may be asked next. Being covered doesn't sign anyone out there, so it's asked less then.
    private var classroomTried = Date.distantPast, classroomPause = Date.distantPast
    private var seen: NSObjectProtocol?

    static let dayChoices = [3, 7, 14, 30]
    static let backChoices = [0, 14, 30, 90]

    override var interval: TimeInterval { connection == nil ? .infinity : 600 }
    /// Covered or not, Home Access has to hear from us or it signs the person out.
    override var runsWhenCovered: Bool { connection?.home != nil }
    override var glanceInterval: TimeInterval { 60 }

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        guard !sample else { return }
        showGrades = load("showGrades") ?? true
        gradesInSimple = load("gradesInSimple") ?? false
        showingGrades = load("showingGrades") ?? false
        days = load("days") ?? 7
        back = load("back") ?? 0
        muted = load("muted") ?? []
        if let saved = load("connection", as: SchoolConnection.self) {
            connection = saved
            home = saved.home == nil ? .off : .unchecked
            classroom = saved.classroom == .direct ? .unchecked : .off
            calendars = saved.classroom == .calendars ? .unchecked : .off
            data = SchoolFile.load(SchoolFile.cache) ?? SchoolSnapshot()
        }
        // Classroom is asked less while the widget is covered, so it's looked at again when it's not.
        seen = NotificationCenter.default.addObserver(forName: .widgetsVisibilityChanged, object: nil, queue: .main) { [weak self] _ in
            guard let self, self.active, self.connection?.classroom == .direct, WidgetManager.shared.anyVisible,
                  Date() >= self.classroomPause, FeatureStore.isDue(self.classroomTried, every: 540) else { return }
            self.refreshNow()
        }
        let on = connection != nil
        DispatchQueue.main.async { if PermissionWatcher.shared.school != on { PermissionWatcher.shared.school = on } }
    }

    /// Counts finished Connects, so the form knows when to close.
    @Published private(set) var connects = 0
    /// Other Google accounts are signed in to this profile, but not the school's.
    @Published private(set) var accountMissing = false

    // MARK: Connecting

    /// The Connect button. macOS shows its own question about the browser's saved sign-ins, unless only
    /// class calendars are wanted.
    func connect(_ new: SchoolConnection) {
        guard !isSample, !connecting, let browser = new.browser else { return }
        let done = { [self] in
            // A check that started while macOS was asking is for the old choice.
            vault.outdate()
            let old = connection
            if old?.profile != new.profile || old?.browserID != new.browserID || old?.home != new.home { forgetHome() }
            if new.classroom != .calendars { data.calendarItems = []; data.calendarReadAt = nil }
            if new.classroom != .direct || old?.profile != new.profile || old?.browserID != new.browserID || old?.account != new.account { forgetClassroom() }
            connection = new
            save(new, "connection")
            home = new.home == nil ? .off : .unchecked
            classroom = new.classroom == .direct ? .unchecked : .off
            calendars = new.classroom == .calendars ? .unchecked : .off
            store(data)
            PermissionWatcher.shared.school = true
            updateActive()
            checkNow()
            connects += 1
        }
        if new.usesSignIns { unlock(browser, then: done) } else { _ = vault.restart(); connectError = nil; done() }
    }

    private func forgetHome() { data.homeItems = []; data.grades = []; data.homeReadAt = nil; data.student = nil }
    private func forgetClassroom() {
        data.classroomItems = []; data.classroomReadAt = nil
        data.classroomEmail = nil; data.classroomAccount = nil; data.classroomAccounts = []
    }

    /// Checks everything at once, after a click.
    func checkNow() {
        classroomTried = .distantPast
        refreshNow()
    }

    /// Reads Classroom from another of the profile's Google accounts.
    func useAccount(_ email: String) {
        guard !isSample, var c = connection, c.classroom == .direct, email != data.classroomEmail else { return }
        // A check that's still under way is for the other account.
        vault.outdate()
        let known = data.classroomAccounts
        forgetClassroom()
        data.classroomAccounts = known
        c.account = GoogleClassroom.mark(email)
        connection = c
        save(c, "connection")
        store(data)
        classroom = .unchecked
        checkNow()
    }

    /// Shows the student who is open in Home Access now, instead of the one from before.
    func switchStudent() {
        guard !isSample, connection?.home != nil else { return }
        // A check that's still under way is for the other student.
        vault.outdate()
        forgetHome()
        store(data)
        home = .unchecked
        checkNow()
    }

    /// Asks macOS again, after a click.
    func allowAgain() {
        guard let browser = connection?.browser else { return }
        unlock(browser) { [self] in checkNow() }
    }

    private func unlock(_ browser: ChromiumBrowser, then done: @escaping () -> Void) {
        guard !connecting else { return }
        askedBrowser = browser.name
        connecting = true
        connectError = nil
        let round = vault.restart()
        DispatchQueue.global(qos: .userInitiated).async { [self] in
            // Waits here while macOS asks.
            let result = ChromeCookies.key(for: browser, ask: true)
            DispatchQueue.main.async { [self] in
                guard vault.round == round else { return }
                connecting = false
                switch result {
                case .success(let key): vault.key = key; done()
                case .failure(let failure):
                    connectError = Self.explain(failure, browser)
                    if connection != nil { checkNow() }
                }
            }
        }
    }

    func clearError() { connectError = nil }

    static func explain(_ failure: ChromeCookies.Failure, _ browser: ChromiumBrowser) -> String {
        failure == .denied ? "macOS didn't allow it. Try again and choose Always Allow." : BrowserUsage.message(failure, browser: browser)
    }

    /// Forgets everything: the choice, the key, and every assignment and grade on this Mac.
    func disconnect() {
        guard !isSample else { return }
        _ = vault.restart()
        followUps.forEach { $0.cancel() }
        followUps = []
        connection = nil
        AppEnv.defaults.removeObject(forKey: "feature.schoolWork.connection")
        AppEnv.defaults.removeObject(forKey: "feature.schoolWork.muted")
        muted = []
        home = .off; classroom = .off; calendars = .off
        classroomTried = .distantPast
        data = SchoolSnapshot()
        connecting = false; checking = false; connectError = nil
        try? FileManager.default.removeItem(at: SchoolFile.cache)
        try? FileManager.default.removeItem(at: SchoolLog.url)
        PermissionWatcher.shared.school = false
        updateActive()
    }

    // MARK: Opening things

    /// Home Access in the school profile, which asks for the sign-in when it needs one. Checks again
    /// while the person is there.
    func openHome() {
        guard !isSample, let c = connection, let url = c.home.flatMap(HomeAccess.classwork) else { return }
        SchoolChrome.open(url, in: c)
        checkSoon()
    }

    /// Checks again while the person signs in, until nothing is signed out.
    private func checkSoon() {
        followUps.forEach { $0.cancel() }
        // The browser writes new sign-ins to disk within about 30 seconds.
        followUps = [20.0, 45.0, 90.0, 180.0].map { delay in
            let work = DispatchWorkItem { [weak self] in
                guard let self, (self.home != .ok && self.home != .off) || (self.classroom != .ok && self.classroom != .off) else { return }
                self.checkNow()
            }
            DispatchQueue.main.asyncAfter(deadline: .now() + delay, execute: work)
            return work
        }
    }

    func open(_ item: SchoolItem) {
        guard !isSample, let c = connection else { return }
        if let link = item.link, SchoolCalendar.isClass(link), let url = URL(string: link) { SchoolChrome.open(url, in: c); return }
        if item.source == .homeAccess, let url = c.home.flatMap(HomeAccess.classwork) { SchoolChrome.open(url, in: c); return }
        openClassroom()
    }

    func openGrades() {
        guard !isSample, let c = connection, let url = c.home.flatMap(HomeAccess.classwork) else { return }
        SchoolChrome.open(url, in: c)
    }

    func openClassroom() {
        guard !isSample, let c = connection else { return }
        // By number, another account that is signed in could open instead of a sign-in page.
        let chooser = URL(string: "https://accounts.google.com/AccountChooser?continue=https%3A%2F%2Fclassroom.google.com%2Fh")!
        SchoolChrome.open(classroom == .signedOut && accountMissing ? chooser : GoogleClassroom.page(data.classroomAccount ?? 0), in: c)
        if classroom != .ok, classroom != .off { checkSoon() }
    }

    /// Lets the widget read class calendars. macOS asks the first time.
    func allowCalendar() {
        guard !isSample else { return }
        PermissionWatcher.shared.request(.event) { [weak self] ok in if ok { self?.checkNow() } }
    }

    /// Google's page for choosing which calendars it sends to a Mac. Class calendars often start unticked.
    func chooseCalendars() {
        guard !isSample, let c = connection, let url = URL(string: "https://calendar.google.com/calendar/syncselect") else { return }
        SchoolChrome.open(url, in: c)
    }

    static func openInternetAccounts() {
        if let url = URL(string: "x-apple.systempreferences:com.apple.Internet-Accounts-Settings.extension") { NSWorkspace.shared.open(url) }
    }

    // MARK: Small choices

    func hide(_ item: SchoolItem) {
        guard !isSample else { return }
        let now = Date()
        item.ticks.forEach { data.hidden[$0] = now }
        store(data)
    }

    func unhideAll() { data.hidden = [:]; store(data) }
    func setShowGrades(_ on: Bool) { showGrades = on; save(on, "showGrades"); if !on { show(grades: false) } }
    func setGradesInSimple(_ on: Bool) { gradesInSimple = on; save(on, "gradesInSimple") }
    func setDays(_ n: Int) { days = n; save(n, "days") }
    func setBack(_ n: Int) { back = n; save(n, "back") }
    func show(grades: Bool) { showingGrades = grades; save(grades, "showingGrades") }
    func setMuted(_ course: String, _ on: Bool) {
        let mark = SchoolText.fingerprint(course)
        if on { muted.insert(mark) } else { muted.remove(mark) }
        save(muted, "muted")
    }

    func isMuted(_ course: String) -> Bool { muted.contains(SchoolText.fingerprint(course)) }

    var courses: [String] {
        Set(data.grades.map(\.course) + (data.homeItems + data.classroomItems + data.calendarItems).map(\.course)).filter { !$0.isEmpty }.sorted()
    }

    private func store(_ snapshot: SchoolSnapshot) {
        guard !isSample, connection != nil, let json = try? JSONEncoder().encode(snapshot) else { return }
        SchoolFile.write(json, to: SchoolFile.cache)
    }

    // MARK: Checking

    /// The browser key and what has to be remembered between checks. In memory only.
    private final class Vault: @unchecked Sendable {
        private let lock = NSLock()
        private var _key: Data?, _round = 0
        private var _renewed: [String: (from: String, to: String)] = [:]

        private func read<T>(_ f: () -> T) -> T { lock.lock(); defer { lock.unlock() }; return f() }
        var key: Data? { get { read { _key } } set { read { _key = newValue } } }
        var round: Int { read { _round } }

        /// Anything started before this can no longer bring results back.
        func restart() -> Int {
            read { _round += 1; _key = nil; _renewed = [:]; return _round }
        }

        /// The same for a smaller change, keeping the key and the sign-in.
        func outdate() { read { _round += 1 } }

        /// Chrome's cookies, with the ones Home Access renewed for us, unless Chrome has a newer sign-in.
        func freshen(_ jar: [String: String]) -> [String: String] {
            read {
                var out = jar
                for (name, r) in _renewed { if jar[name] == r.from { out[name] = r.to } else { _renewed[name] = nil } }
                return out
            }
        }

        func remember(_ renewed: [String: String], jar: [String: String]) {
            read { for (name, value) in renewed { if let from = jar[name] { _renewed[name] = (from, value) } } }
        }
    }

    override func refresh() async {
        let (start, round) = await MainActor.run { (connection, vault.round) }
        guard let c = start, let browser = c.browser else { return }
        // Disconnected or changed meanwhile: nothing more is asked for, and nothing written down.
        let current = { [vault] in vault.round == round }
        let note: (String) -> Void = { if current() { SchoolLog.note($0) } }
        let (asksClassroom, known, hint) = await MainActor.run { () -> (Bool, SchoolSnapshot, Int?) in
            checking = true
            let now = Date(), wait: TimeInterval = WidgetManager.shared.anyVisible ? 540 : 3_500
            let asks = c.classroom == .direct && now >= classroomPause && FeatureStore.isDue(classroomTried, every: wait, now: now)
            if asks, vault.round == round { classroomTried = now }
            // Every account is looked at after a launch, a change, and while this one has no classes.
            let hint = classroom == .unchecked || classroom == .trouble(.empty) ? nil : data.classroomAccount
            if c.classroom == .direct, now < classroomPause, classroom == .unchecked { classroom = .trouble(.slowDown) }
            return (asks, data, hint)
        }
        note("check: home access \(c.home == nil ? "off" : "on"), classroom \(c.classroom)\(c.classroom == .direct && !asksClassroom ? ", not yet" : "")")

        let found = c.classroom == .calendars && SchoolCalendar.allowed ? SchoolCalendar.read() : nil
        if let found { note("calendar: \(found.calendars) class calendars, \(found.items.count) due") }

        var home: SchoolReader.Home?
        if let base = c.home, let host = URL(string: base)?.host {
            switch cookies([host], c, browser).map({ $0[host] ?? [:] }) {
            case .failure(let trouble):
                home = .init(status: .trouble(trouble.trouble))
            case .success(let own) where own.isEmpty:
                home = .init(status: .signedOut)
            case .success(let own):
                note("home access: \(own.count) cookies")
                let site = SchoolSite(host: host, cookies: vault.freshen(own), agent: browser.userAgent, note: note)
                home = await SchoolReader.home(base, known: known.student) { current() ? await site.get($0, label: $1) : .offline }
                if current() { vault.remember(site.renewed, jar: own) }
            }
            note("home access: \(home!.status), classes \(home!.courses.count), rows \(home!.courses.reduce(0) { $0 + $1.items.count })")
        }

        var classroom: SchoolReader.Classroom?
        if asksClassroom, current() {
            // Google's cookies are for all of its sites, so only the sign-in ones are taken from there.
            switch cookies(["google.com", GoogleClassroom.host], c, browser, only: ["google.com": GoogleClassroom.signInNames]).map({ GoogleClassroom.cookies(google: $0["google.com"] ?? [:], classroom: $0[GoogleClassroom.host] ?? [:]) }) {
            case .failure(let trouble):
                classroom = .init(status: .trouble(trouble.trouble))
            case .success(let own) where !GoogleClassroom.isSignedIn(own):
                classroom = .init(status: .signedOut)
            case .success(let own):
                note("classroom: \(own.count) cookies")
                let site = SchoolSite(host: GoogleClassroom.host, cookies: own, agent: browser.userAgent, note: note)
                classroom = await SchoolReader.classroom(wanted: c.account, hint: hint,
                                                         get: { current() ? await site.get($0, label: $1) : .offline },
                                                         ask: { current() ? await site.ask($0, $1, $2) : .offline })
            }
            let r = classroom!
            func count(_ s: SchoolItem.State) -> Int { r.items.filter { $0.state == s }.count }
            note("classroom: \(r.status), classes \(r.classes), to do \(count(.open)), missing \(count(.missing)), done \(count(.done))\(r.accounts.map { ", accounts \($0.count)" } ?? "")")
        }

        let (homeResult, classroomResult) = (home, classroom)
        await MainActor.run {
            checking = false
            apply(homeResult, classroomResult, found, round: round)
            // In case the last line was being written while the person clicked Disconnect.
            if connection == nil { try? FileManager.default.removeItem(at: SchoolLog.url) }
        }
    }

    /// These sites' own cookies, and no other's.
    private func cookies(_ hosts: [String], _ c: SchoolConnection, _ browser: ChromiumBrowser, only: [String: Set<String>] = [:]) -> Result<[String: [String: String]], TroubleError> {
        if ChromeCookies.folderBlocked(browser) { return .failure(.folderBlocked) }
        guard SchoolChrome.exists(browser, c.profile), let db = ChromeCookies.cookieFile(browser, profile: c.profile) else { return .failure(.unreadable) }
        // A second go with the key read again, in case the browser made a new one.
        for _ in 0..<2 {
            let round = vault.round
            var key = vault.key
            if key == nil {
                // After a relaunch. With Always Allow macOS hands it over without asking.
                switch SchoolChrome.quietKey(browser) {
                case .key(let found): key = found; if vault.round == round { vault.key = found }
                case .needsAllow: return .failure(.needsAllow)
                case .busy: return .failure(.busy)
                case .missing: return .failure(.unreadable)
                }
            }
            var stats = ChromeCookies.ReadStats()
            guard let key, let jars = ChromeCookies.read(db, domains: hosts, key: key, only: only, stats: &stats) else { return .failure(.unreadable) }
            if stats.undecryptable == 0 || jars.values.contains(where: { !$0.isEmpty }) { return .success(jars) }
            vault.key = nil
        }
        return .failure(.unreadable)
    }

    private struct TroubleError: Error {
        let trouble: SchoolStatus.Trouble
        static let needsAllow = Self(trouble: .needsAllow), busy = Self(trouble: .busy)
        static let unreadable = Self(trouble: .unreadable), folderBlocked = Self(trouble: .folderBlocked)
    }

    private func apply(_ home: SchoolReader.Home?, _ classroom: SchoolReader.Classroom?, _ found: SchoolCalendar.Found?, round: Int) {
        // Disconnected or changed meanwhile: none of this belongs here any more.
        guard vault.round == round, var c = connection else { return }
        let now = Date()
        var next = data
        next.hidden = next.hidden.filter { now.timeIntervalSince($0.value) < 180 * 86_400 }
        if let home {
            if home.status == .ok || home.status == .trouble(.partly) {
                next.grades = home.courses.map { SchoolGrade(course: $0.name, average: $0.average) }
                next.homeItems = home.courses.flatMap(\.items)
                next.homeReadAt = now
                if home.askedStudent { next.student = home.student }
            }
            if home.status != .trouble(.busy), self.home != home.status { self.home = home.status }
        }
        if let r = classroom {
            if r.isRead {
                next.classroomItems = r.items
                next.classroomReadAt = now
            }
            if let email = r.email {
                next.classroomEmail = email
                next.classroomAccount = r.account
                // From here on it's this one, however Google numbers them. A personal one only if it's picked.
                if c.account == nil, r.isRead, !SchoolChrome.isPersonal(email) { c.account = GoogleClassroom.mark(email); connection = c; save(c, "connection") }
            }
            if let all = r.accounts, !all.isEmpty { next.classroomAccounts = all }
            accountMissing = r.status == .signedOut && r.email == nil && r.accounts?.isEmpty == false
            if r.status == .trouble(.slowDown) { classroomPause = now + 3_600 }
            if r.status == .trouble(.busy) { classroomTried = .distantPast } else if self.classroom != r.status { self.classroom = r.status }
        }
        let seen: SchoolCalendars = c.classroom != .calendars ? .off : found.map { .found($0.calendars) } ?? .notAllowed
        if calendars != seen { calendars = seen }
        next.calendarItems = found?.items ?? []
        if seen.count > 0 { next.calendarReadAt = now }
        if next != data { data = next; store(next) }
        // Only a check that got past the question it's about.
        if home != nil || classroom != nil, c.browser?.name == askedBrowser, self.home != .trouble(.needsAllow), self.classroom != .trouble(.needsAllow), connectError != nil { connectError = nil }
        if home?.status == .trouble(.busy) || classroom?.status == .trouble(.busy) {
            DispatchQueue.main.asyncAfter(deadline: .now() + 30) { [weak self] in if self?.active == true { self?.refreshNow() } }
        }
    }

    // MARK: What to show

    func board(at time: Date) -> SchoolBoard {
        // Made-up data doesn't grow old while the app window is open.
        let now = isSample ? madeAt : time
        return SchoolBoard(home: home, classroom: classroom, calendars: calendars, data: data, days: days, back: back == 0 ? nil : back, muted: muted,
                    browser: connection?.browser?.name ?? "Chrome", now: now)
    }

    override func glance(at now: Date) -> Glance {
        guard connection != nil else { return Glance(value: "", caption: "connect your school", art: .symbol("graduationcap")) }
        return board(at: now).glance(average: showGrades && gradesInSimple)
    }

    // MARK: Made-up data

    override func loadSample() {
        let now = Date(), c = Calendar.current, today = c.startOfDay(for: now)
        func day(_ n: Int, _ hour: Int? = nil) -> Date { c.date(byAdding: .hour, value: hour ?? 0, to: c.date(byAdding: .day, value: n, to: today)!)! }
        connection = SchoolConnection(browserID: "com.google.Chrome", profile: "Profile 1", profileName: "School", home: "https://hac.example.org/HomeAccess", classroom: .direct)
        home = .ok
        classroom = .ok
        data.homeItems = [
            SchoolItem("Cell respiration lab", course: "AP Biology", due: day(-3), state: .missing, source: .homeAccess),
            SchoolItem("Unit 4 test", course: "Algebra II", due: day(3), source: .homeAccess),
        ]
        data.classroomItems = [
            SchoolItem("Gatsby chapters 5 and 6", course: "English III", due: day(0, 23) + 3540, hasTime: true, source: .classroom),
            SchoolItem("Causes of World War I", course: "World History", due: day(1, 15), hasTime: true, source: .classroom),
            SchoolItem("Vocabulario 3", course: "Spanish III", due: day(4), source: .classroom),
        ]
        data.grades = [("AP Biology", "91"), ("Algebra II", "88.5"), ("English III", "94"), ("World History", "90"), ("Spanish III", "97"), ("Chemistry", "86")]
            .map { SchoolGrade(course: $0.0, average: $0.1) }
        data.homeReadAt = now - 180
        data.classroomReadAt = now - 180
        data.classroomEmail = "pat@students.example.org"
    }

    #if DEBUG
    /// For checking every state by eye. Sample stores only.
    func pose(home: SchoolStatus? = nil, classroom: SchoolStatus? = nil, calendars: SchoolCalendars? = nil, grades: Bool = false, connected: Bool = true, connecting: Bool = false,
              edit: (inout SchoolSnapshot) -> Void = { _ in }) {
        guard isSample else { return }
        if let home { self.home = home }
        if let classroom { self.classroom = classroom }
        if let calendars { self.calendars = calendars }
        showingGrades = grades
        self.connecting = connecting
        if !connected { connection = nil }
        edit(&data)
    }
    #endif
}
