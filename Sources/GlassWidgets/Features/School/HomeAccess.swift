import Foundation

/// Reads Home Access Center (eSchoolPLUS), the grade site many US districts run on their own
/// address. The Classwork page is plain HTML made by the server: one `div.AssignmentClass` per class.
enum HomeAccess {
    struct Course: Equatable {
        var name: String
        var average: String?
        var items: [SchoolItem]
    }

    enum Page: Equatable {
        /// `complete` is false when some of it couldn't be read, so what's missing isn't "nothing due".
        case classes([Course], complete: Bool)
        /// The right page without a class on it: summer, before the first report card, or a message instead.
        case empty
        /// The sign-in page came back.
        case signedOut
        /// Home Access asks which marking period to show, and only a person can answer.
        case choose
        /// Not a page this app knows.
        case unknown
    }

    // MARK: The address

    static let commonPath = "/HomeAccess"

    /// The site's root from any address on it, such as "https://hac.example.org/HomeAccess".
    /// Always https. nil when it isn't a web address.
    static func base(from typed: String) -> String? {
        var text = typed.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty, !text.contains(where: \.isWhitespace) else { return nil }
        if !text.contains("://") { text = "https://" + text }
        guard let c = URLComponents(string: text), let scheme = c.scheme?.lowercased(), scheme == "https" || scheme == "http",
              c.user == nil, c.password == nil, let host = c.host?.lowercased(), isHost(host) else { return nil }
        // An http address is asked for over https; its own port wouldn't answer there.
        let port = scheme == "https" ? c.port.flatMap { $0 == 443 ? nil : ":\($0)" } ?? "" : ""
        let parts = c.path.split(separator: "/").map(String.init)
        let pages: Set<String> = ["account", "content", "classes", "home", "student", "grades", "attendance", "registration", "error", "default.aspx"]
        var root: [String]
        if let i = parts.firstIndex(where: { $0.lowercased() == "homeaccess" }) {
            root = Array(parts[...i])
        } else if let i = parts.firstIndex(where: { pages.contains($0.lowercased()) }) {
            root = Array(parts[..<i])
        } else {
            root = parts.isEmpty ? ["HomeAccess"] : parts.filter { !$0.contains(".") }
        }
        root = root.filter { $0 != ".." && $0 != "." }
        let allowed = CharacterSet.alphanumerics.union(CharacterSet(charactersIn: "-_~."))
        guard root.allSatisfy({ $0.unicodeScalars.allSatisfy { $0.isASCII && allowed.contains($0) } }) else { return nil }
        return "https://\(host)\(port)" + root.map { "/" + $0 }.joined()
    }

    private static func isHost(_ host: String) -> Bool {
        let labels = host.split(separator: ".", omittingEmptySubsequences: false)
        return labels.count >= 2 && host.count <= 253 && Int(labels.last ?? "") == nil
            && labels.allSatisfy { !$0.isEmpty && $0.count <= 63 && $0.allSatisfy { $0.isASCII && ($0.isLetter || $0.isNumber || $0 == "-") } }
    }

    static func assignments(_ base: String) -> URL? { URL(string: base + "/Content/Student/Assignments.aspx") }
    /// The page people see. Signed out, it leads to the sign-in page and back.
    static func classwork(_ base: String) -> URL? { URL(string: base + "/Classes/Classwork") }
    static func registration(_ base: String) -> URL? { URL(string: base + "/Content/Student/Registration.aspx") }

    /// Whether an address is one of the site's own, or a school sign-in service's, sign-in pages.
    static func isSignIn(path: String) -> Bool {
        let p = path.lowercased()
        return ["/logon", "/login", "/signin", "/sign-in", "/saml", "/adfs", "/sso", "sessiontimeout", "/logoff", "/logout"].contains(where: p.contains)
    }

    // MARK: The page

