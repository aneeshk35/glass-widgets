namespace GlassWidgets.Features.Accounts;

/// <summary>AI services whose usage can be read from an account.</summary>
public enum AiSite { Claude, ChatGpt, Grok, GrokBot }

public static class AiSites
{
    public static readonly AiSite[] All = [AiSite.Claude, AiSite.ChatGpt, AiSite.Grok, AiSite.GrokBot];

    /// <summary>Saved in settings, the same as on the Mac, so never rename one.</summary>
    public static string Id(this AiSite s) => s switch { AiSite.Claude => "claude", AiSite.ChatGpt => "chatgpt", AiSite.Grok => "grok", _ => "grokBot" };
    public static string Title(this AiSite s) => s switch { AiSite.Claude => "Claude", AiSite.ChatGpt => "ChatGPT", AiSite.Grok => "Grok", _ => "Grok Bot" };

    /// <summary>The site that's asked, and the only one its sign-in goes to. Grok Bot is made by the Cursor team, and its
    /// usage is metered on the Cursor account.</summary>
    public static string Domain(this AiSite s) => s switch { AiSite.Claude => "claude.ai", AiSite.ChatGpt => "chatgpt.com", AiSite.Grok => "grok.com", _ => "cursor.com" };
    public static string Origin(this AiSite s) => $"https://{s.Domain()}/";

    public static string SignInPage(this AiSite s) => s switch
    {
        AiSite.Claude => "https://claude.ai/login", AiSite.ChatGpt => "https://chatgpt.com/auth/login", AiSite.Grok => "https://accounts.x.ai/sign-in?redirect=grok-com", _ => "https://cursor.com/dashboard",
    };

    /// <summary>What the app window says this service can show.</summary>
    public static string Summary(this AiSite s) => s switch
    {
        AiSite.Claude => "Session and weekly usage", AiSite.ChatGpt => "Codex 5-hour and weekly usage. Chat has no usage meter.", AiSite.Grok => "Queries left", _ => "Weekly usage of the Grok Bot app. Sign in with your Cursor account.",
    };

    /// <summary>The cookie a site sets once you're signed in. Without it there's nothing to ask.</summary>
    public static bool IsSessionCookie(this AiSite s, string name) => s switch
    {
        AiSite.Claude => name == "sessionKey", AiSite.ChatGpt => name.StartsWith("__Secure-next-auth.session-token", StringComparison.Ordinal), AiSite.Grok => name is "sso" or "sso-rw", _ => name == "WorkosCursorSessionToken",
    };

    // ---- Services the person switched off. Every AI widget leaves them out.

    private const string HiddenKey = "hiddenAISites";
    public static event Action? ShownChanged;

    public static bool Shows(AiSite s) => !Prefs.Get<string[]>(HiddenKey, []).Contains(s.Id());

    public static void SetShows(AiSite s, bool shown)
    {
        var hidden = Prefs.Get<string[]>(HiddenKey, []).Where(h => h != s.Id());
        Prefs.Set(HiddenKey, (shown ? hidden : hidden.Append(s.Id())).Order(StringComparer.Ordinal).ToArray());
        ShownChanged?.Invoke();
    }
}
