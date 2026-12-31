using System.Text.Json;

namespace GlassWidgets.Features.Ops;

/// <summary>
/// Every GitHub request here goes through the person's own `gh`, so this app never sees a token.
/// Knows who is signed in and when a rate limit ends, so three widgets don't each find out.
/// </summary>
internal static class GitHubOps
{
    /// <param name="Partial">GitHub left something out, usually an organization that wants single sign-on again.</param>
    public sealed record Reply(JsonElement Data, bool Partial);

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, DateTime> Limits = [];
    private static readonly Dictionary<string, string> Quiet = new() { ["GH_PROMPT_DISABLED"] = "1", ["GH_NO_UPDATE_NOTIFIER"] = "1" };
    private static (string Name, DateTime At)? _login;
    private static Task<Got<string>>? _checking;

    /// <summary>The signed-in person's name, from one check shared by every widget here.</summary>
    public static async Task<Got<string>> Viewer()
    {
        Task<Got<string>> task;
        lock (Gate)
        {
            if (_login is { } known && DateTime.UtcNow - known.At < TimeSpan.FromMinutes(10)) return known.Name;
            task = _checking ??= Task.Run(Ask);
        }
        try { return await task; }
        finally { lock (Gate) { if (_checking == task) _checking = null; } }

        static async Task<Got<string>> Ask()
        {
            var r = await GraphQL("query { viewer { login } }");
            if (r.Problem is { } p) return p;
            if (OpsText.Filled(r.Value.Data.Get("viewer", "login")) is not { } name) return new OpsProblem(OpsKind.Failed, "GitHub");
            lock (Gate) _login = (name, DateTime.UtcNow);
            return name;
        }
    }

    private static OpsProblem? Blocked(string resource)
    {
        lock (Gate) return Limits.TryGetValue(resource, out var until) && until > DateTime.UtcNow ? new OpsProblem(OpsKind.Limited, "GitHub", Until: until) : null;
    }

    public static async Task<Got<Reply>> GraphQL(string query, params (string Name, string Value)[] variables)
    {
        if (Blocked("graphql") is { } p) return p;
        // Through the input, not the command line: queries are long, full of quotes, and hold text from elsewhere.
        var body = JsonSerializer.Serialize(new { query, variables = variables.ToDictionary(v => v.Name, v => v.Value) });
        if (await Shell.Run("gh", ["api", "graphql", "--input", "-"], env: Quiet, input: body, timeout: 25) is not { } o) return Missing();
        // A reply can carry both data and errors, and then gh exits with 1.
        if (!o.TimedOut && ReadReply(o.Json) is { } reply) return reply;
        return await Settle(Classify(o), "graphql");
    }

    /// <summary>`jq` trims the reply before it reaches this app; GitHub's own are many times larger.</summary>
    public static async Task<Got<JsonElement>> Rest(string path, string? jq = null, string method = "GET")
    {
        if (Blocked("core") is { } p) return p;
        string[] args = ["api", path, "--method", method, "-H", "X-GitHub-Api-Version: 2022-11-28"];
        if (jq != null) args = [.. args, "--jq", jq];
        if (await Shell.Run("gh", args, env: Quiet, timeout: 25) is not { } o) return Missing();
        return o.Ok ? o.Json : await Settle(Classify(o), "core");
    }

    /// <summary>Not installed, or there but not something that can be started safely.</summary>
    private static OpsProblem Missing() => Shell.Which("gh") == null ? new(OpsKind.NoTool, "GitHub")
        : new(OpsKind.Failed, "GitHub", "gh is on this PC but couldn't be started. Install it from cli.github.com.");

    private static async Task<OpsProblem> Settle(OpsProblem p, string resource)
    {
        if (p.Kind == OpsKind.SignedOut) lock (Gate) _login = null;
        if (p.Kind != OpsKind.Limited) return p;
        var until = DateTime.UtcNow.AddSeconds(120);
        // Asking how much is left is free. With requests left it's the short, unannounced kind of limit.
        if (await Shell.Run("gh", ["api", "rate_limit"], env: Quiet) is { Ok: true } o && o.Json.Get("resources", resource) is var r
            && OpsText.Whole(r.Get("remaining")) == 0 && r.Get("reset").Date is { } reset)
            until = reset > DateTime.UtcNow.AddSeconds(30) ? reset : DateTime.UtcNow.AddSeconds(30);
        lock (Gate) Limits[resource] = until;
        return p with { Until = until };
    }

    /// <summary>The data of a GraphQL reply, or null when it holds none worth using.</summary>
    public static Reply? ReadReply(JsonElement root)
    {
        var data = root.Get("data");
        if (!data.Members.Any(m => m.Value.Exists)) return null;
        var errors = root.Get("errors").Items.ToList();
        return errors.Any(e => e.Get("type").Str == "RATE_LIMITED") ? null : new Reply(data, errors.Count > 0);
    }

    private static readonly string[] Network = ["error connecting to", "dial tcp", "no such host", "connection refused", "connection reset", "i/o timeout",
        "network is unreachable", "tls handshake", "proxyconnect", "context deadline exceeded", "connectex:", "wsarecv:", "wsasend:"];

    public static OpsProblem Classify(Shell.Output o)
    {
        if (o.TimedOut) return new(OpsKind.Offline, "GitHub", "GitHub took too long to answer. It will try again by itself.");
        // gh ends with 4 when it has no account at all.
        if (o.Status == 4) return new(OpsKind.SignedOut, "GitHub");
        var err = o.Err.ToLowerInvariant();
        if (err.Contains("http 401") || err.Contains("bad credentials")) return new(OpsKind.SignedOut, "GitHub");
        if (err.Contains("rate limit") || o.Out.Contains("RATE_LIMITED")) return new(OpsKind.Limited, "GitHub");
        if (Network.Any(err.Contains)) return new(OpsKind.Offline, "GitHub");
        var at = err.IndexOf("http ", StringComparison.Ordinal);
        int? status = at >= 0 && int.TryParse(err.AsSpan(at + 5, Math.Min(3, err.Length - at - 5)), out var n) ? n : null;
        return new(OpsKind.Failed, "GitHub", status >= 500 ? "GitHub is having trouble. It will try again by itself." : null, Reason: Refusal(o.Json), Http: status);
    }

    /// <summary>GitHub's own reason for turning an action down, or null.</summary>
    public static string? Refusal(JsonElement root) => OpsText.Filled(root.Get("errors").At(0).Get("message")) ?? OpsText.Filled(root.Get("message"));
}
