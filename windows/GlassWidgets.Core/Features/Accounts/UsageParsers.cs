using System.Globalization;
using System.Text.Json;

namespace GlassWidgets.Features.Accounts;

/// <summary>What a usage reply said. Note explains why there are no windows, when the reply does.</summary>
public sealed record UsageRead(IReadOnlyList<UsageWindow> Windows, string? Plan, string? Note = null);

/// <summary>
/// Turns each service's usage JSON into windows. These replies are unofficial and change without notice, so every
/// parser checks types, ignores unknown fields, and returns null for a shape it doesn't recognise (shown as "Couldn't
/// read usage") rather than guessing.
/// </summary>
public static class UsageParsers
{
    public sealed record ClaudeOrg(string Uuid, string? Plan, bool Chat);

    /// <summary>claude.ai/api/organizations. Chat organizations come first, since they carry the usage meter.</summary>
    public static List<ClaudeOrg>? ClaudeOrganizations(JsonElement root)
    {
        if (!root.IsArray) return null;
        var orgs = new List<ClaudeOrg>();
        foreach (var o in root.Items)
        {
            if (o.Get("uuid").Str is not { } uuid || !IsSafeId(uuid)) continue;
            var can = o.Get("capabilities").Items.Select(c => c.Str).ToList();
            var tier = o.Get("rate_limit_tier").Str ?? "";
            var plan = can.Contains("claude_max") || tier.Contains("claude_max") ? "Max plan" : can.Contains("claude_pro") || tier.Contains("claude_pro") ? "Pro plan" : can.Contains("raven") ? "Team plan" : null;
            orgs.Add(new ClaudeOrg(uuid, plan, can.Contains("chat")));
        }
        return [.. orgs.Where(o => o.Chat), .. orgs.Where(o => !o.Chat)];
    }

    /// <summary>claude.ai/api/organizations/{uuid}/usage: {five_hour: {utilization 0 to 100, resets_at}, seven_day: …}.</summary>
    public static List<UsageWindow>? Claude(JsonElement root)
    {
        if (!root.IsObject || !(root.TryGetProperty("five_hour", out _) || root.TryGetProperty("seven_day", out _))) return null;
        var windows = new List<UsageWindow>();
        foreach (var (key, label) in new[] { ("five_hour", "Session"), ("seven_day", "Weekly"), ("seven_day_opus", "Weekly Opus"), ("seven_day_sonnet", "Weekly Sonnet") })
            if (root.Get(key, "utilization").Num is { } percent) windows.Add(Percent(key, label, percent, Date(root.Get(key, "resets_at"))));
        // The newer list: [{kind: "weekly_all", percent, resets_at, scope: {model: {display_name}}}]. It only fills gaps.
        foreach (var item in root.Get("limits").Items.Take(12))
        {
            if (item.Get("kind").Str is not { } kind || item.Get("percent").Num is not { } percent) continue;
            var (id, label) = kind switch { "session" or "five_hour" => ("five_hour", "Session"), "weekly_all" => ("seven_day", "Weekly"), _ => ("", "") };
            if (kind == "weekly_scoped" && item.Get("scope", "model", "display_name").Str?.Trim() is { Length: >= 1 and <= 20 } name && !name.Equals("all models", StringComparison.OrdinalIgnoreCase))
                (id, label) = ("weekly_" + name.ToLowerInvariant(), "Weekly " + name);
            if (id.Length == 0 || windows.Any(w => w.Id == id || w.Label == label)) continue;
            windows.Add(Percent(id, label, percent, Date(item.Get("resets_at"))));
        }
        return windows;
    }

    /// <summary>
    /// Codex usage: the reply of chatgpt.com/backend-api/wham/usage, or what Codex itself writes in its session files.
    /// Both have a primary and a secondary window with used_percent, a length and a reset time.
    /// </summary>
    public static UsageRead? Codex(JsonElement root, DateTime now)
    {
        if (!root.IsObject || !new[] { "rate_limit", "rate_limits", "plan_type" }.Any(k => root.TryGetProperty(k, out _))) return null;
        JsonElement[] holders = [root.Get("rate_limit"), root.Get("rate_limits"), root];
        var windows = new List<UsageWindow>();
        foreach (var (name, fallback) in new[] { ("primary", "Codex"), ("secondary", "Codex weekly") })
        {
            var w = holders.SelectMany(h => new[] { h.Get(name + "_window"), h.Get(name) }).FirstOrDefault(e => e.IsObject);
            if ((w.Get("used_percent").Num ?? w.Get("usedPercent").Num) is not { } percent) continue;
            var seconds = w.Get("limit_window_seconds").Num ?? w.Get("window_seconds").Num ?? w.Get("window_minutes").Num * 60;
            var reset = Date(w.Get("reset_at")) ?? Date(w.Get("resets_at")) ?? After(now, w.Get("reset_after_seconds").Num ?? w.Get("resets_in_seconds").Num);
            windows.Add(Percent("codex_" + name, seconds is > 0 ? "Codex " + WindowName(seconds.Value) : fallback, percent, reset));
        }
        return new UsageRead(windows, PlanName(root.Get("plan_type").Str), windows.Count == 0 && root.Get("credits", "unlimited").Bool == true ? "Unlimited" : null);
    }

