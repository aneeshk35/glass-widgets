using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace GlassWidgets.Features.School;

/// <summary>The only requests this app can send to Classroom's own data service. Both only read. The same service can also
/// turn work in, so nothing else can be asked for: SchoolSite takes one of these and never a name from anywhere else.</summary>
public enum ClassroomCall
{
    /// <summary>Which classes the account is in.</summary>
    Classes,
    /// <summary>Assignments and questions, picked by how far along the student is with them.</summary>
    Work,
}

/// <summary>Where the student is with a piece of work.</summary>
public enum ClassroomStage
{
    /// <summary>Assigned and missing: everything that isn't turned in.</summary>
    Todo,
    Missing,
    /// <summary>Turned in, late, returned, graded or excused.</summary>
    Done,
}

/// <summary>
/// Reads what's due and what's missing from Google Classroom, the way its own To-do page does.
///
/// Google documents none of this and can change it any day. What is known comes from people who took the site apart, above
/// all github.com/Felix3322/GoogleClassroomAPI (MIT). So every answer is checked, and one that looks wrong is reported as
/// "changed", never as "nothing due".
/// </summary>
public static class GoogleClassroom
{
    public const string Host = "classroom.google.com";
    public const string Home = "https://" + Host + "/";

    /// <summary>The name of a request on the wire. Null for anything that isn't one of the two.</summary>
    public static string? RpcId(ClassroomCall call) => call switch { ClassroomCall.Classes => "gXtzob", ClassroomCall.Work => "pONvgf", _ => null };

    /// <summary>Classroom's own numbers, as its To-do page sends them.</summary>
    public static string Numbers(ClassroomStage stage) => stage switch { ClassroomStage.Todo => "1,2", ClassroomStage.Missing => "2", _ => "3,4,8,10,5,7,9,6,11" };

    public sealed record Class(string Id, string Name);

    /// <summary>What one Classroom page says about who is signed in, and what its data requests need. Never saved or logged.</summary>
    public sealed record Page(string Email, string Token, string Session, string Build);

    /// <summary>Question: its page has another address.</summary>
    public sealed record Work(string Id, string ClassId, string Title, DateTime? Due = null, bool HasTime = false, bool Question = false)
    {
        internal string Key => ClassId + "/" + Id;
    }

    /// <summary>Next is the token of the next page, or null after the last. Unread counts rows that made no sense.</summary>
    public sealed record Listing<T>(IReadOnlyList<T> Rows, string? Next, int Unread);

    public enum Said { Value, SignedOut, Refused, Changed }

    public readonly record struct Answer<T>(Said Said, T? Value = default)
    {
        public static implicit operator Answer<T>(Said said) => new(said);
        public static implicit operator Answer<T>(T value) => new(Said.Value, value);
    }

    // ---- Addresses

    private static string N(int n) => n.ToString(CultureInfo.InvariantCulture);

    public static Uri PageOf(int account) => new($"https://{Host}/u/{N(account)}/h");

    /// <summary>Whether a page is really account `account`'s. Google quietly shows the first account instead of one that isn't there.</summary>
    public static bool IsPage(string path, int account)
    {
        var p = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return p is ["u", var n, ..] ? n == N(account) : account == 0;
    }

    public static Uri? Service(ClassroomCall call, int account, Page page, int number)
    {
        if (RpcId(call) is not { } id) return null;
        var query = $"rpcids={id}&source-path=/u/{N(account)}/h&f.sid={Escaped(page.Session)}&bl={Escaped(page.Build)}&hl=en&soc-app=1&soc-platform=1&soc-device=1&_reqid={N(number)}&rt=c";
        return new Uri($"https://{Host}/u/{N(account)}/_/ClassroomUi/data/batchexecute?{query}");
    }

