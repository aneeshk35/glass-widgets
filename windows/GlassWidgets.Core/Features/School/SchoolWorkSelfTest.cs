using System.Text;
using System.Text.Json;
using static GlassWidgets.Features.School.SchoolPages;

namespace GlassWidgets.Features.School;

/// <summary>Checks what a whole round does, from the choice on the Accounts page to what's saved, with a made-up sign-in window
/// and made-up sites.</summary>
public sealed class SchoolWorkSelfTest : SelfTest
{
    private sealed class FakeWindow : ISchoolSignIn
    {
        public bool Available { get; set; } = true;
        public string Agent => "test";
        public Dictionary<string, Dictionary<string, string>> Jars { get; } = [];
        public List<string> Opened { get; } = [];
        public List<string> Sites { get; } = [];
        public List<string> AskedFor { get; } = [];
        /// <summary>What the person does in the window: the cookies after each step.</summary>
        public Queue<Dictionary<string, string>> Steps { get; } = [];
        public Action? WhileOpen { get; set; }
        public Action? WhileAsked { get; set; }

        public Task<bool> SignIn(string startUrl, string site, string title, string note, Func<IReadOnlyDictionary<string, string>, bool> done)
        {
            Opened.Add(startUrl);
            Sites.Add(site);
            WhileOpen?.Invoke();
            while (Steps.TryDequeue(out var now)) if (done(now)) return Task.FromResult(true);
            return Task.FromResult(false);
        }
        public Task<Dictionary<string, string>> Cookies(string url)
        {
            AskedFor.Add(url);
            WhileAsked?.Invoke();
            return Available ? Task.FromResult(new Dictionary<string, string>(Jars.GetValueOrDefault(new Uri(url).Host) ?? [])) : throw new InvalidOperationException();
        }
        public Task<bool> SignOut() { Jars.Clear(); return Task.FromResult(true); }
    }

