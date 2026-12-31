using System.Globalization;
using System.Text;
using Meeting = GlassWidgets.Features.Day.NextMeetingStore.Meeting;

namespace GlassWidgets.Features.Day;

/// <summary>Calendar files, call links and the next meeting, on made-up data.</summary>
public sealed class DayCalendarSelfTest : SelfTest
{
    private static readonly TimeZoneInfo York = CitySearch.Zone("America/New_York")!, Berlin = CitySearch.Zone("Europe/Berlin")!;

    public override Task Run()
    {
        Rules();
        Files();
        Repeats();
        Zones();
        Odd();
        Links();
        Next();
        return Task.CompletedTask;
    }

    // ---- Rules

    /// <summary>The days a rule falls on, as "1/5 1/12".</summary>
    private static string Days(string rule, string start, string from, string to, string? until = null)
    {
        static DateTime D(string s) => IcsTime.Parse(s)!.Value.Wall;
        return string.Join(" ", IcsRule.Parse(rule)!.Between(D(start), D(from), D(to), until == null ? null : D(until), new IcsBudget(100_000)).Select(d => d.ToString("M/d", CultureInfo.InvariantCulture)));
    }

    private void Rules()
    {
        Equal(Days("FREQ=DAILY", "20260101T090000", "20260110", "20260113"), "1/10 1/11 1/12", "daily");
        Equal(Days("FREQ=DAILY;INTERVAL=3", "20260101T090000", "20260110", "20260120"), "1/10 1/13 1/16 1/19", "every third day");
        Equal(Days("FREQ=DAILY;COUNT=4", "20260101T090000", "20260103", "20260201"), "1/3 1/4", "daily, counted from the start");
        Equal(Days("FREQ=DAILY;BYDAY=MO,TU,WE,TH,FR", "20260101T090000", "20260102", "20260108"), "1/2 1/5 1/6 1/7", "workdays");
        Equal(Days("FREQ=WEEKLY", "20260107T090000", "20260101", "20260201"), "1/7 1/14 1/21 1/28", "weekly");
        Equal(Days("FREQ=WEEKLY;BYDAY=MO,WE,FR", "20260105T090000", "20260112", "20260119"), "1/12 1/14 1/16", "three days a week");
        // The example in RFC 5545 that shows what WKST is for.
        Equal(Days("FREQ=WEEKLY;INTERVAL=2;COUNT=4;BYDAY=TU,SU;WKST=MO", "19970805T090000", "19970801", "19971001"), "8/5 8/10 8/19 8/24", "week from Monday");
        Equal(Days("FREQ=WEEKLY;INTERVAL=2;COUNT=4;BYDAY=TU,SU;WKST=SU", "19970805T090000", "19970801", "19971001"), "8/5 8/17 8/19 8/31", "week from Sunday");
        Equal(Days("FREQ=WEEKLY;INTERVAL=2;BYDAY=TU,SU;WKST=SU", "19970805T090000", "20260601", "20260630"), "6/2 6/14 6/16 6/28", "every other week, far on");
        Equal(Days("FREQ=MONTHLY", "20260131T090000", "20260101", "20260801"), "1/31 3/31 5/31 7/31", "the 31st");
        Equal(Days("FREQ=MONTHLY;BYDAY=2TU", "20260113T090000", "20260101", "20260501"), "1/13 2/10 3/10 4/14", "second Tuesday");
        Equal(Days("FREQ=MONTHLY;BYDAY=-1FR", "20260130T090000", "20260201", "20260501"), "2/27 3/27 4/24", "last Friday");
        Equal(Days("FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1", "20260130T090000", "20260201", "20260601"), "2/27 3/31 4/30 5/29", "last workday");
        Equal(Days("FREQ=MONTHLY;BYDAY=TU;BYSETPOS=2", "20260113T090000", "20260201", "20260401"), "2/10 3/10", "second Tuesday the way Outlook says it");
        Equal(Days("FREQ=MONTHLY;BYMONTHDAY=1,-1", "20260101T090000", "20260201", "20260401"), "2/1 2/28 3/1 3/31", "first and last day");
        Equal(Days("FREQ=MONTHLY;BYDAY=FR;BYMONTHDAY=13", "20260213T090000", "20260101", "20261231"), "2/13 3/13 11/13", "Friday the 13th");
        Equal(Days("FREQ=MONTHLY;INTERVAL=5;BYDAY=MO", "20260105T090000", "20260601", "20260630"), "6/1 6/8 6/15 6/22 6/29", "every fifth month");
        Equal(Days("FREQ=YEARLY", "20240229T090000", "20250101", "20330101"), "2/29 2/29", "29 February");
        Equal(Days("FREQ=YEARLY;BYMONTH=11;BYDAY=4TH", "20201126T120000", "20260101", "20280101"), "11/26 11/25", "Thanksgiving");
        Equal(Days("FREQ=YEARLY;BYMONTH=6,7", "20260610T090000", "20260601", "20270701"), "6/10 7/10 6/10", "two months a year");
        Equal(Days("FREQ=YEARLY;BYDAY=20MO", "19970519T090000", "19980101", "20000101"), "5/18 5/17", "20th Monday of the year");
        Equal(Days("FREQ=YEARLY;INTERVAL=2;BYMONTHDAY=1", "20250101T090000", "20260601", "20270301"), "1/1 2/1", "first days every other year");
        Equal(Days("FREQ=DAILY", "20260101T090000", "20260101", "20260201", "20260103T090000"), "1/1 1/2 1/3", "until is part of it");
        Equal(Days("FREQ=WEEKLY;BYDAY=TU", "20260105T090000", "20260101", "20260120"), "1/5 1/6 1/13", "a start the rule doesn't name");
        Equal(Days("FREQ=MONTHLY;BYMONTHDAY=31;BYMONTH=2", "20260101T090000", "20260201", "20360201"), "", "a day that never comes");
        Equal(Days("freq=weekly;byday=we;", "20260107T090000", "20260110", "20260115"), "1/14", "small letters");
        foreach (var bad in new[] { "", "FREQ=HOURLY", "FREQ=YEARLY;BYWEEKNO=20", "FREQ=DAILY;INTERVAL=0", "FREQ=DAILY;COUNT=x", "FREQ=WEEKLY;BYDAY=XX", "FREQ=MONTHLY;BYDAY=99MO", "FREQ=MONTHLY;BYMONTHDAY=40", "FREQ=DAILY;BYHOUR=9,15", "FREQ=DAILY;UNTIL=soon", "INTERVAL=2", "FREQ=YEARLY;RSCALE=CHINESE", "FREQ=MONTHLY;RSCALE=GREGORIAN;SKIP=BACKWARD" })
            Equal(IcsRule.Parse(bad), null, $"rule \"{bad}\"");
        var budget = new IcsBudget(50);
        Check(IcsRule.Parse("FREQ=DAILY;COUNT=1000000")!.Between(new DateTime(1900, 1, 1), new DateTime(2026, 1, 1), new DateTime(2026, 2, 1), null, budget).Count() == 0 && budget.Left < 0, "work has a limit");
        Equal(IcsRule.Parse("FREQ=YEARLY;INTERVAL=100000")!.Between(new DateTime(2026, 1, 1), new DateTime(2026, 1, 2), new DateTime(9000, 1, 1), null, new IcsBudget(50)).Count(), 0, "past the end of time");

        Equal(IcsTime.Parse("20260104T090000Z"), new IcsTime(new DateTime(2026, 1, 4, 9, 0, 0), false, true), "UTC time");
        Equal(IcsTime.Parse("20260104"), new IcsTime(new DateTime(2026, 1, 4), true, false), "date");
        Equal(IcsTime.Parse("20260104T235960", "X"), new IcsTime(new DateTime(2026, 1, 4, 23, 59, 59), false, false, "X"), "leap second");
        foreach (var bad in new[] { "", "2026", "20261301", "20260230", "20260104T99", "20260104X090000", "tomorrow" }) Equal(IcsTime.Parse(bad), null, $"date \"{bad}\"");
        Equal((IcsTime.Duration("PT1H30M"), IcsTime.Duration("P1DT2H"), IcsTime.Duration("P2W"), IcsTime.Duration("-PT15M")), (TimeSpan.FromMinutes(90), TimeSpan.FromHours(26), TimeSpan.FromDays(14), TimeSpan.FromMinutes(-15)), "durations");
        Check(IcsTime.Duration("1H") == null && IcsTime.Duration("PT5") == null && IcsTime.Duration("PXH") == null, "broken durations");
    }