    /// <summary>An assignment's own page; for a question, the class it's in.</summary>
    public static string Link(Work w, int account)
    {
        static string Code(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=');
        var course = $"https://{Host}/u/{N(account)}/c/{Code(w.ClassId)}";
        return w.Question ? course : $"{course}/a/{Code(w.Id)}/details";
    }

    /// <summary>Whether an address is a class's page, or one inside it.</summary>
    public static bool IsClass(string? link) =>
        Uri.TryCreate(link, UriKind.Absolute, out var u) && u is { Scheme: "https", Host: Host, IsDefaultPort: true, UserInfo.Length: 0 } && u.AbsolutePath.Split('/').Contains("c");

    /// <summary>The same page without the account's number: accounts are numbered per browser, so the number from the app's own
    /// sign-in window could be somebody else's in the person's browser. Null for anything but a class's page.</summary>
    public static string? ForBrowser(string? link)
    {
        if (!IsClass(link)) return null;
        var p = new Uri(link!).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return Home + string.Join('/', p is ["u", _, ..] ? p[2..] : p);
    }

    // ---- Requests

    // Which fields to send back, exactly as the site asks for them: it turns requests without these away.
    private const string Post = "[1,1,1,1,1,null,null,[1,1,1,null,1,1,1],1,1,1,1,1,1,null,null,null,null,1,null,null,null,1,[1],1,[null,null,1,1,1,null,1]]";
    private const string Coursework = "[1,1,1,1,1,1,[1],1,null,[1,1],1,1,null,1,[[1,1,[],[null,1]],1,1],null,null,null,1]";
    private const string WorkFields = $"[[{Post},{Coursework},[null,1],null,[1,1]],[{Post}],[{Post},{Coursework},[1]],null,null,[{Post}]]";
    private const string ClassFields = "[1,1,null,null,1,1,null,1,[null,1,null,1,null,1,[1,1,1,1,1,1],null,[1],1,1,1,1,[1,1],[1,1]],1,1,null,null,1,null,null,null,null,null,null,[1,1,1,1,1,1,1],1,null,null,1,null,null,null,[1,1],1,1,null,null,1,1,1,1,null,1,1,[null,null,null,null,1,1,null,null,1,null,null,null,null,null,null,null,null,1,1,1,1,1,1],null,[1,1,1],[1,1,null,1],1,1,1,[[[1,1,1],1],[[[1,1]]],1],null,1,[1,1],null,null,1,null,[null,null,1],1]";

    public static string ClassArguments(string? after = null) => $"[[100,{Quoted(after)},1,0],{ClassFields},[[null,[[1]]],null,null,[1,2,3],null,null,[1,2]]]";

    /// <summary>Assignments (2) and questions (5) that are posted (2), in these classes, at this stage.</summary>
    public static string WorkArguments(IEnumerable<string> classes, ClassroomStage stage, string? after = null)
    {
        var ids = string.Join(',', classes.Where(IsId).Select(c => $"[{c}]"));
        var gap = string.Join(',', Enumerable.Repeat("null", 10));
        return $"[[100,{Quoted(after)},1,0],{WorkFields},[[null,[{ids}],[2,5],[2],{gap},[{Numbers(stage)}]]]]";
    }

    public static byte[] Form(ClassroomCall call, string arguments, string token) =>
        Encoding.UTF8.GetBytes($"f.req={Escaped($"[[[{Quoted(RpcId(call))},{Quoted(arguments)},null,\"generic\"]]]")}&at={Escaped(token)}&");

    /// <summary>Whether a form asks this one question and nothing else: made again from what's in it, it has to come out the same.
    /// SchoolSite sends no other.</summary>
    internal static bool IsForm(ClassroomCall call, byte[] form)
    {
        if (Encoding.UTF8.GetString(form).Split('&') is not [var ask, var at, ""] || !ask.StartsWith("f.req=", StringComparison.Ordinal) || !at.StartsWith("at=", StringComparison.Ordinal)) return false;
        return J.Parse(Uri.UnescapeDataString(ask[6..])).At(0).At(0).At(1).Str is { } arguments && form.AsSpan().SequenceEqual(Form(call, arguments, Uri.UnescapeDataString(at[3..])));
    }

    private static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static string Quoted(string? s) => s == null ? "null" : JsonSerializer.Serialize(s, Plain);
    private static string Escaped(string s) => Uri.EscapeDataString(s);

    /// <summary>Ids go into requests as they are, so only plain digits are accepted.</summary>
    public static bool IsId(string s) => s.Length is >= 1 and <= 21 && s.All(char.IsAsciiDigit);

    // ---- Answers

    public static Answer<Page> ReadPage(byte[] body)
    {
        var html = Encoding.UTF8.GetString(body);
        if (!html.Contains("WIZ_global_data", StringComparison.Ordinal)) return Said.Changed;
        var token = Setting("SNlM0e", html);
        // Only a signed-in page has a token, so with one it's the address that moved.
        if (Setting("oPEP7c", html) is not { } email || !email.Contains('@')) return token == null ? Said.SignedOut : Said.Changed;
        if (token == null || Setting("FdrFJe", html) is not { } session || Setting("cfb2h", html) is not { } build) return Said.Changed;
        return new Page(email, token, session, build);
    }

    /// <summary>One text value out of the page's settings: "SNlM0e":"…". Null when it isn't there or is empty.</summary>
    private static string? Setting(string name, string html)
    {
        var key = $"\"{name}\":";
        for (var at = html.IndexOf(key, StringComparison.Ordinal); at >= 0; at = html.IndexOf(key, at + 1, StringComparison.Ordinal))
        {
            var start = at + key.Length;
            while (start < html.Length && char.IsWhiteSpace(html[start])) start++;
            if (start >= html.Length || html[start] != '"') continue;
            var end = start + 1;
            while (end < html.Length && html[end] != '"') end += html[end] == '\\' ? 2 : 1;
            if (end >= html.Length) continue;
            return J.Parse(html[start..(end + 1)]).Str is { Length: > 0 } value ? value : null;
        }
        return null;
    }

    /// <summary>The answer to `call` out of a reply: )]}', then lengths and arrays, one of which holds it as text.</summary>
    public static Answer<JsonElement> Payload(ClassroomCall call, byte[] body)
    {
        var from = 0;
        while (Array.IndexOf(body, (byte)'[', from) is >= 0 and var start && Close(body, start) is { } end)
        {
            foreach (var row in J.Parse(body.AsSpan(start, end - start + 1)).Items)
            {
                if (row.At(0).Str != "wrb.fr" || row.At(1).Str != RpcId(call) || row.GetArrayLength() <= 2) continue;
                if (row.At(2).Str is { } text) return J.Parse(text) is { ValueKind: JsonValueKind.Array } list ? list : Said.Changed;
                // Google's usual numbers: 16 is "not signed in", 3 is "I don't understand the request".
                return row.At(5).At(0).Int switch { 16 => Said.SignedOut, 3 => Said.Changed, _ => Said.Refused };
            }
            from = end + 1;
        }
        return Said.Changed;
    }

    /// <summary>Where the array that opens at `start` ends, brackets inside texts ignored.</summary>
    private static int? Close(byte[] b, int start)
    {
        var depth = 0;
        var inText = false;
        for (var i = start; i < b.Length; i++)
        {
            if (inText)
            {
                if (b[i] == '\\') i++;
                else if (b[i] == '"') inText = false;
            }
            else if (b[i] == '"') inText = true;
            else if (b[i] == '[') depth++;
            else if (b[i] == ']' && --depth == 0) return i;
        }
        return null;
    }

    /// <summary>["hrq.crs", [more, [token]], [class, …]]. Null for any other shape.</summary>
    public static Listing<Class>? Classes(JsonElement list)
    {
        if (list.At(0).Str != "hrq.crs" || !Next(list, out var next)) return null;
        var found = new List<Class>();
        var unread = 0;
        foreach (var c in list.At(2).Items)
        {
            if (Id(c.At(0)) is not { } id || c.At(5).Str is not { } name) { unread++; continue; }
            // 2 is archived.
            if (c.At(20).Int is { } state && state != 1) continue;
            found.Add(new Class(id, name.Trim()));
        }
        return new(found, next, unread);
    }

    /// <summary>["hrsi.qr", [more, [token]], [[kind, assignment, …, question, …], …]]. Null for any other shape.</summary>
    public static Listing<Work>? WorkIn(JsonElement list)
    {
        if (list.At(0).Str != "hrsi.qr" || !Next(list, out var next)) return null;
        var found = new List<Work>();
        var unread = 0;
        foreach (var r in list.At(2).Items)
        {
            var kind = r.At(0).Int;
            // Announcements and materials aren't work. Anything else might be.
            if (kind is 3 or 7) continue;
            var body = kind switch { 2 => r.At(1), 5 => r.At(3), _ => default };
            JsonElement post = body.At(0), key = post.At(0), details = body.At(1);
            if (Number(key.At(0)) is not { } id || Id(key.At(1)) is not { } course || post.At(5).Str?.Trim() is not { Length: > 0 } title || !details.IsArray) { unread++; continue; }
            // 3 is deleted.
            if (post.At(8).Int == 3) continue;
            var due = Moment(details.At(0));
            if (due == null && details.At(0).Exists) { unread++; continue; }
            var time = details.At(2);
            found.Add(new Work(id, course, title, due, due != null && (time.Bool ?? (time.Num is not { } n || n != 0)), kind == 5));
        }
        return new(found, next, unread);
    }

    /// <summary>[false], or [true, ["token"]] when there's more. False when it's neither, or when something that isn't rows is in
    /// the place of the rows: the shape changed.</summary>
    private static bool Next(JsonElement list, out string? token)
    {
        token = null;
        var paging = list.At(1);
        // Yes and no can also come as 1 and 0.
        if ((paging.At(0).Bool ?? paging.At(0).Num switch { 0 => false, 1 => true, _ => (bool?)null }) is not { } more) return false;
        if (list.At(2) is { Exists: true, IsArray: false }) return false;
        if (!more) return true;
        token = paging.At(1).At(0).Str;
        return !string.IsNullOrEmpty(token);
    }

    /// <summary>The same values can come as numbers or as text.</summary>
    private static string? Number(JsonElement e) => (e.Str ?? (e.ValueKind == JsonValueKind.Number ? e.GetRawText() : "")) is var s && IsId(s) ? s : null;
    /// <summary>["123"]</summary>
    private static string? Id(JsonElement e) => Number(e.At(0));

    /// <summary>Milliseconds since 1970, between 2010 and 2100.</summary>
    private static DateTime? Moment(JsonElement e)
    {
        var n = e.Num ?? (double.TryParse(e.Str, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0);
        return n is > 1_262_304_000_000 and < 4_102_444_800_000 ? DateTime.UnixEpoch.AddMilliseconds(n) : null;
    }

    // ---- Sign-in

    private static readonly HashSet<string> SignInNames = ["SID", "HSID", "SSID", "APISID", "SAPISID", "SIDCC",
        .. new[] { "PSID", "PSIDTS", "PSIDCC", "PSIDRTS", "PAPISID" }.SelectMany(n => new[] { "__Secure-1" + n, "__Secure-3" + n })];

    /// <summary>Google's sign-in cookies, and Classroom's own. `google` is what every Google site gets and `classroom` what
    /// Classroom gets, which is the same and its own on top. What Google sets for ads and its other products is left out.</summary>
    public static Dictionary<string, string> Cookies(IReadOnlyDictionary<string, string> google, IReadOnlyDictionary<string, string> classroom) =>
        classroom.Where(c => SignInNames.Contains(c.Key) || !google.TryGetValue(c.Key, out var shared) || shared != c.Value).ToDictionary(c => c.Key, c => c.Value);

    public static bool IsSignedIn(IReadOnlyDictionary<string, string> jar) => jar.ContainsKey("SID") || jar.ContainsKey("__Secure-1PSID");

    /// <summary>Google addresses ignore case.</summary>
    public static string Mark(string email) => SchoolText.Fingerprint(email.ToLowerInvariant());

    private static readonly HashSet<string> Personal = ["gmail.com", "googlemail.com", "outlook.com", "hotmail.com", "icloud.com", "yahoo.com", "me.com", "live.com"];

    /// <summary>An account anyone can make, not one a school runs.</summary>
    public static bool IsPersonal(string email) => Personal.Contains(email[(email.LastIndexOf('@') + 1)..].ToLowerInvariant());
}
