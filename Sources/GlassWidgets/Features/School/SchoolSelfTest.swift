#if DEBUG
import Foundation
import SQLite3

/// Checks the school parsers and rules against made-up pages. Returns what failed.
enum SchoolSelfTest {
    private static var failures: [String] = []
    static var count = 0

    static func check(_ ok: Bool, _ what: String) {
        count += 1
        if !ok { failures.append(what) }
    }

    static func equal<T: Equatable>(_ a: T, _ b: T, _ what: String) {
        check(a == b, "\(what): got \(a), wanted \(b)")
    }

    static func run() -> [String] {
        failures = []
        count = 0
        SchoolLog.paused = true
        defer { SchoolLog.paused = false }
        addresses(); html(); homeAccess(); marks(); calendars(); merging(); lists(); boards(); classroom(); classroomBoards(); browser(); files()
        let done = DispatchSemaphore(value: 0)
        Task.detached { await readers(); await classroomReaders(); done.signal() }
        check(done.wait(timeout: .now() + 20) == .success, "readers timed out")
        return failures
    }

    private static let cal = Calendar.current
    static func day(_ y: Int, _ m: Int, _ d: Int, _ h: Int = 0, _ min: Int = 0) -> Date {
        cal.date(from: DateComponents(year: y, month: m, day: d, hour: h, minute: min))!
    }
    /// A Wednesday, mid-morning.
    static let now = day(2026, 9, 30, 10)

    // MARK: Addresses and redirects

    private static func addresses() {
        for (typed, want) in [
            ("https://hac.example.org/HomeAccess/Account/LogOn?ReturnUrl=%2fHomeAccess%2f", "https://hac.example.org/HomeAccess"),
            ("hac.example.org", "https://hac.example.org/HomeAccess"),
            ("  http://HAC.Example.org/homeaccess/Classes/Classwork ", "https://hac.example.org/homeaccess"),
            ("https://hac.example.org/HomeAccess/Content/Student/Assignments.aspx", "https://hac.example.org/HomeAccess"),
            ("https://hac.example.org:8443/HomeAccess/", "https://hac.example.org:8443/HomeAccess"),
            ("http://hac.example.org:80/", "https://hac.example.org/HomeAccess"),
            ("https://esp.example.org/district7/HomeAccess/Home/WeekView", "https://esp.example.org/district7/HomeAccess"),
            ("https://hac.example.org/HAC2/Account/LogOn", "https://hac.example.org/HAC2"),
        ] { equal(HomeAccess.base(from: typed), want, "address \(typed)") }
        for bad in ["", "not a site", "localhost", "ftp://hac.example.org", "https://user:pw@hac.example.org/HomeAccess", "file:///etc/hosts", "https://10.0.0.1/", "https://exa_mple", "javascript:alert(1)"] {
            check(HomeAccess.base(from: bad) == nil, "address \(bad) should be refused")
        }
        let from = URL(string: "https://hac.example.org/HomeAccess/x")!
        func to(_ s: String) -> String? { SchoolSite.allowed(URL(string: s), from: from)?.absoluteString }
        equal(to("https://hac.example.org/HomeAccess/Account/LogOn"), "https://hac.example.org/HomeAccess/Account/LogOn", "same host")
        equal(to("http://hac.example.org/a"), "https://hac.example.org/a", "http is raised to https")
        for bad in ["https://evil.example.org/", "https://hac.example.org.evil.com/", "https://hac.example.org:8443/a", "http://hac.example.org:8080/a", "https://u:p@hac.example.org/", "https://accounts.google.com/ServiceLogin"] {
            check(to(bad) == nil, "redirect to \(bad)")
        }
        check(HomeAccess.isSignIn(path: "/HomeAccess/Account/LogOn"), "LogOn path")
        check(!HomeAccess.isSignIn(path: "/HomeAccess/Content/Student/Assignments.aspx"), "Assignments path")
        check(!HomeAccess.isSignIn(path: "/HomeAccess/Error/HttpError"), "Error path")
    }

    private static func html() {
        let t = SchoolHTML.parse(Data("<div title='a > b'>One &amp; <b>two</b><script>if (a<b) '<td>'</script><!-- <p>no</p> --> 3 &lt; 4&nbsp;&#39;x&#x27; &bogus;<br>end".utf8))
        equal(t.visibleText, "One & two 3 < 4 'x' &bogus; end", "text")
        equal(t.first { $0.tag == "div" }?.attributes["title"], "a > b", "attribute with >")
        // Cells and rows that are never closed, and a table inside a cell.
        let rows = SchoolHTML.parse(Data("<table id=a><tr><td>1<td>2<table><tr><td>in</table><tr><td>3</table>after".utf8)).first { $0.id == "a" }!.all(stop: ["tr", "table"]) { $0.tag == "tr" }
        equal(rows.count, 2, "unclosed rows")
        equal(rows.first?.children.filter { $0.tag == "td" }.count ?? 0, 2, "unclosed cells")
        // Broken and hostile input ends quietly.
        for s in ["<", "<a", "<a href=", "<a href='", "</", "<!--", "<script>", "&", "&#99999999;", "<td></table></tr>", String(repeating: "<div>", count: 60_000), String(repeating: "<table><tr><td>", count: 20_000)] {
            _ = SchoolHTML.parse(Data(s.utf8)).visibleText
        }
        check(true, "hostile input")
    }

