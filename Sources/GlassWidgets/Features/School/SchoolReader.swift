import Foundation

/// How Home Access or Google Classroom is doing.
enum SchoolStatus: Equatable {
    enum Trouble: Equatable {
        case offline, failed
        /// Read, apart from some of it.
        case partly
        /// It loaded, and nothing in it could be read.
        case changed
        /// It loaded without any classes: summer, or a message in their place.
        case empty
        /// The site asked for fewer requests.
        case slowDown
        /// Home Access wants a marking period picked first.
        case choose
        /// Someone picked another student there.
        case otherStudent
        /// macOS said no, or the browser's key no longer fits.
        case needsAllow
        case folderBlocked
        /// Another keychain question is open, so this check has to wait its turn.
        case busy
        case unreadable
    }

    case off, unchecked, ok, signedOut
    case trouble(Trouble)
}

/// How the class calendars are doing.
enum SchoolCalendars: Equatable {
    case off, unchecked, notAllowed
    case found(Int)

    var count: Int { if case .found(let n) = self { return n } else { return 0 } }
}

/// One check of Home Access. Holds nothing between checks.
enum SchoolReader {
    struct Home {
        var status: SchoolStatus
        var courses: [HomeAccess.Course] = []
        /// Whose classes these are, when the site says.
        var student: SchoolStudent?
        /// Whether the page that says it could be opened.
        var askedStudent = false
    }

    typealias Get = (URL, String) async -> SchoolSite.Reply

    /// `known` is the student whose work is shown now.
    static func home(_ base: String, known: SchoolStudent?, get: Get) async -> Home {
        guard let assignments = HomeAccess.assignments(base), let classwork = HomeAccess.classwork(base) else { return Home(status: .trouble(.failed)) }
        var loaded = false
        switch await get(assignments, "home access assignments") {
        case .offline: return Home(status: .trouble(.offline))
        case .elsewhere: return Home(status: .signedOut)
        case .page(let status, let path, let body):
            if HomeAccess.isSignIn(path: path) { return Home(status: .signedOut) }
            loaded = status == 200 && !path.lowercased().contains("/error/")
            if loaded {
                switch HomeAccess.parse(body) {
                case .classes(let courses, let complete):
                    let read = Home(status: complete ? .ok : .trouble(.partly), courses: courses)
                    return check(await whose(read, base, classwork, known: known, get: get), known: known)
                case .empty: return Home(status: .trouble(.empty))
                case .signedOut: return Home(status: .signedOut)
                case .choose: return Home(status: .trouble(.choose))
                case .unknown: break
                }
            }
        }
        // With no session, this page answers with a plain error. The one people open sends them to
        // sign in, so it tells the two apart.
        switch await get(classwork, "home access classwork") {
        case .offline: return Home(status: .trouble(.offline))
        case .elsewhere: return Home(status: .signedOut)
        case .page(let status, let path, let body):
            if HomeAccess.isSignIn(path: path) || HomeAccess.parse(body) == .signedOut { return Home(status: .signedOut) }
            return Home(status: .trouble(loaded && status == 200 ? .changed : .failed))
        }
    }

    /// One sign-in can hold several children, and the choice is made on the site. The assignments page
    /// doesn't say whose it is; the page around it does.
    private static func whose(_ read: Home, _ base: String, _ classwork: URL, known: SchoolStudent?, get: Get) async -> Home {
        guard case .page(200, let path, let body) = await get(classwork, "home access student"), !HomeAccess.isSignIn(path: path) else { return read }
        var out = read
        out.askedStudent = true
        guard let mark = HomeAccess.studentMark(body) else { return out }
        if let known, known.mark == mark { out.student = known; return out }
        // Asked once per student: this page has more on it than a name.
        var name = ""
        if known == nil, let url = HomeAccess.registration(base), case .page(200, _, let body) = await get(url, "home access name") { name = HomeAccess.studentName(body) }
        out.student = SchoolStudent(mark: mark, name: name)
        return out
    }

    /// Another student's work never takes the place of the one shown.
    static func check(_ read: Home, known: SchoolStudent?) -> Home {
        guard let known else { return read }
        if !read.askedStudent { return Home(status: .trouble(.failed)) }
        if let now = read.student, now.mark != known.mark { return Home(status: .trouble(.otherStudent)) }
        return read
    }
}