    // ---- Files

    private static readonly DateTime Now = new(2026, 1, 6, 12, 0, 0, DateTimeKind.Utc);      // a Tuesday

    private static string Event(params string[] lines) => "BEGIN:VEVENT\r\n" + string.Join("\r\n", lines) + "\r\nEND:VEVENT\r\n";
    private static byte[] File(params string[] parts) => Encoding.UTF8.GetBytes("BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" + string.Concat(parts) + "END:VCALENDAR\r\n");

    private static List<IcsEvent> Read(DateTime now, double hours, params string[] parts) =>
        IcsCalendar.Read(File(parts), now.AddDays(-1), now.AddDays(4), "maya@example.com")!.Between(now, now.AddHours(hours), York);

    /// <summary>"Standup 01-06 14:00-14:15", in UTC.</summary>
    private static string Text(IEnumerable<IcsEvent> events) =>
        string.Join(", ", events.Select(e => $"{e.Title} {e.Start.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)}-{e.End.ToString("HH:mm", CultureInfo.InvariantCulture)}"));
    private static string Two(params string[] parts) => Text(Read(Now, 48, parts));

    private void Files()
    {
        Equal(Two(Event("UID:1", "SUMMARY:Standup", "DTSTART:20260106T140000Z", "DTEND:20260106T141500Z")), "Standup 01-06 14:00-14:15", "UTC event");
        Equal(Two(Event("UID:1", "SUMMARY:Standup", "DTSTART;TZID=America/New_York:20260106T090000", "DURATION:PT1H")), "Standup 01-06 14:00-15:00", "event with a zone and a duration");
        Equal(Two(Event("UID:1", "SUMMARY:Floating", "DTSTART:20260106T090000", "DTEND:20260106T100000")), "Floating 01-06 14:00-15:00", "event without a zone is where you are");
        Equal(Two(Event("UID:1", "SUMMARY:On now", "DTSTART:20260106T110000Z", "DTEND:20260106T130000Z")), "On now 01-06 11:00-13:00", "event that's on");
        Equal(Two(Event("UID:1", "SUMMARY:Over", "DTSTART:20260106T110000Z", "DTEND:20260106T120000Z")), "", "event that just ended");
        Equal(Two(Event("UID:1", "SUMMARY:Later", "DTSTART:20260108T120000Z", "DTEND:20260108T130000Z")), "", "event past two days");
        Equal(Two(Event("UID:1", "SUMMARY:Point", "DTSTART:20260106T130000Z")), "Point 01-06 13:00-13:00", "event without an end");
        var day = Read(Now, 48, Event("UID:1", "SUMMARY:Holiday", "DTSTART;VALUE=DATE:20260107", "DTEND;VALUE=DATE:20260108"));
        Check(day is [{ AllDay: true }] && day[0].Start == new DateTime(2026, 1, 7, 5, 0, 0) && (day[0].End - day[0].Start).TotalHours == 24, "all-day event starts at midnight where you are");
        Equal(Two(Event("UID:1", "SUMMARY:Flight", "DTSTART;TZID=America/New_York:20260106T180000", "DTEND;TZID=Europe/Berlin:20260107T080000")), "Flight 01-06 23:00-07:00", "ends in another zone");

        // Folding, escapes, alarms
        var folded = Read(Now, 48, "BEGIN:VEVENT\r\nUID:1\r\nSUMMARY:Plan\\, build\\; sh\r\n ip\\nand \\\\ rest\r\nDTSTART:2026010\r\n\t6T140000Z\r\nDURATION:PT30M\r\nBEGIN:VALARM\r\nSUMMARY:Alarm\r\nDURATION:PT5M\r\nDESCRIPTION:https://zoom.us/j/5\r\nEND:VALARM\r\nEND:VEVENT\r\n");
        Equal(Text(folded), "Plan, build; ship and \\ rest 01-06 14:00-14:30", "folded and escaped, alarm left out");
        Check(folded[0].Link == null, "an alarm's link isn't the event's");
        Equal(IcsCalendar.Unescape(@"a\nb\Nc\,d\\n"), "a\nb\nc,d\\n", "escapes");
        // Folded in the middle of é (C3 A9)
        byte[] split = [.. "BEGIN:VCALENDAR\nBEGIN:VEVENT\nDTSTART:20260106T140000Z\nSUMMARY:Caf"u8, 0xC3, (byte)'\n', (byte)' ', 0xA9, .. "\nEND:VEVENT\nEND:VCALENDAR"u8];
        Equal(IcsCalendar.Read(split, Now, Now.AddDays(1))!.Between(Now, Now.AddDays(1), York)[0].Title, "Café", "a letter folded in half");
        Check(IcsCalendar.Read([0xEF, 0xBB, 0xBF, .. File()], Now, Now) != null, "a byte order mark");

        Equal(Read(Now, 48, Event("DTSTART:20260106T140000Z", "X-ALT-DESC;FMTTYPE=text/html:<a href=\"https://zoom.us/j/5\">Join</a>", "DESCRIPTION:\\n"))[0].Link?.Url, "https://zoom.us/j/5", "a link that's only in the HTML notes");

        // Who's coming
        var people = Read(Now, 48, "X-WR-CALNAME:Maya's work\r\n", Event("UID:1", "SUMMARY:Review", "DTSTART:20260106T140000Z", "DURATION:PT1H", "ATTENDEE;CN=\"Lee; Ann\";PARTSTAT=ACCEPTED:mailto:ann@example.com",
            "ATTENDEE;PARTSTAT=DECLINED:mailto:bo@example.com", "ATTENDEE;PARTSTAT=TENTATIVE:MAILTO:Maya@Example.com", "ATTENDEE;CUTYPE=ROOM;PARTSTAT=ACCEPTED:mailto:room@example.com", "LOCATION:https://meet.google.com/abc-defg-hij"));
        Check(people is [{ People: 3, Link.Service: "Meet" }], "people without the room");
        string[] declined = ["UID:1", "SUMMARY:No", "DTSTART:20260106T140000Z", "DURATION:PT1H", "ATTENDEE;PARTSTAT=DECLINED:mailto:maya@example.com"];
        Equal(Two(Event(declined)), "", "declined by you");
        Equal(IcsCalendar.Read(File("X-WR-CALNAME:kenji@example.com\r\n", Event([.. declined[..4], "ATTENDEE;PARTSTAT=DECLINED:mailto:kenji@example.com"])), Now, Now.AddDays(2))!.Between(Now, Now.AddDays(2), York).Count, 0, "declined by the one the calendar is named after");
        Equal(Two(Event("UID:1", "SUMMARY:Off", "STATUS:CANCELLED", "DTSTART:20260106T140000Z", "DURATION:PT1H")), "", "cancelled");
        Equal(Two(Event("UID:1", "SEQUENCE:1", "SUMMARY:Old", "DTSTART:20260106T140000Z", "DURATION:PT1H"), Event("UID:1", "SEQUENCE:2", "SUMMARY:New", "DTSTART:20260106T150000Z", "DURATION:PT1H")), "New 01-06 15:00-16:00", "only the newest version");
        Equal(IcsCalendar.Read(File("X-WR-CALNAME:Work\\, etc\r\n"), Now, Now)!.Name, "Work, etc", "the calendar's name");
    }

