using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using static GlassWidgets.Features.School.SchoolPages;
using G = GlassWidgets.Features.School.GoogleClassroom;

namespace GlassWidgets.Features.School;

/// <summary>Checks the Classroom reader against made-up replies, in the shapes the site is known to use.</summary>
public sealed class ClassroomSelfTest : SelfTest
{
    public override async Task Run()
    {
        Requests();
        ReadsPages();
        Answers();
        SignIns();
        Sorting();
        TogetherWithHomeAccess();
        Boards();
        await Readers();
        await OnlyTwoQuestions();
    }

    // ---- Made-up replies

    private static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static string Json(string s) => JsonSerializer.Serialize(s, Plain);

    /// <summary>A reply the way it's sent: a guard line, then lengths and arrays over several lines.</summary>
    internal static byte[] Reply(ClassroomCall call, string? payload, string error = "null") =>
        Encoding.UTF8.GetBytes($")]}}'\n\n1234\n[[\"wrb.fr\",\"{G.RpcId(call)}\",{(payload == null ? "null" : Json(payload))},null,null,{error},\"generic\"]\n,[\"di\",41]\n,[\"af.httprm\",41,\"-1\",7]\n]\n25\n[[\"e\",4,null,null,99]]\n");

    internal static string Course(string id, string name, bool archived = false)
    {
        var c = Enumerable.Repeat("null", 24).ToArray();
        (c[0], c[5], c[20]) = ($"[\"{id}\"]", Json(name), archived ? "2" : "1");
        return $"[{string.Join(',', c)}]";
    }

    private static string Ms(DateTime? d) => d is { } t ? ((long)(t - DateTime.UnixEpoch).TotalMilliseconds).ToString(CultureInfo.InvariantCulture) : "null";

    internal static string Post(string id, string course, string title, DateTime? due, bool time = true, int kind = 2, int live = 2)
    {
        var post = $"[[\"{id}\",[\"{course}\"]],1,1,1,[\"9\"],{Json(title)},null,null,{live}]";
        var body = $"[{post},[{Ms(due)},1,{(time ? "true" : "false")},100],[\"x\"]]";
        return kind == 5 ? $"[5,null,null,{body}]" : kind == 7 ? $"[7,null,null,null,null,[{post}]]" : $"[{kind},{body}]";
    }