/// One check of Google Classroom.
extension SchoolReader {
    struct Classroom {
        var status: SchoolStatus
        /// The account it was read from, and its number in this browser profile.
        var email: String?
        var account = 0
        /// Every account found, when all of them were looked at.
        var accounts: [String]?
        var classes = 0
        var items: [SchoolItem] = []
        /// Whether `items` can take the place of the ones from before.
        var isRead: Bool { status == .ok || status == .trouble(.partly) }
    }

    typealias Ask = (ClassroomCall, URL, Data) async -> SchoolSite.Reply

    private struct Stop: Error { let status: SchoolStatus }

    /// `wanted` is the fingerprint of the school account's address, when it's known, and `hint` the
    /// number it had last time.
    static func classroom(wanted: String?, hint: Int?, now: Date = Date(), get: Get, ask: Ask) async -> Classroom {
        var out = Classroom(status: .unchecked)
        do {
            let page = try await account(wanted, hint, &out, get)
            func answer(_ call: ClassroomCall, _ arguments: String) async throws -> GoogleClassroom.Payload {
                guard let url = GoogleClassroom.service(call, account: out.account, page: page, number: Int.random(in: 100_000...999_999)) else { throw Stop(status: .trouble(.changed)) }
                let body = try open(await ask(call, url, GoogleClassroom.body(call, arguments, token: page.token)))
                switch GoogleClassroom.payload(call, in: body.data) {
                case .value(let p): return p
                case .signedOut: throw Stop(status: .signedOut)
                case .refused: throw Stop(status: .trouble(.failed))
                case .changed: throw Stop(status: .trouble(.changed))
                }
            }

            var classes: [GoogleClassroom.Class] = [], whole = true, token: String?
            for turn in 0..<5 {
                guard let r = GoogleClassroom.classes(try await answer(.classes, GoogleClassroom.classArguments(after: token))) else { throw Stop(status: .trouble(.changed)) }
                if r.unread > 0 { whole = false }
                if turn == 0, r.classes.isEmpty, r.unread > 0 { throw Stop(status: .trouble(.changed)) }
                classes += r.classes
                token = r.next
                if token == nil { break }
            }
            if token != nil { whole = false }
            out.classes = classes.count
            guard !classes.isEmpty else { throw Stop(status: .trouble(whole ? .empty : .changed)) }

            func list(_ stage: GoogleClassroom.Stage, pages: Int) async throws -> (work: [GoogleClassroom.Work], whole: Bool) {
                var work: [GoogleClassroom.Work] = [], unread = 0, token: String?, seen = Set<String>()
                for _ in 0..<pages {
                    guard let r = GoogleClassroom.work(try await answer(.work, GoogleClassroom.workArguments(classes.map(\.id), stage, after: token))) else { throw Stop(status: .trouble(.changed)) }
                    work += r.work.filter { seen.insert($0.classID + "/" + $0.id).inserted }
                    unread += r.unread
                    // The same page over and over.
                    if let next = r.next, next == token { throw Stop(status: .trouble(.changed)) }
                    token = r.next
                    if token == nil { break }
                }
                if work.isEmpty, unread > 0 { throw Stop(status: .trouble(.changed)) }
                return (work, unread == 0 && token == nil)
            }
            let todo = try await list(.todo, pages: 10), missing = try await list(.missing, pages: 10)
            // Only so that finished work can clear its copy from Home Access, so the first page will do.
            let done = try await list(.done, pages: 1)
            guard let sorted = sort(todo: todo.work, missing: missing.work, done: done.work, now: now) else { throw Stop(status: .trouble(.changed)) }

            let names = Dictionary(classes.map { ($0.id, $0.name) }, uniquingKeysWith: { a, _ in a })
            out.items = sorted.items.map { w, state in
                SchoolItem(w.title, course: names[w.classID] ?? "Classroom", due: w.due, hasTime: w.hasTime, state: state, source: .classroom,
                           link: GoogleClassroom.link(w, account: out.account))
            }
            out.status = whole && todo.whole && missing.whole && sorted.sure ? .ok : .trouble(.partly)
        } catch let stop as Stop {
            out.status = stop.status
        } catch {
            out.status = .trouble(.failed)
        }
        return out
    }