    // MARK: Home Access

    /// Markup as the public scrapers and their saved pages show it; every name is made up.
    static let classwork = """
    <!DOCTYPE html><html><head><title>HomeAccess</title><script>var x = "<div class='AssignmentClass'>no</div>";</script></head><body>
    <form method="post" action="./Assignments.aspx" id="fmMain"><input type="hidden" name="__VIEWSTATE" value="V" />
    <select name="ctl00$plnMain$ddlReportCardRuns" id="plnMain_ddlReportCardRuns"><option value="ALL">(All Runs)</option><option selected="selected" value="1-2027">1</option></select>
    <div class="AssignmentClass">
      <div class="sg-header sg-header-square">
        <button id="plnMain_rptAssigmnetsByCourse_btnShowHide_0" type="button" class="sg-button"></button>
        <a class="sg-header-heading" href="#" onclick="OpenClassPopUpWithMarkingPeriod('4000520',1); return false;">
          0520 - 3    AP Biology
        </a>
        <span id="plnMain_rptAssigmnetsByCourse_lblLastUpdDate_0" class="sg-header-sub-heading">(Last Updated: 9/29/2026)</span>
        <span id="plnMain_rptAssigmnetsByCourse_lblHdrAverage_0" class="sg-header-heading sg-right" title="">Average 88.40</span>
      </div>
      <div class="sg-content-grid">
        <table class="sg-asp-table" cellspacing="0" rules="all" border="1" id="plnMain_rptAssigmnetsByCourse_dgCourseAssignments_0">
          <tr class="sg-asp-table-header-row"><td>Date Due</td><td>Date Assigned</td><td>Assignment</td><td>Category</td><td>Score</td><td>Total Points</td><td class="sg-view-quick">Weight</td><td class="sg-view-quick">Weighted Score</td><td class="sg-view-quick">Weighted Total Points</td><td class="sg-view-quick">Percentage</td></tr>
          <tr class="sg-asp-table-data-row"><td>10/01/2026</td><td>09/28/2026</td><td>
            <a title="Title: Assignment Course
    Classwork: Reading &amp; Notes Ch. 7
    Extra Credit: N" href="#" onclick="OpenAssignmentPopUp('4000520', '1', '6'); return false;">
              Reading &amp; Notes Ch. 7
            </a><label style="display:none">*</label></td><td>Daily</td><td>
            </td><td>10.00</td><td class="sg-view-quick">1.00</td><td class="sg-view-quick">&nbsp;</td><td class="sg-view-quick">10.0000</td><td class="sg-view-quick">&nbsp;</td></tr>
          <tr class="sg-asp-table-data-row"><td>09/22/2026</td><td>09/18/2026</td><td><a href="#">Osmosis Worksheet</a><label style="display:none">*</label></td><td>Daily</td><td>
              Z
            </td><td>20.00</td><td>1.00</td><td>0.00</td><td>20.0000</td><td>0.00%</td></tr>
          <tr class="sg-asp-table-data-row"><td>09/18/2026</td><td>09/16/2026</td><td><a href="#">Field Trip Form</a></td><td>Daily</td><td>X</td><td>10.00</td><td></td><td></td><td></td><td></td></tr>
          <tr class="sg-asp-table-data-row"><td>09/15/2026</td><td>&nbsp;</td><td><a href="#">Chapter 4 Quiz</a> <span>*</span></td><td>Minor</td><td>11.00</td><td>25.00</td><td></td><td></td><td></td><td>44.00%</td></tr>
        </table>
        <div class="sg-asp-table-group"><table class="sg-asp-table" id="plnMain_rptAssigmnetsByCourse_dgCourseCategories_0">
          <tr class="sg-asp-table-header-row"><td>Category</td><td>Student's Points</td><td>&nbsp;/ Maximum Points</td><td>&nbsp;= Percent</td></tr>
          <tr class="sg-asp-table-data-row"><td>Daily</td><td>0.0000</td><td>20.00</td><td>0.000%</td></tr></table></div>
      </div>
    </div>
    <div class="AssignmentClass">
      <div class="sg-header"><a class="sg-header-heading" href="#">1133H - 5    Algebra II Honors</a><span id="x_lblHdrAverage_1" class="sg-header-heading sg-right">Average 93.00%</span></div>
      <div class="sg-content-grid"><table class="sg-asp-table" id="x_dgCourseAssignments_1">
        <tr class="sg-asp-table-header-row"><th>Assignment</th><th>Score</th><th>Category</th><th>Date Due</th></tr>
        <tr class="sg-asp-table-data-row"><td><a href="#">Homework 6</a></td><td></td><td>Daily</td><td>10/2/2026</td></tr>
        <tr class="sg-asp-table-data-row"><td>Bell Ringer</td><td>I</td><td>Daily</td><td>9/29/2026</td></tr>
        <tr class="sg-asp-table-data-row"><td>Homework 5</td><td>Missing</td><td>Daily</td><td>9/28/2026</td></tr>
        <tr class="sg-asp-table-data-row"><td>Homework 4</td><td>9/10</td><td>Daily</td><td>9/25/2026</td></tr>
        <tr class="sg-asp-table-data-row"><td>Portfolio</td><td></td><td>Daily</td><td>&nbsp;</td></tr>
      </table></div>
    </div>
    <div class="AssignmentClass"><div class="sg-header"><a class="sg-header-heading" href="#">2201 - 1    Spanish III</a><span id="x_lblHdrAverage_2" class="sg-header-heading sg-right">Average</span></div><div class="sg-content-grid"></div></div>
    <div class="AssignmentClass"><div class="sg-header"><a class="sg-header-heading" href="#">3301 - 2    Art I</a><span class="sg-header-sub-heading">This course was dropped as of 9/1/2026</span></div></div>
    </form></body></html>
    """

