import Foundation

/// The only requests this app can send to Classroom's own data service. Both only read. The same
/// service can also turn work in, so nothing else can be asked for: `SchoolSite` takes one of these
/// and never a name from anywhere else.
enum ClassroomCall: String, CaseIterable {
    /// Which classes the account is in.
    case classes = "gXtzob"
    /// Assignments and questions, picked by how far along the student is with them.
    case work = "pONvgf"
}

/// Reads what's due and what's missing from Google Classroom, the way its own To-do page does.
///
/// Google documents none of this and can change it any day. What is known comes from people who
/// took the site apart, above all github.com/Felix3322/GoogleClassroomAPI (MIT). So every answer is
/// checked, and one that looks wrong is reported as "changed", never as "nothing due".
enum GoogleClassroom {
    static let host = "classroom.google.com"

    struct Class: Equatable { var id: String, name: String }

    /// What one Classroom page says about who is signed in, and what its data requests need.
    struct Page: Equatable {
        var email: String
        var token: String, session: String, build: String
    }

    struct Work: Equatable {
        var id: String, classID: String, title: String
        var due: Date?
        var hasTime = false
        /// A question, whose page has another address.
        var question = false
    }

    struct List: Equatable {
        var work: [Work] = []
        var next: String?
        /// Rows that made no sense.
        var unread = 0
    }

    /// Where the student is with a piece of work. Classroom's own numbers, as its To-do page sends them.
    enum Stage: String, CaseIterable {
        /// Assigned and missing: everything that isn't turned in.
        case todo = "1,2"
        case missing = "2"
        /// Turned in, late, returned, graded or excused.
        case done = "3,4,8,10,5,7,9,6,11"
    }

    enum Answer<T: Equatable>: Equatable {
        case value(T)
        case signedOut, refused, changed
    }

    // MARK: Addresses

    static func page(_ account: Int) -> URL { URL(string: "https://\(host)/u/\(account)/h")! }

    /// Whether a page is really account `account`'s. Google quietly shows the first account instead of
    /// one that isn't there.
    static func isPage(_ path: String, of account: Int) -> Bool {
        let p = path.split(separator: "/").map(String.init)
        if p.first == "u", p.count > 1 { return p[1] == String(account) }
        return account == 0
    }

    static func service(_ call: ClassroomCall, account: Int, page: Page, number: Int) -> URL? {
        var c = URLComponents()
        c.scheme = "https"; c.host = host; c.path = "/u/\(account)/_/ClassroomUi/data/batchexecute"
        c.queryItems = [("rpcids", call.rawValue), ("source-path", "/u/\(account)/h"), ("f.sid", page.session), ("bl", page.build), ("hl", "en"),
                        ("soc-app", "1"), ("soc-platform", "1"), ("soc-device", "1"), ("_reqid", String(number)), ("rt", "c")]
            .map { URLQueryItem(name: $0.0, value: $0.1) }
        // A plain "+" would be read as a space.
        c.percentEncodedQuery = c.percentEncodedQuery?.replacingOccurrences(of: "+", with: "%2B")
        return c.url
    }

    /// An assignment's own page; for a question, the class it's in.
    static func link(_ w: Work, account: Int) -> String {
        func code(_ s: String) -> String { Data(s.utf8).base64EncodedString().replacingOccurrences(of: "=", with: "") }
        let course = "https://\(host)/u/\(account)/c/\(code(w.classID))"
        return w.question ? course : course + "/a/\(code(w.id))/details"
    }

    // MARK: Requests

    // Which fields to send back, exactly as the site asks for them: it turns requests without these away.
    private static let post = "[1,1,1,1,1,null,null,[1,1,1,null,1,1,1],1,1,1,1,1,1,null,null,null,null,1,null,null,null,1,[1],1,[null,null,1,1,1,null,1]]"
    private static let coursework = "[1,1,1,1,1,1,[1],1,null,[1,1],1,1,null,1,[[1,1,[],[null,1]],1,1],null,null,null,1]"
    private static let workFields = "[[\(post),\(coursework),[null,1],null,[1,1]],[\(post)],[\(post),\(coursework),[1]],null,null,[\(post)]]"
    private static let classFields = "[1,1,null,null,1,1,null,1,[null,1,null,1,null,1,[1,1,1,1,1,1],null,[1],1,1,1,1,[1,1],[1,1]],1,1,null,null,1,null,null,null,null,null,null,[1,1,1,1,1,1,1],1,null,null,1,null,null,null,[1,1],1,1,null,null,1,1,1,1,null,1,1,[null,null,null,null,1,1,null,null,1,null,null,null,null,null,null,null,null,1,1,1,1,1,1],null,[1,1,1],[1,1,null,1],1,1,1,[[[1,1,1],1],[[[1,1]]],1],null,1,[1,1],null,null,1,null,[null,null,1],1]"

