using System.Net;
using System.Text;
using System.Text.Json;

namespace GlassWidgets;

/// <summary>Plain web requests for widgets. Never logs addresses, headers or replies, keeps no cookies, and
/// doesn't carry keys along when a reply redirects to another site.</summary>
public static class Net
{
    public sealed record Reply(int Status, byte[] Data, Dictionary<string, string> Headers)   // lower-case names
    {
        public bool Ok => Status is >= 200 and < 300;
        public string Text => Encoding.UTF8.GetString(Data);
        /// <summary>The parsed reply; an Undefined element when it isn't JSON, which the J helpers read as "nothing there".</summary>
        public JsonElement Json => J.Parse(Data);
    }

    /// <summary>Tests put a stand-in here; null means the real network.</summary>
    public static Func<HttpRequestMessage, Task<Reply?>>? Stub { get; set; }

    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5), ConnectTimeout = TimeSpan.FromSeconds(15),
    }) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>Null when there's no connection. `body` is sent as JSON. Only local tools (Ollama, Docker) may use http.</summary>
    public static async Task<Reply?> Send(string url, string method = "GET", Dictionary<string, string>? headers = null, object? body = null,
        double timeout = 20, int limit = 32 << 20)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !Allowed(uri)) return null;
        if (AppPaths.IsTemporary && Stub == null) return null;      // tests and drawings never use the network
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
        try
        {
            for (var hop = 0; hop < 6; hop++)
            {
                using var request = new HttpRequestMessage(new HttpMethod(method), uri);
                request.Headers.TryAddWithoutValidation("Accept", "application/json");
                request.Headers.TryAddWithoutValidation("User-Agent", "GlassWidgets");
                if (body != null) request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body)) { Headers = { { "Content-Type", "application/json" } } };
                foreach (var (k, v) in headers ?? [])
                {
                    request.Headers.Remove(k);
                    if (!request.Headers.TryAddWithoutValidation(k, v)) request.Content?.Headers.TryAddWithoutValidation(k, v);
                }
                if (Stub != null) return await Stub(request);
                using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } to)
                {
                    var next = to.IsAbsoluteUri ? to : new Uri(uri, to);
                    if (method is "GET" or "HEAD" && MayFollow(uri, next, headers is { Count: > 0 })) { uri = next; continue; }
                }
                var data = await Read(response, limit, stop.Token);
                if (data == null) return null;
                var fields = new Dictionary<string, string>();
                foreach (var h in response.Headers.Concat(response.Content.Headers)) fields[h.Key.ToLowerInvariant()] = string.Join(", ", h.Value);
                return new Reply((int)response.StatusCode, data, fields);
            }
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or InvalidDataException or InvalidOperationException or FormatException) { return null; }
    }

    /// <summary>A redirect keeps to the same server when there are headers, and never leads from the web to a program on this PC.</summary>
    internal static bool MayFollow(Uri from, Uri to, bool headers) =>
        Allowed(to) && ((to.Host == from.Host && to.Scheme == from.Scheme && to.Port == from.Port) || (!headers && to.Scheme == "https" && (from.IsLoopback || !to.IsLoopback)));

    private static bool Allowed(Uri u) => u.UserInfo.Length == 0 && (u.Scheme == "https" || (u.Scheme == "http" && u.Host is "127.0.0.1" or "localhost" or "[::1]"));

    private static async Task<byte[]?> Read(HttpResponseMessage r, int limit, CancellationToken stop)
    {
        await using var s = await r.Content.ReadAsStreamAsync(stop);
        using var all = new MemoryStream();
        var chunk = new byte[64 << 10];
        for (int n; (n = await s.ReadAsync(chunk, stop)) > 0;)
        {
            all.Write(chunk, 0, n);
            if (all.Length > limit) return null;
        }
        return all.ToArray();
    }
}

/// <summary>Reads JSON that may not have the shape it should: anything missing or of the wrong type is null.</summary>
public static class J
{
    public static JsonElement Parse(ReadOnlySpan<byte> data)
    {
        // Windows PowerShell and older editors put this mark at the start of UTF-8 files.
        if (data.StartsWith("\uFEFF"u8)) data = data[3..];
        try { var r = new Utf8JsonReader(data, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }); return JsonElement.ParseValue(ref r); }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return default; }
    }

    public static JsonElement Parse(string text) => Parse(Encoding.UTF8.GetBytes(text));

    extension(JsonElement e)
    {
        /// <summary>A member of an object, by path: `Get("a", "b")`. Undefined when any step is missing.</summary>
        public JsonElement Get(params ReadOnlySpan<string> path)
        {
            foreach (var p in path) { if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e)) return default; }
            return e;
        }
        public JsonElement At(int i) => e.ValueKind == JsonValueKind.Array && i >= 0 && i < e.GetArrayLength() ? e[i] : default;
        public bool Exists => e.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
        public bool IsArray => e.ValueKind == JsonValueKind.Array;
        public bool IsObject => e.ValueKind == JsonValueKind.Object;
        /// <summary>The one that can throw (InvalidOperationException): JavaScript programs cut text in the middle of an emoji, and .NET won't read half of one.</summary>
        public string? Str => e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        /// <summary>The same, but text that can't be read counts as missing. For chat logs, where one bad line mustn't hide the rest.</summary>
        public string? Words { get { try { return e.Str; } catch (InvalidOperationException) { return null; } } }
        public double? Num => e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out var d) ? d : null;
        public long? Int => e.ValueKind != JsonValueKind.Number ? null : e.TryGetInt64(out var l) ? l : e.TryGetDouble(out var d) && Math.Abs(d) < 9e18 ? (long)d : null;
        public bool? Bool => e.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
        /// <summary>A date from ISO text, or a Unix time in seconds or milliseconds. UTC.</summary>
        public DateTime? Date => e.Str is { } s ? DateText.Parse(s) : e.Num is { } n ? DateText.FromUnix(n) : null;
        public IEnumerable<JsonElement> Items => e.ValueKind == JsonValueKind.Array ? e.EnumerateArray() : [];
        public IEnumerable<JsonProperty> Members => e.ValueKind == JsonValueKind.Object ? e.EnumerateObject() : [];
    }
}