    internal static string Listing(IReadOnlyCollection<string> rows, string? next = null) =>
        $"[\"hrsi.qr\",{(next == null ? "[false]" : $"[true,[\"{next}\"]]")}{(rows.Count == 0 ? "" : $",[{string.Join(',', rows)}]")}]";

    internal static string Html(string email, string? token = "tok:1+/=") =>
        $"<script>window.WIZ_global_data = {{\"oPEP7c\":\"{email}\",\"FdrFJe\":\"-77\",\"cfb2h\":\"build_1.2+3\"{(token == null ? "" : $",\"SNlM0e\":\"{token.Replace("=", @"\u003d")}\"")}}};</script>";

    // ---- Requests: two of them, both reads, in the shape the site sends

    private void Requests()
    {
        Equal(Enum.GetValues<ClassroomCall>().Select(G.RpcId), ["gXtzob", "pONvgf"], "the only requests there are");
        Equal(G.RpcId((ClassroomCall)2), null, "and no made-up one");
        foreach (var text in new[] { G.ClassArguments(), G.ClassArguments("a\"b"), G.WorkArguments(["111", "222"], ClassroomStage.Todo), G.WorkArguments(["111"], ClassroomStage.Done, "t") }) Check(J.Parse(text).IsArray, "arguments are proper JSON");
        // The whole request, fields included, against a sum of the one that's known to work.
        static string Sum(string s) => Encoding.UTF8.GetBytes(s).Aggregate(0xcbf29ce484222325UL, (sum, b) => unchecked((sum ^ b) * 0x100000001b3UL)).ToString("x", CultureInfo.InvariantCulture);
        Equal(Sum(G.ClassArguments("T")), "24f7ab8c8328225f", "the class request");
        Equal(Sum(G.WorkArguments(["111"], ClassroomStage.Todo, "T")), "e6ae723fd19dfebb", "the work request");
        Equal(Enum.GetValues<ClassroomStage>().Select(G.Numbers), ["1,2", "2", "3,4,8,10,5,7,9,6,11"], "the To-do page's own stages");
        var args = J.Parse(G.WorkArguments(["111", "2x2", "333"], ClassroomStage.Todo));
        var filter = args.At(2).At(0);
        Check(filter.GetArrayLength() == 15 && filter.At(1).GetRawText() == "[[111],[333]]" && filter.At(2).GetRawText() == "[2,5]" && filter.At(3).GetRawText() == "[2]" && filter.At(14).GetRawText() == "[1,2]", "the to-do request, and only real class numbers in it");
        Equal(args.At(0).At(0).Int, 100, "page size");
        Equal(Encoding.UTF8.GetString(G.Form(ClassroomCall.Work, "[\"a b\"]", "x+/=")), "f.req=%5B%5B%5B%22pONvgf%22%2C%22%5B%5C%22a%20b%5C%22%5D%22%2Cnull%2C%22generic%22%5D%5D%5D&at=x%2B%2F%3D&", "form");
        Equal(G.Service(ClassroomCall.Classes, 2, Pat, 5)?.AbsoluteUri,
            "https://classroom.google.com/u/2/_/ClassroomUi/data/batchexecute?rpcids=gXtzob&source-path=/u/2/h&f.sid=-77&bl=build_1.2%2B3&hl=en&soc-app=1&soc-platform=1&soc-device=1&_reqid=5&rt=c", "address");
        Equal(G.Service((ClassroomCall)7, 0, Pat, 5), null, "no address for anything else");
        Equal(G.Link(new("456", "123", ""), 1), "https://classroom.google.com/u/1/c/MTIz/a/NDU2/details", "link");
        Equal(G.Link(new("456", "1234", "", Question: true), 0), "https://classroom.google.com/u/0/c/MTIzNA", "a question opens its class");
        Check(G.IsClass("https://classroom.google.com/u/0/c/MTIzNA") && !G.IsClass("https://evil.example/c/x") && !G.IsClass("http://classroom.google.com/c/x") && !G.IsClass("https://classroom.google.com/u/0/h")
            && !G.IsClass("https://a@classroom.google.com/c/x") && !G.IsClass(null), "only class pages open");
        Equal(G.ForBrowser("https://classroom.google.com/u/2/c/MTIz/a/NDU2/details"), "https://classroom.google.com/c/MTIz/a/NDU2/details", "the person's browser numbers its accounts its own way");
        Equal(G.ForBrowser("https://classroom.google.com/c/MTIz"), "https://classroom.google.com/c/MTIz", "no number to take away");
        Equal(G.ForBrowser("https://evil.example/u/2/c/x"), null, "nothing but Classroom");
    }

    private static readonly G.Page Pat = new("pat@students.example.org", "tok:1+/=", "-77", "build_1.2+3");

    private void ReadsPages()
    {
        static G.Answer<G.Page> Read(string html) => G.ReadPage(Encoding.UTF8.GetBytes(html));
        Equal(Read(Html("pat@students.example.org")).Value, Pat, "page settings");
        Equal(Read(Html("", null)).Said, G.Said.SignedOut, "a page for nobody");
        Equal(Read(Html("")).Said, G.Said.Changed, "signed in, but the address isn't where it was");
        Equal(Read(Html("pat@example.org", null)).Said, G.Said.Changed, "a page without its token");
        Equal(Read("<h1>Hi</h1>").Said, G.Said.Changed, "some other page");
        foreach (var cut in new[] { "WIZ_global_data \"oPEP7c\":", "WIZ_global_data \"oPEP7c\":\"", "WIZ_global_data \"oPEP7c\":\"a\\", "WIZ_global_data \"oPEP7c\":7" }) Equal(Read(cut).Said, G.Said.SignedOut, "cut off: " + cut);
        Check(G.IsPage("/u/2/h", 2) && !G.IsPage("/u/0/h", 2) && G.IsPage("/h", 0) && !G.IsPage("/h", 1) && !G.IsPage("/u/1/h", 0), "whose page it is");
    }

    private void Answers()
    {
        static G.Answer<JsonElement> Classes(string? s, string error = "null") => G.Payload(ClassroomCall.Classes, Reply(ClassroomCall.Classes, s, error));
        var r = G.Classes(Classes($"[\"hrq.crs\",[false],[{Course("111", " AP [Biology] \\ \"B\" ")},{Course("222", "Old", archived: true)},[\"zork\"]]]").Value);
        Check(r is { Next: null, Unread: 1 } && r.Rows.SequenceEqual([new G.Class("111", "AP [Biology] \\ \"B\"")]), "classes");
        Equal(Classes(null, "[16]").Said, G.Said.SignedOut, "error 16");
        Equal(Classes(null, "[3]").Said, G.Said.Changed, "error 3");
        Equal(Classes(null, "[7]").Said, G.Said.Refused, "error 7");
        Equal(Classes(null).Said, G.Said.Refused, "no answer");
        Equal(Classes("{oops").Said, G.Said.Changed, "broken answer");
        Equal(G.Payload(ClassroomCall.Work, Reply(ClassroomCall.Classes, "[]")).Said, G.Said.Changed, "someone else's answer");
        Equal(G.Payload(ClassroomCall.Work, "<html>[[\"wrb.fr\""u8.ToArray()).Said, G.Said.Changed, "cut off");
        Equal(G.Payload(ClassroomCall.Work, []).Said, G.Said.Changed, "nothing");
        Equal(G.Payload(ClassroomCall.Work, Encoding.UTF8.GetBytes(new string('[', 200_000))).Said, G.Said.Changed, "nothing but brackets");

        static G.Listing<G.Work>? Work(string s) => G.Payload(ClassroomCall.Work, Reply(ClassroomCall.Work, s)) is { Said: G.Said.Value } a ? G.WorkIn(a.Value) : null;
        var due = Date(2026, 10, 1, 23, 59);
        var list = Work(Listing([Post("1", "111", "Lab", due, time: false), Post("2", "111", "Why?", null, kind: 5), Post("3", "111", "Slides", null, kind: 7), Post("4", "111", "Gone", due, live: 3), "[2,[\"new shape\"]]", "[2,null]"], "T2"));
        Equal(list?.Rows, [new G.Work("1", "111", "Lab", due), new G.Work("2", "111", "Why?", Question: true)], "work");
        Check(list is { Next: "T2", Unread: 2 }, "what couldn't be read is counted");
        Check(Work("[\"hrsi.qr\",[false]]") is { Rows.Count: 0, Next: null, Unread: 0 }, "nothing there");
        // The same values can come as numbers or as text.
        G.Listing<G.Work>? Loose(string moment, string time) => Work(Listing([$"[2,[[[1,[111]],1,1,1,[\"9\"],\"Lab\",null,null,2],[{moment},1,{time},100]]]"]));
        Equal(Loose($"\"{Ms(due)}\"", "null")?.Rows, [new G.Work("1", "111", "Lab", due, HasTime: true)], "numbers as text");
        Equal(Loose(Ms(due), "0")?.Rows[0].HasTime, false, "0 for no time");
        Equal(Loose("4200000000000000", "1")?.Unread, 1, "a due date in micros");
        Check(Work("[\"hrsi.qr\",[0]]") is { Next: null, Rows.Count: 0 }, "0 for no more");
        Equal(Work("[\"hrsi.qr\",[1,[\"T\"]]]")?.Next, "T", "1 for more");
        Equal(Work(Listing([Post("1", "111", "Lab", due, kind: 8), Post("2", "111", "Slides", null, kind: 7)]))?.Unread, 1, "a new kind of work is noticed");
        foreach (var bad in new[] { "[\"hrsi.zz\",[false]]", "[\"hrsi.qr\"]", "[\"hrsi.qr\",[true]]", "[\"hrsi.qr\",[false],\"x\"]", "[]", "[\"hrsi.qr\",[]]", "[\"hrsi.qr\",[2]]" }) Check(Work(bad) == null, "a new shape isn't 'nothing': " + bad);
        Equal(Work(Listing([Post("1", "111", "Lab", DateTime.UnixEpoch.AddSeconds(5))]))?.Unread, 1, "a due date in 1970");
        Equal(Work(Listing([Post("1x", "111", "Lab", due), Post("1", "1 1", "Lab", due), Post("1", "111", "  ", due)]))?.Unread, 3, "odd ids and no title");
    }

    private void SignIns()
    {
        // Every Google site gets SID, the ad cookies and the rest; Classroom gets those and its own.
        Dictionary<string, string> google = new() { ["SID"] = "a", ["__Secure-1PSIDTS"] = "b", ["NID"] = "ads", ["AEC"] = "x" }, all = new(google) { ["OSID"] = "c", ["SIDCC"] = "d" };
        var jar = G.Cookies(google, all);
        Equal(jar.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => c.Key + "=" + c.Value), ["OSID=c", "SID=a", "SIDCC=d", "__Secure-1PSIDTS=b"], "sign-in cookies only");
        Check(G.IsSignedIn(jar) && !G.IsSignedIn(new Dictionary<string, string> { ["OSID"] = "c" }), "signed in");
        Check(G.IsPersonal("Pat@Gmail.com") && !G.IsPersonal("pat@students.example.org"), "whose account");
        Equal(G.Mark("Pat@Example.org"), G.Mark("pat@example.org"), "Google addresses ignore case");
    }

    // ---- The three lists have to agree

    private void Sorting()
    {
        static G.Work W(string id, DateTime? due, string course = "111") => new(id, course, "W" + id, due);
        DateTime past = Date(2026, 9, 1), next = Date(2026, 10, 3);
        SchoolState[]? States(G.Work[] todo, G.Work[] missing, G.Work[] done) => SchoolReader.Sort(todo, missing, done, Now)?.Items.Select(i => i.State).ToArray();
        bool? Sure(G.Work[] todo, G.Work[] missing, G.Work[] done) => SchoolReader.Sort(todo, missing, done, Now)?.Sure;
        Equal(States([W("1", next), W("2", past)], [W("2", past)], [W("3", past)]), [SchoolState.Open, SchoolState.Missing, SchoolState.Done], "lists");
        Equal(Sure([W("1", next), W("2", past)], [W("2", past)], [W("3", past)]), true, "and they agree");
        G.Work[] same = [W("1", next), W("2", past), W("3", past)];
        Check(States(same, same, same) == null, "a filter that's ignored is noticed");
        Check(States(same, same, []) == null, "even with nothing finished");
        Check(States([W("1", next)], [W("8", past), W("9", past)], []) == null, "missing work that isn't to do");
        Equal(States([W("1", next), W("2", next)], [], [W("2", next)]), [SchoolState.Open, SchoolState.Done], "handed in during the check");
        Equal(Sure([W("1", next), W("2", next)], [], [W("2", next)]), false, "which isn't quite sure");
        Equal(States([W("1", next), W("2", next)], [W("2", next)], []), [SchoolState.Open, SchoolState.Missing], "marked missing early by the teacher");
        Equal(States([W("1", next)], [W("1", next)], []), [SchoolState.Missing], "even when it's the only thing there is");
        Check(States([W("1", next), W("2", next), W("3", next)], [], [W("2", next), W("3", next)]) == null, "two that are both done and not");
        G.Work[] soon = [W("1", Now.AddHours(12)), W("2", past)];
        Equal(States(soon, soon, []), [SchoolState.Missing, SchoolState.Missing], "all missing, one of them due within a day");
        Equal(States([W("1", next)], [W("9", past)], []), [SchoolState.Open, SchoolState.Missing], "one that turned missing during the check");
        Equal(Sure([W("1", next)], [W("9", past)], []), false, "which isn't quite sure either");
        Equal(States([W("1", next)], [], [W("1", past, "222")]), [SchoolState.Open, SchoolState.Done], "the same number in another class");
    }

    private void TogetherWithHomeAccess()
    {
        var d = Date(2026, 10, 1);
        SchoolState Both(SchoolState h, SchoolState c) => SchoolPlan.Merge([SchoolItem.Of("Cell lab", "Biology", d, SchoolSource.HomeAccess, h)], [SchoolItem.Of("Cell lab", "Biology", d, SchoolSource.Classroom, c)])[0].State;
        Equal([Both(SchoolState.Open, SchoolState.Done), Both(SchoolState.Open, SchoolState.Missing), Both(SchoolState.Open, SchoolState.Open), Both(SchoolState.Done, SchoolState.Missing), Both(SchoolState.Missing, SchoolState.Done), Both(SchoolState.Incomplete, SchoolState.Done)],
            new[] { SchoolState.Done, SchoolState.Missing, SchoolState.Open, SchoolState.Done, SchoolState.Missing, SchoolState.Incomplete }, "the gradebook first, then Classroom");
        SchoolItem[] old = [SchoolItem.Of("Old", "Art", Date(2026, 6, 1), SchoolSource.Classroom, SchoolState.Missing), SchoolItem.Of("Undated", "Art", null, SchoolSource.Classroom, SchoolState.Missing)];
        Equal(SchoolPlan.List(old, None, None, 7, Now).Missing.Count, 2, "all missing work, like Classroom's own list");
        Equal(SchoolPlan.List(old, None, None, 7, Now, back: 30).Missing.Select(i => i.Title), ["Undated"], "or only lately");
    }

    // ---- What it says

    private void Boards()
    {
        static SchoolBoard Board(SchoolStatus h, SchoolStatus c, SchoolSnapshot d) => new(h, c, d, 7, None, Now);
        var fresh = new SchoolSnapshot { HomeReadAt = Now.AddMinutes(-1), ClassroomReadAt = Now.AddMinutes(-1) };
        foreach (var h in SchoolSelfTest.Asked) foreach (var c in SchoolSelfTest.Asked)
        {
            if (h == SchoolStatus.Off && c == SchoolStatus.Off) continue;
            var b = Board(h, c, fresh);
            var g = b.Glance(false);
            var name = $"({h}, {c})";
            var good = h is SchoolStatus.Off or SchoolStatus.Ok && c is SchoolStatus.Off or SchoolStatus.Ok;
            Equal(b.Certain, good, "certain " + name);
            Equal(g.Caption.Contains("nothing"), good, "nothing due only when known " + name);
            Check(g.Value != "0", "never 0 " + name);
            if (h == SchoolStatus.SignedOut || c == SchoolStatus.SignedOut) Check(g.Alert && g.Caption.Contains("signed out"), "signed out shows " + name);
            if (!good && h != SchoolStatus.Unchecked && c != SchoolStatus.Unchecked) Check(b.Notices.Count > 0, "a reason " + name);
            Equal(b.Notices.Select(n => n.Text).Distinct().Count(), b.Notices.Count, "said once " + name);
            Check(g.Caption.Length <= 26, "short enough " + name);
        }
        var shut = Board(SchoolStatus.Off, SchoolStatus.SignedOut, new());
        Check(shut is { AllSignedOut: true, HomeNotice: null } && shut.Notices is [{ Text: "Classroom signed out", Action: SchoolBoard.Act.SignInClassroom }], "Classroom alone signed out");
        Equal(Board(SchoolStatus.SignedOut, SchoolStatus.SignedOut, new()).Notices.Select(n => n.Action), new SchoolBoard.Act?[] { SchoolBoard.Act.SignInHome, SchoolBoard.Act.SignInClassroom }, "each has its own button");
        Check(!Board(SchoolStatus.Ok, SchoolStatus.SignedOut, fresh).AllSignedOut, "Home Access still answers");
        Equal(Board(SchoolStatus.Ok, SchoolStatus.SignedOut, fresh).Covered, "Home Access", "and is named");
        Check(!Board(SchoolStatus.Unchecked, SchoolStatus.SignedOut, new()).AllSignedOut, "not all signed out before both were asked");
        var kept = fresh with { ClassroomItems = [SchoolItem.Of("Lab", "Biology", Date(2026, 10, 1), SchoolSource.Classroom)], ClassroomReadAt = Now.AddHours(-2) };
        var asleep = Board(SchoolStatus.Ok, SchoolStatus.SignedOut, kept);
        Check(asleep.Due.Count == 1 && asleep.Notices[0].Age == "2h ago" && asleep.Glance(false).Caption == "classroom signed out", "keeps the list, says how old");
        Check(Board(SchoolStatus.Off, SchoolStatus.Ok, kept) is { Certain: false } late && late.Notices[0].Action == SchoolBoard.Act.Retry, "an old answer isn't 'nothing due'");
        Equal(Board(SchoolStatus.Unreadable, SchoolStatus.Unreadable, new()).Notices.Count, 1, "the window's trouble is said once");
        Equal(Board(SchoolStatus.Off, SchoolStatus.Empty, new()).Notices[0].Action, SchoolBoard.Act.Account, "no classes leads to the account");
        Equal(Board(SchoolStatus.Ok, SchoolStatus.Offline, kept with { ClassroomReadAt = null }).Glance(false).Caption, "couldn't check it all", "half of it isn't all of it");
        Check(Board(SchoolStatus.Off, SchoolStatus.SignedOut, kept with { ClassroomReadAt = Now.AddDays(-15) }).Due.Count == 0, "two weeks old is too old");
        var june = kept with { ClassroomItems = [SchoolItem.Of("June", "Biology", Date(2026, 6, 1), SchoolSource.Classroom, SchoolState.Missing)], ClassroomReadAt = Now.AddMinutes(-1) };
        foreach (var (back, n) in new (int?, int)[] { (30, 0), (null, 1) }) Equal(new SchoolBoard(SchoolStatus.Off, SchoolStatus.Ok, june, 7, None, Now, back).Missing.Count, n, "how far back");

        // Due last night, read just before: it isn't known to be handed in.
        var midnight = Date(2026, 9, 30);
        var night = new SchoolSnapshot { ClassroomItems = [SchoolItem.Of("Essay", "English", midnight.AddMinutes(-1), SchoolSource.Classroom, hasTime: true)], ClassroomReadAt = midnight.AddMinutes(-5) };
        Check(new SchoolBoard(SchoolStatus.Off, SchoolStatus.Ok, night, 7, None, midnight.AddMinutes(3)) is { Due.Count: 1, Soon: 1 }, "last night's work stays until it's checked again");
        Check(new SchoolBoard(SchoolStatus.Off, SchoolStatus.Ok, night, 14, None, midnight.AddMinutes(3)) is { Due.Count: 1, Soon: 1 }, "whatever the number of days");
    }

    // ---- Whole checks, with made-up replies

    private static string Asked(byte[] form) => Uri.UnescapeDataString(Encoding.UTF8.GetString(form));
    private static SchoolReply Ok(ClassroomCall call, Uri url, string? payload, string error = "null") => new SchoolReply.Page(200, url.AbsolutePath, Reply(call, payload, error));

    /// <summary>Three Google accounts: a personal one, one that's signed out, and the school's.</summary>
    internal static Task<SchoolReply> Accounts(Uri url, string label) => Task.FromResult(url.AbsolutePath switch
    {
        "/u/0/h" => Page(Html("pat@gmail.com"), path: "/u/0/h"), "/u/1/h" => Elsewhere, "/u/2/h" => Page(Html("Pat@students.example.org"), path: "/u/2/h"), _ => Page(Html("pat@gmail.com"), path: "/u/0/h"),
    });

    private static readonly DateTime Next = Date(2026, 10, 3), Past = Date(2026, 9, 1);

    internal static SchoolReader.Ask Service(string[]? todo = null, string[]? missing = null, string[]? done = null, string? classes = null) => (call, url, form) =>
    {
        if (!url.AbsolutePath.StartsWith("/u/2/")) return Task.FromResult(Page("", 500));
        var text = Asked(form);
        return Task.FromResult(Ok(call, url, call == ClassroomCall.Classes ? classes ?? $"[\"hrq.crs\",[false],[{Course("111", "Biology")},{Course("222", "Art")}]]"
            : text.Contains(",[1,2]]]]") ? Listing(todo ?? [Post("1", "111", "Lab", Next), Post("2", "222", "Sketch", Past)])
            : text.Contains(",[2]]]]") ? Listing(missing ?? [Post("2", "222", "Sketch", Past)]) : Listing(done ?? [Post("3", "111", "Reading", Past)])));
    };

    private async Task Readers()
    {
        var mark = G.Mark("pat@students.example.org");
        static Task<SchoolReply> Just(SchoolReply r) => Task.FromResult(r);
        Task<SchoolReader.Classroom> Check1(string? wanted, SchoolReader.Ask ask, SchoolReader.Get? get = null, int? hint = null) => SchoolReader.ReadClassroom(wanted, hint, Now, get ?? Accounts, ask);
        Task<SchoolReader.Classroom> Run(SchoolReader.Ask ask, SchoolReader.Get? get = null, int? hint = null) => Check1(mark, ask, get, hint);
        async Task Status(Task<SchoolReader.Classroom> run, SchoolStatus want, string what) => Equal((await run).Status, want, "classroom: " + what);

        var good = await Run(Service());
        Check(good is { Status: SchoolStatus.Ok, Account: 2, Classes: 2, Accounts.Count: 2 }, $"classroom: read ({good.Status}, {good.Account})");
        Equal(good.Items.Select(i => $"{i.Title}|{i.Course}|{i.State}"), ["Lab|Biology|Open", "Sketch|Art|Missing", "Reading|Biology|Done"], "classroom: work");
        Equal(good.Items[0].Link, "https://classroom.google.com/u/2/c/MTEx/a/MQ/details", "classroom: link for the right account");
        var auto = await Check1(null, Service());
        Check(auto.Account == 2 && auto.Email?.ToLowerInvariant() == "pat@students.example.org", "classroom: the school account is found");
        var pages = 0;
        var quick = await Run(Service(), (url, label) => { pages++; return Accounts(url, label); }, 2);
        Check(quick is { Status: SchoolStatus.Ok, Accounts: null } && pages == 1, "classroom: one page when the account is where it was");
        Check(await Run(Service(), hint: 0) is { Status: SchoolStatus.Ok, Account: 2 }, "classroom: renumbered accounts");
        Check(await Check1("someone else", Service()) is { Status: SchoolStatus.SignedOut, Items.Count: 0, Accounts.Count: 2 }, "classroom: never another account's work");
        // Only a personal account is signed in, and the school's may be the one that isn't.
        var lone = await Check1(null, Service(), (url, _) => Just(url.AbsolutePath == "/u/1/h" ? Elsewhere : Page(Html("pat@gmail.com"), path: "/u/0/h")));
        Check(lone is { Status: SchoolStatus.SignedOut, Email: null, Accounts: ["pat@gmail.com"] }, "classroom: a personal account is never taken for the school's");
        Check(await Run(Service(), (url, label) => url.AbsolutePath == "/u/0/h" ? Just(Page("", 403, url.AbsolutePath)) : Accounts(url, label)) is { Status: SchoolStatus.Ok, Account: 2 }, "classroom: past an account that's blocked");
        Check(await Run(Service(), (url, label) => url.AbsolutePath == "/u/0/h" ? Just(Elsewhere) : Accounts(url, label)) is { Status: SchoolStatus.Ok, Account: 2 }, "classroom: past two that are signed out");
        await Status(Check1("x", Service(), (url, _) => Just(url.AbsolutePath == "/u/0/h" ? Page("", 403, url.AbsolutePath) : url.AbsolutePath == "/u/1/h" ? Elsewhere : Page(Html("a@gmail.com"), path: "/u/0/h"))), SchoolStatus.SignedOut, "signed out matters more than another one that's blocked");
        await Status(Run(Service(), (_, _) => Just(Elsewhere)), SchoolStatus.SignedOut, "signed out");
        await Status(Run(Service(), (_, _) => Just(Offline)), SchoolStatus.Offline, "offline");
        await Status(Run(Service(), (_, _) => Just(Page("<h1>New</h1>", path: "/u/0/h"))), SchoolStatus.Changed, "new page");
        await Status(Run((_, _, _) => Just(Elsewhere)), SchoolStatus.SignedOut, "signed out half way");
        await Status(Run((_, _, _) => Just(Page("", 429))), SchoolStatus.SlowDown, "too many requests");
        await Status(Run((_, _, _) => Just(Page("", 500))), SchoolStatus.Failed, "down");
        await Status(Run((_, _, _) => Just(Page("", 401))), SchoolStatus.SignedOut, "401");
        await Status(Run((c, u, _) => Just(Ok(c, u, null, "[3]"))), SchoolStatus.Changed, "request turned away");
        await Status(Run(Service(classes: "[\"hrq.crs\",[false]]")), SchoolStatus.Empty, "no classes");
        await Status(Run(Service(classes: "[\"hrq.crs\",[false],[[\"zork\"]]]")), SchoolStatus.Changed, "classes in a new shape");
        await Status(Run(Service(["[2,[\"zork\"]]"], [], [])), SchoolStatus.Changed, "work in a new shape");
        var partly = await Run(Service([Post("1", "111", "Lab", Next), "[2,[\"zork\"]]"], []));
        Check(partly.Status == SchoolStatus.Partly && partly.Items.Count(i => i.State == SchoolState.Open) == 1, "classroom: partly read keeps what it got");
        string[] all = [Post("1", "111", "Lab", Next), Post("2", "222", "Sketch", Past), Post("3", "111", "Reading", Past)];
        await Status(Run(Service(all, all, all)), SchoolStatus.Changed, "filters ignored");
        await Status(Run(Service(["[8,null,null,[\"zork\"]]"], [], [])), SchoolStatus.Changed, "only a new kind of work");
        await Status(Run(Service(missing: [Post("2", "222", "Sketch", Past), "[2,[\"zork\"]]"])), SchoolStatus.Partly, "missing list partly read");
        await Status(Run(Service(classes: $"[\"hrq.crs\",[false],[{Course("111", "Biology")},[\"zork\"]]]")), SchoolStatus.Partly, "one class unreadable");
        // The school first and a personal one after it, and only personal ones.
        static SchoolReader.Get SignedIn(params string[] emails) => (url, _) =>
        {
            var n = int.Parse(url.AbsolutePath.Split('/')[2], CultureInfo.InvariantCulture);
            return Just(n < emails.Length ? Page(Html(emails[n]), path: $"/u/{n}/h") : Page(Html(emails[0]), path: "/u/0/h"));
        };
        static Task<SchoolReply> Nowhere(ClassroomCall c, Uri u, byte[] f) => Just(Offline);
        Equal((await Check1(null, Nowhere, SignedIn("pat@students.example.org", "pat@gmail.com"))).Account, 0, "classroom: the school's, wherever it is");
        Equal((await Check1(null, Nowhere, SignedIn("a@gmail.com", "b@gmail.com"))).Email, "a@gmail.com", "classroom: a personal one when that's all there is");
        var twoPages = await Run((call, url, form) => call != ClassroomCall.Classes ? Service()(call, url, form)
            : Just(Ok(call, url, Asked(form).Contains("T2") ? $"[\"hrq.crs\",[false],[{Course("222", "Art")}]]" : $"[\"hrq.crs\",[true,[\"T2\"]],[{Course("111", "Biology")}]]")));
        Check(twoPages is { Status: SchoolStatus.Ok, Classes: 2 }, "classroom: classes on two pages");
        // A new page every time, with one row that's on all of them.
        var turn = 0;
        var endless = await Run((call, url, form) =>
        {
            if (call == ClassroomCall.Classes || !Asked(form).Contains(",[1,2]]]]")) return Service(missing: [])(call, url, form);
            turn++;
            return Just(Ok(call, url, Listing([Post("1", "111", "Lab", Next), Post($"{turn + 10}", "111", $"W{turn}", Next)], $"T{turn + 1}")));
        });
        Check(endless.Status == SchoolStatus.Partly && turn == 10 && endless.Items.Count(i => i.State == SchoolState.Open) == 11, "classroom: stops, says it's not all, and counts nothing twice");
        // Several pages, and a server that repeats itself.
        var paged = await Run((call, url, form) => call == ClassroomCall.Classes || !Asked(form).Contains(",[1,2]]]]") ? Service(missing: [])(call, url, form)
            : Just(Ok(call, url, Asked(form).Contains("T2") ? Listing([Post("5", "111", "Second", Next)]) : Listing([Post("4", "111", "First", Next)], "T2"))));
        Check(paged.Status == SchoolStatus.Ok, "classroom: several pages");
        Equal(paged.Items.Where(i => i.State == SchoolState.Open).Select(i => i.Title), ["First", "Second"], "classroom: every page");
        await Status(Run((call, url, form) => call == ClassroomCall.Classes ? Service()(call, url, form) : Just(Ok(call, url, Listing([Post("4", "111", "First", Next)], "T2")))), SchoolStatus.Changed, "the same page for ever");
    }

    /// <summary>Nothing but the two questions, to Classroom only. These stop before anything is sent: a request that got further
    /// would come back as offline here.</summary>
    private async Task OnlyTwoQuestions()
    {
        var site = new SchoolSite(new Uri(G.Home), new Dictionary<string, string>(), "test", keeps: true, _ => { });
        var info = new G.Page("a@b.c", "t", "s", "b");
        Uri classes = G.Service(ClassroomCall.Classes, 0, info, 1)!, work = G.Service(ClassroomCall.Work, 0, info, 1)!;
        byte[] askClasses = G.Form(ClassroomCall.Classes, "[]", "t"), askWork = G.Form(ClassroomCall.Work, "[]", "t"), twice = Encoding.UTF8.GetBytes("f.req=" + Uri.EscapeDataString("[[[\"gXtzob\",\"[]\",null,\"generic\"],[\"zZzzz\",\"[]\",null,\"generic\"]]]") + "&at=t&"), other = "f.req=%5B%5B%5B%22zZzzz%22%2C%22%5B%5D%22%2Cnull%2C%22generic%22%5D%5D%5D&at=t&"u8.ToArray();
        Check(await site.Ask(ClassroomCall.Classes, classes, askClasses) is SchoolReply.Offline && await site.Ask(ClassroomCall.Work, work, askWork) is SchoolReply.Offline, "the two questions may go");
        foreach (var (call, url, form, what) in new[]
        {
            (ClassroomCall.Work, classes, askWork, "another question's address"), (ClassroomCall.Classes, classes, askWork, "another question's form"), (ClassroomCall.Classes, classes, other, "an unknown form"), (ClassroomCall.Classes, classes, [], "an empty form"),
            (ClassroomCall.Classes, classes, twice, "two questions in one form"), (ClassroomCall.Classes, classes, [.. askClasses, .. other], "one form after another"), (ClassroomCall.Classes, classes, [.. askClasses, .. "x=1"u8], "something more"),
            ((ClassroomCall)5, classes, askClasses, "an unknown question"), (ClassroomCall.Classes, new Uri("https://classroom.google.com/u/0/h?rpcids=gXtzob"), askClasses, "a page"),
            (ClassroomCall.Classes, new Uri("https://evil.example/data/batchexecute?rpcids=gXtzob"), askClasses, "another site"), (ClassroomCall.Classes, new Uri(classes.AbsoluteUri.Replace("https", "http")), askClasses, "in the open"),
            (ClassroomCall.Classes, new Uri(classes.AbsoluteUri.Replace("google.com", "google.com:444")), askClasses, "another port"), (ClassroomCall.Classes, new Uri(classes.AbsoluteUri + "&rpcids=zZzzz"), askClasses, "a second question"),
        }) Check(await site.Ask(call, url, form) is SchoolReply.Elsewhere, "refused: " + what);
        var home = new SchoolSite(new Uri("https://hac.example.org:8443/HomeAccess"), new Dictionary<string, string>(), "test", true, _ => { });
        Check(await home.Ask(ClassroomCall.Classes, classes, askClasses) is SchoolReply.Elsewhere, "refused: Classroom's question with Home Access's cookies");
        Check(await home.Get(new Uri("https://hac.example.org:8443/HomeAccess/x"), "x") is SchoolReply.Offline, "the address that was typed");
        foreach (var url in new[] { "https://hac.example.org/HomeAccess/x", "http://hac.example.org:8443/x", "https://classroom.google.com/u/0/h", "https://a@hac.example.org:8443/x" }) Check(await home.Get(new Uri(url), "x") is SchoolReply.Elsewhere, "refused: " + url);
    }
}