    static let logOn = """
    <html><head><title>Login</title></head><body><form action="/HomeAccess/Account/LogOn?ReturnUrl=%2fHomeAccess" method="post">
    <input name="__RequestVerificationToken" type="hidden" value="t"><input name="LogOnDetails.UserName" type="text"><input name="LogOnDetails.Password" type="password"></form></body></html>
    """

    private static func homeAccess() {
        guard case .classes(let courses, let complete) = HomeAccess.parse(Data(classwork.utf8)) else { return check(false, "classwork page not read") }
        check(complete, "all of the page is understood")
        equal(courses.map(\.name), ["AP Biology", "Algebra II Honors", "Spanish III"], "classes")
        equal(courses.map(\.average), ["88.4", "93", nil], "averages")
        guard courses.count == 3 else { return }
        let bio = courses[0].items, algebra = courses[1].items
        equal(bio.map(\.title), ["Reading & Notes Ch. 7", "Osmosis Worksheet", "Field Trip Form", "Chapter 4 Quiz"], "titles")
        equal(bio.map(\.state), [.open, .missing, .done, .done], "states")
        equal(bio.first?.due, day(2026, 10, 1), "due date")
        equal(algebra.map(\.title), ["Homework 6", "Bell Ringer", "Homework 5", "Homework 4", "Portfolio"], "other column order: titles")
        equal(algebra.map(\.state), [.open, .incomplete, .missing, .done, .open], "other column order: states")
        equal(algebra.map(\.due), [day(2026, 10, 2), day(2026, 9, 29), day(2026, 9, 28), day(2026, 9, 25), nil], "other column order: dates")
        equal(HomeAccess.parse(Data(logOn.utf8)), .signedOut, "sign-in page")
        equal(HomeAccess.parse(Data("<html><body><h1>Error</h1>An error occurred.</body></html>".utf8)), .unknown, "error page")
        equal(HomeAccess.parse(Data()), .unknown, "empty reply")
        equal(HomeAccess.parse(Data("<select name='ctl00$plnMain$ddlMarkingPeriods'><option value='10/12/2026|12/18/2026'>Q2</option></select>".utf8)), .choose, "term question")
        equal(HomeAccess.parse(Data("<select name='ctl00$plnMain$ddlReportCardRuns'></select><p>Your access to classwork has been disabled.</p>".utf8)), .empty, "a page without classes isn't 'nothing due'")
        equal(HomeAccess.parse(Data("<select name='ctl00$plnMain$ddlReportCardRuns'></select><div class='NewBlock'><a class='sg-header-heading'>0520 - 3 Biology</a></div>".utf8)), .unknown, "classes in a new wrapper must not pass for summer")
        func whole(_ html: String) -> Bool? { if case .classes(_, let all) = HomeAccess.parse(Data(html.utf8)) { return all } else { return nil } }
        equal(whole(classwork.replacingOccurrences(of: "<td>10/01/2026</td>", with: "<td>1 October 2026</td>")), false, "a date in another form is noticed")
        equal(whole(classwork.replacingOccurrences(of: "<th>Score</th>", with: "<th>Zork</th>")), false, "one class that can't be read is noticed")
        let long = String(repeating: "Very long name ", count: 60)
        equal(whole(classwork.replacingOccurrences(of: "Osmosis Worksheet", with: long)), true, "a very long name")
        let renamed = classwork.replacingOccurrences(of: "<td>Score</td>", with: "<td>Zork</td>").replacingOccurrences(of: "<th>Score</th>", with: "<th>Zork</th>")
        equal(HomeAccess.parse(Data(renamed.utf8)), .unknown, "a renamed Score column must not pass for no work")
        equal(HomeAccess.courseName("Homeroom"), "Homeroom", "name without a code")
        equal(HomeAccess.average("Classwork Average 87.05%"), "87.05", "average with words")
        for (shown, want) in [("89.95", "89.95"), ("99.95%", "99.95"), ("93.50", "93.5"), ("100.00", "100"), ("100", "100"), ("nan", "nan"), ("0", "0")] { equal(HomeAccess.average("Average \(shown)"), want, "average \(shown) stays as the school shows it") }
        equal([89.95, 69.99, 88.7, 85.5, 100].map(HomeAccess.number), ["89.9", "69.9", "88.7", "85.5", "100"], "never rounded up")
        equal(HomeAccess.studentMark(Data("<div class='sg-banner' data-student-id='111'>".utf8)), SchoolText.fingerprint("111"), "student number")
        equal(HomeAccess.average("Average B+"), "B+", "letter average")
        equal(HomeAccess.day("9/8/26 11:59 PM"), day(2026, 9, 8), "short year")
        // On a Mac set to the Buddhist calendar too.
        equal(HomeAccess.day("9/8/2026").map { Calendar(identifier: .gregorian).component(.year, from: $0) }, 2026, "an ordinary year")
        for bad in ["", "soon", "13/1/2026", "9-8-2026", "9/8"] { check(HomeAccess.day(bad) == nil, "date \(bad)") }
    }

