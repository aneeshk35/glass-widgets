#if DEBUG
import Foundation

/// Made-up Classroom replies, in the shapes the site is known to use.
extension SchoolSelfTest {
    private typealias G = GoogleClassroom
    private static func json(_ any: Any) -> String { String(decoding: try! JSONSerialization.data(withJSONObject: any, options: [.fragmentsAllowed, .withoutEscapingSlashes]), as: UTF8.self) }

    /// A reply the way it's sent: a guard line, then lengths and arrays over several lines.
    private static func reply(_ call: ClassroomCall, _ payload: String?, error: String = "null") -> Data {
        let row = "[\"wrb.fr\",\"\(call.rawValue)\",\(payload.map { json($0) } ?? "null"),null,null,\(error),\"generic\"]"
        return Data(")]}'\n\n1234\n[\(row)\n,[\"di\",41]\n,[\"af.httprm\",41,\"-1\",7]\n]\n25\n[[\"e\",4,null,null,99]]\n".utf8)
    }

    private static func course(_ id: String, _ name: String, archived: Bool = false) -> String {
        var c = Array(repeating: "null", count: 24)
        c[0] = "[\"\(id)\"]"; c[5] = json(name); c[20] = archived ? "2" : "1"
        return "[\(c.joined(separator: ","))]"
    }

    static func ms(_ d: Date?) -> String { d.map { String(Int($0.timeIntervalSince1970 * 1000)) } ?? "null" }

    private static func post(_ id: String, _ course: String, _ title: String, due: Date?, time: Bool = true, kind: Int = 2, live: Int = 2) -> String {
        let base = "[[\"\(id)\",[\"\(course)\"]],1,1,1,[\"9\"],\(json(title)),null,null,\(live)]"
        let body = "[\(base),[\(ms(due)),1,\(time),100],[\"x\"]]"
        return kind == 5 ? "[5,null,null,\(body)]" : kind == 7 ? "[7,null,null,null,null,[\(base)]]" : "[\(kind),\(body)]"
    }