    /// Puts the three lists together, or gives up when they can't all be true. Google picks what goes in
    /// each list, so if it ever stopped listening to that part of the request, finished work would come
    /// back as due. Then the lists would be the same, which is what this looks for.
    static func sort(todo: [GoogleClassroom.Work], missing: [GoogleClassroom.Work], done: [GoogleClassroom.Work], now: Date)
        -> (items: [(GoogleClassroom.Work, SchoolItem.State)], sure: Bool)? {
        func key(_ w: GoogleClassroom.Work) -> String { w.classID + "/" + w.id }
        let late = Set(missing.map(key)), finished = Set(done.map(key)), open = Set(todo.map(key))
        // Missing means its time has passed. A teacher can mark something missing early, but not
        // everything there is, unless that's just one thing (and it isn't finished as well).
        if late == open, late.count > 1 || !late.isDisjoint(with: finished), missing.contains(where: { ($0.due ?? now) > now + 86_400 }) { return nil }
        // Something handed in, or falling due, between two of the requests can be in both. More than that can't.
        let both = open.union(late).intersection(finished), stray = late.subtracting(open)
        guard both.count <= 1, stray.count <= 1 || stray.count < late.count else { return nil }
        let all = todo + missing.filter { stray.contains(key($0)) }
        return (all.filter { !both.contains(key($0)) }.map { ($0, late.contains(key($0)) ? .missing : .open) } + done.map { ($0, .done) },
                both.isEmpty && stray.isEmpty)
    }

    /// Finds the school account among the ones this browser profile is signed in to.
    private static func account(_ wanted: String?, _ hint: Int?, _ out: inout Classroom, _ get: Get) async throws -> GoogleClassroom.Page {
        func page(_ n: Int) async throws -> GoogleClassroom.Page?? {
            let reply = await get(GoogleClassroom.page(n), "classroom page")
            if case .elsewhere = reply { return .some(nil) }
            let body = try open(reply)
            // Shown the first account instead: there is no account with this number.
            guard GoogleClassroom.isPage(body.path, of: n) else { return nil }
            switch GoogleClassroom.read(page: body.data) {
            case .value(let p): return p
            case .signedOut: return .some(nil)
            case .refused, .changed: throw Stop(status: .trouble(.changed))
            }
        }
        // One account that's signed out or can't be read doesn't keep the school's from being found.
        var trouble: Stop?, signedOut = false
        func look(_ n: Int) async throws -> GoogleClassroom.Page?? {
            do {
                let p = try await page(n)
                if case .some(.none) = p { signedOut = true }
                return p
            } catch let s as Stop where s.status != .trouble(.offline) && s.status != .trouble(.slowDown) {
                if s.status == .signedOut { signedOut = true } else if trouble == nil { trouble = s }
                return .some(nil)
            }
        }
        if let wanted, let hint, case .some(.some(let p)) = try await look(hint), GoogleClassroom.mark(p.email) == wanted {
            out.email = p.email; out.account = hint
            return p
        }
        let hinted = trouble
        // Google numbers them from 0, and a signed-out one keeps its number.
        var found: [(Int, GoogleClassroom.Page)] = [], skipped = 0
        for n in 0..<8 {
            guard let answer = try await look(n) else { break }
            if let p = answer { found.append((n, p)) } else { skipped += 1 }
        }
        out.accounts = found.map(\.1.email)
        let pick: (Int, GoogleClassroom.Page)?
        if let wanted { pick = found.first { GoogleClassroom.mark($0.1.email) == wanted } }
        // A personal account only when it's the only kind there is: one that couldn't be read may be the school's.
        else { pick = found.first { !SchoolChrome.isPersonal($0.1.email) } ?? (skipped == 0 ? found.first : nil) }
        guard let pick else { throw hinted ?? (signedOut ? nil : trouble) ?? Stop(status: .signedOut) }
        out.email = pick.1.email; out.account = pick.0
        return pick.1
    }

    private static func open(_ reply: SchoolSite.Reply) throws -> (path: String, data: Data) {
        switch reply {
        case .offline: throw Stop(status: .trouble(.offline))
        case .elsewhere: throw Stop(status: .signedOut)
        case .page(200, let path, let body): return (path, body)
        case .page(401, _, _): throw Stop(status: .signedOut)
        case .page(429, _, _): throw Stop(status: .trouble(.slowDown))
        case .page: throw Stop(status: .trouble(.failed))
        }
    }
}