    private static func marks() {
        for (s, want) in [("", .open), ("-", .open), ("M", .missing), ("Missing", .missing), ("MSG", .missing), ("Z", .missing), ("z", .missing), ("Not Turned In", .missing),
                          ("I", .incomplete), ("INC", .incomplete), ("X", .done), ("EX", .done), ("Exempt", .done), ("Excused", .done), ("95.00", .done), ("0", .done), ("9/10", .done), ("A", .done),
                          ("Not Graded", .open), ("Pending", .open), ("M (0)", .missing), ("M 0", .missing), ("0 (M)", .missing), ("INC 50", .incomplete), ("M+", nil), ("Late", .done), ("L 85", .done),
                          ("B-", .done), ("N/A", .done), ("Zork", nil)] as [(String, SchoolItem.State?)] {
            equal(HomeAccess.state(s), want, "mark '\(s)'")
        }
    }

    // MARK: Calendars

    private static func calendars() {
        let e = SchoolCalendar.Event.self
        let found = SchoolCalendar.read([
            e.init(calendar: "World History", title: "Assignment: Worksheet 5.2", start: day(2026, 9, 30, 23, 59), allDay: false, url: nil, notes: "Due tonight.\n\nhttps://classroom.google.com/c/MTEx/a/MjIy/details"),
            e.init(calendar: "World History", title: "Unit 5 review", start: day(2026, 10, 3), allDay: true, url: "https://classroom.google.com/u/0/c/MTEx/a/MzMz/details", notes: nil),
            e.init(calendar: "World History", title: "Tutoring in room 204", start: day(2026, 10, 1, 14), allDay: false, url: nil, notes: "Bring questions."),
            e.init(calendar: "Family", title: "Dentist", start: day(2026, 10, 1, 9), allDay: false, url: nil, notes: "See https://classroom.google.com/ for homework"),
            e.init(calendar: "Chemistry", title: "Assignment: Old one", start: day(2026, 9, 1), allDay: true, url: nil, notes: nil),
            e.init(calendar: "Home", title: "Assignment: paint the fence", start: day(2026, 10, 1), allDay: true, url: nil, notes: nil, online: false),
            e.init(calendar: "pat@gmail.com", title: "Assignment: taxes", start: day(2026, 10, 1), allDay: true, url: nil, notes: nil),
            e.init(calendar: "Sam", title: "Question: who picks up Sam?", start: day(2026, 9, 22), allDay: false, url: nil, notes: nil),
            e.init(calendar: "Home", title: "Assignment: copied", start: day(2026, 10, 1), allDay: true, url: "https://classroom.google.com/c/MTEx/a/MzMz/details", notes: nil, online: false),
            e.init(calendar: "World History", title: "Assignment: No link", start: day(2026, 10, 4), allDay: true, url: nil, notes: nil),
        ], now: now)
        equal(found.calendars, 1, "class calendars")
        check(!SchoolCalendar.mayBeGoogle(.calDAV, account: "iCloud") && !SchoolCalendar.mayBeGoogle(.local, account: "") && SchoolCalendar.mayBeGoogle(.calDAV, account: "Google"), "iCloud isn't Google")
        equal(found.items.map(\.title), ["Worksheet 5.2", "Unit 5 review", "No link"], "calendar work")
        equal(found.items.map(\.hasTime), [true, false, false], "calendar times")
        equal(found.items.first?.link, "https://classroom.google.com/c/MTEx/a/MjIy/details", "calendar link")
        check(!SchoolCalendar.isWork("https://evil.example/c/x/a/y/details") && !SchoolCalendar.isWork("https://classroom.google.com/c/MTEx"), "only assignment pages count")
    }

    // MARK: Rules

    private static func item(_ t: String, _ c: String, _ due: Date?, _ s: SchoolItem.State = .open, _ src: SchoolItem.Source = .homeAccess, time: Bool = false) -> SchoolItem {
        SchoolItem(t, course: c, due: due, hasTime: time, state: s, source: src)
    }

