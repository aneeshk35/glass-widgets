using System.Text.Json;

namespace GlassWidgets.Features.Accounts;

/// <summary>
/// One request to a service's own site, made inside a page of that site. With TokenFrom, the page first reads that
/// address and sends the accessToken it finds along; the token never leaves the page.
/// </summary>
public sealed record SiteRequest(string Path, string Method = "GET", string? Body = null, string? TokenFrom = null);

/// <summary>Status 0 means no answer. AtToken: the reply is from TokenFrom, because that step didn't work. Html: a web page
/// came back instead of data. Blocked: the site's own bot check or region page.</summary>
public sealed record SiteReply(int Status, string Body = "", bool Html = false, bool Blocked = false, bool AtToken = false)
{
    public JsonElement Json => J.Parse(Body);
}

public enum CheckResult
{
    Ok,
    /// <summary>Signed in, but the numbers weren't in a shape we know, or the usage call failed.</summary>
    Unreadable,
    SignedOut,
    /// <summary>No connection, or a reply that doesn't say either way.</summary>
    Failed,
    /// <summary>Turned away by the site's bot check or a region block, often because of a VPN. Not a sign-in problem.</summary>
    Blocked,
    /// <summary>The service said to slow down.</summary>
    Throttled,
}

/// <summary>PlanKnown is false when the check couldn't tell the plan, so the saved label stays.</summary>
public sealed record CheckOutcome(CheckResult Result, IReadOnlyList<UsageWindow>? Windows = null, string? Plan = null, bool PlanKnown = false, string? Note = null)
{
    public static readonly CheckOutcome Unreadable = new(CheckResult.Unreadable), SignedOut = new(CheckResult.SignedOut), Failed = new(CheckResult.Failed), Blocked = new(CheckResult.Blocked), Throttled = new(CheckResult.Throttled);
}

/// <summary>Asks a service for its usage numbers the way its own settings page does. `ask` makes the requests.</summary>
public static class UsageClient
{
    /// <summary>Grok's chat modes, each with its own allowance.</summary>
    public static readonly string[] GrokModes = ["auto", "fast", "expert", "heavy"];

    public static Task<CheckOutcome> Check(AiSite site, Func<SiteRequest, Task<SiteReply>> ask, DateTime? now = null) => site switch
    {
        AiSite.Claude => Claude(ask), AiSite.ChatGpt => ChatGpt(ask, now ?? DateTime.UtcNow), AiSite.Grok => Grok(ask, now ?? DateTime.UtcNow), _ => GrokBot(ask, now ?? DateTime.UtcNow),
    };

    private static async Task<CheckOutcome> Claude(Func<SiteRequest, Task<SiteReply>> ask)
    {
        var first = await ask(new SiteRequest("/api/organizations"));
        if (first.Blocked) return CheckOutcome.Blocked;
        if (first.Html) return CheckOutcome.Failed;
        switch (first.Status)
        {
            case 200: break;
            case 401 or 403: return CheckOutcome.SignedOut;
            case 429: return CheckOutcome.Throttled;
            default: return CheckOutcome.Failed;
        }
        if (UsageParsers.ClaudeOrganizations(first.Json) is not { Count: > 0 } orgs) return CheckOutcome.Unreadable;
        // Team members can belong to several organizations; the first one that reports usage counts.
        UsageParsers.ClaudeOrg? empty = null;
        foreach (var org in orgs.Take(4))
        {
            var r = await ask(new SiteRequest($"/api/organizations/{org.Uuid}/usage"));
            if (r.Blocked) return CheckOutcome.Blocked;
            if (r.Status != 200 || r.Html || UsageParsers.Claude(r.Json) is not { } windows) continue;
            if (windows.Count > 0) return new CheckOutcome(CheckResult.Ok, windows, org.Plan, true);
            empty ??= org;
        }
        // "No usage yet" only when a usage reply really said so.
        return empty != null ? new CheckOutcome(CheckResult.Ok, [], empty.Plan, true) : new CheckOutcome(CheckResult.Unreadable, Plan: orgs[0].Plan, PlanKnown: true);
    }

    private static async Task<CheckOutcome> ChatGpt(Func<SiteRequest, Task<SiteReply>> ask, DateTime now)
    {
        const string session = "/api/auth/session";
        var r = await ask(new SiteRequest("/backend-api/wham/usage", TokenFrom: session));
        if (r is { Status: 404, AtToken: false, Html: false }) r = await ask(new SiteRequest("/backend-api/codex/rate_limits", TokenFrom: session));
        if (r.Blocked) return CheckOutcome.Blocked;
        if (r.AtToken) return r.Html ? CheckOutcome.Failed : r.Status switch { 401 or 403 => CheckOutcome.SignedOut, 429 => CheckOutcome.Throttled, _ => CheckOutcome.Failed };
        if (r.Status == 0) return CheckOutcome.Failed;
        if (r is { Status: 200, Html: false }) return UsageParsers.Codex(r.Json, now) is { } read ? new CheckOutcome(CheckResult.Ok, read.Windows, read.Plan, read.Plan != null, read.Note) : CheckOutcome.Unreadable;
        // Signed in (the session gave a token), but no Codex meter for this account.
        if (r is { Status: 403, Html: false }) return new CheckOutcome(CheckResult.Ok, []);
        // The token already proved the sign-in, so any other answer (moved, overloaded) is a reading problem.
        return CheckOutcome.Unreadable;
    }