    private void Repeats()
    {
        const string daily = "RRULE:FREQ=DAILY";
        string[] standup = ["UID:s", "SUMMARY:Standup", "DTSTART;TZID=America/New_York:20250106T090000", "DTEND;TZID=America/New_York:20250106T091500", daily];
        Equal(Two(Event(standup)), "Standup 01-06 14:00-14:15, Standup 01-07 14:00-14:15", "a year of standups");
        Equal(Two(Event([.. standup, "EXDATE;TZID=America/New_York:20260106T090000,20260110T090000"])), "Standup 01-07 14:00-14:15", "left out");
        Equal(Two(Event([.. standup, "EXDATE:20260106T140000Z"])), "Standup 01-07 14:00-14:15", "left out, said in UTC");
        Equal(Two(Event([.. standup, "EXDATE;VALUE=DATE:20260107"])), "Standup 01-06 14:00-14:15", "left out by day");
        string[] moved = ["UID:s", "RECURRENCE-ID;TZID=America/New_York:20260106T090000", "SUMMARY:Standup, late", "DTSTART;TZID=America/New_York:20260106T110000", "DURATION:PT15M"];
        Equal(Two(Event(standup), Event(moved)), "Standup, late 01-06 16:00-16:15, Standup 01-07 14:00-14:15", "one moved");
        Equal(Two(Event(moved), Event(standup)), "Standup, late 01-06 16:00-16:15, Standup 01-07 14:00-14:15", "one moved, written first");
        Equal(Two(Event(standup), Event("UID:s", "RECURRENCE-ID:20260106T140000Z", "SUMMARY:Away", "DTSTART:20260301T140000Z", "DURATION:PT15M")), "Standup 01-07 14:00-14:15", "one moved far away leaves its place free");
        Equal(Two(Event(standup), Event("UID:s", "RECURRENCE-ID:20260301T140000Z", "SUMMARY:Early", "DTSTART:20260107T200000Z", "DURATION:PT15M")), "Standup 01-06 14:00-14:15, Standup 01-07 14:00-14:15, Early 01-07 20:00-20:15", "one moved here from far away");
        Equal(Two(Event(standup), Event([.. moved, "STATUS:CANCELLED"])), "Standup 01-07 14:00-14:15", "one cancelled");
        Equal(Two(Event(standup), Event([.. moved, "ATTENDEE;PARTSTAT=DECLINED:mailto:maya@example.com"])), "Standup 01-07 14:00-14:15", "one declined");
        Equal(Two(Event([.. standup, "STATUS:CANCELLED"]), Event(moved)), "", "the whole series cancelled");
        Equal(Two(Event([.. standup[..4], "RRULE:FREQ=DAILY;UNTIL=20260106T140000Z"])), "Standup 01-06 14:00-14:15", "until, in UTC");
        Equal(Two(Event([.. standup[..4], "RRULE:FREQ=DAILY;UNTIL=20260106"])), "Standup 01-06 14:00-14:15", "until, a day");
        Equal(Two(Event([.. standup[..4], "RRULE:FREQ=DAILY;UNTIL=20251201T000000Z"])), "", "long over");
        Equal(Two(Event([.. standup[..4], "RRULE:FREQ=DAILY;COUNT=366"])), "Standup 01-06 14:00-14:15", "the last of 366");
        Equal(Two(Event("UID:r", "SUMMARY:Extra", "DTSTART:20250101T090000Z", "DURATION:PT1H", "RDATE:20260106T150000Z,20270101T090000Z", "RDATE;VALUE=PERIOD:20260107T150000Z/PT2H,20260107T200000Z/20260107T203000Z")),
            "Extra 01-06 15:00-16:00, Extra 01-07 15:00-17:00, Extra 01-07 20:00-20:30", "extra dates");
        var days = Read(Now, 48, Event("UID:h", "SUMMARY:Rota", "DTSTART;VALUE=DATE:20250107", "RRULE:FREQ=WEEKLY", "EXDATE;VALUE=DATE:20260113"));
        Check(days is [{ AllDay: true }] && days[0].Start == new DateTime(2026, 1, 6, 5, 0, 0), "an all-day event every week");

        // Nine in New York stays nine there when the clocks change on 8 March 2026.
        var march = new DateTime(2026, 3, 7, 0, 0, 0, DateTimeKind.Utc);
        Equal(Text(Read(march, 72, Event(standup))), "Standup 03-07 14:00-14:15, Standup 03-08 13:00-13:15, Standup 03-09 13:00-13:15", "across a clock change");
        Equal(Text(Read(march, 72, Event("UID:n", "SUMMARY:Night", "DTSTART;TZID=America/New_York:20260301T023000", "DURATION:PT1H", daily))), "Night 03-07 07:30-08:30, Night 03-08 07:30-08:30, Night 03-09 06:30-07:30", "an hour that's skipped");

        var c = IcsCalendar.Read(File(Event([.. standup[..4], "RRULE:FREQ=HOURLY"])), Now.AddDays(-1), Now.AddDays(3))!;
        Check(c.Unreadable == 1 && c.Between(Now, Now.AddDays(2), York).Count == 0, "a rule that can't be read is counted");
    }