    private sealed class FakeSite(Uri origin, IReadOnlyDictionary<string, string> jar, List<string> sent, Func<string, SchoolReply> home, Dictionary<string, string> renewed) : ISchoolSite
    {
        public IReadOnlyDictionary<string, string> Renewed => renewed;
        public Task<SchoolReply> Get(Uri url, string label)
        {
            sent.Add($"{origin.Host} {string.Join(' ', jar.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}"))}");
            return origin.Host == GoogleClassroom.Host ? ClassroomSelfTest.Accounts(url, label) : Task.FromResult(home(url.AbsolutePath));
        }
        public Task<SchoolReply> Ask(ClassroomCall call, Uri url, byte[] form) => ClassroomSelfTest.Service()(call, url, form);
    }

    private const string Root = "https://hac.example.org/HomeAccess", Hac = "hac.example.org";
    private static SchoolReply Works(string path) => path.EndsWith("Assignments.aspx") ? Page(Classwork) : Page("<div class='sg-banner' data-student-id='111'></div>");
    private static Dictionary<string, string> Jar(params (string, string)[] all) => all.ToDictionary(c => c.Item1, c => c.Item2);
    private static Dictionary<string, string> Google => Jar(("SID", "s1"), ("NID", "ads"));

    public override async Task Run()
    {
        await FirstRound();
        await SigningIn();
        await Timing();
        await Changes();
        await OddAnswers();
        await ClockSetBack();
        await NothingAskedAfterwards();
        Vault();
        await Files();
        LeftBehind();
    }

    private static async Task<bool> Round(SchoolWork w, DateTime now, bool visible = true)
    {
        if (w.Plan(now, visible) is not { } job) return false;
        await w.Run(job);
        return w.Apply(job, now);
    }

    private async Task FirstRound()
    {
        var window = new FakeWindow();
        var sent = new List<string>();
        Func<string, SchoolReply> home = Works;
        Dictionary<string, string> renewed = [];
        var w = new SchoolWork(window, (o, jar, keeps, _) => { Check(keeps == (o.Host == Hac), "only Home Access's cookies are kept fresh"); return new FakeSite(o, jar, sent, p => home(p), renewed); });
        Check(!await Round(w, Now) && window.AskedFor.Count == 0, "nothing is read before it's connected");
        w.Connect(new() { Home = Root, Classroom = true });
        Check(w is { Home: SchoolStatus.Unchecked, Classroom: SchoolStatus.Unchecked }, "not checked yet");
        await Round(w, Now);
        Check(w is { Home: SchoolStatus.SignedOut, Classroom: SchoolStatus.SignedOut } && sent.Count == 0, "no cookies: signed out, without asking the sites");

        window.Jars[Hac] = Jar((".AuthCookie", "A"));
        window.Jars["google.com"] = Google;
        window.Jars[GoogleClassroom.Host] = new(Google) { ["OSID"] = "o1" };
        w.AskSoon();
        renewed = Jar((".AuthCookie", "B"));
        Check(await Round(w, Now) && w is { Home: SchoolStatus.Ok, Classroom: SchoolStatus.Ok, AccountMissing: false }, "read");
        Check(w.Data.Grades.Count == 3 && w.Data.HomeItems.Count > 0 && w.Data.ClassroomItems.Count == 3 && w.Data.HomeReadAt == Now && w.Data.ClassroomReadAt == Now, "kept");
        Check(sent.Contains($"{Hac} .AuthCookie=A") && sent.Where(s => s.StartsWith(GoogleClassroom.Host)).All(s => s == $"{GoogleClassroom.Host} OSID=o1 SID=s1"), "each site gets its own cookies, and none for ads");
        Equal(w.Connection?.Account, GoogleClassroom.Mark("pat@students.example.org"), "the school account is remembered as a fingerprint");
        Equal(w.Data.ClassroomEmail, "Pat@students.example.org", "whose it is");
        sent.Clear();
        renewed = [];
        await Round(w, Now.AddMinutes(10));
        Check(sent.Where(s => s.StartsWith(Hac)).All(s => s == $"{Hac} .AuthCookie=B"), "the renewed ticket is used");
        sent.Clear();
        window.Jars[Hac] = Jar((".AuthCookie", "C"));
        await Round(w, Now.AddMinutes(20));
        Check(sent.Where(s => s.StartsWith(Hac)).All(s => s == $"{Hac} .AuthCookie=C"), "until there's a newer sign-in");

        // Trouble keeps what was read before, with its time.
        home = _ => Offline;
        await Round(w, Now.AddMinutes(30));
        Check(w.Home == SchoolStatus.Offline && w.Data.Grades.Count == 3 && w.Data.HomeReadAt == Now.AddMinutes(20), "offline keeps the last grades");
        window.Available = false;
        await Round(w, Now.AddMinutes(40));
        Check(w is { Home: SchoolStatus.Unreadable, Classroom: SchoolStatus.Unreadable } && w.Data.ClassroomItems.Count == 3, "no sign-in window");
    }

    private async Task SigningIn()
    {
        var window = new FakeWindow();
        var sent = new List<string>();
        var w = new SchoolWork(window, (o, jar, _, _) => new FakeSite(o, jar, sent, p => jar.GetValueOrDefault(".AuthCookie") == "good" ? Works(p) : Elsewhere, []));
        w.Connect(new() { Home = Root });
        window.Jars[Hac] = Jar((".AuthCookie", "old"), ("ASP.NET_SessionId", "1"));
        await Round(w, Now);
        Equal(w.Home, SchoolStatus.SignedOut, "a sign-in that ran out");
        // The old ticket is still there when the window opens, and doesn't close it.
        window.Steps.Enqueue(Jar((".AuthCookie", "old")));
        window.Steps.Enqueue(Jar((".AuthCookie", "good"), ("ASP.NET_SessionId", "2")));
        window.Steps.Enqueue(Jar((".AuthCookie", "too late")));
        await w.OpenHome(closes: true);
        Equal(window.Steps.Count, 1, "closes by itself after the new sign-in");
        Equal(window.Opened, [Root + "/Classes/Classwork"], "at the site's own page");
        // Home Access's cookies went with the window.
        window.Jars.Clear();
        await Round(w, Now.AddMinutes(1));
        Equal(w.Home, SchoolStatus.Ok, "signed in, also when the window's browser has closed");
        // Only looked at: the sign-in page's own cookies don't take the place of the sign-in.
        window.Steps.Clear();
        window.Steps.Enqueue(Jar(("ASP.NET_SessionId", "9")));
        window.Jars[Hac] = Jar(("ASP.NET_SessionId", "9"));
        await w.OpenHome(closes: false);
        await Round(w, Now.AddMinutes(2));
        Equal(w.Home, SchoolStatus.Ok, "a look at the page changes nothing");
        // Disconnected while the window was open.
        window.Steps.Enqueue(Jar((".AuthCookie", "good")));
        window.WhileOpen = w.Disconnect;
        await w.OpenHome(closes: true);
        window.WhileOpen = null;
        window.Jars.Clear();
        w.Connect(new() { Home = Root });
        await Round(w, Now.AddMinutes(3));
        Equal(w.Home, SchoolStatus.SignedOut, "a sign-in from before Disconnect is gone");

        // A site whose cookies have other names, and a regular check that lands while its window is still open.
        window = new FakeWindow();
        w = new SchoolWork(window, (o, jar, _, _) => new FakeSite(o, jar, sent, p => jar.GetValueOrDefault("TICKET") == "good" ? Works(p) : Elsewhere, []));
        w.Connect(new() { Home = Root });
        await Round(w, Now);
        window.Steps.Enqueue(Jar(("TICKET", "good")));
        window.WhileOpen = () => { window.Jars[Hac] = Jar(("TICKET", "good")); Round(w, Now.AddMinutes(1)).GetAwaiter().GetResult(); };
        await w.OpenHome(closes: true);
        Equal(w.Home, SchoolStatus.Ok, "read while the window was open");
        window.Jars.Clear();
        await Round(w, Now.AddMinutes(2));
        Equal(w.Home, SchoolStatus.Ok, "and still signed in after it closed");
        // The same when it was opened before the first check was done.
        window = new FakeWindow();
        w = new SchoolWork(window, (o, jar, _, _) => new FakeSite(o, jar, sent, p => jar.GetValueOrDefault("TICKET") == "good" ? Works(p) : Elsewhere, []));
        w.Connect(new() { Home = Root });
        window.Steps.Enqueue(Jar(("TICKET", "good")));
        await w.OpenHome(closes: false);
        await Round(w, Now);
        Equal(w.Home, SchoolStatus.Ok, "signed in before the first check");

        var none = Jar();
        Check(!SchoolSignedIn.Home(Jar(("__RequestVerificationToken", "x"), ("ASP.NET_SessionId", "y")), none) && SchoolSignedIn.Home(Jar((".ASPXAUTH", "x")), none) && !SchoolSignedIn.Home(Jar((".AuthCookie", "")), none), "what a Home Access sign-in looks like");
        Check(!SchoolSignedIn.Home(Jar((".AspNetCore.Correlation.OAuth.x", "N"), ("auth_state", "1")), none), "on the way to the district's own sign-in isn't signed in");
        var google = Jar(("SID", "s"), ("OSID", "o"));
        Check(SchoolSignedIn.Classroom(google, none) && !SchoolSignedIn.Classroom(Jar(("SID", "s")), none) && !SchoolSignedIn.Classroom(Jar(("OSID", "o")), none), "signed in to Google and into Classroom");
        Check(!SchoolSignedIn.Classroom(google, google) && SchoolSignedIn.Classroom(Jar(("SID", "s"), ("OSID", "o2")), google), "and not with the one that was refused");
    }

    private async Task Timing()
    {
        var window = new FakeWindow { Jars = { ["google.com"] = Google, [GoogleClassroom.Host] = new(Google) { ["OSID"] = "o" } } };
        var sent = new List<string>();
        SchoolReply? classroom = null;
        var w = new SchoolWork(window, (o, jar, _, _) => new SlowSite(new FakeSite(o, jar, sent, Works, []), () => classroom));
        w.Connect(new() { Classroom = true });
        async Task<int> Asks(double minutes, bool visible = true) { sent.Clear(); await Round(w, Now.AddMinutes(minutes), visible); return sent.Count; }
        Check(await Asks(0) > 1, "every account is looked at the first time");
        Equal(await Asks(5), 0, "not again after 5 minutes");
        Equal(await Asks(10), 1, "after 10, and only the account it was");
        Equal(await Asks(20, visible: false), 0, "less often while covered");
        Check(w.ClassroomIsDue(Now.AddMinutes(20)) && !w.ClassroomIsDue(Now.AddMinutes(12)), "looked at when it can be seen again");
        Equal(await Asks(70, visible: false), 1, "but once an hour");
        classroom = Page("", 429);
        await Round(w, Now.AddMinutes(80));
        Equal(w.Classroom, SchoolStatus.SlowDown, "too many requests");
        w.AskSoon();
        Equal(await Asks(100), 0, "waits an hour, even after a click");
        Check(!w.ClassroomIsDue(Now.AddMinutes(100)), "and when it's uncovered");
        classroom = null;
        Equal(await Asks(141), 1, "then asks again");
        Equal(w.Classroom, SchoolStatus.Ok, "and is fine");
    }

    private sealed class SlowSite(ISchoolSite inner, Func<SchoolReply?> instead) : ISchoolSite
    {
        public IReadOnlyDictionary<string, string> Renewed => inner.Renewed;
        public Task<SchoolReply> Get(Uri url, string label) => instead() is { } r ? Task.FromResult(r) : inner.Get(url, label);
        public Task<SchoolReply> Ask(ClassroomCall call, Uri url, byte[] form) => inner.Ask(call, url, form);
    }

    private async Task Changes()
    {
        var window = new FakeWindow { Jars = { [Hac] = Jar((".AuthCookie", "A")), ["google.com"] = Google, [GoogleClassroom.Host] = new(Google) { ["OSID"] = "o" } } };
        var sent = new List<string>();
        var student = "111";
        Action? during = null;
        var w = new SchoolWork(window, (o, jar, _, _) => new FakeSite(o, jar, sent, p => { during?.Invoke(); return p.EndsWith("Assignments.aspx") ? Page(Classwork) : Page($"<div class='sg-banner' data-student-id='{student}'></div>"); }, []));
        w.Connect(new() { Home = Root, Classroom = true });
        await Round(w, Now);
        // Another child is picked on the site.
        student = "222";
        await Round(w, Now.AddMinutes(10));
        Check(w.Home == SchoolStatus.OtherStudent && w.Data.Student?.Mark == SchoolText.Fingerprint("111") && w.Data.HomeItems.Count > 0, "another child's work isn't mixed in");
        Check(w.SwitchStudent() && w.Data is { Student: null, Grades.Count: 0 }, "switching drops the first one's");
        await Round(w, Now.AddMinutes(11));
        Check(w.Home == SchoolStatus.Ok && w.Data.Student?.Mark == SchoolText.Fingerprint("222"), "and shows the other");

        Check(!w.UseAccount(w.Data.ClassroomEmail!), "the same account changes nothing");
        Check(w.UseAccount("pat@gmail.com") && w.Classroom == SchoolStatus.Unchecked && w.Data.ClassroomItems.Count == 0 && w.Data.ClassroomAccounts.Count == 2, "another account, with the list of them kept");
        Equal(w.Connection?.Account, GoogleClassroom.Mark("pat@gmail.com"), "is remembered");
        // Opened by number when it's only to look, and Classroom's own cookies are the ones that count.
        await w.OpenClassroom(closes: false);
        Check(window.Opened[^1] == "https://classroom.google.com/h" && window.Sites[^1] == GoogleClassroom.Home, "Classroom opens at its own page");

        // Ticking off and leaving out.
        var lab = w.Data.HomeItems[0];
        w.Hide(lab, Now);
        Check(lab.Ticks.All(w.Data.Hidden.ContainsKey), "ticked off");
        await Round(w, Now.AddMinutes(20));
        Check(w.Data.Hidden.Count == lab.Keys.Count, "still, after a check");
        await Round(w, Now.AddDays(181));
        Equal(w.Data.Hidden.Count, 0, "for half a year");
        Check(w.Courses.Contains("AP Biology") && w.Courses.Count == w.Courses.Distinct().Count(), "classes, each once");

        // Changed or disconnected in the middle of a check: nothing more is asked, and nothing comes back.
        sent.Clear();
        during = () => { during = null; w.Disconnect(); };
        Check(!await Round(w, Now.AddDays(182)), "a check from before Disconnect is dropped");
        Check(sent.Count == 1 && w is { Connection: null, Home: SchoolStatus.Off, Data.Grades.Count: 0, ToSave: null }, "and stops at once");
        w.Connect(new() { Home = Root, Classroom = true });
        await Round(w, Now.AddDays(183));
        w.Connect(new() { Home = Root });
        Check(w is { Classroom: SchoolStatus.Off, Data.ClassroomItems.Count: 0, Data.Grades.Count: 3 }, "without Classroom, its work goes and the grades stay");
        w.Connect(new() { Home = "https://other.example.org/HomeAccess" });
        Check(w.Data is { Grades.Count: 0, HomeReadAt: null }, "another school's grades don't stay");
        var other = w.Plan(Now.AddDays(184), true)!;
        await w.Run(other);
        Check(window.AskedFor[^1].StartsWith("https://other.example.org/HomeAccess") && !sent.Any(s => s.StartsWith("other")), "and the first one's cookies don't go there");
        w.LoadSample(Now);
        var board = new SchoolBoard(w.Home, w.Classroom, w.Data, 7, None, Now);
        Check(board is { Certain: true, Missing.Count: 1, Due.Count: 4 }, "made-up data for the gallery");
    }

    /// <summary>Whatever comes back, the check ends with a status. One that ended without would leave "checking", or yesterday's
    /// "nothing due", standing.</summary>
    private async Task OddAnswers()
    {
        var window = new FakeWindow { Jars = { [Hac] = Jar((".AuthCookie", "A")), ["google.com"] = Google, [GoogleClassroom.Host] = new(Google) { ["OSID"] = "o" } } };
        // Half an emoji in a class's name, which can't be turned into text.
        var w = new SchoolWork(window, (o, jar, _, _) => new OddSite(new FakeSite(o, jar, [], Works, []), (c, u, f) => c == ClassroomCall.Classes
            ? Task.FromResult<SchoolReply>(new SchoolReply.Page(200, u.AbsolutePath, Encoding.UTF8.GetBytes(")]}'\n[[\"wrb.fr\",\"gXtzob\",\"[\\\"hrq.crs\\\",[false],[[[\\\"111\\\"],null,null,null,null,\\\"Art \\\\ud83d\\\"]]]\"]]"))) : ClassroomSelfTest.Service()(c, u, f)));
        w.Connect(new() { Home = Root, Classroom = true });
        Check(await Round(w, Now) && w is { Home: SchoolStatus.Ok, Classroom: SchoolStatus.Failed or SchoolStatus.Changed }, "text that's broken off is trouble with Classroom only");
        w = new SchoolWork(window, (o, jar, _, _) => new FakeSite(o, jar, [], _ => throw new InvalidDataException(), []));
        w.Connect(new() { Home = Root, Classroom = true });
        Check(await Round(w, Now) && w is { Home: SchoolStatus.Failed, Classroom: SchoolStatus.Ok }, "trouble with Home Access doesn't take Classroom along");
    }

    /// <summary>Reading cookies opens a hidden page on the profile, which would get in the way of clearing it.</summary>
    private async Task NothingAskedAfterwards()
    {
        var window = new FakeWindow { Jars = { [Hac] = Jar((".AuthCookie", "A")), ["google.com"] = Google, [GoogleClassroom.Host] = new(Google) { ["OSID"] = "o" } } };
        var w = new SchoolWork(window, (o, jar, _, _) => new FakeSite(o, jar, [], Works, []));
        w.Connect(new() { Home = Root, Classroom = true });
        var job = w.Plan(Now, true)!;
        w.Disconnect();
        await w.Run(job);
        Check(window.AskedFor.Count == 0 && !w.Apply(job, Now), "disconnected before the check began: the window isn't asked for anything");
        // While Google's cookies are being read.
        w.Connect(new() { Classroom = true });
        job = w.Plan(Now, true)!;
        window.WhileAsked = w.Disconnect;
        await w.Run(job);
        Equal(window.AskedFor.Count, 1, "disconnected halfway: nothing more is asked for");
    }

    private sealed class OddSite(ISchoolSite inner, SchoolReader.Ask ask) : ISchoolSite
    {
        public IReadOnlyDictionary<string, string> Renewed => inner.Renewed;
        public Task<SchoolReply> Get(Uri url, string label) => inner.Get(url, label);
        public Task<SchoolReply> Ask(ClassroomCall call, Uri url, byte[] form) => ask(call, url, form);
    }

    /// <summary>A PC whose clock was hours ahead when it started, until Windows corrected it.</summary>
    private async Task ClockSetBack()
    {
        var window = new FakeWindow { Jars = { [Hac] = Jar((".AuthCookie", "A")), ["google.com"] = Google, [GoogleClassroom.Host] = new(Google) { ["OSID"] = "o" } } };
        var sent = new List<string>();
        SchoolReply? classroom = null;
        var w = new SchoolWork(window, (o, jar, _, _) => new SlowSite(new FakeSite(o, jar, sent, Works, []), () => classroom));
        w.Connect(new() { Classroom = true });
        await Round(w, Now.AddHours(6));
        SchoolBoard Board(DateTime at) => new(w.Home, w.Classroom, w.Data with { ClassroomItems = [] }, 7, None, at);
        Check(Board(Now.AddHours(6)).Certain && !Board(Now).Certain && Board(Now).Notices.Count == 1, "a time that's still to come doesn't count as just now");
        Check(Board(Now.AddHours(6).AddSeconds(-30)).Certain, "a small correction changes nothing");
        sent.Clear();
        Check(w.ClassroomIsDue(Now), "asked again after the correction");
        await Round(w, Now);
        Check(sent.Count > 0 && w.Data.ClassroomReadAt == Now && Board(Now).Certain, "and right from then on");
        classroom = Page("", 429);
        w.AskSoon();
        await Round(w, Now.AddHours(6));
        classroom = null;
        sent.Clear();
        w.AskSoon();
        await Round(w, Now.AddHours(6).AddSeconds(-30));
        Equal(sent.Count, 0, "a pause stays a pause");
        await Round(w, Now.AddMinutes(10));
        Equal(w.Classroom, SchoolStatus.Ok, "but not for longer than an hour");
    }

    /// <summary>Disconnect couldn't delete the file, for example because another program had it open.</summary>
    private void LeftBehind()
    {
        Secrets.Protector ??= new Flip();
        var path = AppPaths.File($"school-test-{Guid.NewGuid():N}.bin");
        void Write() => File.WriteAllBytes(path, Secrets.Protector!.Protect(JsonSerializer.SerializeToUtf8Bytes(new SchoolFile.Saved(new() { Home = Root }, new() { Grades = [new("Art", "90")] }))));
        Write();
        var w = new SchoolWork(new FakeWindow());
        w.Start(leftBehind: false, path);
        Check(w is { Connection.Home: Root, Data.Grades.Count: 1 }, "back after a restart");
        w = new SchoolWork(new FakeWindow());
        w.Start(leftBehind: true, path);
        Check(w is { Connection: null, Data.Grades.Count: 0 } && !File.Exists(path), "a school that was disconnected doesn't come back by itself");
        // A save that was cut off by a crash.
        Write();
        File.WriteAllText(path + ".0123456789abcdef0123456789abcdef.tmp", "x");
        Check(SchoolFile.Delete(path) && Directory.GetFiles(AppPaths.Data, Path.GetFileName(path) + "*").Length == 0, "nothing of it stays");
    }

    private void Vault()
    {
        var v = new SchoolVault();
        var held = Jar(("a", "1"), ("b", "2"));
        v.Hold(held, v.Era);
        Equal(v.Choose(Jar(("a", "9"))).Values.ToList(), ["1", "2"], "half a sign-in is none");
        Equal(v.Choose(Jar(("a", "9"), ("b", "8"), ("c", "7"))).Values.ToList(), ["9", "8", "7"], "the window's own when it has all of it");
        v.Remember(Jar(("a", "3"), ("z", "0")), held, v.Era);
        Equal(v.Freshen(held).Values.ToList(), ["3", "2"], "renewed");
        var era = v.Era;
        v.Restart();
        v.Remember(Jar(("a", "3")), held, era);
        v.Hold(held, era);
        Check(v.Freshen(held)["a"] == "1" && v.Choose(Jar()).Count == 0, "nothing from before is brought back");
    }

    private sealed class Flip : IProtector
    {
        public byte[] Protect(byte[] data) => [.. data.Select(b => (byte)(b ^ 0x5A))];
        public byte[] Unprotect(byte[] data) => Protect(data);
    }

    private async Task Files()
    {
        // Windows has a real one here already; this stands in on other computers.
        Secrets.Protector ??= new Flip();
        var path = AppPaths.File($"school-test-{Guid.NewGuid():N}.bin");
        Check(SchoolFile.Load(path) == null, "nothing saved yet");
        var data = new SchoolSnapshot
        {
            HomeItems = [SchoolItem.Of("Lab", "Biology", Now, SchoolSource.HomeAccess, SchoolState.Missing)], Grades = [new("Biology", "91"), new("Art", null)], HomeReadAt = Now, Student = new("m", "Pat Lee"),
            ClassroomAccounts = ["pat@students.example.org"], Hidden = new Dictionary<string, DateTime> { ["a"] = Now },
        };
        var saved = new SchoolFile.Saved(new() { Home = Root, Classroom = true, Account = "f" }, data);
        for (var i = 0; i < 2; i++) await SchoolFile.Save(saved, path);
        var back = SchoolFile.Load(path);
        Equal(JsonSerializer.Serialize(back), JsonSerializer.Serialize(saved), "round trip");
        Equal(back?.Data.HomeReadAt?.Kind, DateTimeKind.Utc, "times stay UTC");
        Check(back?.Data.HomeItems[0].Due == Now && back.Data.HomeItems[0].State == SchoolState.Missing, "work comes back whole");
        var text = Encoding.UTF8.GetString(File.ReadAllBytes(path));
        Check(!text.Contains("Biology") && !text.Contains("Pat") && !text.Contains("example.org"), "nothing in it can be read");
        var w = new SchoolWork(new FakeWindow());
        w.Restore(back!);
        Check(w is { Home: SchoolStatus.Unchecked, Classroom: SchoolStatus.Unchecked } && w.Data.Grades.Count == 2, "last numbers after a restart");
        // A delete beats the save before it.
        var late = SchoolFile.Save(saved, path);
        Check(SchoolFile.Delete(path), "deleted");
        await late;
        Check(!File.Exists(path) && SchoolFile.Delete(path), "and stays deleted");
        foreach (var bad in new[] { "", "{}", "{\"Connection\":null}", "junk" })
        {
            File.WriteAllBytes(path, Secrets.Protector.Protect(Encoding.UTF8.GetBytes(bad)));
            Check(SchoolFile.Load(path) == null, "a broken file is no file: " + bad);
        }
        File.WriteAllText(path, "not encrypted");
        Check(SchoolFile.Load(path) == null, "nor is one that isn't ours");
        // Files that lack parts still open.
        File.WriteAllBytes(path, Secrets.Protector.Protect("{\"Connection\":{\"Home\":\"https://hac.example.org/HomeAccess\"},\"Data\":{\"Hidden\":{\"a\":\"2026-09-30T10:00:00Z\"}}}"u8.ToArray()));
        Check(SchoolFile.Load(path) is { Connection.Classroom: false, Data.Hidden.Count: 1, Data.Grades.Count: 0 }, "a file from another version still opens");
        SchoolFile.Delete(path);
    }
}