    private static async Task<CheckOutcome> Grok(Func<SiteRequest, Task<SiteReply>> ask, DateTime now)
    {
        var windows = new List<UsageWindow>();
        int signedOut = 0, blocked = 0, throttled = 0, answered = 0;
        foreach (var mode in GrokModes)
        {
            var r = await ask(new SiteRequest("/rest/rate-limits", "POST", JsonSerializer.Serialize(new { requestKind = "DEFAULT", modelName = mode })));
            if (r.Status == 0) return windows.Count > 0 ? new CheckOutcome(CheckResult.Ok, windows) : CheckOutcome.Failed;
            if (r.Blocked) blocked++;
            else if (r.Html) continue;
            else if (r.Status == 200) { answered++; if (UsageParsers.Grok(r.Json, mode, now) is { } w) windows.Add(w); }
            else if (r.Status == 401 || (r.Status == 403 && NamesTheAccount(r.Body))) signedOut++;
            else if (r.Status == 403) blocked++;
            else if (r.Status == 429) throttled++;
        }
        if (windows.Count > 0) return new CheckOutcome(CheckResult.Ok, windows);
        if (signedOut > 0 && answered == 0) return CheckOutcome.SignedOut;
        if (blocked > 0) return CheckOutcome.Blocked;
        return throttled > 0 ? CheckOutcome.Throttled : answered > 0 ? CheckOutcome.Unreadable : CheckOutcome.Failed;
    }

    /// <summary>Only a refusal that names the account means signed out; any other 403 is the site turning the request away.</summary>
    private static bool NamesTheAccount(string body) =>
        new[] { "blocked-user", "user is blocked", "invalid-credentials", "bad-credentials", "unauthenticated", "session not found" }.Any(w => body.Contains(w, StringComparison.OrdinalIgnoreCase));

    /// <summary>Grok Bot's weekly allowance, from the same status call its own Usage and billing page makes.</summary>
    private static async Task<CheckOutcome> GrokBot(Func<SiteRequest, Task<SiteReply>> ask, DateTime now)
    {
        var r = await ask(new SiteRequest("/api/dashboard/get-sand-usage-status", "POST", "{}"));
        if (r.Blocked) return CheckOutcome.Blocked;
        if (r.Html || r.Status == 0) return CheckOutcome.Failed;
        return r.Status switch
        {
            200 => UsageParsers.GrokBot(r.Json, now) is { } read ? new CheckOutcome(CheckResult.Ok, read.Windows, read.Plan, read.Plan != null, read.Note) : CheckOutcome.Unreadable,
            401 or 403 => CheckOutcome.SignedOut, 429 => CheckOutcome.Throttled, >= 500 => CheckOutcome.Failed, _ => CheckOutcome.Unreadable,
        };
    }

    // ---- The script that runs in the page

    /// <summary>
    /// The script for a request: an expression whose value is a promise of a JSON text that ReadReply understands. The
    /// request goes in as JSON, so nothing in it can be read as code.
    /// </summary>
    public static string Script(SiteRequest request) =>
        "(" + Template + ")(" + JsonSerializer.Serialize(new { path = request.Path, method = request.Method, body = request.Body, token = request.TokenFrom }) + ")";

    private const string Template = """
        async (q) => {
          const stop = new AbortController();
          const timer = setTimeout(() => stop.abort(), 20000);
          const get = async (path, init) => {
            const r = await fetch(path, Object.assign({ credentials: 'include', cache: 'no-store', signal: stop.signal }, init));
            const text = await r.text();
            const html = (r.headers.get('content-type') || '').includes('html') || /^\s*</.test(text);
            const blocked = r.headers.get('cf-mitigated') === 'challenge' || /app-unavailable-in-region/.test(r.url)
              || (html && (r.status === 403 || r.status === 503) && /Just a moment|challenge-platform/.test(text));
            return { status: r.status, text, html, blocked };
          };
          const reply = (r, atToken) => JSON.stringify({ status: r.status, html: r.html, blocked: r.blocked, atToken, body: r.text.slice(0, 262144) });
          let atToken = false;
          try {
            const headers = { 'Accept': 'application/json' };
            if (q.token) {
              atToken = true;
              const s = await get(q.token, { headers: { 'Accept': 'application/json' } });
              if (s.status !== 200 || s.html) return reply(Object.assign(s, { text: '' }), true);
              const session = JSON.parse(s.text);
              const token = session && session.accessToken;
              if (typeof token !== 'string' || !token) return reply({ status: 401, html: false, blocked: false, text: '' }, true);
              headers['Authorization'] = 'Bearer ' + token;
              atToken = false;
            }
            if (q.body) headers['Content-Type'] = 'application/json';
            return reply(await get(q.path, { method: q.method, headers, body: q.body || undefined }), false);
          } catch (e) {
            return JSON.stringify({ status: 0, html: false, blocked: false, atToken, body: '' });
          } finally { clearTimeout(timer); }
        }
        """;

    /// <summary>What the script returned; "no answer" when it isn't what we asked for.</summary>
    public static SiteReply ReadReply(string? json) =>
        J.Parse(json ?? "") is { ValueKind: JsonValueKind.Object } e ? new SiteReply((int)(e.Get("status").Int ?? 0), e.Get("body").Str ?? "", e.Get("html").Bool == true, e.Get("blocked").Bool == true, e.Get("atToken").Bool == true) : new SiteReply(0);
}
