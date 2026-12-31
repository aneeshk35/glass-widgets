using System.Globalization;
using System.Net;
using System.Text;

namespace GlassWidgets.Features.School;

/// <summary>What a request to a school site came to.</summary>
public abstract record SchoolReply
{
    /// <summary>Path is where the page really came from, after any redirects within the site.</summary>
    public sealed record Page(int Status, string Path, byte[] Body) : SchoolReply;
    /// <summary>The site sent us somewhere else, which for these sites means signing in.</summary>
    public sealed record Elsewhere : SchoolReply;
    public sealed record Offline : SchoolReply;

    private SchoolReply() { }
}

/// <summary>The requests a check can make. SchoolSite is the real one.</summary>
public interface ISchoolSite
{
    Task<SchoolReply> Get(Uri url, string label);
    Task<SchoolReply> Ask(ClassroomCall call, Uri url, byte[] form);
    /// <summary>Cookies the site renewed during these requests. In memory only.</summary>
    IReadOnlyDictionary<string, string> Renewed { get; }
}

/// <summary>
/// Read-only requests to one site with that site's own cookies. Always https, and a redirect to any other host or port stops
/// there. Pages are fetched with GET; the one thing that can be posted is a ClassroomCall, and those only read.
/// </summary>
public sealed class SchoolSite : ISchoolSite
{
    private const int Limit = 12 << 20;
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(5), ConnectTimeout = TimeSpan.FromSeconds(20),
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly HttpClient _client;
    private readonly bool _offline;
    private readonly Uri _origin;
    private readonly bool _keeps;
    private readonly string _agent;
    private readonly Action<string> _note;
    private readonly Dictionary<string, string> _jar, _renewed = [];

    /// <summary>Only the host and port of `origin` are ever asked. With `keeps`, cookies the site renews are used from then on;
    /// Google's never are. `through` is for tests, which have no network.</summary>
    public SchoolSite(Uri origin, IReadOnlyDictionary<string, string> cookies, string agent, bool keeps, Action<string> note, HttpMessageHandler? through = null)
    {
        _client = through == null ? Client : new HttpClient(through) { Timeout = Timeout.InfiniteTimeSpan };
        _offline = through == null && AppPaths.IsTemporary;      // tests and drawings never use the network
        (_origin, _agent, _keeps, _note) = (origin, agent, keeps && origin.Host != GoogleClassroom.Host, note);
        _jar = cookies.Where(c => IsPlain(c.Key) && !c.Key.Contains('=') && IsPlain(c.Value)).ToDictionary(c => c.Key, c => c.Value);
    }

    public IReadOnlyDictionary<string, string> Renewed => _renewed;

    /// <summary>Nothing that could end the cookie, or the header.</summary>
    private static bool IsPlain(string s) => s.All(c => c is >= ' ' and < '\x7F' and not ';');

    private static bool Same(Uri a, Uri b) => a.Scheme == "https" && b.Scheme == "https" && a.UserInfo.Length == 0 && a.Port == b.Port && a.Host.Equals(b.Host, StringComparison.OrdinalIgnoreCase);

    public Task<SchoolReply> Get(Uri url, string label) => Send(url, null, label);

    /// <summary>Asks Classroom's data service one of its two questions.</summary>
    public Task<SchoolReply> Ask(ClassroomCall call, Uri url, byte[] form)
    {
        var id = GoogleClassroom.RpcId(call);
        var ok = id != null && Same(url, new Uri(GoogleClassroom.Home)) && url.AbsolutePath.EndsWith("/data/batchexecute", StringComparison.Ordinal)
            && url.Query.TrimStart('?').Split('&').Where(q => q.StartsWith("rpcids=", StringComparison.Ordinal)).SequenceEqual(["rpcids=" + id])
            && GoogleClassroom.IsForm(call, form);
        return ok ? Send(url, form, "classroom " + call.ToString().ToLowerInvariant()) : Task.FromResult<SchoolReply>(new SchoolReply.Elsewhere());
    }