    static func classArguments(after token: String? = nil) -> String {
        "[[100,\(quoted(token)),1,0],\(classFields),[[null,[[1]]],null,null,[1,2,3],null,null,[1,2]]]"
    }

    /// Assignments (2) and questions (5) that are posted (2), in these classes, at this stage.
    static func workArguments(_ classes: [String], _ stage: Stage, after token: String? = nil) -> String {
        let ids = classes.filter(isID).map { "[\($0)]" }.joined(separator: ",")
        let gap = Array(repeating: "null", count: 10).joined(separator: ",")
        return "[[100,\(quoted(token)),1,0],\(workFields),[[null,[\(ids)],[2,5],[2],\(gap),[\(stage.rawValue)]]]]"
    }

    static func body(_ call: ClassroomCall, _ arguments: String, token: String) -> Data {
        let form = "[[[\(quoted(call.rawValue)),\(quoted(arguments)),null,\"generic\"]]]"
        return Data("f.req=\(escaped(form))&at=\(escaped(token))&".utf8)
    }

    private static func quoted(_ s: String?) -> String {
        guard let s, let json = try? JSONSerialization.data(withJSONObject: s, options: [.fragmentsAllowed, .withoutEscapingSlashes]) else { return "null" }
        return String(decoding: json, as: UTF8.self)
    }

    private static let plain = CharacterSet(charactersIn: "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~")
    private static func escaped(_ s: String) -> String { s.addingPercentEncoding(withAllowedCharacters: plain) ?? "" }

    static func isID(_ s: String) -> Bool { (1...21).contains(s.count) && s.allSatisfy { $0.isASCII && $0.isNumber } }

    // MARK: Answers

    static func read(page body: Data) -> Answer<Page> {
        let html = String(decoding: body, as: UTF8.self)
        guard html.contains("WIZ_global_data") else { return .changed }
        guard let email = setting("oPEP7c", in: html), email.contains("@") else {
            // Only a signed-in page has a token, so then it's the address that moved.
            return setting("SNlM0e", in: html) == nil ? .signedOut : .changed
        }
        guard let token = setting("SNlM0e", in: html), let session = setting("FdrFJe", in: html), let build = setting("cfb2h", in: html) else { return .changed }
        return .value(Page(email: email, token: token, session: session, build: build))
    }

    /// One text value out of the page's settings: "SNlM0e":"…".
    private static func setting(_ name: String, in html: String) -> String? {
        guard let r = html.range(of: "\"\(name)\":\\s*\"(?:[^\"\\\\]|\\\\.)*\"", options: .regularExpression),
              let colon = html[r].firstIndex(of: ":") else { return nil }
        let text = Data(html[html.index(after: colon)..<r.upperBound].utf8)
        guard let value = (try? JSONSerialization.jsonObject(with: text, options: .fragmentsAllowed)) as? String, !value.isEmpty else { return nil }
        return value
    }

    /// The answer to `call` out of a reply: `)]}'`, then lengths and arrays, one of which holds it as text.
    static func payload(_ call: ClassroomCall, in body: Data) -> Answer<Payload> {
        var rest = body[...]
        while let start = rest.firstIndex(of: UInt8(ascii: "[")), let end = close(rest, from: start) {
            let rows = (try? JSONSerialization.jsonObject(with: Data(rest[start...end]))) as? [Any] ?? []
            for case let row as [Any] in rows where row.count > 2 && row[0] as? String == "wrb.fr" && row[1] as? String == call.rawValue {
                if let text = row[2] as? String {
                    guard let list = (try? JSONSerialization.jsonObject(with: Data(text.utf8))) as? [Any] else { return .changed }
                    return .value(Payload(list: list))
                }
                // Google's usual numbers: 16 is "not signed in", 3 is "I don't understand the request".
                let code = row.count > 5 ? (row[5] as? [Any])?.first as? Int : nil
                return code == 16 ? .signedOut : code == 3 ? .changed : .refused
            }
            rest = rest[(end + 1)...]
        }
        return .changed
    }

    struct Payload: Equatable {
        var list: [Any]
        static func == (a: Payload, b: Payload) -> Bool { NSArray(array: a.list) == NSArray(array: b.list) }
    }

    /// Where the array that opens at `start` ends, brackets inside texts ignored.
    private static func close(_ b: Data.SubSequence, from start: Int) -> Int? {
        var depth = 0, inText = false, i = start
        while i < b.endIndex {
            switch b[i] {
            case UInt8(ascii: "\\") where inText: i += 1
            case UInt8(ascii: "\""): inText.toggle()
            case UInt8(ascii: "[") where !inText: depth += 1
            case UInt8(ascii: "]") where !inText:
                depth -= 1
                if depth == 0 { return i }
            default: break
            }
            i += 1
        }
        return nil
    }

