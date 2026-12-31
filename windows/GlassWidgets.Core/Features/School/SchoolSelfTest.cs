using System.Globalization;
using System.Text;
using static GlassWidgets.Features.School.SchoolPages;

namespace GlassWidgets.Features.School;

/// <summary>Checks the Home Access reader, the rules and the wording against made-up pages.</summary>
public sealed class SchoolSelfTest : SelfTest
{
    public override async Task Run()
    {
        Addresses();
        Html();
        HomeAccessPages();
        Marks();
        Merging();
        Lists();
        Days();
        Boards();
        Renewals();
        await Readers();
    }

    // ---- Addresses and redirects

    private void Addresses()
    {
        foreach (var (typed, want) in new[]
        {
            ("https://hac.example.org/HomeAccess/Account/LogOn?ReturnUrl=%2fHomeAccess%2f", "https://hac.example.org/HomeAccess"),
            ("hac.example.org", "https://hac.example.org/HomeAccess"),
            ("  http://HAC.Example.org/homeaccess/Classes/Classwork ", "https://hac.example.org/homeaccess"),
            ("https://hac.example.org/HomeAccess/Content/Student/Assignments.aspx", "https://hac.example.org/HomeAccess"),
            ("https://hac.example.org:8443/HomeAccess/", "https://hac.example.org:8443/HomeAccess"),
            ("http://hac.example.org:80/", "https://hac.example.org/HomeAccess"),
            ("https://esp.example.org/district7/HomeAccess/Home/WeekView", "https://esp.example.org/district7/HomeAccess"),
            ("https://hac.example.org/HAC2/Account/LogOn", "https://hac.example.org/HAC2"),
        }) Equal(HomeAccess.Base(typed), want, "address " + typed);
        foreach (var bad in new[] { "", "not a site", "localhost", "ftp://hac.example.org", "https://user:pw@hac.example.org/HomeAccess", "file:///etc/hosts", "https://10.0.0.1/", "https://exa_mple", "javascript:alert(1)",
            "https://hac.example.org/a%20b/HomeAccess", @"\\server\share", "https://[::1]/HomeAccess", "http://" })
            Check(HomeAccess.Base(bad) == null, $"address {bad} should be refused");
        var from = new Uri("https://hac.example.org/HomeAccess");
        string? To(string s, Uri? origin = null) => SchoolSite.Allowed(new Uri(s), origin ?? from)?.AbsoluteUri;
        Equal(To("https://hac.example.org/HomeAccess/Account/LogOn"), "https://hac.example.org/HomeAccess/Account/LogOn", "same host");
        Equal(To("http://hac.example.org/a?b=c"), "https://hac.example.org/a?b=c", "http is raised to https");
        Equal(To("http://hac.example.org/a", new Uri("https://hac.example.org:8443/x")), "https://hac.example.org:8443/a", "at the site's own port");
        foreach (var bad in new[] { "https://evil.example.org/", "https://hac.example.org.evil.com/", "https://hac.example.org:8443/a", "http://hac.example.org:8080/a", "https://u:p@hac.example.org/", "https://accounts.google.com/ServiceLogin", "file:///x" })
            Check(To(bad) == null, "redirect to " + bad);
        Check(HomeAccess.IsSignIn("/HomeAccess/Account/LogOn"), "LogOn path");
        Check(!HomeAccess.IsSignIn("/HomeAccess/Content/Student/Assignments.aspx"), "Assignments path");
        Check(!HomeAccess.IsSignIn("/HomeAccess/Error/HttpError"), "Error path");
    }