    static func parse(_ data: Data) -> Page {
        let root = SchoolHTML.parse(data)
        let blocks = root.all { $0.tag == "div" && $0.classes.contains("AssignmentClass") }
        if blocks.isEmpty {
            if root.first(where: { ($0.tag == "input" && ($0.attributes["name"] ?? "").lowercased().hasPrefix("logondetails"))
                || ($0.tag == "input" && $0.attributes["type"]?.lowercased() == "password")
                || ($0.tag == "form" && isSignIn(path: $0.attributes["action"] ?? "")) }) != nil { return .signedOut }
            let selects = root.all { $0.tag == "select" }.map { ($0.attributes["name"] ?? $0.id).lowercased() }
            if selects.contains(where: { $0.contains("ddlmarkingperiods") }) { return .choose }
            // With a table or a class heading there is something to read, only not in a way known here.
            let other = root.first { $0.id.contains("CourseAssignments") || $0.classes.contains("sg-asp-table-data-row") || $0.classes.contains("sg-header-heading") }
            return other == nil && selects.contains { $0.contains("ddlreportcardruns") } ? .empty : .unknown
        }
        var courses: [Course] = []
        var tables = 0, understood = 0, complete = true
        for block in blocks {
            guard let heading = block.first(where: { $0.tag == "a" && $0.classes.contains("sg-header-heading") })
                    ?? block.first(where: { $0.classes.contains("sg-header-heading") && !$0.classes.contains("sg-right") }) else { complete = false; continue }
            let name = courseName(heading.visibleText)
            if name.isEmpty { complete = false; continue }
            let header = block.first { $0.classes.contains("sg-header") }
            if header?.visibleText.lowercased().contains("dropped as of") == true { continue }
            let average = block.first { $0.id.contains("lblHdrAverage") }
                ?? block.first { $0.tag == "span" && $0.classes.contains("sg-header-heading") && $0 !== heading }
            var items: [SchoolItem] = []
            for table in block.all(where: { $0.tag == "table" }) {
                let named = table.id.contains("CourseAssignments")
                guard let columns = columns(table) else {
                    if named, rows(table).count > 1 { tables += 1 }
                    continue
                }
                tables += 1
                understood += 1
                let work = read(table, columns, course: name)
                items += work.items
                if !work.complete { complete = false }
            }
            // Two sections can share a name; keep both so their averages do too.
            let copies = courses.filter { $0.name == name || $0.name.hasPrefix(name + " (") }.count
            courses.append(Course(name: copies == 0 ? name : "\(name) (\(copies + 1))", average: average.flatMap { Self.average($0.visibleText) }, items: items))
        }
        if courses.isEmpty || (tables > 0 && understood == 0) { return .unknown }
        return .classes(courses, complete: complete && tables == understood)
    }