    /// `["hrq.crs", [more, [token]], [class, …]]`
    static func classes(_ p: Payload) -> (classes: [Class], next: String?, unread: Int)? {
        guard p.list.first as? String == "hrq.crs", let next = next(p) else { return nil }
        var out: [Class] = [], unread = 0
        for row in rows(p) {
            guard let c = row as? [Any], let id = id(at(c, 0)), let name = at(c, 5) as? String else { unread += 1; continue }
            // 2 is archived.
            if let state = at(c, 20) as? Int, state != 1 { continue }
            out.append(Class(id: id, name: name.trimmingCharacters(in: .whitespacesAndNewlines)))
        }
        return (out, next.token, unread)
    }

    /// `["hrsi.qr", [more, [token]], [[kind, assignment, …, question, …], …]]`
    static func work(_ p: Payload) -> List? {
        guard p.list.first as? String == "hrsi.qr", let next = next(p) else { return nil }
        var out = List(next: next.token)
        for row in rows(p) {
            guard let r = row as? [Any], let kind = at(r, 0) as? Int else { out.unread += 1; continue }
            guard let slot = [2: 1, 5: 3][kind] else {
                // Announcements and materials aren't work. Anything else might be.
                if kind != 3, kind != 7 { out.unread += 1 }
                continue
            }
            guard let body = at(r, slot) as? [Any], let post = at(body, 0) as? [Any], let key = at(post, 0) as? [Any],
                  let id = (at(key, 0)).flatMap(number), let course = self.id(at(key, 1)),
                  let title = (at(post, 5) as? String)?.trimmingCharacters(in: .whitespacesAndNewlines), !title.isEmpty,
                  let details = at(body, 1) as? [Any] else { out.unread += 1; continue }
            // 3 is deleted.
            if let state = at(post, 8) as? Int, state == 3 { continue }
            var item = Work(id: id, classID: course, title: title, question: kind == 5)
            if let raw = at(details, 0) {
                guard let due = moment(raw) else { out.unread += 1; continue }
                item.due = due
                item.hasTime = (at(details, 2) as? NSNumber)?.boolValue ?? true
            }
            out.work.append(item)
        }
        return out
    }

    private static func rows(_ p: Payload) -> [Any] { at(p.list, 2) as? [Any] ?? [] }

    /// `[false]`, or `[true, ["token"]]` when there's more. nil when it's neither.
    private static func next(_ p: Payload) -> Paging? {
        guard let paging = at(p.list, 1) as? [Any], let more = at(paging, 0) as? Bool else { return nil }
        // Anything in the place of the rows that isn't rows means the shape changed.
        if let third = at(p.list, 2), !(third is [Any]) { return nil }
        guard more else { return Paging() }
        guard let token = (at(paging, 1) as? [Any])?.first as? String, !token.isEmpty else { return nil }
        return Paging(token: token)
    }

    private struct Paging { var token: String? }

    private static func at(_ list: [Any], _ i: Int) -> Any? { i < list.count && !(list[i] is NSNull) ? list[i] : nil }
    private static func number(_ any: Any) -> String? {
        let s = (any as? String) ?? (any as? NSNumber)?.stringValue ?? ""
        return isID(s) ? s : nil
    }
    /// `["123"]`
    private static func id(_ any: Any?) -> String? { (any as? [Any])?.first.flatMap(number) }

    /// Milliseconds since 1970, between 2010 and 2100.
    private static func moment(_ any: Any) -> Date? {
        guard let n = (any as? NSNumber)?.doubleValue ?? (any as? String).flatMap(Double.init), n > 1_262_304_000_000, n < 4_102_444_800_000 else { return nil }
        return Date(timeIntervalSince1970: n / 1000)
    }

    // MARK: Sign-in

    /// Google's sign-in cookies, and Classroom's own. What Google sets for ads and its other products
    /// is left out.
    static func cookies(google: [String: String], classroom: [String: String]) -> [String: String] {
        google.filter { signInNames.contains($0.key) }.merging(classroom) { $1 }
    }

    static let signInNames = Set(["SID", "HSID", "SSID", "APISID", "SAPISID", "SIDCC"]
        + ["PSID", "PSIDTS", "PSIDCC", "PSIDRTS", "PAPISID"].flatMap { ["__Secure-1" + $0, "__Secure-3" + $0] })

    static func isSignedIn(_ jar: [String: String]) -> Bool { jar["SID"] != nil || jar["__Secure-1PSID"] != nil }

    /// Google addresses ignore case.
    static func mark(_ email: String) -> String { SchoolText.fingerprint(email.lowercased()) }
}
