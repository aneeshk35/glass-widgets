using System.Net;
using System.Text;

namespace GlassWidgets.Features.School;

/// <summary>Checks what really goes out and what's made of the answers, with a stand-in for the network.</summary>
public sealed class SchoolSiteSelfTest : SelfTest
{
    private const string Hac = "https://hac.example.org/HomeAccess/Classes/Classwork";

    private sealed class Wire(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        /// <summary>"GET address | cookies" of everything that was sent.</summary>
        public List<string> Sent { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            Sent.Add($"{request.Method} {request.RequestUri!.AbsoluteUri} | {string.Join(",", request.Headers.TryGetValues("Cookie", out var c) ? c : [])}");
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Page(string text = "", int status = 200, string? to = null, params string[] cookies)
    {
        var r = new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(text)) };
        if (to != null) r.Headers.TryAddWithoutValidation("Location", to);
        foreach (var c in cookies) r.Headers.TryAddWithoutValidation("Set-Cookie", c);
        return r;
    }

    private static (SchoolSite Site, Wire Wire, List<string> Notes) Make(Func<HttpRequestMessage, HttpResponseMessage> answer, string origin = "https://hac.example.org/HomeAccess", bool keeps = true)
    {
        var wire = new Wire(answer);
        var notes = new List<string>();
        return (new SchoolSite(new Uri(origin), new Dictionary<string, string> { [".AuthCookie"] = "A", ["b"] = "2", ["bad"] = "x\r\ny: z", ["worse"] = "1; c=2" }, "Agent/1", keeps, notes.Add, wire), wire, notes);
    }

    public override async Task Run()
    {
        // The sign-in page of the same site, through an address that says http, and a renewed ticket on the way.
        var (site, wire, notes) = Make(r => r.RequestUri!.AbsolutePath.EndsWith("/Classwork") ? Page(status: 302, to: "http://hac.example.org/HomeAccess/Account/LogOn?ReturnUrl=%2f", cookies: [".AuthCookie=B; path=/", "new=1; path=/"]) : Page("in"));
        var page = await site.Get(new Uri(Hac), "x") as SchoolReply.Page;
        Check(page is { Status: 200, Path: "/HomeAccess/Account/LogOn" } && Encoding.UTF8.GetString(page.Body) == "in", "follows a redirect within the site");
        Equal(wire.Sent, [$"GET {Hac} | .AuthCookie=A; b=2", "GET https://hac.example.org/HomeAccess/Account/LogOn?ReturnUrl=%2f | .AuthCookie=B; b=2"], "always over https, with the newest ticket, and nothing that could break the header");
        Check(site.Renewed.Count == 1 && site.Renewed[".AuthCookie"] == "B", "only cookies it had are renewed");
        Check(notes.All(n => !n.Contains("example.org") && !n.Contains("AuthCookie") && !n.Contains("LogOn")), "nothing personal in the notes");

        foreach (var to in new[] { "https://login.example.org/", "//evil.example/", "https://hac.example.org:444/", "https://accounts.google.com/ServiceLogin", "javascript:alert(1)", "https://a@hac.example.org/" })
        {
            (site, wire, _) = Make(_ => Page(status: 302, to: to));
            Check(await site.Get(new Uri(Hac), "x") is SchoolReply.Elsewhere && wire.Sent.Count == 1, "no cookies leave the site: " + to);
        }
        (site, wire, _) = Make(_ => Page(status: 302, to: Hac));
        Check(await site.Get(new Uri(Hac), "x") is SchoolReply.Page { Status: 508 } && wire.Sent.Count == 12, "round and round ends");
        (site, _, _) = Make(_ => Page(status: 302));
        Check(await site.Get(new Uri(Hac), "x") is SchoolReply.Elsewhere, "a redirect to nowhere");

        // Classroom's question is sent once, and Google's cookies are never replaced.
        var info = new GoogleClassroom.Page("a@b.c", "t", "s", "b");
        var url = GoogleClassroom.Service(ClassroomCall.Work, 0, info, 1)!;
        var form = GoogleClassroom.Form(ClassroomCall.Work, "[]", "t");
        (site, wire, _) = Make(_ => Page(status: 302, to: url.AbsoluteUri, cookies: ["b=9"]), GoogleClassroom.Home);
        Check(await site.Ask(ClassroomCall.Work, url, form) is SchoolReply.Elsewhere && wire.Sent is [var once] && once.StartsWith("POST https://classroom.google.com/u/0/_/ClassroomUi/data/batchexecute?rpcids=pONvgf") && site.Renewed.Count == 0, "a question isn't repeated");

        // Trouble on the way.
        foreach (var trouble in new Exception[] { new HttpRequestException(), new IOException(), new InvalidDataException(), new OperationCanceledException() })
        {
            (site, _, _) = Make(_ => throw trouble);
            Check(await site.Get(new Uri(Hac), "x") is SchoolReply.Offline, "no reply: " + trouble.GetType().Name);
        }
        (site, _, _) = Make(_ => Page(new string('x', (12 << 20) + 1)));
        Check(await site.Get(new Uri(Hac), "x") is SchoolReply.Offline, "too large to be a page");
        (site, _, _) = Make(_ => Page("busy", 503));
        Check(await site.Get(new Uri(Hac), "x") is SchoolReply.Page { Status: 503 }, "an error is passed on");
    }
}
