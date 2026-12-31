using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GlassWidgets.Features.Models;

// Shared by the widgets in this folder: reading numbers out of replies, saying what went wrong in plain words,
// and one list of model prices.

/// <summary>Why a service gave no answer.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ModelsProblem>))]
public enum ModelsProblem { Rejected, Forbidden, NeedsManagementKey, NeedsTeam, Limited, Offline, Unexpected, Locked, Server }

public static class ModelsProblems
{
    public static ModelsProblem From(Net.Reply? reply) => reply?.Status switch
    {
        null => ModelsProblem.Offline, 401 => ModelsProblem.Rejected, 403 => ModelsProblem.Forbidden, 429 => ModelsProblem.Limited, _ => ModelsProblem.Unexpected,
    };

    /// <summary>Two or three words, for the end of a row.</summary>
    public static string Short(this ModelsProblem p) => p switch
    {
        ModelsProblem.Rejected => "key refused", ModelsProblem.Forbidden => "no access", ModelsProblem.NeedsManagementKey => "other key", ModelsProblem.NeedsTeam => "team ID?",
        ModelsProblem.Limited => "busy", ModelsProblem.Offline => "no reply", ModelsProblem.Locked => "key locked", ModelsProblem.Server => "check server", _ => "no answer",
    };

    public static string Sentence(this ModelsProblem p, string service) => p switch
    {
        ModelsProblem.Rejected => $"{service} refused the key. Paste a new one under Accounts.",
        ModelsProblem.Forbidden => $"This {service} key isn't allowed to see billing.",
        ModelsProblem.NeedsManagementKey => $"{service} only shows this with a management key.",
        ModelsProblem.NeedsTeam => $"Check the {service} team ID under Accounts.",
        ModelsProblem.Limited => $"{service} asked us to slow down. Trying again later.",
        ModelsProblem.Offline => $"{service} didn't reply. Trying again soon.",
        ModelsProblem.Server => $"Check the {service} server address under Accounts. Except on this PC, it has to use https.",
        ModelsProblem.Locked => $"This PC can't unlock the {service} key. Paste it again under Accounts.",
        _ => $"{service} sent an answer this widget can't read.",
    };

    /// <summary>Something the person has to fix, rather than wait for.</summary>
    public static bool NeedsYou(this ModelsProblem p) => p is not (ModelsProblem.Limited or ModelsProblem.Offline or ModelsProblem.Unexpected);
}

public static class ModelsJson
{
    /// <summary>Services send amounts as numbers or as strings, sometimes both in one reply.</summary>
    public static double? Amount(JsonElement e)
    {
        var v = e.Num ?? (double.TryParse(e.Str, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null);
        return v is { } x && double.IsFinite(x) ? x : null;
    }

    public static string Url(string address, params (string Name, string Value)[] query) =>
        address + "?" + string.Join("&", query.Select(q => $"{q.Name}={Uri.EscapeDataString(q.Value)}"));

    public static Dictionary<string, string> Bearer(string key) => new() { ["Authorization"] = "Bearer " + key };
}

public static class ModelsWords
{
    /// <summary>"just now", "4m ago"</summary>
    public static string Ago(DateTime at, DateTime now) => DateText.Short(at, now) is var s && s == "now" ? "just now" : s + " ago";

    /// <summary>"just read", "4m old"</summary>
    public static string Old(DateTime at, DateTime now) => DateText.Short(at, now) is var s && s == "now" ? "just read" : s + " old";
}

/// <summary>Bills run on UTC months at every provider here.</summary>
public static class ModelsCalendar
{
    public static DateTime MonthStart(DateTime utc) => new(utc.Year, utc.Month, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>"2026-12-27", in UTC.</summary>
    public static string Day(DateTime utc) => utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>"2026-12"</summary>
    public static string Month(DateTime utc) => utc.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    public static DateTime? Date(string? day) =>
        day is { Length: >= 10 } && DateTime.TryParseExact(day[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d : null;

    public static string Iso(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}

public static class ModelsKeys
{
    /// <summary>A key was saved, even if this PC can't unlock it any more (after a password reset, say). That's not the same as having none.</summary>
    public static bool IsSaved(ServiceKey key) => Secrets.Has(key) || File.Exists(Path.Combine(AppPaths.Data, "keys", key.Id + ".bin"));

    /// <summary>Tells one account from another in what's saved on disk, without giving away the key.</summary>
    public static string? Account(Dictionary<string, string>? values)
    {
        var id = values?.GetValueOrDefault("team") ?? values?.GetValueOrDefault("key");
        return string.IsNullOrEmpty(id) ? null : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)).AsSpan(0, 8));
    }
}

/// <summary>A store that needs saved keys, and asks again when one is added, changed or removed.</summary>
public abstract class KeyedStore(bool sample, params string[] kinds) : WidgetStore(sample, kinds)
{
    private bool _listening, _missed;

    protected override void ActiveChanged(bool active)
    {
        if (!active) return;
        // Kept for good once the widget was on: stores live as long as the app.
        if (!_listening) { _listening = true; Secrets.Changed += OnKeys; }
        if (_missed) { _missed = false; RefreshNow(); }
    }

    private void OnKeys() => AppHost.Post(() =>
    {
        KeysChanged();
        // While the widget is off nothing should be asked, but it mustn't come back with the old key's numbers either.
        if (Kinds.Any(AppHost.IsOn)) RefreshNow(); else _missed = true;
    });

    /// <summary>UI thread.</summary>
    protected virtual void KeysChanged() { }

    /// <summary>The saved values of each of these services that has a key; null for one that can't be unlocked.</summary>
    protected static Dictionary<TProvider, Dictionary<string, string>?> SavedKeys<TProvider>(IEnumerable<TProvider> providers, Func<TProvider, ServiceKey> key) where TProvider : notnull =>
        providers.Where(p => ModelsKeys.IsSaved(key(p))).ToDictionary(p => p, p => Secrets.Get(key(p)));

    /// <summary>Asks every provider at the same time. One with an answer that can't be read doesn't spoil the others.</summary>
    protected static async Task<Dictionary<TProvider, TOutcome>> AskAll<TProvider, TOutcome>(Dictionary<TProvider, Dictionary<string, string>?> keys,
        Func<TProvider, Dictionary<string, string>?, Task<TOutcome>> ask, TOutcome unreadable) where TProvider : notnull
    {
        var answers = await Task.WhenAll(keys.Select(async k =>
        {
            try { return (k.Key, Outcome: await ask(k.Key, k.Value)); }
            catch (InvalidOperationException) { return (k.Key, Outcome: unreadable); }
        }));
        return answers.ToDictionary(a => a.Key, a => a.Outcome);
    }

    protected static Dictionary<TProvider, string> Accounts<TProvider>(Dictionary<TProvider, Dictionary<string, string>?> keys) where TProvider : notnull =>
        keys.Select(k => (k.Key, Account: ModelsKeys.Account(k.Value))).Where(k => k.Account != null).ToDictionary(k => k.Key, k => k.Account!);
}