    private static func merging() {
        let d = day(2026, 10, 1)
        func same(_ a: (String, String), _ b: (String, String), _ gap: Int = 0) -> Bool {
            SchoolPlan.match(item(a.0, a.1, d), item(b.0, b.1, cal.date(byAdding: .day, value: gap, to: d), .open, .calendar)) != nil
        }
        check(same(("Cell Lab Report", "AP Biology"), ("Cell lab report", "Bio P3 (Smith)")), "same title, similar class")
        check(same(("Gatsby Essay", "English III"), ("The Gatsby essay", "English 3 - Lee"), 1), "a day apart")
        check(!same(("Homework 5", "Algebra II"), ("Homework 6", "Algebra II")), "different numbers")
        check(!same(("Gatsby Essay", "English III"), ("Gatsby Essay", "English III"), 5), "far apart")
        check(!same(("Homework 5", "Algebra II"), ("Homework 5", "Physics")), "same generic title, different class")
        check(!same(("Unit 3 Test", "Physics"), ("Unit 3 Test", "World History")), "generic test, different class")
        check(same(("Osmosis diffusion poster", "0520 Smith"), ("Osmosis diffusion poster", "Period 3")), "telling title, unmatched class names")
        check(!same(("Notes", "Physics"), ("Warm up", "Physics")), "nothing shared")
        check(!same(("Unit 5 Test Review", "AP Biology"), ("Unit 5 Test", "AP Biology"), 1), "a review isn't the test")
        check(!same(("Unit 5 Test Review", "AP Biology"), ("Unit 5 Test", "AP Biology")), "even on the same day")
        check(!same(("Chapter 5 Reading", "English"), ("Chapter 5 Reading Quiz", "English")), "a reading isn't its quiz")
        check(!same(("Causes of World War I", "History"), ("Causes of World War II", "History")), "another war")
        check(same(("Cell respiration lab report", "Biology"), ("Respiration lab report", "Biology")), "nearly the same title")
        let graded = [item("Unit 5 Test Review", "AP Biology", d, .done), item("Bell Ringer", "AP Biology", d, .done)]
        let next = cal.date(byAdding: .day, value: 1, to: d)
        equal(SchoolPlan.merge(home: graded, classroom: [item("Unit 5 Test", "AP Biology", next, .open, .calendar), item("Bell Ringer", "AP Biology", next, .open, .calendar)]).filter { $0.state == .open }.count, 2, "graded work hides nothing else")
        // The exact copy wins, wherever it is in the list.
        equal(SchoolPlan.merge(home: [item("Warm Up", "Art", d)], classroom: [item("Warm up", "Art", next, .open, .calendar), item("Warm up", "Art", d, .open, .calendar)]).map(\.due), [d, next], "best match first")

        let merged = SchoolPlan.merge(home: [item("Cell Lab Report", "AP Biology", d, .done), item("Map quiz", "World History", d, .missing), item("Essay 2", "English", d)],
                                      classroom: [item("Cell lab report", "Biology", d, .open, .calendar, time: true), item("Map Quiz", "History", d, .open, .calendar), item("Poem", "English", d, .open, .calendar), item("Essay 2", "English", day(2026, 10, 1, 23, 59), .open, .calendar, time: true)])
        equal(merged.map(\.title), ["Cell Lab Report", "Map quiz", "Essay 2", "Poem"], "merged list")
        equal(merged.map(\.state), [.done, .missing, .open, .open], "the gradebook wins")
        equal(merged[2].due, day(2026, 10, 1, 23, 59), "the time comes along")
        equal(merged[0].keys.count, 2, "both fingerprints kept")
        let short = item("Quiz", "Algebra", d)
        equal(short.keys, item("Quiz", "Algebra", day(2026, 10, 1, 9)).keys, "a fingerprint doesn't depend on the hour")
    }