    private void Zones()
    {
        const string body = "DTSTART;TZID={0}:20260706T090000";
        var july = new DateTime(2026, 7, 6, 0, 0, 0, DateTimeKind.Utc);
        string At(string id, string zone = "") => Text(Read(july, 48, zone, Event("UID:1", "SUMMARY:X", string.Format(CultureInfo.InvariantCulture, body, id), "DURATION:PT1H")));
        Equal(At("Eastern Standard Time"), "X 07-06 13:00-14:00", "a Windows zone name");
        Equal(At("W. Europe Standard Time"), "X 07-06 07:00-08:00", "another one");
        Equal(At("\"Europe/Berlin\""), "X 07-06 07:00-08:00", "a name in quotes");
        Equal(At("/example.org/20260101_1/America/Argentina/Buenos_Aires"), "X 07-06 12:00-13:00", "a name with something in front");
        Equal(At("No Such Zone"), "X 07-06 13:00-14:00", "an unknown zone is taken as yours");

        // The way Outlook writes a zone of its own, with rules from 1601.
        const string custom = "BEGIN:VTIMEZONE\r\nTZID:Customized Time Zone\r\nBEGIN:STANDARD\r\nDTSTART:16010101T030000\r\nTZOFFSETFROM:+0200\r\nTZOFFSETTO:+0100\r\nRRULE:FREQ=YEARLY;INTERVAL=1;BYDAY=-1SU;BYMONTH=10\r\nEND:STANDARD\r\n"
            + "BEGIN:DAYLIGHT\r\nDTSTART:16010101T020000\r\nTZOFFSETFROM:+0100\r\nTZOFFSETTO:+0200\r\nRRULE:FREQ=YEARLY;INTERVAL=1;BYDAY=-1SU;BYMONTH=3\r\nEND:DAYLIGHT\r\nEND:VTIMEZONE\r\n";
        Equal(At("Customized Time Zone", custom), "X 07-06 07:00-08:00", "a zone written in the file, summer");
        Equal(Two(custom, Event("UID:1", "SUMMARY:X", "DTSTART;TZID=Customized Time Zone:20260106T150000", "DURATION:PT1H")), "X 01-06 14:00-15:00", "a zone written in the file, winter");
        Equal(Two(Event("UID:1", "SUMMARY:X", "DTSTART;TZID=Customized Time Zone:20260106T150000", "DURATION:PT1H"), custom), "X 01-06 14:00-15:00", "a zone written after the event");

        // The same zone from this computer and from a file agree on every hour of a year, both ways.
        var written = new IcsZone();
        foreach (var (start, before, after, rule) in new[] { ("16010101T030000", "+0200", "+0100", "FREQ=YEARLY;BYDAY=-1SU;BYMONTH=10"), ("16010101T020000", "+0100", "+0200", "FREQ=YEARLY;BYDAY=-1SU;BYMONTH=3") })
        {
            var change = new IcsZone.Change();
            change.Field("DTSTART", start); change.Field("TZOFFSETFROM", before); change.Field("TZOFFSETTO", after); change.Field("RRULE", rule);
            written.Changes.Add(change);
        }
        var known = new IcsZone { System = Berlin };
        var hours = Enumerable.Range(0, 8760).Select(h => new DateTime(2026, 1, 1).AddMinutes(h * 60 + 30)).ToList();
        Equal(hours.FirstOrDefault(h => written.ToUtc(h) != known.ToUtc(h)), default, "zones agree on local times");
        Equal(hours.FirstOrDefault(h => written.FromUtc(h) != known.FromUtc(h)), default, "zones agree on UTC");
        Equal(new DateTime(2026, 7, 1).AddHours(5), DayClock.ToUtc(new DateTime(2026, 7, 1, 1, 0, 0), York), "summer in New York");
    }