    /// <summary>grok.com/rest/rate-limits for one mode: {windowSizeSeconds, remainingQueries, totalQueries, waitTimeSeconds?}.</summary>
    public static UsageWindow? Grok(JsonElement root, string mode, DateTime now)
    {
        if (root.Get("remainingQueries").Num is not { } left || root.Get("totalQueries").Num is not { } total || total is not (> 0 and < 1e9) || left < 0 || left > total * 10) return null;
        return new UsageWindow("grok_" + mode, GrokModeName(mode), null, (int)Math.Min(left, total), (int)total, root.Get("waitTimeSeconds").Num is > 0 and var wait ? After(now, wait) : null);
    }

    /// <summary>
    /// Grok Bot's usage status: {usagePercent, nextResetTimestampUtc, sandTrialCredits, grokPlanLabel, cursorPlanName}. No
    /// percentage means the account has no weekly allowance of its own (a team's pool, or no plan).
    /// </summary>
    public static UsageRead? GrokBot(JsonElement root, DateTime now)
    {
        string[] known = ["usagePercent", "nextResetTimestampUtc", "hasAvailableUsage", "hasNonZeroIncludedLimit", "includedLimitZero", "cursorPlanName", "billingBrand", "sandTrialCredits", "currentPeriodStart"];
        if (!root.IsObject || (root.Members.Any() && !known.Any(k => root.TryGetProperty(k, out _)))) return null;
        var windows = new List<UsageWindow>();
        var pooled = root.Get("usesPooledEnterpriseAllowance").Bool == true;
        // Without a plan the percentage only means something during the free trial.
        var hasLimit = root.Get("includedLimitZero").Bool is { } zero ? !zero : root.Get("hasNonZeroIncludedLimit").Bool ?? true;
        var onTrial = !hasLimit && Date(root.Get("sandTrialExpiresAt")) > now;
        if (!pooled && (hasLimit || onTrial) && root.Get("usagePercent").Num is >= 0 and var percent)
            windows.Add(Percent("grokbot_weekly", onTrial ? "Trial" : "Weekly", percent, Date(root.Get("nextResetTimestampUtc"))));
        if (Whole(root.Get("sandTrialCredits", "totalCents")) is > 0 and var total)
        {
            var left = Math.Clamp(Whole(root.Get("sandTrialCredits", "remainingCents")) ?? 0, 0, total);
            windows.Add(new UsageWindow("grokbot_trial", "Trial credit", 1 - left / total));
        }
        return new UsageRead(windows, ReadyPlanName(root.Get("grokPlanLabel").Str) ?? ReadyPlanName(root.Get("cursorPlanName").Str), windows.Count > 0 ? null : pooled ? "Shared team allowance" : !hasLimit ? "No plan" : null);
    }

    // ---- Helpers

    private static UsageWindow Percent(string id, string label, double percent, DateTime? reset) => new(id, label, Math.Clamp(percent / 100, 0, 1), ResetsAt: reset);

    private static DateTime? After(DateTime now, double? seconds) => seconds is >= 0 and < 1e8 ? now.AddSeconds(seconds.Value) : null;

    /// <summary>64-bit numbers arrive as text in this kind of reply ("500").</summary>
    private static double? Whole(JsonElement e) => e.Num ?? (long.TryParse(e.Str, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null);

    public static string GrokModeName(string mode) => string.Join(' ', mode.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(Capital));

    /// <summary>"5-hour", "weekly", "3-day", "90-minute".</summary>
    public static string WindowName(double seconds)
    {
        var minutes = Math.Round(seconds / 60);
        if (minutes % 60 != 0 && minutes < 180) return $"{Math.Max(1, minutes):0}-minute";
        var hours = Math.Round(seconds / 3600);
        if (hours < 36) return $"{Math.Max(1, hours):0}-hour";
        var days = Math.Round(seconds / 86400);
        return days == 7 ? "weekly" : $"{days:0}-day";
    }

    /// <summary>ISO 8601 text, or Unix time in seconds or milliseconds. A small number isn't a date.</summary>
    public static DateTime? Date(JsonElement e)
    {
        if ((e.Num ?? (double.TryParse(e.Str, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null)) is { } n) return n > 1e9 ? DateText.FromUnix(n > 1e12 ? n / 1000 : n) : null;
        return e.Str is { Length: >= 10 } s && char.IsAsciiDigit(s[0]) ? DateText.Parse(s) : null;
    }

    /// <summary>Ids go into addresses, so only plain UUID characters are accepted.</summary>
    public static bool IsSafeId(string s) => s.Length is >= 8 and <= 64 && s.All(c => char.IsAsciiHexDigit(c) || c == '-');

    /// <summary>"plus" as "Plus plan". Only short plain words, so nothing odd from the server reaches the screen.</summary>
    public static string? PlanName(string? raw) =>
        raw is { Length: >= 1 and <= 20 } && raw.All(c => char.IsAsciiLetter(c) || c == '_') ? Capital(raw.Replace('_', ' ').ToLowerInvariant()) + " plan" : null;

    /// <summary>For names that come ready to show ("SuperGrok Heavy", "Pro+").</summary>
    private static string? ReadyPlanName(string? raw)
    {
        if (raw?.Trim() is not { Length: >= 1 and <= 24 } name || !name.All(c => char.IsAsciiLetter(c) || c is ' ' or '+')) return null;
        name = Capital(name);
        return name.EndsWith(" plan", StringComparison.OrdinalIgnoreCase) ? name : name + " plan";
    }

    private static string Capital(string s) => char.ToUpperInvariant(s[0]) + s[1..];
}