    private static func lists() {
        let all = [item("Tomorrow", "B", day(2026, 10, 1)), item("Earlier today", "B", day(2026, 9, 30, 8), time: true), item("Ungraded", "B", day(2026, 9, 20)),
                   item("Old missing", "B", day(2026, 9, 10), .missing), item("New missing", "B", day(2026, 9, 28), .missing), item("Done", "B", day(2026, 10, 1), .done),
                   item("Next month", "B", day(2026, 10, 20)), item("Seventh day", "B", day(2026, 10, 7, 23, 59), time: true), item("Undated", "B", nil), item("Muted", "Gym", day(2026, 10, 1))]
        let r = SchoolPlan.list(all, hidden: [], muted: [SchoolText.fingerprint("Gym")], days: 7, now: now)
        equal(r.missing.map(\.title), ["New missing", "Old missing"], "missing, newest first")
        equal(r.due.map(\.title), ["Earlier today", "Tomorrow", "Seventh day"], "due, soonest first")
        equal(SchoolPlan.list(all, hidden: Set(all[0].keys), muted: [], days: 7, now: now).due.map(\.title), ["Earlier today", "Muted", "Seventh day"], "ticked off")
        let essay = item("Essay", "English", day(2026, 9, 29)), marked = item("Essay", "English", day(2026, 9, 29), .missing)
        equal(SchoolPlan.list([marked], hidden: Set(essay.ticks), muted: [], days: 7, now: now).missing.count, 1, "ticked off, then marked missing")
        equal(SchoolPlan.list([marked], hidden: Set(marked.ticks), muted: [], days: 7, now: now).missing.count, 0, "missing and ticked off")
        equal(SchoolPlan.top(r.missing, r.due, rows: 4).map(\.title), ["New missing", "Old missing", "Earlier today", "Tomorrow"], "top four")
        let many = (0..<6).map { item("M\($0)", "B", day(2026, 9, 1 + $0), .missing) }
        equal(SchoolPlan.top(many, r.due, rows: 4).filter(\.needsYou).count, 2, "missing work leaves room for what's due")
        equal(SchoolPlan.top(many, [], rows: 4).count, 4, "all missing")

        func when(_ i: SchoolItem) -> String { SchoolText.due(i, at: now) }
        equal(when(item("a", "b", day(2026, 9, 30, 23, 59), time: true)), "today", "11:59 PM is just today")
        check(when(item("a", "b", day(2026, 9, 30, 15), time: true)).hasPrefix("today 3"), "today with a time")
        equal(when(item("a", "b", day(2026, 10, 1))), "tomorrow", "tomorrow")
        equal(when(item("a", "b", day(2026, 10, 2))), day(2026, 10, 2).formatted(.dateTime.weekday(.abbreviated)), "weekday")
        equal(when(item("a", "b", day(2026, 9, 1), .missing)), "missing", "missing")
    }

    private static func boards() {
        var data = SchoolSnapshot()
        data.homeItems = [item("Lab", "Biology", day(2026, 10, 1))]
        data.grades = [SchoolGrade(course: "Biology", average: "90"), SchoolGrade(course: "Art", average: "A"), SchoolGrade(course: "Math", average: "81")]
        data.homeReadAt = now - 7_200
        /// The same, read just now.
        func read(_ d: SchoolSnapshot) -> SchoolSnapshot { var d = d; d.homeReadAt = now - 60; d.calendarReadAt = now - 60; return d }
        func board(_ h: SchoolStatus, _ c: SchoolCalendars = .off, _ d: SchoolSnapshot? = nil) -> SchoolBoard {
            SchoolBoard(home: h, calendars: c, data: d ?? data, days: 7, muted: [], browser: "Chrome", now: now)
        }
        let nothing = SchoolSnapshot()
        let out = board(.signedOut, .off, nothing)
        check(out.allSignedOut && out.notices.count == 1 && !out.certain, "signed out with nothing to show")
        equal(out.glance(average: true).caption, "signed out", "signed-out glance")
        check(out.glance(average: true).alert && out.glance(average: true).value.isEmpty, "signed-out glance lights up")
        // Signed out overnight: yesterday's list stays, with its age.
        let asleep = board(.signedOut)
        check(!asleep.allSignedOut && asleep.due.count == 1 && asleep.notices.first?.age == "2h ago" && asleep.notices.first?.action == .signIn, "signed out keeps the list")
        check(asleep.glance(average: true).value == "1" && asleep.glance(average: true).caption == "home access signed out", "signed-out glance keeps the count")
        equal(asleep.gradesAge, "2h ago", "grades keep their age")
        // The rule that matters most: no "0" and no plain "nothing due" unless every source was read and could tell.
        for h in [SchoolStatus.off, .unchecked, .ok, .signedOut, .trouble(.offline), .trouble(.failed), .trouble(.changed), .trouble(.empty), .trouble(.choose), .trouble(.otherStudent), .trouble(.needsAllow), .trouble(.folderBlocked), .trouble(.busy), .trouble(.partly), .trouble(.unreadable)] {
            for c in [SchoolCalendars.off, .unchecked, .notAllowed, .found(0), .found(1), .found(3)] where !(h == .off && c == .off) {
                let b = board(h, c, read(nothing)), g = b.glance(average: false), name = "(\(h), \(c))"
                check(g.value != "0", "never 0 \(name)")
                check(b.certain == (h == .ok && c == .off), "certain \(name)")
                check((g.caption == "nothing due this week") == b.certain, "nothing due only when known \(name)")
                if case .symbol("checkmark") = g.art { check(b.certain, "a tick only when known \(name)") }
                check(b.allRead == ((h == .off || h == .ok) && (c == .off || c.count > 0)), "all read \(name)")
                if h == .signedOut { check(g.alert && g.caption.contains("signed out"), "signed out shows \(name)") }
                if !b.allRead, h != .unchecked, c != .unchecked, h != .trouble(.busy) { check(!b.notices.isEmpty, "a reason is given \(name)") }
            }
        }
        equal(board(.off, .found(1), read(nothing)).glance(average: false).caption, "nothing in 1 calendar", "calendars say how many")
        equal(board(.off, .found(1), read(nothing)).covered, "1 class calendar", "and in the detailed look")
        equal(board(.ok, .found(3), read(nothing)).glance(average: false).caption, "nothing due found", "no promise from both either")
        equal(board(.ok, .found(3), read(nothing)).covered, "Home Access and 3 class calendars", "both named")
        equal(board(.ok, .found(0), read(nothing)).covered, "Home Access", "only one could be read")
        // Read long ago is not read, even when the last answer was fine.
        var late = read(nothing)
        late.homeReadAt = now - 7_200
        for d in [nothing, late] {
            let b = board(.ok, .off, d)
            check(!b.certain && !b.notices.isEmpty && !b.glance(average: true).caption.hasPrefix("nothing due"), "old reads aren't 'nothing due'")
        }
        late.calendarReadAt = now - 7_200
        check(!board(.off, .found(2), late).allRead && board(.off, .found(2), late).notices.first?.action == .retry, "old calendars either")
        equal(board(.unchecked, .off, nothing).glance(average: true).caption, "reading your classes", "first look")
        equal(board(.unchecked).glance(average: true).value, "1", "last numbers while checking")
        equal(board(.trouble(.offline)).glance(average: false).caption, "due, as of 2h ago", "old numbers say so")
        check(!board(.trouble(.offline), .off, nothing).gradesKnown && board(.trouble(.offline), .off, nothing).homeNotice != nil, "no 'no grades yet' when offline")
        check(!board(.trouble(.empty)).gradesKnown && board(.trouble(.empty)).gradesAge == "2h ago" && board(.trouble(.empty)).grades.count == 3, "a page without classes keeps the last grades")
        check(board(.ok, .notAllowed, read(nothing)).gradesKnown && board(.ok, .notAllowed, read(nothing)).homeNotice == nil, "the calendars' trouble isn't the grades'")
        equal(board(.ok, .notAllowed, read(data)).notices.first?.action, .calendar, "Calendar is offered")
        equal(board(.ok, .found(0), read(data)).notices.first?.action, .addAccount, "no class calendars offers the account")
        check(board(.ok, .found(4), read(data)).notices.isEmpty, "class calendars fill in")
        equal(board(.ok).glance(average: false).value, "1", "due count")
        equal(board(.ok).average, 85.5, "average of number grades")
        var two = data
        two.homeItems.append(item("Late", "Math", day(2026, 9, 20), .missing))
        let g = board(.ok, .off, read(two)).glance(average: false)
        check(g.value == "1" && g.caption == "missing" && g.alert, "missing glance")
        check(board(.unchecked, .unchecked, nothing).waiting, "waiting at first")
        check(!board(.unchecked, .unchecked).waiting, "last numbers show at once after a relaunch")
        var old = data
        old.homeReadAt = now - 20 * 86_400
        check(board(.signedOut, .off, old).due.isEmpty, "weeks-old work is dropped")
    }