    private void Html()
    {
        var t = SchoolHtml.Parse("<div title='a > b'>One &amp; <b>two</b><script>if (a<b) '<td>'</script><!-- <p>no</p> --> 3 &lt; 4&nbsp;&#39;x&#x27; &bogus;<br>end");
        Equal(t.VisibleText, "One & two 3 < 4 'x' &bogus; end", "text");
        Equal(t.First(n => n.Tag == "div")?["title"], "a > b", "attribute with >");
        Equal(SchoolHtml.Parse("a <p style='Display : NONE'>b</p><p hidden>c</p>d").VisibleText, "a d", "hidden words");
        // Cells and rows that are never closed, and a table inside a cell.
        var rows = SchoolHtml.Parse("<table id=a><tr><td>1<td>2<table><tr><td>in</table><tr><td>3</table>after").First(n => n.Id == "a")!.All(n => n.Tag == "tr", "tr", "table").ToList();
        Equal(rows.Count, 2, "unclosed rows");
        Equal(rows[0].Inside.Count(n => n.Tag == "td"), 2, "unclosed cells");
        // Broken and hostile input ends quietly.
        foreach (var s in new[] { "<", "<a", "<a href=", "<a href='", "</", "<!--", "<script>", "&", "&#99999999;", "&#xD800;", "&#x;", "<td></table></tr>", string.Concat(Enumerable.Repeat("<div>", 60_000)), string.Concat(Enumerable.Repeat("<table><tr><td>", 20_000)) })
            _ = SchoolHtml.Parse(s).VisibleText;
        _ = SchoolHtml.Parse([0xFF, 0x3C, 0xC3, 0x28, 0x3E, 0x00]).VisibleText;
        Check(true, "hostile input");
    }

    // ---- Home Access

    private static HomeAccess.Page Read(string html) => HomeAccess.Parse(Encoding.UTF8.GetBytes(html));