    private static func listing(_ rows: [String], next: String? = nil) -> String {
        "[\"hrsi.qr\",\(next.map { "[true,[\"\($0)\"]]" } ?? "[false]")\(rows.isEmpty ? "" : ",[\(rows.joined(separator: ","))]")]"
    }

    private static func html(_ email: String, token: String? = "tok:1+/=") -> String {
        "<script>window.WIZ_global_data = {\"oPEP7c\":\"\(email)\",\"FdrFJe\":\"-77\",\"cfb2h\":\"build_1.2+3\"\(token.map { ",\"SNlM0e\":\"\($0.replacingOccurrences(of: "=", with: "\\u003d"))\"" } ?? "")};</script>"
    }

    static func classroom() {
        // Requests: two of them, both reads, in the shape the site sends.
        equal(ClassroomCall.allCases.map(\.rawValue), ["gXtzob", "pONvgf"], "the only requests there are")
        for text in [G.classArguments(), G.classArguments(after: "a\"b"), G.workArguments(["111", "222"], .todo), G.workArguments(["111"], .done, after: "t")] {
            check((try? JSONSerialization.jsonObject(with: Data(text.utf8))) is [Any], "arguments are proper JSON")
        }
        // The whole request, fields included, against a sum of the one that's known to work.
        func sum(_ s: String) -> String { String(s.utf8.reduce(UInt64(0xcbf29ce484222325)) { ($0 ^ UInt64($1)) &* 0x100000001b3 }, radix: 16) }
        equal(sum(G.classArguments(after: "T")), "24f7ab8c8328225f", "the class request")
        equal(sum(G.workArguments(["111"], .todo, after: "T")), "e6ae723fd19dfebb", "the work request")
        equal(G.Stage.allCases.map(\.rawValue), ["1,2", "2", "3,4,8,10,5,7,9,6,11"], "the To-do page's own stages")
        let args = (try? JSONSerialization.jsonObject(with: Data(G.workArguments(["111", "2x2", "333"], .todo).utf8))) as? [Any]
        let filter = (args?[2] as? [Any])?.first as? [Any]
        check(filter?.count == 15 && filter?[1] as? [[Int]] == [[111], [333]] && filter?[2] as? [Int] == [2, 5] && filter?[3] as? [Int] == [2] && filter?[14] as? [Int] == [1, 2], "the to-do request, and only real class numbers in it")
        equal((args?[0] as? [Any])?.first as? Int, 100, "page size")
        equal(String(decoding: G.body(.work, "[\"a b\"]", token: "x+/="), as: UTF8.self),
              "f.req=%5B%5B%5B%22pONvgf%22%2C%22%5B%5C%22a%20b%5C%22%5D%22%2Cnull%2C%22generic%22%5D%5D%5D&at=x%2B%2F%3D&", "form")
        let page = G.Page(email: "pat@students.example.org", token: "tok:1+/=", session: "-77", build: "build_1.2+3")
        equal(G.service(.classes, account: 2, page: page, number: 5)?.absoluteString,
              "https://classroom.google.com/u/2/_/ClassroomUi/data/batchexecute?rpcids=gXtzob&source-path=/u/2/h&f.sid=-77&bl=build_1.2%2B3&hl=en&soc-app=1&soc-platform=1&soc-device=1&_reqid=5&rt=c", "address")

        // Pages
        equal(G.read(page: Data(html("pat@students.example.org").utf8)), .value(page), "page settings")
        equal(G.read(page: Data(html("", token: nil).utf8)), .signedOut, "a page for nobody")
        equal(G.read(page: Data(html("").utf8)), .changed, "signed in, but the address isn't where it was")
        equal(G.read(page: Data(html("pat@example.org", token: nil).utf8)), .changed, "a page without its token")
        equal(G.read(page: Data("<h1>Hi</h1>".utf8)), .changed, "some other page")
        check(G.isPage("/u/2/h", of: 2) && !G.isPage("/u/0/h", of: 2) && G.isPage("/h", of: 0) && !G.isPage("/h", of: 1) && !G.isPage("/u/1/h", of: 0), "whose page it is")

        // Answers
        func classes(_ s: String?, _ error: String = "null") -> G.Answer<G.Payload> { G.payload(.classes, in: reply(.classes, s, error: error)) }
        if case .value(let p) = classes("[\"hrq.crs\",[false],[\(course("111", " AP [Biology] \\ \"B\" ")),\(course("222", "Old", archived: true)),[\"zork\"]]]"), let r = G.classes(p) {
            check(r.classes == [G.Class(id: "111", name: "AP [Biology] \\ \"B\"")] && r.next == nil && r.unread == 1, "classes: \(r)")
        } else { check(false, "classes") }
        equal(classes(nil, "[16]"), .signedOut, "error 16"); equal(classes(nil, "[3]"), .changed, "error 3"); equal(classes(nil, "[7]"), .refused, "error 7"); equal(classes(nil), .refused, "no answer")
        equal(classes("{oops"), .changed, "broken answer")
        equal(G.payload(.work, in: reply(.classes, "[]")), .changed, "someone else's answer")
        equal(G.payload(.work, in: Data("<html>[[\"wrb.fr\"".utf8)), .changed, "cut off")
        equal(G.payload(.work, in: Data()), .changed, "nothing")
        func work(_ s: String) -> G.List? { if case .value(let p) = G.payload(.work, in: reply(.work, s)) { return G.work(p) } else { return nil } }
        let due = day(2026, 10, 1, 23, 59)
        let list = work(listing([post("1", "111", "Lab", due: due, time: false), post("2", "111", "Why?", due: nil, kind: 5), post("3", "111", "Slides", due: nil, kind: 7),
                                 post("4", "111", "Gone", due: due, live: 3), "[2,[\"new shape\"]]", "[2,null]"], next: "T2"))
        equal(list?.work, [G.Work(id: "1", classID: "111", title: "Lab", due: due), G.Work(id: "2", classID: "111", title: "Why?", hasTime: false, question: true)], "work")
        check(list?.next == "T2" && list?.unread == 2, "what couldn't be read is counted")
        equal(work("[\"hrsi.qr\",[false]]"), G.List(), "nothing there")
        // The same values can come as numbers or as text.
        func loose(_ due: String, _ time: String) -> G.List? { work(listing(["[2,[[[1,[111]],1,1,1,[\"9\"],\"Lab\",null,null,2],[\(due),1,\(time),100]]]"])) }
        equal(loose("\"\(ms(due))\"", "null")?.work, [G.Work(id: "1", classID: "111", title: "Lab", due: due, hasTime: true)], "numbers as text")
        equal(loose(ms(due), "0")?.work.first?.hasTime, false, "0 for no time")
        equal(loose("4200000000000000", "1")?.unread, 1, "a due date in micros")
        equal(work("[\"hrsi.qr\",[0]]"), G.List(), "0 for no more"); equal(work("[\"hrsi.qr\",[1,[\"T\"]]]")?.next, "T", "1 for more")
        equal(work(listing([post("1", "111", "Lab", due: due, kind: 8), post("2", "111", "Slides", due: nil, kind: 7)]))?.unread, 1, "a new kind of work is noticed")
        for bad in ["[\"hrsi.zz\",[false]]", "[\"hrsi.qr\"]", "[\"hrsi.qr\",[true]]", "[\"hrsi.qr\",[false],\"x\"]", "[]", "[\"hrsi.qr\",[]]"] { check(work(bad) == nil, "a new shape isn't 'nothing': \(bad)") }
        equal(work(listing([post("1", "111", "Lab", due: Date(timeIntervalSince1970: 5))]))?.unread, 1, "a due date in 1970")
        equal(G.link(G.Work(id: "456", classID: "123", title: ""), account: 1), "https://classroom.google.com/u/1/c/MTIz/a/NDU2/details", "link")
        equal(G.link(G.Work(id: "456", classID: "1234", title: "", question: true), account: 0), "https://classroom.google.com/u/0/c/MTIzNA", "a question opens its class")
        check(SchoolCalendar.isClass("https://classroom.google.com/u/0/c/MTIzNA") && !SchoolCalendar.isClass("https://evil.example/c/x") && !SchoolCalendar.isClass("http://classroom.google.com/c/x"), "only class pages open")

        // Sign-ins
        let jar = G.cookies(google: ["SID": "a", "__Secure-1PSIDTS": "b", "NID": "ads", "AEC": "x"], classroom: ["OSID": "c"])
        equal(jar, ["SID": "a", "__Secure-1PSIDTS": "b", "OSID": "c"], "sign-in cookies only")
        check(G.isSignedIn(jar) && !G.isSignedIn(["OSID": "c"]), "signed in")

        // The three lists have to agree.
        func w(_ id: String, _ due: Date?) -> G.Work { G.Work(id: id, classID: "111", title: "W" + id, due: due) }
        let past = day(2026, 9, 1), next = day(2026, 10, 3)
        let good = SchoolReader.sort(todo: [w("1", next), w("2", past)], missing: [w("2", past)], done: [w("3", past)], now: now)
        check(good?.sure == true && good?.items.map(\.1) == [.open, .missing, .done], "lists: \(String(describing: good?.items.map(\.1)))")
        let same = [w("1", next), w("2", past), w("3", past)]
        check(SchoolReader.sort(todo: same, missing: same, done: same, now: now) == nil, "a filter that's ignored is noticed")
        check(SchoolReader.sort(todo: same, missing: same, done: [], now: now) == nil, "even with nothing finished")
        check(SchoolReader.sort(todo: [w("1", next)], missing: [w("8", past), w("9", past)], done: [], now: now) == nil, "missing work that isn't to do")
        let moved = SchoolReader.sort(todo: [w("1", next), w("2", next)], missing: [], done: [w("2", next)], now: now)
        check(moved?.sure == false && moved?.items.filter { $0.1 == .open }.count == 1, "handed in during the check")
        let early = SchoolReader.sort(todo: [w("1", next), w("2", next)], missing: [w("2", next)], done: [], now: now)
        check(early?.items.map(\.1) == [.open, .missing], "marked missing early by the teacher")
        func states(_ todo: [G.Work], _ missing: [G.Work], _ done: [G.Work]) -> [SchoolItem.State]? { SchoolReader.sort(todo: todo, missing: missing, done: done, now: now)?.items.map(\.1) }
        equal(states([w("1", next)], [w("1", next)], []), [.missing], "even when it's the only thing there is")
        equal(states([w("1", next)], [w("1", next)], [w("1", next)]), nil, "one thing in all three lists")
        equal(states([w("1", next), w("2", next), w("3", next)], [], [w("2", next), w("3", next)]), nil, "two that are both done and not")
        let soon = [w("1", now + 43_200), w("2", past)]
        equal(states(soon, soon, []), [.missing, .missing], "all missing, one of them due within a day")
        let stray = SchoolReader.sort(todo: [w("1", next)], missing: [w("9", past)], done: [], now: now)
        check(stray?.sure == false && stray?.items.map(\.1) == [.open, .missing], "one that turned missing during the check")
        var twin = w("1", past); twin.classID = "222"
        equal(states([w("1", next)], [], [twin]), [.open, .done], "the same number in another class")

        // Home Access and Classroom together.
        let d = day(2026, 10, 1)
        func both(_ h: SchoolItem.State, _ c: SchoolItem.State) -> SchoolItem.State {
            SchoolPlan.merge(home: [SchoolItem("Cell lab", course: "Biology", due: d, state: h, source: .homeAccess)],
                             classroom: [SchoolItem("Cell lab", course: "Biology", due: d, state: c, source: .classroom)]).first!.state
        }
        equal([both(.open, .done), both(.open, .missing), both(.open, .open), both(.done, .missing), both(.missing, .done), both(.incomplete, .done)],
              [.done, .missing, .open, .done, .missing, .incomplete], "the gradebook first, then Classroom")
        let old = SchoolItem("Old", course: "Art", due: day(2026, 6, 1), state: .missing, source: .classroom), undated = SchoolItem("Undated", course: "Art", due: nil, state: .missing, source: .classroom)
        equal(SchoolPlan.list([old, undated], hidden: [], muted: [], days: 7, now: now).missing.count, 2, "all missing work, like Classroom's own list")
        equal(SchoolPlan.list([old, undated], hidden: [], muted: [], days: 7, back: 30, now: now).missing.map(\.title), ["Undated"], "or only lately")

        // Files and choices from before.
        let before = #"{"grades":[],"homeItems":[],"calendarItems":[],"hidden":{"a":1}}"#
        equal((try? JSONDecoder().decode(SchoolSnapshot.self, from: Data(before.utf8)))?.hidden.count, 1, "an older file still opens")
    }

    static func classroomBoards() {
        func board(_ h: SchoolStatus, _ c: SchoolStatus, _ d: SchoolSnapshot) -> SchoolBoard {
            SchoolBoard(home: h, classroom: c, calendars: .off, data: d, days: 7, muted: [], browser: "Chrome", now: now)
        }
        var fresh = SchoolSnapshot()
        fresh.homeReadAt = now - 60; fresh.classroomReadAt = now - 60
        let all: [SchoolStatus] = [.off, .unchecked, .ok, .signedOut] + [SchoolStatus.Trouble.offline, .failed, .partly, .changed, .empty, .slowDown, .needsAllow, .folderBlocked, .busy, .unreadable].map { .trouble($0) }
        for h in all { for c in all where !(h == .off && c == .off) {
            let b = board(h, c, fresh), g = b.glance(average: false), name = "(\(h), \(c))"
            let good = (h == .off || h == .ok) && (c == .off || c == .ok)
            check(b.certain == good && b.allRead == good, "classroom certain \(name)")
            check((g.caption == "nothing due this week") == good, "classroom nothing due only when known \(name)")
            check(g.value != "0", "classroom never 0 \(name)")
            if h == .signedOut || c == .signedOut { check(g.alert && g.caption.contains("signed out"), "classroom signed out shows \(name)") }
            if !good, ![h, c].contains(.unchecked), ![h, c].contains(.trouble(.busy)) { check(!b.notices.isEmpty, "classroom reason \(name)") }
            check(Set(b.notices.map(\.text)).count == b.notices.count, "said once \(name)")
        } }
        let out = board(.off, .signedOut, SchoolSnapshot())
        check(out.allSignedOut && out.notices.first?.text == "Classroom signed out" && out.notices.first?.action == .signInClassroom && out.homeNotice == nil, "Classroom alone signed out")
        check(!board(.ok, .signedOut, fresh).allSignedOut, "Home Access still answers")
        check(!board(.unchecked, .signedOut, SchoolSnapshot()).allSignedOut, "not all signed out before both were asked")
        var kept = fresh
        kept.classroomItems = [SchoolItem("Lab", course: "Biology", due: day(2026, 10, 1), source: .classroom)]
        kept.classroomReadAt = now - 7_200
        let asleep = board(.ok, .signedOut, kept)
        check(asleep.due.count == 1 && asleep.notices.first?.age == "2h ago" && asleep.glance(average: false).caption == "classroom signed out", "keeps the list, says how old")
        check(board(.off, .ok, kept).notices.first?.action == .retry && !board(.off, .ok, kept).certain, "an old answer isn't 'nothing due'")
        check(board(.trouble(.needsAllow), .trouble(.needsAllow), SchoolSnapshot()).notices.count == 1, "the browser's trouble is said once")
        check(board(.off, .trouble(.empty), SchoolSnapshot()).notices.first?.action == .account, "no classes leads to the account")

        var stale = kept
        stale.classroomReadAt = now - 15 * 86_400
        check(board(.off, .signedOut, stale).due.isEmpty, "two weeks old is too old")
        kept.classroomItems = [SchoolItem("June", course: "Biology", due: day(2026, 6, 1), state: .missing, source: .classroom)]
        kept.classroomReadAt = now - 60
        for (back, n) in [(30, 0), (nil, 1)] as [(Int?, Int)] {
            equal(SchoolBoard(home: .off, classroom: .ok, calendars: .off, data: kept, days: 7, back: back, muted: [], browser: "Chrome", now: now).missing.count, n, "how far back")
        }

        // Due last night, read just before: it isn't known to be handed in.
        let cal = Calendar.current, midnight = cal.startOfDay(for: now)
        var night = SchoolSnapshot()
        night.classroomItems = [SchoolItem("Essay", course: "English", due: midnight - 60, hasTime: true, source: .classroom)]
        night.classroomReadAt = midnight - 300
        let after = SchoolBoard(home: .off, classroom: .ok, calendars: .off, data: night, days: 7, muted: [], browser: "Chrome", now: midnight + 180)
        check(after.due.count == 1 && after.soon == 1, "last night's work stays until it's checked again")
        for (old, way) in [("true", SchoolConnection.Classroom.calendars), ("false", .off), ("\"direct\"", .direct)] {
            let json = "{\"browserID\":\"com.google.Chrome\",\"profile\":\"Default\",\"profileName\":\"School\",\"home\":\"https://hac.example.org/HomeAccess\",\"classroom\":\(old)}"
            let c = try? JSONDecoder().decode(SchoolConnection.self, from: Data(json.utf8))
            check(c?.classroom == way && c?.home != nil && c?.account == nil, "a school connected before still is: \(old)")
        }
    }

    static func classroomReaders() async {
        func page(_ s: String, path: String = "/u/0/h", _ status: Int = 200) -> SchoolSite.Reply { .page(status: status, path: path, body: Data(s.utf8)) }
        func asked(_ body: Data) -> String { String(decoding: body, as: UTF8.self).removingPercentEncoding ?? "" }
        let next = day(2026, 10, 3), past = day(2026, 9, 1)
        let mark = GoogleClassroom.mark("pat@students.example.org")
        let two = "[\"hrq.crs\",[false],[\(course("111", "Biology")),\(course("222", "Art"))]]"
        /// Three Google accounts: a personal one, one that's signed out, and the school's.
        let accounts: SchoolReader.Get = { url, _ in
            switch url.path {
            case "/u/0/h": return page(html("pat@gmail.com"))
            case "/u/1/h": return .elsewhere
            case "/u/2/h": return page(html("Pat@students.example.org"), path: "/u/2/h")
            default: return page(html("pat@gmail.com"))
            }
        }
        func service(_ todo: [String] = [post("1", "111", "Lab", due: next), post("2", "222", "Sketch", due: past)], missing: [String] = [post("2", "222", "Sketch", due: past)],
                     done: [String] = [post("3", "111", "Reading", due: past)], classes: String? = nil) -> SchoolReader.Ask {
            { call, url, body in
                guard url.path.hasPrefix("/u/2/") else { return page("", 500) }
                let text = asked(body)
                let answer = call == .classes ? classes ?? two : text.contains(",[1,2]]]]") ? listing(todo) : text.contains(",[2]]]]") ? listing(missing) : listing(done)
                return .page(status: 200, path: url.path, body: reply(call, answer))
            }
        }
        func run(_ ask: @escaping SchoolReader.Ask, wanted: String? = mark, hint: Int? = nil, get: SchoolReader.Get? = nil) async -> SchoolReader.Classroom {
            await SchoolReader.classroom(wanted: wanted, hint: hint, now: now, get: get ?? accounts, ask: ask)
        }
        let good = await run(service())
        check(good.status == .ok && good.account == 2 && good.classes == 2 && good.accounts?.count == 2, "classroom: read (\(good.status), \(good.account))")
        equal(good.items.map { "\($0.title)|\($0.course)|\($0.state)" }, ["Lab|Biology|open", "Sketch|Art|missing", "Reading|Biology|done"], "classroom: work")
        equal(good.items.first?.link, "https://classroom.google.com/u/2/c/MTEx/a/MQ/details", "classroom: link for the right account")
        let auto = await run(service(), wanted: nil)
        check(auto.account == 2 && auto.email?.lowercased() == "pat@students.example.org", "classroom: the school account is found")
        var pages = 0
        let quick = await run(service(), hint: 2) { url, label in pages += 1; return await accounts(url, label) }
        check(quick.status == .ok && pages == 1 && quick.accounts == nil, "classroom: one page when the account is where it was")
        let moved = await run(service(), hint: 0)
        check(moved.status == .ok && moved.account == 2, "classroom: renumbered accounts")
        let gone = await run(service(), wanted: "someone else")
        check(gone.status == .signedOut && gone.items.isEmpty && gone.accounts?.count == 2, "classroom: never another account's work")
        // Only a personal account is signed in, and the school's may be the one that isn't.
        let lone = await run(service(), wanted: nil) { url, _ in url.path == "/u/0/h" ? page(html("pat@gmail.com")) : url.path == "/u/1/h" ? .elsewhere : page(html("pat@gmail.com")) }
        check(lone.status == .signedOut && lone.email == nil && lone.accounts == ["pat@gmail.com"], "classroom: a personal account is never taken for the school's")
        let shut = await run(service()) { url, label in url.path == "/u/0/h" ? page("", path: url.path, 403) : await accounts(url, label) }
        check(shut.status == .ok && shut.account == 2, "classroom: past an account that's blocked")
        let refused = await run(service()) { url, label in url.path == "/u/0/h" ? page("", path: url.path, 401) : await accounts(url, label) }
        check(refused.status == .ok && refused.account == 2, "classroom: past one that answers 401")
        let late = await run(service()) { url, label in url.path == "/u/0/h" ? .elsewhere : await accounts(url, label) }
        check(late.status == .ok && late.account == 2, "classroom: past two that are signed out")
        equal(await run(service(), wanted: "x") { url, _ in url.path == "/u/0/h" ? page("", path: url.path, 403) : url.path == "/u/1/h" ? .elsewhere : page(html("a@gmail.com")) }.status, .signedOut, "classroom: signed out matters more than another one that's blocked")
        equal(await run(service()) { _, _ in .elsewhere }.status, .signedOut, "classroom: signed out")
        equal(await run(service()) { _, _ in .offline }.status, .trouble(.offline), "classroom: offline")
        equal(await run(service()) { _, _ in page("<h1>New</h1>") }.status, .trouble(.changed), "classroom: new page")
        equal(await run { _, _, _ in .elsewhere }.status, .signedOut, "classroom: signed out half way")
        equal(await run { _, _, _ in page("", 429) }.status, .trouble(.slowDown), "classroom: too many requests")
        equal(await run { _, _, _ in page("", 500) }.status, .trouble(.failed), "classroom: down")
        equal(await run { c, u, _ in .page(status: 200, path: u.path, body: reply(c, nil, error: "[3]")) }.status, .trouble(.changed), "classroom: request turned away")
        equal(await run(service(classes: "[\"hrq.crs\",[false]]")).status, .trouble(.empty), "classroom: no classes")
        equal(await run(service(classes: "[\"hrq.crs\",[false],[[\"zork\"]]]")).status, .trouble(.changed), "classroom: classes in a new shape")
        equal(await run(service(["[2,[\"zork\"]]"], missing: [], done: [])).status, .trouble(.changed), "classroom: work in a new shape")
        let partly = await run(service([post("1", "111", "Lab", due: next), "[2,[\"zork\"]]"], missing: []))
        check(partly.status == .trouble(.partly) && partly.items.filter { $0.state == .open }.count == 1, "classroom: partly read keeps what it got")
        let all = [post("1", "111", "Lab", due: next), post("2", "222", "Sketch", due: past), post("3", "111", "Reading", due: past)]
        equal(await run(service(all, missing: all, done: all)).status, .trouble(.changed), "classroom: filters ignored")
        equal(await run(service(["[8,null,null,[\"zork\"]]"], missing: [], done: [])).status, .trouble(.changed), "classroom: only a new kind of work")
        equal(await run(service(missing: [post("2", "222", "Sketch", due: past), "[2,[\"zork\"]]"])).status, .trouble(.partly), "classroom: missing list partly read")
        equal(await run(service(classes: "[\"hrq.crs\",[false],[\(course("111", "Biology")),[\"zork\"]]]")).status, .trouble(.partly), "classroom: one class unreadable")
        equal(await run { _, _, _ in page("", 401) }.status, .signedOut, "classroom: 401")
        // The school first and a personal one after it, and only personal ones.
        func signedIn(_ emails: [String]) -> SchoolReader.Get {
            { url, _ in
                let n = Int(url.pathComponents[2])!
                return n < emails.count ? page(html(emails[n]), path: "/u/\(n)/h") : page(html(emails[0]))
            }
        }
        let nowhere: SchoolReader.Ask = { _, _, _ in .offline }
        equal(await run(nowhere, wanted: nil, get: signedIn(["pat@students.example.org", "pat@gmail.com"])).account, 0, "classroom: the school's, wherever it is")
        equal(await run(nowhere, wanted: nil, get: signedIn(["a@gmail.com", "b@gmail.com"])).email, "a@gmail.com", "classroom: a personal one when that's all there is")
        let twoPages = await run { call, url, body in
            guard call == .classes else { return await service()(call, url, body) }
            return .page(status: 200, path: url.path, body: reply(call, asked(body).contains("T2") ? "[\"hrq.crs\",[false],[\(course("222", "Art"))]]" : "[\"hrq.crs\",[true,[\"T2\"]],[\(course("111", "Biology"))]]"))
        }
        check(twoPages.status == .ok && twoPages.classes == 2, "classroom: classes on two pages")
        // A new page every time, with one row that's on all of them.
        var turn = 0
        let endless = await run { call, url, body in
            if call == .classes || !asked(body).contains(",[1,2]]]]") { return await service(missing: [])(call, url, body) }
            turn += 1
            return .page(status: 200, path: url.path, body: reply(call, listing([post("1", "111", "Lab", due: next), post("\(turn + 10)", "111", "W\(turn)", due: next)], next: "T\(turn + 1)")))
        }
        check(endless.status == .trouble(.partly) && turn == 10 && endless.items.filter { $0.state == .open }.count == 11, "classroom: stops, says it's not all, and counts nothing twice")
        // Several pages, and a server that repeats itself.
        let paged = await run { call, url, body in
            let text = asked(body)
            if call == .classes || !text.contains(",[1,2]]]]") { return await service(missing: [])(call, url, body) }
            return .page(status: 200, path: url.path, body: reply(call, text.contains("T2") ? listing([post("5", "111", "Second", due: next)]) : listing([post("4", "111", "First", due: next)], next: "T2")))
        }
        check(paged.status == .ok && paged.items.filter { $0.state == .open }.map(\.title) == ["First", "Second"], "classroom: every page")
        equal(await run { call, url, body in
            call == .classes ? await service()(call, url, body) : .page(status: 200, path: url.path, body: reply(call, listing([post("4", "111", "First", due: next)], next: "T2")))
        }.status, .trouble(.changed), "classroom: the same page for ever")

        // Nothing but the two questions, to Classroom only. These stop before anything is sent.
        let site = SchoolSite(host: GoogleClassroom.host, cookies: [:], agent: "test") { _ in }
        let info = GoogleClassroom.Page(email: "a@b.c", token: "t", session: "s", build: "b")
        let courses = GoogleClassroom.service(.classes, account: 0, page: info, number: 1)!
        for (call, url) in [(ClassroomCall.work, courses), (.classes, URL(string: "https://classroom.google.com/u/0/h?rpcids=gXtzob")!), (.classes, URL(string: "https://evil.example/data/batchexecute?rpcids=gXtzob")!),
                            (.classes, URL(string: courses.absoluteString.replacingOccurrences(of: "https", with: "http"))!)] {
            if case .elsewhere = await site.ask(call, url, Data()) { count += 1 } else { check(false, "refused: \(url.path)") }
        }
    }
}
#endif