    // MARK: Browser and files

    private static func browser() {
        let chrome = ChromiumBrowser.all[0]
        let state = #"{"profile":{"last_used":"Default","info_cache":{"Default":{"name":"Pat","user_name":"pat@gmail.com","hosted_domain":"NO_HOSTED_DOMAIN"},"Profile 2":{"name":"School","user_name":"pat@students.example.org","hosted_domain":"students.example.org"},"../x":{"name":"bad"}}}}"#
        let found = SchoolChrome.profiles(localState: Data(state.utf8), browser: chrome)
        equal(found.map(\.folder), ["Default", "Profile 2"], "profiles")
        equal(found.map(\.title), ["Pat (gmail.com)", "School (students.example.org)"], "profile titles")
        equal(SchoolChrome.suggested(found) { _ in [] }?.folder, "Profile 2", "the managed profile is suggested")
        let personal = [SchoolProfile(browser: chrome, folder: "A", name: "A", email: "a@gmail.com"), SchoolProfile(browser: chrome, folder: "B", name: "B", email: "b@gmail.com")]
        equal(SchoolChrome.suggested(personal) { $0.folder == "B" ? ["classroom.google.com"] : [] }?.folder, "B", "else the one that uses Classroom")
        equal(SchoolChrome.homeSuggestions(["www.example.org", "hac.example.org", "homeaccess.example.org", "thacker.example.com", "hackernews.example.com", "example.org"]), ["homeaccess.example.org", "hac.example.org"], "Home Access hosts")
        equal(SchoolChrome.homeSuggestions(["homeaccess.example.com", "hac.example.org"], domain: "students.example.org").first, "hac.example.org", "the school's own site first")
        check(!SchoolChrome.exists(chrome, "../..") && !SchoolChrome.exists(chrome, ""), "folder names stay inside")

        // A cookie file made here, read the way the real one is.
        guard let key = ChromeCookies.deriveKey(Data("made up".utf8)) else { return check(false, "key") }
        let db = FileManager.default.temporaryDirectory.appendingPathComponent("gw-school-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: db) }
        var h: OpaquePointer?
        sqlite3_open(db.path, &h)
        sqlite3_exec(h, "CREATE TABLE meta(key TEXT, value TEXT); INSERT INTO meta VALUES('version','23'); CREATE TABLE cookies(host_key TEXT, name TEXT, value TEXT, encrypted_value BLOB, expires_utc INTEGER);", nil, nil, nil)
        for (host, name) in [(".google.com", "SID"), ("google.com", "BARE"), ("accounts.google.com", "ACCOUNTS"), ("mail.google.com", "MAIL"), ("classroom.google.com", "OSID"),
                             ("hac.example.org", "ASP.NET_SessionId"), (".example.org", "PARENT"), ("other.example.org", "OTHER")] {
            let hex = ChromeCookies.encryptForTest("v-" + name, key: key, hostPrefix: nil).map { String(format: "%02x", $0) }.joined()
            sqlite3_exec(h, "INSERT INTO cookies VALUES('\(host)','\(name)','',x'\(hex)',0)", nil, nil, nil)
        }
        sqlite3_close(h)
        equal(ChromeCookies.read(db, domains: ["hac.example.org"], key: key), ["hac.example.org": ["ASP.NET_SessionId": "v-ASP.NET_SessionId"]], "Home Access's own cookies and nothing else")
        equal(SchoolChrome.hosts(in: db), ["classroom.google.com", "hac.example.org"], "host names, school sites only")
    }

    private static func files() {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent("gw-school-\(UUID().uuidString).json")
        defer { try? FileManager.default.removeItem(at: url) }
        var data = SchoolSnapshot()
        data.homeItems = [item("Lab", "Biology", now)]
        data.hidden = ["a": now]
        for _ in 0..<2 { check(SchoolFile.write(try! JSONEncoder().encode(data), to: url), "write") }
        equal(SchoolFile.load(url), data, "round trip")
        equal((try? FileManager.default.attributesOfItem(atPath: url.path))?[.posixPermissions] as? Int, 0o600, "only this account can read it")
    }

    // MARK: Whole checks, with made-up replies

    private static func readers() async {
        func page(_ html: String, path: String = "/x", _ status: Int = 200) -> SchoolSite.Reply { .page(status: status, path: path, body: Data(html.utf8)) }
        let base = "https://hac.example.org/HomeAccess", error = "/HomeAccess/Error/HttpError", logOnPath = "/HomeAccess/Account/LogOn"
        func home(_ first: SchoolSite.Reply, _ second: SchoolSite.Reply = .offline) async -> SchoolReader.Home {
            await SchoolReader.home(base, known: nil) { url, _ in url.path.hasSuffix("Assignments.aspx") ? first : second }
        }
        let good = await home(page(classwork))
        check(good.status == .ok && good.courses.count == 3, "home: read")
        equal(await home(page(logOn, path: logOnPath)).status, .signedOut, "home: sent to sign in")
        equal(await home(.elsewhere).status, .signedOut, "home: sent to the district's sign-in")
        // What real sites do without a session: an error page, while the page people open asks to sign in.
        equal(await home(page("<h1>Error</h1>", path: error), page(logOn, path: logOnPath)).status, .signedOut, "home: error page, really signed out")
        equal(await home(page("<h1>Error</h1>", path: error), page("<h1>Error</h1>", path: error)).status, .trouble(.failed), "home: down")
        equal(await home(page("", 500), page("", 503)).status, .trouble(.failed), "home: server error")
        equal(await home(page("<h1>New look</h1>"), page("<h1>New look</h1>")).status, .trouble(.changed), "home: new page")
        equal(await home(.offline).status, .trouble(.offline), "home: offline")
        let part = await home(page(classwork.replacingOccurrences(of: "<th>Score</th>", with: "<th>Zork</th>")))
        check(part.status == .trouble(.partly) && part.courses.count == 3, "home: partly read keeps what it got")

        // One sign-in, two children.
        func family(_ id: String, _ name: String, banner: SchoolSite.Reply? = nil) -> SchoolReader.Get {
            { url, _ in
                if url.path.hasSuffix("Assignments.aspx") { return page(classwork) }
                if url.path.hasSuffix("Registration.aspx") { return page("<span id='plnMain_lblRegStudentName'> \(name) </span><span id='plnMain_lblBirthDate'>1/1/2010</span>") }
                return banner ?? page("<div class='sg-banner' data-student-id='\(id)'></div>")
            }
        }
        let pat = SchoolStudent(mark: SchoolText.fingerprint("111"), name: "Pat Lee")
        let one = await SchoolReader.home(base, known: nil, get: family("111", "Pat Lee"))
        check(one.status == .ok && one.student == pat && one.courses.count == 3, "student: name read the first time")
        let again = await SchoolReader.home(base, known: pat) { url, label in url.path.hasSuffix("Registration.aspx") ? .offline : await family("111", "")(url, label) }
        check(again.status == .ok && again.student == pat, "student: name remembered")
        let other = await SchoolReader.home(base, known: pat, get: family("222", "Sam Lee"))
        check(other.status == .trouble(.otherStudent) && other.courses.isEmpty, "student: another child's work never swaps in")
        equal(await SchoolReader.home(base, known: pat, get: family("222", "Sam Lee", banner: .offline)).status, .trouble(.failed), "student: not known whose, not shown")
        let unnamed = await SchoolReader.home(base, known: nil, get: family("", "", banner: page("<p>")))
        check(unnamed.status == .ok && unnamed.student == nil, "student: a site that doesn't say")
    }
}
#endif
