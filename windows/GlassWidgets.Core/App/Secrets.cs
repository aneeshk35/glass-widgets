using System.Text.Json;

namespace GlassWidgets;

/// <summary>Locks bytes so only this Windows user can read them. The Windows app sets the real one (DPAPI).</summary>
public interface IProtector
{
    byte[] Protect(byte[] data);
    byte[] Unprotect(byte[] data);
}

public sealed record KeyField(string Id, string Label, bool Secret = true, string Placeholder = "", bool Optional = false);

/// <summary>A service that needs a key the person pastes on the Accounts page.</summary>
public sealed record ServiceKey(string Id, string Title, string Detail, string Page, params KeyField[] Fields)
{
    private static readonly KeyField Key = new("key", "Key");

    public static readonly ServiceKey OpenRouter = new("openRouter", "OpenRouter", "Provider Bills and Credits Left. A management key also shows your balance.", "https://openrouter.ai/settings/keys", Key);
    public static readonly ServiceKey XAI = new("xai", "xAI", "Provider Bills and Credits Left. Use a management key, not a normal API key.", "https://console.x.ai", Key, new KeyField("team", "Team ID", false));
    public static readonly ServiceKey AnthropicAdmin = new("anthropicAdmin", "Anthropic admin", "Provider Bills. Only organizations can create admin keys.", "https://platform.claude.com/settings/admin-keys", Key);
    public static readonly ServiceKey OpenAIAdmin = new("openAIAdmin", "OpenAI admin", "Provider Bills. Only organization owners can create admin keys.", "https://platform.openai.com/settings/organization/admin-keys", Key);
    public static readonly ServiceKey Vercel = new("vercel", "Vercel", "Deploy Board.", "https://vercel.com/account/settings/tokens", Key);
    public static readonly ServiceKey Sentry = new("sentry", "Sentry", "Error Pulse. Give it only the event:read scope.", "https://sentry.io/settings/account/api/auth-tokens/",
        new KeyField("key", "Token"), new KeyField("org", "Organization slug", false, "my-team"), new KeyField("host", "Server", false, "sentry.io", true));
    public static readonly ServiceKey Langfuse = new("langfuse", "Langfuse", "Production LLM Pulse.", "https://cloud.langfuse.com",
        new KeyField("public", "Public key", false, "pk-lf-…"), new KeyField("key", "Secret key"), new KeyField("host", "Server", false, "cloud.langfuse.com", true));
    public static readonly ServiceKey Linear = new("linear", "Linear", "Next Ticket, beside your GitHub issues.", "https://linear.app/settings/account/security", Key);
    public static readonly ServiceKey HuggingFace = new("huggingFace", "Hugging Face", "Credits Left.", "https://huggingface.co/settings/tokens", Key);
    public static readonly ServiceKey Runpod = new("runpod", "Runpod", "Credits Left. Read-only access is enough.", "https://console.runpod.io/user/settings", Key);

    public static readonly ServiceKey[] All = [OpenRouter, XAI, AnthropicAdmin, OpenAIAdmin, Vercel, Sentry, Langfuse, Linear, HuggingFace, Runpod];

    public bool Equals(ServiceKey? other) => other?.Id == Id;
    public override int GetHashCode() => Id.GetHashCode();
}

/// <summary>Keys and private addresses, encrypted for this Windows user and kept nowhere else. Any thread.</summary>
public static class Secrets
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, Dictionary<string, string>> Cache = [];
    public static IProtector? Protector { get; set; }

    /// <summary>A key was added, changed or removed. Raised on whichever thread changed it.</summary>
    public static event Action? Changed;

    private static string PathOf(string name)
    {
        if (name.Length == 0 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) throw new ArgumentException("bad secret name", nameof(name));
        return Path.Combine(AppPaths.Data, "keys", name + ".bin");
    }

    public static bool Has(ServiceKey key) => Get(key) != null;
    public static Dictionary<string, string>? Get(ServiceKey key) => Get(key.Id);

    /// <summary>The saved values, or null when there are none (or they can't be unlocked).</summary>
    public static Dictionary<string, string>? Get(string name)
    {
        lock (Gate)
        {
            if (Cache.TryGetValue(name, out var known)) return new(known);
            if (Protector == null) return null;
            try
            {
                var path = PathOf(name);
                if (!File.Exists(path)) return null;
                var values = JsonSerializer.Deserialize<Dictionary<string, string>>(Protector.Unprotect(File.ReadAllBytes(path)));
                if (values == null) return null;
                Cache[name] = values;
                return new(values);
            }
            catch { return null; }
        }
    }

    public static bool Set(ServiceKey key, Dictionary<string, string> values) => Set(key.Id, values);

    public static bool Set(string name, Dictionary<string, string> values)
    {
        var clean = values.Select(v => (v.Key, Value: v.Value.Trim())).Where(v => v.Value.Length > 0).ToDictionary(v => v.Key, v => v.Value);
        lock (Gate)
        {
            if (Protector == null) return false;
            try { if (!AppPaths.WriteSafely(PathOf(name), Protector.Protect(JsonSerializer.SerializeToUtf8Bytes(clean)))) return false; }
            catch { return false; }
            Cache[name] = clean;
        }
        Changed?.Invoke();
        return true;
    }

    public static void Remove(ServiceKey key) => Remove(key.Id);

    public static void Remove(string name)
    {
        lock (Gate)
        {
            Cache.Remove(name);
            try { File.Delete(PathOf(name)); } catch { }
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// "https://sentry.example.com:9000" from what was typed as the server, or the fallback when nothing was.
    /// Null when it can't be used: a key must never go to another server than the one meant.
    /// </summary>
    public static string? Server(string? typed, string fallback)
    {
        var text = (typed ?? "").Trim();
        if (text.Length == 0) return "https://" + fallback;
        static bool Local(string host) => host is "localhost" or "127.0.0.1";
        var bare = !text.Contains("://");
        if (!Uri.TryCreate(bare ? "https://" + text : text, UriKind.Absolute, out var u)) return null;
        var host = u.Host.ToLowerInvariant();
        if (host.Length == 0 || u.UserInfo.Length > 0 || host.Any(c => c is '%' or ',' || char.IsWhiteSpace(c))) return null;
        var scheme = bare && Local(host) ? "http" : u.Scheme;
        if (scheme != "https" && !(scheme == "http" && Local(host))) return null;
        return $"{scheme}://{host}" + (u.IsDefaultPort || u.Port < 0 ? "" : $":{u.Port}");
    }
}
