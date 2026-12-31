#if DEBUG
import Foundation

/// Checks the logic of the Day widgets against made-up data. Reads no calendar and plays no sound.
enum DaySelfTest {
    private(set) static var checks = 0

    static func run() -> [String] {
        checks = 0
        var failures: [String] = []
        func check(_ ok: Bool, _ what: String) { checks += 1; if !ok { failures.append(what) } }

        // Timer text
        let timers: [(String, String, Int)] = [
            ("tea 4m", "tea", 240), ("10:30", "", 630), ("1h 20m deploy", "deploy", 4800), ("1h20m", "", 4800), ("1h20", "", 4800),
            ("4m tea", "tea", 240), ("90s", "", 90), ("1.5h review", "review", 5400), ("1,5h", "", 5400), ("eggs 7", "eggs", 420), ("7 eggs", "eggs", 420),
            ("25", "", 1500), ("tea for 4 min", "tea", 240), ("iPhone 15 10m", "iPhone 15", 600), ("5 minutes", "", 300), ("1 hour and 5 minutes nap", "nap", 3900),
            ("5m30 plank", "plank", 330), ("1:10:30 film", "film", 4230), ("Pasta: 9 min", "Pasta", 540), ("2 hrs", "", 7200), ("TEA 4M", "TEA", 240),
            ("  bread   40 mins  ", "bread", 2400), ("call mom in 10m", "call mom", 600), ("0:45", "", 45), ("1h 0m", "", 3600), ("café 3m", "café", 180),
            ("5m 3 eggs", "3 eggs", 300), ("v2 launch 15m", "v2 launch", 900),
            ("1h 20", "", 4800), ("5 min 30", "", 330), ("tea 5m 30", "tea", 330), ("1h 20 deploy", "deploy", 4800), ("deploy 1h 20", "deploy", 4800),
            ("1h20, deploy", "deploy", 4800), ("1h 3 eggs", "3 eggs", 3600), ("10m PM sync", "PM sync", 600), ("7 am walk 20m", "7 am walk", 1200),
            ("2 week review 15m", "2 week review", 900), ("25 admin", "admin", 1500), ("90s plank", "plank", 90),
        ]
        for (text, name, seconds) in timers {
            let r = TimerText.parse(text)
            check(r == .init(name: name, seconds: seconds), "timer \"\(text)\" gave \(r.map { "\($0.name)|\($0.seconds)" } ?? "nil")")
        }
        for text in ["", "tea", "0m", "0", "4mb", "10:75", "999h", "v2 launch", "12:3", "-", "h", "1e9", "call mom 3:30 pm", "3 pm", "3 pm call", "3:30 p.m.", "10 AM", "3 o'clock", "call at 3:30",
                     "meet at 5", "1/2 hour", "1 1/2 hours", "tea 1/2", "2 days", "2 weeks", "2 days 3h", "2d 3h", "1h200", "1:20 h"] {
            check(TimerText.parse(text) == nil, "timer \"\(text)\" should not parse, gave \(TimerText.parse(text).map { "\($0.name)|\($0.seconds)" } ?? "")")
        }
        check(TimerText.describe(4800) == "1 h 20 min" && TimerText.describe(90) == "1 min 30 s", "timer description")
        check(DayCountdown.text(243.2) == "4:04" && DayCountdown.text(4800) == "1:20:00" && DayCountdown.text(-3) == "0:00", "countdown text")

        // Timers running out
        let t0 = Date(timeIntervalSince1970: 1_800_000_000)
        func after(_ s: Double) -> Date { t0.addingTimeInterval(s) }
        var items = [MultiTimerStore.Item(name: "b", length: 60, end: after(60)), .init(name: "a", length: 30, end: after(30)), .init(name: "p", length: 90, left: 5)]
        check(MultiTimerStore.settle(&items, at: after(29)).isEmpty, "timer ended early")
        check(MultiTimerStore.settle(&items, at: after(30)) == [after(30)], "timer didn't end on time")
        check(MultiTimerStore.settle(&items, at: after(31)).isEmpty, "timer ended twice")
        check(MultiTimerStore.sorted(items).map(\.name) == ["a", "b", "p"], "timer order")
        check(MultiTimerStore.settle(&items, at: after(9000)) == [after(60)], "timer after sleep, or a paused one ended")

        func timer(_ name: String, done: Bool) -> MultiTimerStore.Item { .init(name: name, length: 9, end: done ? nil : after(9), finished: done ? after(0) : nil) }
        func shown(_ done: Int, _ going: Int) -> [String] {
            MultiTimerStore.shown((0..<done).map { timer("d\($0)", done: true) } + (0..<going).map { timer("g\($0)", done: false) }, most: 4).map(\.name)
        }
        check(shown(4, 3) == ["d0", "d1", "g0", "g1"] && shown(4, 1) == ["d0", "d1", "d2", "g0"] && shown(5, 0) == ["d0", "d1", "d2", "d3"] && shown(1, 5) == ["d0", "g0", "g1", "g2"], "finished timers hide running ones")
        check(DaySound.isFresh(after(60), at: after(360), since: after(0)) && !DaySound.isFresh(after(60), at: after(20_000), since: after(0)), "ring after sleep")
        check(!DaySound.isFresh(after(60), at: after(360), since: after(350)) && DaySound.isFresh(after(60), at: after(100), since: after(90)), "ring for one that ended before the app opened")

        // Focus
        var s = FocusSessionStore.Session(phase: .focus, task: "x", length: 1500, breakLength: 300, end: after(1500))
        check(s.settle(at: after(1499)).isEmpty && s.phase == .focus, "focus ended early")
        check(s.settle(at: after(1500)) == [.focus(after(1500))] && s.phase == .rest && s.end == after(1800), "break didn't follow focus")
        check(s.settle(at: after(1800)) == [.rest(after(1800))] && s.phase == .idle && s.task == "x" && s.end == nil, "break didn't end")
        s = .init(phase: .focus, task: "x", length: 1500, breakLength: 300, end: after(1500))
        check(s.settle(at: after(90_000)) == [.focus(after(1500)), .rest(after(1800))] && s.phase == .idle, "focus and break while asleep")
        s = .init(phase: .focus, task: "", length: 1500, breakLength: 0, end: after(1500))
        check(s.settle(at: after(1500)) == [.focus(after(1500))] && s.phase == .idle, "focus without a break")
        s = .init(phase: .focus, task: "", length: 1500, breakLength: 300, end: nil, left: 400)
        check(s.settle(at: after(90_000)).isEmpty && s.paused && s.secondsLeft(at: after(1)) == 400, "paused focus moved")
        let decoded = (try? JSONEncoder().encode(s)).flatMap { try? JSONDecoder().decode(FocusSessionStore.Session.self, from: $0) }
        check(decoded == s, "focus session doesn't survive saving")
        let ids = "Start Focus (6B1C2D3E-0000-4000-8000-000000000001)\nTimer (long) (6B1C2D3E-0000-4000-8000-000000000002)\nNonsense\n"
        check(FocusSessionStore.parseShortcuts(ids).map(\.name) == ["Start Focus", "Timer (long)"], "shortcut list")

        // Call links
        func link(_ s: String) -> String? { URL(string: s).flatMap { MeetingLink.check($0) }.map { $0.service + " " + $0.url.absoluteString } }
        let good = [
            ("https://us02web.zoom.us/j/8412345678?pwd=abc", "Zoom"), ("https://zoom.us/my/someone", "Zoom"), ("https://meet.google.com/abc-defg-hij", "Meet"),
            ("https://teams.microsoft.com/l/meetup-join/19%3ameeting_x%40thread.v2/0?context=%7b%7d", "Teams"), ("https://teams.microsoft.com/meet/2345?p=x", "Teams"),
            ("https://teams.live.com/meet/9345", "Teams"), ("https://acme.webex.com/meet/someone", "Webex"), ("https://acme.webex.com/acme/j.php?MTID=m1", "Webex"),
            ("https://app.slack.com/huddle/T01/C01", "Slack huddle"), ("https://facetime.apple.com/join#v=1&p=abc", "FaceTime"),
        ]
        for (url, service) in good { check(link(url) == "\(service) \(url)", "link \(url) gave \(link(url) ?? "nil")") }
        check(link("http://zoom.us/j/1") == "Zoom https://zoom.us/j/1", "http link should open as https")
        for bad in ["https://zoom.us.evil.com/j/1", "https://evil.com/zoom.us/j/1", "https://zoom.us@evil.com/j/1", "https://evilzoom.us/j/1", "https://zoom.us/u/abc",
                    "https://support.zoom.us/hc/en-us", "https://meet.google.com/", "https://meet.google.com/tel/abc", "https://teams.microsoft.com/meetingOptions/?x=1",
                    "zoommtg://zoom.us/join?confno=1", "file:///etc/passwd", "https://zoom.us:8443/j/1", "https://user:pw@zoom.us/j/1", "https://help.webex.com/join/x",
                    "https://www.google.com/url?q=https://evil.com/j/1", "https://facetime.apple.com/"] {
            check(link(bad) == nil, "link \(bad) should be refused")
        }
        check(link("https://nam02.safelinks.protection.outlook.com/?url=https%3A%2F%2Fteams.microsoft.com%2Fmeet%2F123&data=x") == "Teams https://teams.microsoft.com/meet/123", "Outlook redirect")
        check(link("https://www.google.com/url?q=https://zoom.us/j/5&sa=D") == "Zoom https://zoom.us/j/5", "Google redirect")
        let notes = "Agenda: https://docs.google.com/document/d/1\n<a href=\"https://zoom.us/j/99?pwd=a&amp;x=1\">Join</a>\nFind your local number: https://zoom.us/u/abc"
        check(MeetingLink.find(url: nil, location: "Room 4", notes: notes)?.url.absoluteString == "https://zoom.us/j/99?pwd=a&x=1", "link in HTML notes")
        check(MeetingLink.find(url: URL(string: "https://example.com"), location: "zoom.us/j/7", notes: notes)?.url.absoluteString == "https://zoom.us/j/7", "location comes before notes")
        check(MeetingLink.find(url: nil, location: nil, notes: "Microsoft Teams\nJoin: <https://teams.microsoft.com/l/meetup-join/abc>")?.service == "Teams", "link in angle brackets")

        // Next meeting
        func m(_ id: String, _ start: Double, _ end: Double, people: Int = 0, link: MeetingLink? = nil) -> NextMeetingStore.Meeting {
            .init(id: id, title: id, start: after(start * 60), end: after(end * 60), people: people, link: link)
        }
        let day = [m("a", -30, 30, people: 2), m("b", 20, 50, people: 2), m("c", 60, 90)]
        func hero(_ at: Double) -> String? { NextMeetingStore.pick(day, at: after(at * 60)).hero?.id }
        check(hero(0) == "a" && hero(14) == "a", "a running meeting should stay up")
        check(hero(15) == "b" && hero(25) == "b" && hero(49) == "b", "the next one should take over five minutes before")
        check(hero(50) == "c" && hero(95) == nil, "after a meeting ends")
        let onCall = [m("on call", -60, 420), m("call", 60, 90, people: 3), m("pill", 65, 70)]
        func during(_ at: Double) -> String? { NextMeetingStore.pick(onCall, at: after(at * 60)).hero?.id }
        check(during(0) == "call" && during(66) == "call" && during(100) == "on call", "a block of your own time hides the next call")
        check(NextMeetingStore.pick(onCall, at: after(0)).rest.first?.id == "on call", "the block that's on should still be listed")
        check(NextMeetingStore.pick([m("on call", -60, 420), m("far", 5000, 5030, people: 3)], at: after(0)).hero?.id == "on call", "a call on another day replaces what's on now")
        check(NextMeetingStore.pick(day, at: after(0)).rest.map(\.id) == ["b", "c"], "what follows")
        check(NextMeetingStore.countdown(day[1], at: after(15 * 60)).value == "5" && NextMeetingStore.countdown(day[1], at: after(15 * 60 + 30)).value == "5", "countdown rounds up")
        check(NextMeetingStore.countdown(day[0], at: after(0)) == ("30", "min left"), "time left in a running meeting")
        let zoom = MeetingLink.check(URL(string: "https://zoom.us/j/1")!)
        let twice = NextMeetingStore.tidy([m("x", 5, 6), .init(id: "x2", title: "x", start: after(300), end: after(360), people: 3, link: zoom)], callsOnly: false)
        check(twice.count == 1 && twice[0].link == zoom && twice[0].people == 3, "one meeting on two calendars")
        check(NextMeetingStore.tidy([m("solo", 1, 2), m("pair", 1, 2, people: 2), m("call", 1, 2, link: zoom)], callsOnly: true).map(\.id) == ["call", "pair"], "only meetings")
        let probe = NextMeetingStore(.nextMeeting, sample: true)
        check(!probe.needsYou(day[2], at: after(54 * 60)) && probe.needsYou(day[2], at: after(55 * 60)) && probe.needsYou(day[2], at: after(64 * 60)) && !probe.needsYou(day[2], at: after(66 * 60)), "alert window")

        // Reminders
        let cal = Calendar.autoupdatingCurrent, today = cal.startOfDay(for: t0)
        func r(_ id: String, _ due: Date, _ hasTime: Bool) -> RemindersListStore.Row { .init(id: id, title: id, due: due, hasTime: hasTime, list: "") }
        let nine = today.addingTimeInterval(9 * 3600), yesterday = cal.date(byAdding: .day, value: -1, to: today)!
        check(RemindersListStore.sorted([r("any", today, false), r("nine", nine, true), r("old", yesterday, false)]).map(\.id) == ["old", "nine", "any"], "reminder order")
        check(!r("any", today, false).overdue(at: today.addingTimeInterval(80_000)) && r("old", yesterday, false).overdue(at: today), "overdue by day")
        check(!r("nine", nine, true).overdue(at: nine) && r("nine", nine, true).overdue(at: nine.addingTimeInterval(1)), "overdue by time")
        let untimed = RemindersListStore.dueDate(DateComponents(year: 2027, month: 1, day: 15)), timed = RemindersListStore.dueDate(DateComponents(timeZone: TimeZone(identifier: "UTC"), year: 2027, month: 1, day: 15, hour: 8))
        check(untimed?.1 == false && timed?.1 == true && timed?.0 == Date(timeIntervalSince1970: 1_800_000_000), "due date from parts, got \(timed.map { "\($0.0.timeIntervalSince1970)" } ?? "nil")")

        // Time zones
        let london = TimeZone(identifier: "Europe/London")!, tokyo = TimeZone(identifier: "Asia/Tokyo")!, york = TimeZone(identifier: "America/New_York")!
        let hours = TimeZonesStore.Hours()
        let winter = TimeZonesStore.day(t0, in: london)           // 15 Jan 2027
        let shared = TimeZonesStore.overlap([london, york], hours: hours, in: winter)
        check(shared?.start == winter.start.addingTimeInterval(14 * 3600) && shared?.end == winter.start.addingTimeInterval(17 * 3600) && shared?.count == 2, "London and New York share 14 to 17")
        check(TimeZonesStore.overlap([london, tokyo], hours: hours, in: winter) == nil, "London and Tokyo share nothing")
        let angeles = TimeZone(identifier: "America/Los_Angeles")!, west = TimeZonesStore.day(t0, in: angeles)
        check(TimeZonesStore.overlap([angeles, london, london], hours: hours, in: west) == nil, "the best time is in the middle of your night")
        check(TimeZonesStore.overlap([york, london, london], hours: hours, in: TimeZonesStore.day(t0, in: york))?.count == 3, "a shared time with two people")
        let fall = TimeZonesStore.day(Date(timeIntervalSince1970: 1_793_520_000), in: angeles)      // 1 November 2026, the clocks go back
        check(fall.duration == 25 * 3600 && TimeZonesStore.moment(12, in: fall, zone: angeles) == fall.start.addingTimeInterval(13 * 3600) && TimeZonesStore.moment(0, in: fall, zone: angeles) == fall.start,
              "noon on a 25-hour day")
        let zones = TimeZonesStore(.timeZones, sample: true), riyadh = TimeZone(identifier: "Asia/Riyadh")!
        func at10(_ days: Double) -> Date { Date(timeIntervalSince1970: 1_800_000_000 - 3600 + days * 86_400) }      // 10:00 in Riyadh, from Friday 15 January 2027
        check(!zones.working(at10(0), in: riyadh) && !zones.working(at10(1), in: riyadh) && zones.working(at10(2), in: riyadh), "weekend in Riyadh")
        let dhaka = TimeZone(identifier: "Asia/Dhaka")!, algiers = TimeZone(identifier: "Africa/Algiers")!
        check(!zones.working(at10(0), in: dhaka) && zones.working(at10(2), in: dhaka) && !zones.working(at10(0.1), in: algiers) && zones.working(at10(2.1), in: algiers), "weekend in Dhaka and Algiers")
        check(zones.working(at10(0.1), in: london) && !zones.working(at10(2.1), in: london), "weekend in London")
        let lateUTC = Date(timeIntervalSince1970: 1_800_000_000 + 12 * 3600)      // 20:00 in London, 05:00 the next day in Tokyo
        check(TimeZonesStore.dayOffset(lateUTC, in: tokyo, from: london) == 1 && TimeZonesStore.dayOffset(lateUTC, in: london, from: tokyo) == -1 && TimeZonesStore.dayOffset(t0, in: york, from: london) == 0, "day offset")
        let spring = TimeZonesStore.day(Date(timeIntervalSince1970: 1_806_231_600), in: london)      // 28 March 2027, the clocks go forward
        check(spring.duration == 23 * 3600 && TimeZonesStore.counts([london], hours: hours, in: spring).reduce(0, +) == 32, "a 23-hour day, got \(spring.duration / 3600)")
        check(TimeZonesStore.date(at: 0.5, in: winter) == winter.start.addingTimeInterval(12 * 3600) && TimeZonesStore.date(at: 1, in: winter) < winter.end, "place on the strip")
        check(TimeZonesStore.Hours(from: 22, to: 6).contains(23) && !TimeZonesStore.Hours(from: 22, to: 6).contains(12), "night shift")
        check(CitySearch.find("san fr").first?.zone == "America/Los_Angeles" && CitySearch.find("tok").first?.name == "Tokyo", "city search")
        check(CitySearch.find("sao pa").first?.zone == "America/Sao_Paulo" && CitySearch.find("York").first?.name == "New York", "city search, accents and second words")
        check(CitySearch.find("Mumbai").first != nil && CitySearch.find("pst").first?.zone == "America/Los_Angeles" && CitySearch.find("zzzz").isEmpty && CitySearch.find(" ").isEmpty, "city search, extras and letters")
        check(CitySearch.all.count == Set(CitySearch.all).count, "a city is listed twice")

        // Clock
        var gmt = Calendar(identifier: .gregorian)
        gmt.timeZone = TimeZone(identifier: "UTC")!
        gmt.locale = Locale(identifier: "en_GB")
        gmt.firstWeekday = 2
        func at(_ h: Int, _ min: Int) -> Date { gmt.date(from: DateComponents(year: 2026, month: 12, day: 27, hour: h, minute: min))! }
        for (h, min, words) in [(16, 10, "ten past|four"), (16, 0, "|four o'clock"), (0, 0, "|midnight"), (12, 1, "|noon"), (23, 58, "|midnight"), (23, 35, "twenty five to|twelve"),
                                (11, 45, "quarter to|twelve"), (12, 30, "half past|twelve"), (12, 40, "twenty to|one"), (9, 58, "|ten o'clock")] {
            let w = ClockCalendarStore.words(at(h, min), calendar: gmt)
            check("\(w.lead)|\(w.hour)" == words, "\(h):\(min) reads \(w)")
        }
        let month = ClockCalendarStore.month(at(12, 0), calendar: gmt)      // December 2026 starts on a Tuesday
        check(month.weeks.count == 5 && month.weeks[0] == [nil, 1, 2, 3, 4, 5, 6] && month.weeks[4].compactMap { $0 } == [28, 29, 30, 31] && month.today == 27, "month from Monday")
        gmt.firstWeekday = 1
        check(ClockCalendarStore.month(at(12, 0), calendar: gmt).weeks[0] == [nil, nil, 1, 2, 3, 4, 5], "month from Sunday")
        check(DayClock.withoutSuffix("h:mm\u{202F}a") == "h:mm" && DayClock.withoutSuffix("a h:mm") == "h:mm" && DayClock.withoutSuffix("HH:mm") == "HH:mm", "time pattern")
        return failures
    }
}
#endif