    private void Odd()
    {
        byte[] Bytes(string s) => Encoding.UTF8.GetBytes(s);
        foreach (var bad in new[] { "", "<html>BEGIN:VCALENDAR</html>", "{}", "\r\n\r\n", "BEGIN:VCARD\r\nEND:VCARD" }) Equal(IcsCalendar.Read(Bytes(bad), Now, Now), null, "not a calendar");
        // An event cut off in the middle, a stray END, no colon, no start, an end before its start.
        Equal(Two("BEGIN:VEVENT\r\nSUMMARY:Cut off\r\nDTSTART:20260106T130000Z\r\n", Event("SUMMARY:Whole", "DTSTART:20260106T140000Z", "DTEND:20260106T130000Z"), "END:VALARM\r\nnonsense\r\n;:\r\n", Event("SUMMARY:No start"), Event("SUMMARY:Bad start", "DTSTART:soon")), "Whole 01-06 14:00-14:00", "a broken file");
        // The first and last years there are, which some programs write for "always".
        string[] call = ["UID:1", "SUMMARY:Call", "DTSTART;TZID=Europe/Berlin:20260101T150000", "DURATION:PT1H"];
        Equal(Two(Event([.. call, "RRULE:FREQ=DAILY;UNTIL=99991231T235959Z"])), "Call 01-06 14:00-15:00, Call 01-07 14:00-15:00", "repeats until the year 9999");
        Equal(Two(Event([.. call, "RRULE:FREQ=DAILY;COUNT=6", "EXDATE;TZID=Europe/Berlin:00010101T000000", "RDATE;TZID=Europe/Berlin:00010101T000000"])), "Call 01-06 14:00-15:00", "a date in the year 1");
        foreach (var end in new[] { "DTEND:99991231T000000Z", "DTEND;TZID=Asia/Tokyo:99991231T000000", "DTEND;TZID=Europe/Berlin:99991231T000000" })
            foreach (var rule in new[] { "RRULE:FREQ=YEARLY", "RRULE:FREQ=YEARLY;UNTIL=99991231", "RDATE:20260107T140000Z" })
                Check(Read(Now, 48, Event([.. call[..3], end, rule])).Count > 0, $"no end: {end} {rule}");
        Equal(Two("BEGIN:VTIMEZONE\r\nTZID:Mine\r\nBEGIN:STANDARD\r\nDTSTART:00010101T000000\r\nTZOFFSETFROM:+0200\r\nTZOFFSETTO:+0100\r\nRRULE:FREQ=YEARLY;UNTIL=00010101\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\n",
            Event("SUMMARY:X", "DTSTART;TZID=Mine:20260106T150000", "DURATION:PT1H"), Event("DTSTART;TZID=Mine:00010101T000000")), "X 01-06 14:00-15:00", "a zone since the year 1");

        var many = new StringBuilder("BEGIN:VCALENDAR\r\n");
        for (var i = 0; i < 30_000; i++) many.Append("BEGIN:VEVENT\r\nUID:").Append(i).Append("\r\nSUMMARY:Old\r\nDTSTART:20150101T090000Z\r\nDTEND:20150101T100000Z\r\nDESCRIPTION:https://zoom.us/j/1\r\nEND:VEVENT\r\n");
        for (var i = 0; i < 3000; i++) many.Append("BEGIN:VEVENT\r\nUID:r").Append(i).Append("\r\nSUMMARY:Daily\r\nDTSTART;TZID=America/New_York:19900101T090000\r\nDURATION:PT1H\r\nRRULE:FREQ=DAILY;COUNT=900000\r\nEND:VEVENT\r\n");
        many.Append("BEGIN:VEVENT\r\nATTACH:").Append('A', 3_000_000).Append("\r\nEND:VEVENT\r\nEND:VCALENDAR");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var big = IcsCalendar.Read(Bytes(many.ToString()), Now, Now.AddDays(2))!;
        Check(big.Between(Now, Now.AddDays(2), York).Count > 0 && watch.Elapsed.TotalSeconds < 15, $"a huge calendar took {watch.Elapsed.TotalSeconds:0.0} s");
        // Without a connection the same calendar is used for a day, and asked every minute.
        var offline = IcsCalendar.Read(File([.. Enumerable.Range(0, 40).Select(i => Event($"UID:{i}", $"DTSTART;TZID=/x/{i}/Europe/Berlin:20260106T150000", "DURATION:PT1H"))]), Now, Now.AddDays(2))!;
        for (var i = 0; i < 1500; i++) offline.Between(Now, Now.AddDays(2), York);
        Check(offline.Unreadable == 0 && offline.Between(Now, Now.AddDays(2), York).All(e => e.Start == new DateTime(2026, 1, 6, 14, 0, 0)), "asking again and again doesn't use up the limit for zones");
        Equal(offline.Between(Now, Now.AddDays(2), TimeZoneInfo.Utc).Count, 40, "nor does going to another zone");
        Hostile();
    }