    /// "0520 - 3    AP Biology" → "AP Biology".
    static func courseName(_ text: String) -> String {
        guard let r = text.range(of: #"^\S+\s+-\s+\S+\s+(?=\S)"#, options: .regularExpression) else { return text }
        return String(text[r.upperBound...])
    }

    /// Which student the page around the classwork is for. Only a fingerprint of their number is kept.
    static func studentMark(_ data: Data) -> String? {
        let banner = SchoolHTML.parse(data).first { $0.classes.contains("sg-banner") && !($0.attributes["data-student-id"] ?? "").isEmpty }
        return banner?.attributes["data-student-id"].map(SchoolText.fingerprint)
    }

    /// The name on the registration page, the only thing taken from it.
    static func studentName(_ data: Data) -> String {
        String((SchoolHTML.parse(data).first { $0.id == "plnMain_lblRegStudentName" }?.visibleText ?? "").prefix(80))
    }

    /// "Average 93.50" → "93.5", "Classwork Average 87.00%" → "87", "Average" → nil. The school's own
    /// digits, never rounded: 89.95 isn't an A yet.
    static func average(_ text: String) -> String? {
        guard var last = text.split(separator: " ").last.map(String.init), last.lowercased() != "average", !last.hasSuffix(":") else { return nil }
        if last.hasSuffix("%") { last.removeLast() }
        if last.range(of: #"^[0-9]*\.?[0-9]+$"#, options: .regularExpression) != nil {
            guard last.contains(".") else { return last }
            while last.hasSuffix("0") { last.removeLast() }
            return last.hasSuffix(".") ? String(last.dropLast()) : last
        }
        return last.count <= 3 && last.contains(where: \.isLetter) ? last : nil
    }

    /// One decimal, rounded down.
    static func number(_ n: Double) -> String {
        let r = (n * 10 + 0.000_001).rounded(.down) / 10
        return r == r.rounded() ? String(format: "%.0f", r) : String(format: "%.1f", r)
    }

    private struct Columns { var due: Int; var title: Int; var score: Int; var total: Int? }

    /// The table's own rows, not those of tables inside it.
    private static func rows(_ table: SchoolHTML.Node) -> [SchoolHTML.Node] { table.all(stop: ["tr", "table"]) { $0.tag == "tr" } }
    private static func cells(_ row: SchoolHTML.Node) -> [SchoolHTML.Node] { row.children.filter { $0.tag == "td" || $0.tag == "th" } }

    /// Districts turn columns on, off and around, so they're found by their headings.
    private static func columns(_ table: SchoolHTML.Node) -> Columns? {
        let rows = rows(table)
        guard let header = rows.first(where: { $0.classes.contains("sg-asp-table-header-row") }) ?? rows.first else { return nil }
        let names = cells(header).map { $0.visibleText.lowercased().filter { $0.isLetter || $0 == " " }.trimmingCharacters(in: .whitespaces) }
        guard let due = names.firstIndex(where: { $0 == "date due" || $0 == "due date" || $0 == "due" }),
              let title = names.firstIndex(where: { ["assignment", "assignment name", "classwork", "title", "description"].contains($0) }),
              let score = names.firstIndex(where: { ["score", "grade", "mark", "points earned"].contains($0) }) else { return nil }
        return Columns(due: due, title: title, score: score, total: names.firstIndex(of: "total points"))
    }

    private static func read(_ table: SchoolHTML.Node, _ columns: Columns, course: String) -> (items: [SchoolItem], complete: Bool) {
        var complete = true
        let items = rows(table).compactMap { row -> SchoolItem? in
            if row.classes.contains("sg-asp-table-header-row") { return nil }
            let cells = cells(row)
            guard cells.count > max(columns.due, columns.title, columns.score) else { return nil }
            let link = cells[columns.title].first { $0.tag == "a" }
            var title = link?.visibleText ?? ""
            if title.isEmpty { title = cells[columns.title].visibleText }
            // A star after the name marks a dropped score.
            while title.hasSuffix("*") { title = String(title.dropLast()).trimmingCharacters(in: .whitespaces) }
            guard !title.isEmpty else { return nil }
            let state = state(cells[columns.score].visibleText)
            let written = cells[columns.due].visibleText, due = day(written)
            // A mark nobody here knows, or a date written some other way, would otherwise drop the
            // work without a word.
            if state == nil || (due == nil && state == .open && written.contains(where: \.isNumber)) { complete = false }
            return SchoolItem(title, course: course, due: due, state: state ?? .open, source: .homeAccess)
        }
        return (items, complete)
    }

    /// What the Score column says. Districts write marks their own way; "X" is widely "excused",
    /// so it never counts as missing. An empty score only means it isn't graded yet. nil for a mark
    /// that isn't known here.
    static func state(_ score: String) -> SchoolItem.State? {
        let s = score.uppercased().trimmingCharacters(in: CharacterSet(charactersIn: " .()*"))
        if s.isEmpty || s == "-" || s == "--" { return .open }
        if s.contains("MISSING") || s.contains("NOT TURNED IN") || s.contains("NOT HANDED IN") { return .missing }
        // "M (0)" is missing too, whatever number stands beside the mark.
        let marks = Set(s.split { " ()*,;:/".contains($0) }.map(String.init))
        if !marks.isDisjoint(with: ["M", "MI", "MS", "MIS", "MISS", "MSG", "Z", "NTI", "NHI"]) { return .missing }
        if !marks.isDisjoint(with: ["I", "INC", "INCOMPLETE"]) { return .incomplete }
        // Words like "Not graded" or "Pending" aren't a grade, so the work stays on the list.
        if s.hasPrefix("NOT ") || s.hasPrefix("NO ") || ["PENDING", "NG", "NYG", "TBD", "TBA", "UNGRADED", "UPCOMING"].contains(s) { return .open }
        if s.contains(where: \.isNumber) || !marks.isDisjoint(with: finished) || s == "N/A" { return .done }
        return s.range(of: #"^[A-F][+-]?$"#, options: .regularExpression) != nil ? .done : nil
    }

    /// Excused, passed, or handed in: nothing left for the student to do.
    private static let finished: Set<String> = ["X", "EX", "EXC", "EXE", "EXM", "EXEMPT", "EXCUSED", "WAIVED", "DROPPED", "P", "PASS", "S", "U", "CR", "NC", "FAIL",
                                                "L", "LT", "LATE", "COMPLETE", "COMPLETED", "DONE", "TURNED", "SUBMITTED", "COLLECTED"]

    /// "9/8/2026", "09/08/26 11:59 PM" → that day, as midnight here. The site writes ordinary dates
    /// whichever calendar the Mac is set to.
    static func day(_ text: String) -> Date? {
        guard let first = text.split(separator: " ").first else { return nil }
        let p = first.split(separator: "/").compactMap { Int($0) }
        guard p.count == 3, (1...12).contains(p[0]), (1...31).contains(p[1]) else { return nil }
        let year = p[2] < 100 ? 2000 + p[2] : p[2]
        guard (2000...2100).contains(year) else { return nil }
        return Calendar(identifier: .gregorian).date(from: DateComponents(year: year, month: p[0], day: p[1]))
    }
}