    private void HomeAccessPages()
    {
        var page = Read(Classwork);
        Check(page is { Kind: HomeAccess.PageKind.Classes, Complete: true }, "all of the page is understood");
        var courses = page.Courses;
        Equal(courses.Select(c => c.Name), ["AP Biology", "Algebra II Honors", "Spanish III"], "classes");
        Equal(courses.Select(c => c.Average), ["88.4", "93", null], "averages");
        if (courses.Count != 3) return;
        IReadOnlyList<SchoolItem> bio = courses[0].Items, algebra = courses[1].Items;
        Equal(bio.Select(i => i.Title), ["Reading & Notes Ch. 7", "Osmosis Worksheet", "Field Trip Form", "Chapter 4 Quiz"], "titles");
        Equal(bio.Select(i => i.State), [SchoolState.Open, SchoolState.Missing, SchoolState.Done, SchoolState.Done], "states");
        Equal(bio[0].Due, Date(2026, 10, 1), "due date");
        Equal(algebra.Select(i => i.Title), ["Homework 6", "Bell Ringer", "Homework 5", "Homework 4", "Portfolio"], "other column order: titles");
        Equal(algebra.Select(i => i.State), [SchoolState.Open, SchoolState.Incomplete, SchoolState.Missing, SchoolState.Done, SchoolState.Open], "other column order: states");
        Equal(algebra.Select(i => i.Due), [Date(2026, 10, 2), Date(2026, 9, 29), Date(2026, 9, 28), Date(2026, 9, 25), null], "other column order: dates");
        Equal(Read(LogOn).Kind, HomeAccess.PageKind.SignedOut, "sign-in page");
        Equal(Read("<html><body><h1>Error</h1>An error occurred.</body></html>").Kind, HomeAccess.PageKind.Unknown, "error page");
        Equal(Read("").Kind, HomeAccess.PageKind.Unknown, "empty reply");
        Equal(Read("<select name='ctl00$plnMain$ddlMarkingPeriods'><option value='10/12/2026|12/18/2026'>Q2</option></select>").Kind, HomeAccess.PageKind.Choose, "term question");
        Equal(Read("<select name='ctl00$plnMain$ddlReportCardRuns'></select><p>Your access to classwork has been disabled.</p>").Kind, HomeAccess.PageKind.Empty, "a page without classes isn't 'nothing due'");
        Equal(Read("<select name='ctl00$plnMain$ddlReportCardRuns'></select><div class='NewBlock'><a class='sg-header-heading'>0520 - 3 Biology</a></div>").Kind, HomeAccess.PageKind.Unknown, "classes in a new wrapper must not pass for summer");
        bool? Whole(string html) => Read(html) is { Kind: HomeAccess.PageKind.Classes } p ? p.Complete : null;
        Equal(Whole(Classwork.Replace("<td>10/01/2026</td>", "<td>1 October 2026</td>")), false, "a date in another form is noticed");
        Equal(Whole(Classwork.Replace("<td>10/01/2026</td>", "<td>02/30/2026</td>")), false, "so is a day that doesn't exist");
        Equal(Whole(Classwork.Replace("<th>Score</th>", "<th>Zork</th>")), false, "one class that can't be read is noticed");
        Equal(Whole(Classwork.Replace("Osmosis Worksheet", string.Concat(Enumerable.Repeat("Very long name ", 60)))), true, "a very long name");
        Equal(Read(Classwork.Replace("<td>Score</td>", "<td>Zork</td>").Replace("<th>Score</th>", "<th>Zork</th>")).Kind, HomeAccess.PageKind.Unknown, "a renamed Score column must not pass for no work");
        Equal(Read(Classwork.Replace("1133H - 5    Algebra II Honors", "0520 - 4    AP Biology")).Courses.Select(c => c.Name), ["AP Biology", "AP Biology (2)", "Spanish III"], "two sections of one class");
        Equal(HomeAccess.CourseName("Homeroom"), "Homeroom", "name without a code");
        Equal(HomeAccess.Average("Classwork Average 87.05%"), "87.05", "average with words");
        foreach (var (shown, want) in new[] { ("89.95", "89.95"), ("99.95%", "99.95"), ("93.50", "93.5"), ("100.00", "100"), ("100", "100"), ("0", "0"), ("0.00", "0") }) Equal(HomeAccess.Average("Average " + shown), want, $"average {shown} stays as the school shows it");
        Equal(HomeAccess.Average("Average:"), null, "no average");
        Equal(new[] { 89.95, 69.99, 88.7, 85.5, 100, 0 }.Select(HomeAccess.Number), ["89.9", "69.9", "88.7", "85.5", "100", "0"], "never rounded up");
        Equal(new SchoolGrade("Art", "nan").Number, null, "a word is no number");
        Equal(HomeAccess.StudentMark("<div class='sg-banner' data-student-id='111'>"u8.ToArray()), SchoolText.Fingerprint("111"), "student number");
        Equal(HomeAccess.Average("Average B+"), "B+", "letter average");
        Equal(HomeAccess.Day("9/8/26 11:59 PM"), Date(2026, 9, 8), "short year");
        foreach (var bad in new[] { "", "soon", "13/1/2026", "9-8-2026", "9/8", "2/30/2026", "9/8/2026/1", "-9/8/2026" }) Check(HomeAccess.Day(bad) == null, "date " + bad);
        // Whatever Windows is set to.
        var before = CultureInfo.CurrentCulture;
        try
        {
            foreach (var name in new[] { "de-DE", "th-TH", "ar-SA", "tr-TR" })
            {
                CultureInfo.CurrentCulture = new CultureInfo(name);
                Equal(HomeAccess.Day("9/8/2026"), Date(2026, 9, 8), "an ordinary date in " + name);
                Equal(HomeAccess.Number(85.5), "85.5", "a number in " + name);
                Equal(HomeAccess.State("missing"), SchoolState.Missing, "a mark in " + name);
                Equal(new SchoolGrade("Math", "85.5").Number, 85.5, "an average in " + name);
                Equal(SchoolItem.Of("Quiz", "Algebra", Date(2026, 9, 8), SchoolSource.HomeAccess).Keys, [SchoolText.Fingerprint("h|Algebra|Quiz|2026-09-08")], "a fingerprint in " + name);
            }
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    private void Marks()
    {
        foreach (var (s, want) in new (string, SchoolState?)[]
        {
            ("", SchoolState.Open), ("-", SchoolState.Open), ("M", SchoolState.Missing), ("Missing", SchoolState.Missing), ("MSG", SchoolState.Missing), ("Z", SchoolState.Missing), ("z", SchoolState.Missing),
            ("Not Turned In", SchoolState.Missing), ("I", SchoolState.Incomplete), ("INC", SchoolState.Incomplete), ("X", SchoolState.Done), ("EX", SchoolState.Done), ("Exempt", SchoolState.Done), ("Excused", SchoolState.Done),
            ("95.00", SchoolState.Done), ("0", SchoolState.Done), ("9/10", SchoolState.Done), ("A", SchoolState.Done), ("Not Graded", SchoolState.Open), ("Pending", SchoolState.Open), ("M (0)", SchoolState.Missing),
            ("M 0", SchoolState.Missing), ("0 (M)", SchoolState.Missing), ("INC 50", SchoolState.Incomplete), ("M+", null), ("Late", SchoolState.Done), ("L 85", SchoolState.Done), ("B-", SchoolState.Done), ("N/A", SchoolState.Done), ("Zork", null),
        }) Equal(HomeAccess.State(s), want, $"mark '{s}'");
    }

    // ---- Rules

    private static SchoolItem Item(string title, string course, DateTime? due, SchoolState state = SchoolState.Open, SchoolSource source = SchoolSource.HomeAccess, bool time = false) => SchoolItem.Of(title, course, due, source, state, time);

    private void Merging()
    {
        DateTime d = Date(2026, 10, 1), next = Date(2026, 10, 2);
        bool Same((string, string) a, (string, string) b, int gap = 0) => SchoolPlan.Match(Item(a.Item1, a.Item2, d), Item(b.Item1, b.Item2, Date(2026, 10, 1 + gap), source: SchoolSource.Classroom)) != null;
        Check(Same(("Cell Lab Report", "AP Biology"), ("Cell lab report", "Bio P3 (Smith)")), "same title, similar class");
        Check(Same(("Gatsby Essay", "English III"), ("The Gatsby essay", "English 3 - Lee"), 1), "a day apart");
        Check(!Same(("Homework 5", "Algebra II"), ("Homework 6", "Algebra II")), "different numbers");
        Check(!Same(("Gatsby Essay", "English III"), ("Gatsby Essay", "English III"), 5), "far apart");
        Check(!Same(("Homework 5", "Algebra II"), ("Homework 5", "Physics")), "same generic title, different class");
        Check(!Same(("Unit 3 Test", "Physics"), ("Unit 3 Test", "World History")), "generic test, different class");
        Check(Same(("Osmosis diffusion poster", "0520 Smith"), ("Osmosis diffusion poster", "Period 3")), "telling title, unmatched class names");
        Check(!Same(("Notes", "Physics"), ("Warm up", "Physics")), "nothing shared");
        Check(!Same(("Unit 5 Test Review", "AP Biology"), ("Unit 5 Test", "AP Biology"), 1), "a review isn't the test");
        Check(!Same(("Unit 5 Test Review", "AP Biology"), ("Unit 5 Test", "AP Biology")), "even on the same day");
        Check(!Same(("Chapter 5 Reading", "English"), ("Chapter 5 Reading Quiz", "English")), "a reading isn't its quiz");
        Check(!Same(("Causes of World War I", "History"), ("Causes of World War II", "History")), "another war");
        Check(Same(("Cell respiration lab report", "Biology"), ("Respiration lab report", "Biology")), "nearly the same title");
        Check(Same(("Canción de otoño", "Español"), ("cancion de otono", "Espanol 2")), "with and without accents");
        // Neither is proper text, and .NET won't take accents off such text.
        Check(Same(("Poster \ufffe one", "Art"), ("Poster one", "Art")) && Same(("Poster one \ud83d", "Art"), ("Poster one", "Art")), "characters that aren't any");
        SchoolItem[] graded = [Item("Unit 5 Test Review", "AP Biology", d, SchoolState.Done), Item("Bell Ringer", "AP Biology", d, SchoolState.Done)];
        Equal(SchoolPlan.Merge(graded, [Item("Unit 5 Test", "AP Biology", next, source: SchoolSource.Classroom), Item("Bell Ringer", "AP Biology", next, source: SchoolSource.Classroom)]).Count(i => i.State == SchoolState.Open), 2, "graded work hides nothing else");
        // The exact copy wins, wherever it is in the list.
        Equal(SchoolPlan.Merge([Item("Warm Up", "Art", d)], [Item("Warm up", "Art", next, source: SchoolSource.Classroom), Item("Warm up", "Art", d, source: SchoolSource.Classroom)]).Select(i => i.Due), [d, next], "best match first");

        var merged = SchoolPlan.Merge([Item("Cell Lab Report", "AP Biology", d, SchoolState.Done), Item("Map quiz", "World History", d, SchoolState.Missing), Item("Essay 2", "English", d)],
            [Item("Cell lab report", "Biology", d, SchoolState.Open, SchoolSource.Classroom, true), Item("Map Quiz", "History", d, SchoolState.Open, SchoolSource.Classroom), Item("Poem", "English", d, SchoolState.Open, SchoolSource.Classroom),
                Item("Essay 2", "English", Date(2026, 10, 1, 23, 59), SchoolState.Open, SchoolSource.Classroom, true)]);
        Equal(merged.Select(i => i.Title), ["Cell Lab Report", "Map quiz", "Essay 2", "Poem"], "merged list");
        Equal(merged.Select(i => i.State), [SchoolState.Done, SchoolState.Missing, SchoolState.Open, SchoolState.Open], "the gradebook wins");
        Equal(merged[2].Due, Date(2026, 10, 1, 23, 59), "the time comes along");
        Check(merged[2].HasTime, "and that there is one");
        Equal(merged[0].Keys.Count, 2, "both fingerprints kept");
        Equal(Item("Quiz", "Algebra", d).Keys, Item("Quiz", "Algebra", Date(2026, 10, 1, 9)).Keys, "a fingerprint doesn't depend on the hour");
    }

    private void Lists()
    {
        SchoolItem[] all = [Item("Tomorrow", "B", Date(2026, 10, 1)), Item("Earlier today", "B", Date(2026, 9, 30, 8), time: true), Item("Ungraded", "B", Date(2026, 9, 20)),
            Item("Old missing", "B", Date(2026, 9, 10), SchoolState.Missing), Item("New missing", "B", Date(2026, 9, 28), SchoolState.Missing), Item("Done", "B", Date(2026, 10, 1), SchoolState.Done),
            Item("Next month", "B", Date(2026, 10, 20)), Item("Seventh day", "B", Date(2026, 10, 7, 23, 59), time: true), Item("Undated", "B", null), Item("Muted", "Gym", Date(2026, 10, 1))];
        var (missing, due) = SchoolPlan.List(all, None, new HashSet<string> { SchoolText.Fingerprint("Gym") }, 7, Now);
        Equal(missing.Select(i => i.Title), ["New missing", "Old missing"], "missing, newest first");
        Equal(due.Select(i => i.Title), ["Earlier today", "Tomorrow", "Seventh day"], "due, soonest first");
        Equal(SchoolPlan.List(all, all[0].Keys.ToHashSet(), None, 7, Now).Due.Select(i => i.Title), ["Earlier today", "Muted", "Seventh day"], "ticked off");
        SchoolItem essay = Item("Essay", "English", Date(2026, 9, 29)), marked = Item("Essay", "English", Date(2026, 9, 29), SchoolState.Missing);
        Equal(SchoolPlan.List([marked], essay.Ticks.ToHashSet(), None, 7, Now).Missing.Count, 1, "ticked off, then marked missing");
        Equal(SchoolPlan.List([marked], marked.Ticks.ToHashSet(), None, 7, Now).Missing.Count, 0, "missing and ticked off");
        Equal(SchoolPlan.Top(missing, due, 4).Select(i => i.Title), ["New missing", "Old missing", "Earlier today", "Tomorrow"], "top four");
        var many = Enumerable.Range(0, 6).Select(n => Item("M" + n, "B", Date(2026, 9, 1 + n), SchoolState.Missing)).ToList();
        Equal(SchoolPlan.Top(many, due, 4).Count(i => i.NeedsYou), 2, "missing work leaves room for what's due");
        Equal(SchoolPlan.Top(many, [], 4).Count, 4, "all missing");
        Equal(SchoolPlan.Top([], due, 4).Count, 3, "nothing missing");

        CultureInfo us = new("en-US"), german = new("de-DE");
        string When(SchoolItem i, CultureInfo? c = null) => SchoolText.Due(i, Now, culture: c ?? us);
        Equal(When(Item("a", "b", Date(2026, 9, 30, 23, 59), time: true)), "today", "11:59 PM is just today");
        Equal(When(Item("a", "b", Date(2026, 9, 30, 15), time: true)), "today 3 PM", "today with a time");
        Equal(When(Item("a", "b", Date(2026, 9, 30, 15), time: true), german), "today 15:00", "on a 24-hour clock");
        Equal(When(Item("a", "b", Date(2026, 10, 1))), "tomorrow", "tomorrow");
        Equal(When(Item("a", "b", Date(2026, 10, 2))), "Fri", "weekday");
        Equal(When(Item("a", "b", Date(2026, 10, 12))), "Oct 12", "date");
        Equal(When(Item("a", "b", Date(2026, 9, 1), SchoolState.Missing)), "missing", "missing");
        Equal(When(Item("a", "b", null)), "no date", "no date");
        Equal(SchoolText.Full(Item("Lab", "Biology", Date(2026, 10, 2, 15), time: true), culture: us), "Lab\nBiology\nDue Friday, October 2, 3 PM", "the whole of it");
        Equal(SchoolText.Full(Item("Lab", "", null)), "Lab", "only a title");
    }

    /// <summary>Days follow the PC's clock, also where the clocks change.</summary>
    private void Days()
    {
        var newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        // 11:30 PM on October 1 in New York is October 2 in UTC.
        var late = new DateTime(2026, 10, 2, 3, 30, 0, DateTimeKind.Utc);
        Equal(SchoolDay.Of(late, newYork), new DateOnly(2026, 10, 1), "a day here, not in UTC");
        var item = new SchoolItem { Title = "a", Course = "b", Due = late, HasTime = true };
        var us = new CultureInfo("en-US");
        Equal(SchoolText.Due(item, new DateTime(2026, 10, 1, 16, 0, 0, DateTimeKind.Utc), newYork, us), "today " + late.AddHours(-4).ToString("t", us), "late tonight");
        Equal(SchoolText.Due(item, new DateTime(2026, 10, 1, 3, 0, 0, DateTimeKind.Utc), newYork, us), "tomorrow", "an hour before midnight it's still tomorrow");
        Equal(SchoolDay.Start(new DateOnly(2026, 11, 2), newYork) - SchoolDay.Start(new DateOnly(2026, 11, 1), newYork), TimeSpan.FromHours(25), "the long day");
        // Like in Chile, where the clocks go forward at midnight and September 6, 2026 starts at one.
        TimeZoneInfo.TransitionTime Midnight(int month) => TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1), month, 1, DayOfWeek.Sunday);
        var chile = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(-4), "test", "test", "test summer",
            [TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new DateTime(2020, 1, 1), new DateTime(2030, 12, 31), TimeSpan.FromHours(1), Midnight(9), Midnight(4))]);
        var start = SchoolDay.Start(new DateOnly(2026, 9, 6), chile);
        Equal(SchoolDay.Of(start, chile), new DateOnly(2026, 9, 6), "a day without a midnight");
        Equal(SchoolDay.Of(start.AddTicks(-1), chile), new DateOnly(2026, 9, 5), "right after the day before");
        // Work due in the long week is still inside it on its last evening.
        var last = new SchoolItem { Title = "a", Course = "b", Due = SchoolDay.Start(new DateOnly(2026, 11, 5), newYork).AddHours(23), HasTime = true };
        Equal(SchoolPlan.List([last], None, None, 7, SchoolDay.Start(new DateOnly(2026, 10, 29), newYork), zone: newYork).Due.Count, 1, "seven days, whatever the clocks do");
    }

    // ---- What it says

    internal static readonly SchoolStatus[] Asked = [.. Enum.GetValues<SchoolStatus>()];

    private void Boards()
    {
        var data = new SchoolSnapshot { HomeItems = [Item("Lab", "Biology", Date(2026, 10, 1))], Grades = [new("Biology", "90"), new("Art", "A"), new("Math", "81")], HomeReadAt = Now.AddHours(-2) };
        // The same, read just now.
        static SchoolSnapshot Read(SchoolSnapshot d) => d with { HomeReadAt = Now.AddMinutes(-1) };
        SchoolBoard Board(SchoolStatus h, SchoolSnapshot? d = null) => new(h, SchoolStatus.Off, d ?? data, 7, None, Now);
        var nothing = new SchoolSnapshot();
        var shut = Board(SchoolStatus.SignedOut, nothing);
        Check(shut is { AllSignedOut: true, Notices.Count: 1, Certain: false }, "signed out with nothing to show");
        Check(shut.Glance(true) is { Caption: "signed out", Alert: true, Value: "" }, "signed-out glance lights up");
        // Signed out overnight: yesterday's list stays, with its age.
        var asleep = Board(SchoolStatus.SignedOut);
        Check(!asleep.AllSignedOut && asleep.Due.Count == 1 && asleep.Notices[0] is { Age: "2h ago", Action: SchoolBoard.Act.SignInHome }, "signed out keeps the list");
        Check(asleep.Glance(true) is { Value: "1", Caption: "home access signed out", Alert: true }, "signed-out glance keeps the count");
        Equal(asleep.GradesAge, "2h ago", "grades keep their age");
        // The rule that matters most: no "0" and no "nothing due" unless every source was read just now.
        foreach (var h in Asked.Where(s => s != SchoolStatus.Off))
        {
            var b = Board(h, Read(nothing));
            var g = b.Glance(false);
            Check(g.Value != "0", $"never 0 ({h})");
            Equal(b.Certain, h == SchoolStatus.Ok, $"certain ({h})");
            Equal(g.Caption.Contains("nothing due"), b.Certain, $"nothing due only when known ({h})");
            if (g.Art is Art.Icon { Name: "check" }) Check(b.Certain, $"a tick only when known ({h})");
            if (!b.Certain && h != SchoolStatus.Unchecked) Check(b.Notices.Count > 0, $"a reason is given ({h})");
            Check(b.Notices.All(n => (n.Button == null) == (n.Action == null)), $"a button does something ({h})");
        }
        // Read long ago is not read, even when the last answer was fine.
        foreach (var d in new[] { nothing, nothing with { HomeReadAt = Now.AddHours(-2) } })
        {
            var b = Board(SchoolStatus.Ok, d);
            Check(!b.Certain && b.Notices is [{ Action: SchoolBoard.Act.Retry }] && !b.Glance(true).Caption.Contains("nothing due"), "old reads aren't 'nothing due'");
        }
        Equal(Board(SchoolStatus.Unchecked, nothing).Glance(true).Caption, "reading your classes", "first look");
        Equal(Board(SchoolStatus.Unchecked).Glance(true).Value, "1", "last numbers while checking");
        Equal(Board(SchoolStatus.Offline).Glance(false).Caption, "due, as of 2h ago", "old numbers say so");
        Check(Board(SchoolStatus.Offline, nothing) is { GradesKnown: false, HomeNotice: not null }, "no 'no grades yet' when offline");
        Check(Board(SchoolStatus.Empty) is { GradesKnown: false, GradesAge: "2h ago", Grades.Count: 3 }, "a page without classes keeps the last grades");
        Check(Board(SchoolStatus.Ok, Read(nothing)) is { GradesKnown: true, HomeNotice: null }, "no grades yet, and that's known");
        Equal(Board(SchoolStatus.Ok).Glance(false).Value, "1", "due count");
        Equal(Board(SchoolStatus.Ok).Average, 85.5, "average of number grades");
        Check(Board(SchoolStatus.Ok, Read(data with { HomeItems = [] })).Glance(true) is { Value: "85.5", Caption: "average, nothing due" }, "average in the simple look");
        Check(Board(SchoolStatus.Ok, Read(data with { HomeItems = [.. data.HomeItems, Item("Late", "Math", Date(2026, 9, 20), SchoolState.Missing)] })).Glance(false) is { Value: "1", Caption: "missing", Alert: true }, "missing glance");
        Check(Board(SchoolStatus.Unchecked, nothing).Waiting, "waiting at first");
        Check(!Board(SchoolStatus.Unchecked).Waiting, "last numbers show at once after a relaunch");
        Check(Board(SchoolStatus.SignedOut, data with { HomeReadAt = Now.AddDays(-20) }).Due.Count == 0, "weeks-old work is dropped");
        Equal(new SchoolBoard(SchoolStatus.Ok, SchoolStatus.Off, Read(data), 7, new HashSet<string> { SchoolText.Fingerprint("Math") }, Now).Grades.Select(g => g.Course), ["Biology", "Art"], "a class left out");
    }

    // ---- Cookies a site renews

    private void Renewals()
    {
        (string, string)? Fresh(string line) => SchoolSite.Fresh(line, "hac.example.org", Now);
        Equal(Fresh(".AuthCookie=ABC123; path=/HomeAccess; secure; HttpOnly"), (".AuthCookie", "ABC123"), "a renewed ticket");
        Equal(Fresh("a=b=c; expires=Wed, 21-Oct-2065 07:28:00 GMT; domain=.example.org"), ("a", "b=c"), "a date with dashes");
        Equal(Fresh("a=b; Max-Age=60; expires=Thu, 01 Jan 1970 00:00:00 GMT"), ("a", "b"), "an age counts before a date");
        foreach (var bad in new[] { "a=; path=/", "a=b; expires=Thu, 01 Jan 1970 00:00:00 GMT", "a=b; max-age=0", "a=b; max-age=-1", "=b", "", "a", "a=\u00e9", "a=b; domain=evil.example", "a=b; domain=ample.org" }) Check(Fresh(bad) == null, "not kept: " + bad);
    }

    // ---- Whole checks, with made-up replies

    private async Task Readers()
    {
        const string root = "https://hac.example.org/HomeAccess", error = "/HomeAccess/Error/HttpError", logOnPath = "/HomeAccess/Account/LogOn";
        async Task<SchoolReader.Home> Home(SchoolReply first, SchoolReply? second = null) =>
            await SchoolReader.ReadHome(root, null, (url, _) => Task.FromResult(url.AbsolutePath.EndsWith("Assignments.aspx") ? first : second ?? Offline));
        var good = await Home(Page(Classwork));
        Check(good.Status == SchoolStatus.Ok && good.Courses.Count == 3, "home: read");
        Equal((await Home(Page(LogOn, path: logOnPath))).Status, SchoolStatus.SignedOut, "home: sent to sign in");
        Equal((await Home(Elsewhere)).Status, SchoolStatus.SignedOut, "home: sent to the district's sign-in");
        // What real sites do without a session: an error page, while the page people open asks to sign in.
        Equal((await Home(Page("<h1>Error</h1>", path: error), Page(LogOn, path: logOnPath))).Status, SchoolStatus.SignedOut, "home: error page, really signed out");
        Equal((await Home(Page("<h1>Error</h1>", path: error), Page("<h1>Error</h1>", path: error))).Status, SchoolStatus.Failed, "home: down");
        Equal((await Home(Page("", 500), Page("", 503))).Status, SchoolStatus.Failed, "home: server error");
        Equal((await Home(Page("<h1>New look</h1>"), Page("<h1>New look</h1>"))).Status, SchoolStatus.Changed, "home: new page");
        Equal((await Home(Offline)).Status, SchoolStatus.Offline, "home: offline");
        var part = await Home(Page(Classwork.Replace("<th>Score</th>", "<th>Zork</th>")));
        Check(part is { Status: SchoolStatus.Partly, Courses.Count: 3 }, "home: partly read keeps what it got");

        // One sign-in, two children.
        SchoolReader.Get Family(string id, string name, SchoolReply? banner = null) => (url, _) => Task.FromResult(url.AbsolutePath.EndsWith("Assignments.aspx") ? Page(Classwork)
            : url.AbsolutePath.EndsWith("Registration.aspx") ? Page($"<span id='plnMain_lblRegStudentName'> {name} </span><span id='plnMain_lblBirthDate'>1/1/2010</span>")
            : banner ?? Page($"<div class='sg-banner' data-student-id='{id}'></div>"));
        var pat = new SchoolStudent(SchoolText.Fingerprint("111"), "Pat Lee");
        var one = await SchoolReader.ReadHome(root, null, Family("111", "Pat Lee"));
        Check(one.Status == SchoolStatus.Ok && one.Student == pat && one.Courses.Count == 3, "student: name read the first time");
        var again = await SchoolReader.ReadHome(root, pat, (url, label) => url.AbsolutePath.EndsWith("Registration.aspx") ? Task.FromResult(Offline) : Family("111", "")(url, label));
        Check(again.Status == SchoolStatus.Ok && again.Student == pat, "student: name remembered");
        var other = await SchoolReader.ReadHome(root, pat, Family("222", "Sam Lee"));
        Check(other is { Status: SchoolStatus.OtherStudent, Courses.Count: 0 }, "student: another child's work never swaps in");
        Equal((await SchoolReader.ReadHome(root, pat, Family("222", "Sam Lee", Offline))).Status, SchoolStatus.Failed, "student: not known whose, not shown");
        var unnamed = await SchoolReader.ReadHome(root, null, Family("", "", Page("<p>")));
        Check(unnamed is { Status: SchoolStatus.Ok, Student: null }, "student: a site that doesn't say");
    }
}