    /// <summary>Files made to keep a PC busy for hours. An invitation from anyone can end up in a calendar.</summary>
    private void Hostile()
    {
        void Quick(string what, bool unread, params string[] parts)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var c = IcsCalendar.Read(File(parts), Now.AddDays(-1), Now.AddDays(3))!;
            c.Between(Now, Now.AddDays(2), York);
            Check(watch.Elapsed.TotalSeconds < 15, $"{what} took {watch.Elapsed.TotalSeconds:0.0} s");
            Equal(c.Unreadable, unread ? 1 : 0, $"{what}, and says so");
        }
        string Many(int count, Func<int, string[]> make) => string.Concat(Enumerable.Range(0, count).Select(i => Event(make(i))));
        var days = string.Join(",", Enumerable.Repeat("MO,TU,WE,TH,FR", 4000));
        Quick("the same days over and over", false, Many(50, i => [$"UID:{i}", "DTSTART:19260101T140000Z", $"RRULE:FREQ=WEEKLY;COUNT=900000;BYDAY={days}"]));
        var all = string.Join(",", Enumerable.Range(1, 53).SelectMany(n => new[] { "MO", "TU", "WE", "TH", "FR", "SA", "SU" }.SelectMany(d => new[] { $"{n}{d}", $"-{n}{d}" })));
        Quick("every day of the year by name", true, Many(5000, i => [$"UID:{i}", "DTSTART:16010101T140000Z", $"RRULE:FREQ=YEARLY;COUNT=900000;BYDAY={all}"]));
        Quick("one event changed again and again", true, Many(8000, _ => ["UID:x", "DTSTART:20260101T140000Z", "RRULE:FREQ=DAILY"]), Many(8000, _ => ["UID:x", "RECURRENCE-ID:20260106T140000Z", "DTSTART:20260107T140000Z"]));
        const string change = "BEGIN:STANDARD\r\nDTSTART:16010101T000000\r\nTZOFFSETFROM:+0100\r\nTZOFFSETTO:+0200\r\nRRULE:FREQ=DAILY\r\nEND:STANDARD\r\n";
        Quick("zones that change every day", true, string.Concat(Enumerable.Range(0, 100).Select(z => $"BEGIN:VTIMEZONE\r\nTZID:z{z}\r\n{string.Concat(Enumerable.Repeat(change, 200))}END:VTIMEZONE\r\n")),
            Many(100, z => [$"UID:{z}", $"DTSTART;TZID=z{z}:20260106T140000", "RRULE:FREQ=DAILY", $"EXDATE;TZID=z{z}:{string.Join(",", Enumerable.Range(1700, 3000).Select(y => $"{y}0101T000000"))}"]));
    }

    // ---- Call links

    private void Links()
    {
        static string? Link(string s) => MeetingLink.Check(s) is { } l ? $"{l.Service} {l.Url}" : null;
        foreach (var (url, service) in new[]
        {
            ("https://us02web.zoom.us/j/8412345678?pwd=abc", "Zoom"), ("https://zoom.us/my/someone", "Zoom"), ("https://meet.google.com/abc-defg-hij", "Meet"),
            ("https://teams.microsoft.com/l/meetup-join/19%3ameeting_x%40thread.v2/0?context=%7b%7d", "Teams"), ("https://teams.microsoft.com/meet/2345?p=x", "Teams"),
            ("https://teams.live.com/meet/9345", "Teams"), ("https://acme.webex.com/meet/someone", "Webex"), ("https://acme.webex.com/acme/j.php?MTID=m1", "Webex"),
            ("https://app.slack.com/huddle/T01/C01", "Slack huddle"), ("https://facetime.apple.com/join#v=1&p=abc", "FaceTime"),
        }) Equal(Link(url), $"{service} {url}", "call link");
        Equal(Link("http://zoom.us/j/1"), "Zoom https://zoom.us/j/1", "http link should open as https");
        foreach (var bad in new[]
        {
            "https://zoom.us.evil.com/j/1", "https://evil.com/zoom.us/j/1", "https://zoom.us@evil.com/j/1", "https://evilzoom.us/j/1", "https://zoom.us/u/abc", "https://support.zoom.us/hc/en-us", "https://meet.google.com/",
            "https://meet.google.com/tel/abc", "https://teams.microsoft.com/meetingOptions/?x=1", "zoommtg://zoom.us/join?confno=1", "file:///etc/passwd", "https://zoom.us:8443/j/1", "https://user:pw@zoom.us/j/1",
            "https://help.webex.com/join/x", "https://www.google.com/url?q=https://evil.com/j/1", "https://facetime.apple.com/", "", "zoom",
        }) Equal(Link(bad), null, $"link {bad} should be refused");
        Equal(Link("https://nam02.safelinks.protection.outlook.com/?url=https%3A%2F%2Fteams.microsoft.com%2Fmeet%2F123&data=x"), "Teams https://teams.microsoft.com/meet/123", "Outlook redirect");
        Equal(Link("https://www.google.com/url?q=https://zoom.us/j/5&sa=D"), "Zoom https://zoom.us/j/5", "Google redirect");
        const string notes = "Agenda: https://docs.google.com/document/d/1\n<a href=\"https://zoom.us/j/99?pwd=a&amp;x=1\">Join</a>\nFind your local number: https://zoom.us/u/abc";
        Equal(MeetingLink.Find([], "Room 4", notes)?.Url, "https://zoom.us/j/99?pwd=a&x=1", "link in HTML notes");
        Equal(MeetingLink.Find(["https://example.com"], "zoom.us/j/7", notes)?.Url, "https://zoom.us/j/7", "location comes before notes");
        Equal(MeetingLink.Find([], null, "Microsoft Teams\nJoin: <https://teams.microsoft.com/l/meetup-join/abc>")?.Service, "Teams", "link in angle brackets");
        Equal(MeetingLink.First("Dial in (https://zoom.us/j/12).")?.Url, "https://zoom.us/j/12", "link in brackets");
        Equal(MeetingLink.First("https://evil.com/?next=https://zoom.us/j/1 and a@zoom.us/j/1")?.Url, null, "link inside another");
        Equal(MeetingLink.First(string.Concat(Enumerable.Repeat("a.", 30_000))), null, "a long text of dots");
    }

    // ---- The next meeting

    private static readonly DateTime T0 = DateTime.UnixEpoch.AddSeconds(1_800_000_000);
    private static DateTime After(double minutes) => T0.AddMinutes(minutes);
    private static Meeting M(string id, double start, double end, int people = 0, MeetingLink? link = null) => new(id, id, After(start), After(end), people, link);

    private void Next()
    {
        List<Meeting> day = [M("a", -30, 30, 2), M("b", 20, 50, 2), M("c", 60, 90)];
        var utc = TimeZoneInfo.Utc;
        string? Hero(double at) => NextMeetingStore.Pick(day, After(at), utc).Hero?.Id;
        Check(Hero(0) == "a" && Hero(14) == "a", "a running meeting should stay up");
        Check(Hero(15) == "b" && Hero(25) == "b" && Hero(49) == "b", "the next one should take over five minutes before");
        Check(Hero(50) == "c" && Hero(95) == null, "after a meeting ends");
        List<Meeting> onCall = [M("on call", -60, 420), M("call", 60, 90, 3), M("pill", 65, 70)];
        string? During(double at) => NextMeetingStore.Pick(onCall, After(at), utc).Hero?.Id;
        Check(During(0) == "call" && During(66) == "call" && During(100) == "on call", "a block of your own time hides the next call");
        Equal(NextMeetingStore.Pick(onCall, After(0), utc).After[0].Id, "on call", "the block that's on should still be listed");
        Equal(NextMeetingStore.Pick([M("on call", -60, 420), M("far", 5000, 5030, 3)], After(0), utc).Hero?.Id, "on call", "a call on another day replaces what's on now");
        Equal(NextMeetingStore.Pick(day, After(0), utc).After.Select(m => m.Id), ["b", "c"], "what follows");
        var british = (CultureInfo)CultureInfo.GetCultureInfo("en-GB").Clone();
        british.DateTimeFormat.ShortTimePattern = "HH:mm";
        (string, string) Count(Meeting m, double at) => NextMeetingStore.Countdown(m, After(at), utc, british);
        Equal(Count(day[1], 15), ("5", "minutes"), "countdown");
        Equal(Count(day[1], 15.5), ("5", "minutes"), "countdown rounds up");
        Equal(Count(day[1], 19.2), ("1", "minute"), "one minute");
        Equal(Count(day[0], 0), ("30", "min left"), "time left in a running meeting");
        Equal(Count(M("x", 200, 230), 0), ("3h 20m", "to go"), "hours");
        Equal(Count(M("x", 1500, 1530), 0), ("09:00", "tomorrow"), "tomorrow");
        Equal(Count(M("x", 2700, 2730), 0), ("05:00", "Sunday"), "the day after");

        var zoom = MeetingLink.Check("https://zoom.us/j/1");
        var twice = NextMeetingStore.Tidy([M("x", 5, 6), new("x2", "x", After(5), After(6), 3, zoom)], false);
        Check(twice.Count == 1 && twice[0].Link == zoom && twice[0].People == 3, "one meeting on two calendars");
        Equal(NextMeetingStore.Tidy([M("solo", 1, 2), M("pair", 1, 2, 2), M("call", 1, 2, 0, zoom)], true).Select(m => m.Id), ["call", "pair"], "only meetings");
        var probe = new NextMeetingStore(true);
        Check(!probe.NeedsYou(day[2], After(54)) && probe.NeedsYou(day[2], After(55)) && probe.NeedsYou(day[2], After(64)) && !probe.NeedsYou(day[2], After(66)), "alert window");
        Check(probe.Glance(DateTime.UtcNow) is { Value: "12", Unit: "min", Caption: "Design review" }, "sample meeting");
        Equal(probe.Join(probe.Meetings[0]), null, "a sample opens nothing");
        Equal(NextMeetingStore.ToMeeting(new("u", "Trip", After(0), After(3000), false, 0, null)), null, "a trip isn't a meeting");
        Equal(NextMeetingStore.ToMeeting(new("u", "Holiday", After(0), After(60), true, 0, null)), null, "an all-day event isn't a meeting");
        Equal(NextMeetingStore.ToMeeting(new("u", "", After(0), After(60), false, 0, null))?.Title, "Untitled event", "no title");

        // Pasted addresses
        const string google = "https://calendar.google.com/calendar/ical/maya%40example.com/private-0123456789abcdef/basic.ics";
        Equal(NextMeetingStore.Check($"  {google}\n"), (google, null), "Google's secret address");
        Equal(NextMeetingStore.Check("webcal://p01-caldav.icloud.com/published/2/abc"), ("https://p01-caldav.icloud.com/published/2/abc", null), "iCloud's address");
        foreach (var bad in new[] { "", "hello", "http://example.com/a.ics", "https://user:pw@example.com/a.ics", "https://localhost/a.ics", "https://calendar.google.com/calendar/u/0/r", "https://calendar.google.com/calendar/embed?src=x", "https://outlook.live.com/owa/calendar/a/b/calendar.html", "file:///a.ics", "https://example.com/a b.ics" })
            Check(NextMeetingStore.Check(bad) is { Address: null, Problem.Length: > 0 }, $"address \"{bad}\" should be refused");
        Equal((NextMeetingStore.ServiceOf(google), NextMeetingStore.ServiceOf("https://outlook.office365.com/owa/calendar/x/y/calendar.ics"), NextMeetingStore.ServiceOf("https://cal.example.org/x.ics")), ("Google Calendar", "Outlook", "cal.example.org"), "service names");
        Equal(NextMeetingStore.OwnersIn(google), ["maya@example.com"], "whose calendar it is");
        Check(!new NextMeetingStore.Calendar(google, "Work", "Google Calendar", NextMeetingStore.Trouble.None, null, 0).ToString().Contains("private"), "an address in a log");
    }
}