    private async Task<SchoolReply> Send(Uri url, byte[]? form, string label)
    {
        if (!Same(url, _origin)) return new SchoolReply.Elsewhere();
        if (_offline) return new SchoolReply.Offline();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            var at = url;
            for (var hop = 0; hop < 12; hop++)
            {
                using var request = Request(at, form);
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token);
                Keep(response, at);
                var status = (int)response.StatusCode;
                if (status is >= 300 and < 400)
                {
                    // A question that's sent elsewhere isn't asked again there.
                    if (form == null && response.Headers.Location is { } to && Allowed(new Uri(at, to), _origin) is { } next) { at = next; continue; }
                    _note($"{label}: {status} to another site");
                    return new SchoolReply.Elsewhere();
                }
                if (await Read(response, stop.Token) is not { } data) { _note($"{label}: {status}, too large"); return new SchoolReply.Offline(); }
                _note($"{label}: {status}, {data.Length} bytes{(at.AbsolutePath == url.AbsolutePath ? "" : ", redirected")}");
                return new SchoolReply.Page(status, at.AbsolutePath, data);
            }
            _note($"{label}: redirected round and round");
            return new SchoolReply.Page(508, url.AbsolutePath, []);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or InvalidDataException or InvalidOperationException or FormatException)
        {
            _note($"{label}: no reply ({(e is HttpRequestException h ? h.HttpRequestError.ToString() : e.GetType().Name)})");
            return new SchoolReply.Offline();
        }
    }

    private HttpRequestMessage Request(Uri url, byte[]? form)
    {
        var r = new HttpRequestMessage(form == null ? HttpMethod.Get : HttpMethod.Post, url);
        void Set(string name, string value) => r.Headers.TryAddWithoutValidation(name, value);
        if (_jar.Count > 0) Set("Cookie", string.Join("; ", _jar.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}")));
        if (_agent.Length > 0) Set("User-Agent", _agent);
        Set("Accept", form == null ? "text/html,application/xhtml+xml;q=0.9,*/*;q=0.8" : "*/*");
        Set("Accept-Language", "en-US,en;q=0.9");
        if (form == null) return r;
        Set("Origin", _origin.GetLeftPart(UriPartial.Authority));
        Set("Referer", _origin.GetLeftPart(UriPartial.Authority) + "/");
        Set("X-Same-Domain", "1");
        r.Content = new ByteArrayContent(form);
        r.Content.Headers.TryAddWithoutValidation("Content-Type", "application/x-www-form-urlencoded;charset=UTF-8");
        return r;
    }

    private static async Task<byte[]?> Read(HttpResponseMessage r, CancellationToken stop)
    {
        await using var s = await r.Content.ReadAsStreamAsync(stop);
        using var all = new MemoryStream();
        var chunk = new byte[64 << 10];
        for (int n; (n = await s.ReadAsync(chunk, stop)) > 0;)
        {
            if (all.Length + n > Limit) return null;
            all.Write(chunk, 0, n);
        }
        return all.ToArray();
    }

    /// <summary>Where a redirect may go: the same host and port over https, or nowhere.</summary>
    public static Uri? Allowed(Uri target, Uri origin)
    {
        if (!target.IsAbsoluteUri || target.UserInfo.Length > 0) return null;
        // Sites behind a proxy sometimes name themselves with http. Ask over https all the same.
        if (target.Scheme == "http" && target.IsDefaultPort) target = new UriBuilder(target) { Scheme = "https", Port = origin.Port }.Uri;
        return Same(target, origin) ? target : null;
    }

    /// <summary>Home Access hands out a fresh sign-in ticket halfway through its life. The sign-in window's copy doesn't see the
    /// one sent here, so it has to be used here or the sign-in would run out anyway.</summary>
    private void Keep(HttpResponseMessage response, Uri url)
    {
        if (!_keeps || !response.Headers.TryGetValues("Set-Cookie", out var lines)) return;
        foreach (var line in lines)
        {
            if (Fresh(line, url.Host, DateTime.UtcNow) is not var (name, value) || !_jar.ContainsKey(name)) continue;
            _jar[name] = value;
            _renewed[name] = value;
        }
    }

    /// <summary>The name and value of a Set-Cookie line, or null when it takes the cookie away, has run out, is for another site
    /// or can't be sent back.</summary>
    public static (string Name, string Value)? Fresh(string line, string host, DateTime now)
    {
        var parts = line.Split(';', StringSplitOptions.TrimEntries);
        var eq = parts[0].IndexOf('=');
        if (eq <= 0) return null;
        string name = parts[0][..eq].Trim(), value = parts[0][(eq + 1)..].Trim();
        if (value.Length == 0 || !IsPlain(name) || !IsPlain(value)) return null;
        DateTime? ends = null;
        var aged = false;
        foreach (var part in parts.Skip(1))
        {
            var at = part.IndexOf('=');
            if (at < 0) continue;
            string key = part[..at].Trim().ToLowerInvariant(), text = part[(at + 1)..].Trim();
            // An age counts before a date.
            if (key == "max-age" && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var seconds)) { aged = true; ends = seconds > 0 ? now.AddSeconds(Math.Min(seconds, 1e9)) : now; }
            else if (key == "expires" && !aged) ends = DateText.Parse(text.Replace('-', ' ')) ?? ends;
            else if (key == "domain" && text.TrimStart('.') is { Length: > 0 } domain && !("." + host).EndsWith("." + domain, StringComparison.OrdinalIgnoreCase)) return null;
        }
        return ends <= now ? null : (name, value);
    }
}

/// <summary>A plain record of the last checks, so one that comes back empty can be explained: status codes, sizes and counts.
/// Never titles, class names, grades, addresses or cookies.</summary>
public static class SchoolLog
{
    private static readonly Lock Gate = new();
    public static string FilePath => AppPaths.File("school-check.log");

    public static void Note(string line)
    {
        // Made-up checks don't belong in it.
        if (AppPaths.IsTemporary) return;
        lock (Gate)
        {
            try
            {
                var lines = File.Exists(FilePath) && new FileInfo(FilePath).Length < 1 << 20 ? File.ReadAllLines(FilePath) : [];
                var all = lines.Append($"{DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)} {line}").TakeLast(300);
                AppPaths.WriteSafely(FilePath, Encoding.UTF8.GetBytes(string.Join('\n', all) + "\n"));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public static void Delete() { lock (Gate) { try { File.Delete(FilePath); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } } }
}
