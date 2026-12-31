using System.Globalization;
using System.Text.Json;

namespace GlassWidgets.Features.Ops;

public enum OpsKind { NoTool, SignedOut, NeedsKey, BadKey, Offline, Limited, Failed }

/// <summary>Why a widget of this group has nothing fresh to show, in words for the person reading it.</summary>
/// <param name="Detail">A sentence of its own, for problems that need more than the usual words.</param>
/// <param name="Until">When a rate limit ends. UTC.</param>
/// <param name="Reason">The service's own words for turning something down.</param>
/// <param name="Http">The web status it came with.</param>
public sealed record OpsProblem(OpsKind Kind, string Service, string? Detail = null, DateTime? Until = null, string? Reason = null, int? Http = null)
{
    public string Text => Detail ?? Kind switch
    {
        OpsKind.NoTool => "This widget uses GitHub's own command-line tool, gh. Install it, then sign in.",
        OpsKind.SignedOut => "GitHub is signed out. Run gh auth login in a terminal and this fills in by itself.",
        OpsKind.NeedsKey => $"Add your {Service} key to see this.",
        OpsKind.BadKey => $"{Service} no longer accepts your key. Add a new one.",
        OpsKind.Offline => $"Can't reach {Service}. It will try again by itself.",
        OpsKind.Limited => $"{Service} is limiting requests from your account{(Until is { } u ? $". Back at {OpsText.Time(u)}" : " for a while")}.",
        _ => $"Couldn't read {Service}. It will try again by itself.",
    };

    /// <summary>For the corner of a widget that still shows older data.</summary>
    public string Short => Kind switch
    {
        OpsKind.NoTool => "gh is missing", OpsKind.SignedOut => "Signed out", OpsKind.NeedsKey => "No key", OpsKind.BadKey => "Key refused",
        OpsKind.Offline => "Offline", OpsKind.Limited => "Rate limited", _ => "Couldn't check",
    };

    public bool NeedsYou => Kind is OpsKind.NoTool or OpsKind.SignedOut or OpsKind.NeedsKey or OpsKind.BadKey;

    public Glance Glance => Kind switch
    {
        OpsKind.NoTool => new("", "install gh", Art: new Art.Icon("download")),
        OpsKind.SignedOut => new("", "gh is signed out", Art: new Art.Icon("signedOut"), Alert: true),
        OpsKind.NeedsKey => new("", $"add a {Service} key", Art: new Art.Icon("lock")),
        OpsKind.BadKey => new("", "key refused", Art: new Art.Icon("lock"), Alert: true),
        OpsKind.Offline => new("", "offline", Art: new Art.Icon("globe")),
        OpsKind.Limited => new("", Until is { } u ? $"back at {OpsText.Time(u)}" : "rate limited", Art: new Art.Icon("clock")),
        _ => new("", "couldn't check", Art: new Art.Icon("warning")),
    };
}

/// <summary>What asking a service brought: a value, or the problem that came instead.</summary>
public readonly record struct Got<T>(T Value, OpsProblem? Problem)
{
    public static implicit operator Got<T>(T value) => new(value, null);
    public static implicit operator Got<T>(OpsProblem problem) => new(default!, problem);
}

/// <summary>What the widgets here share: a problem, the age of the last good data, and a pace that changes.</summary>
public abstract class OpsStore : WidgetStore
{
    protected OpsStore(bool sample, string kind, double usualPace) : base(sample, kind)
    {
        _usualPace = _pace = usualPace;
        if (sample) CheckedAt = DateTime.UtcNow;
    }

    private readonly double _usualPace;
    private double _pace;
    private int _notices;
    private bool _followsKeys, _keysChanged;

    public OpsProblem? Problem { get; private set; }
    /// <summary>When the shown data was last known to be right. Null until the first good answer.</summary>
    public DateTime? CheckedAt { get; private set; }
    /// <summary>The outcome of something the person just did, shown for a few seconds.</summary>
    public string? Notice { get; private set; }

    public override TimeSpan Interval => TimeSpan.FromSeconds(_pace);

    /// <summary>Changes how often this store refreshes. UI thread.</summary>
    private void SetPace(double seconds)
    {
        if (IsSample || seconds == _pace) return;
        _pace = seconds;
        UpdateActive();
    }

    /// <summary>Records a refresh that didn't work, keeping whatever is on screen.</summary>
    internal void Fail(OpsProblem p) => Publish(() =>
    {
        Problem = p;
        SetPace(PaceAfter(p, DateTime.UtcNow));
    });

    internal static double PaceAfter(OpsProblem p, DateTime now) => p.Kind switch
    {
        // Signing in happens in a terminal, so look again soon. Neither check costs anything.
        OpsKind.SignedOut or OpsKind.NoTool => 30,
        OpsKind.NeedsKey or OpsKind.BadKey => 600,
        OpsKind.Limited => Math.Clamp((p.Until is { } u ? (u - now).TotalSeconds : 120) + 5, 60, 3600),
        _ => 60,
    };

    /// <summary>Records a refresh that worked. Inside Publish.</summary>
    protected void Succeed(double? pace = null)
    {
        Problem = null;
        CheckedAt = DateTime.UtcNow;
        SetPace(pace ?? _usualPace);
    }

    /// <summary>Nothing shown counts any more, as after another key. Inside Publish.</summary>
    protected void ForgetAge() => CheckedAt = null;

    protected void Say(string text) => Publish(() =>
    {
        Notice = text;
        var n = ++_notices;
        _ = Task.Delay(TimeSpan.FromSeconds(9)).ContinueWith(_ => AppHost.Post(() => { if (_notices == n) Publish(() => Notice = null); }), TaskScheduler.Default);
    });

    /// <summary>The time to measure running things by: while a service can't be reached, they stand still at the last
    /// known moment instead of seeming to run on.</summary>
    public DateTime Clock(DateTime now) => Problem == null ? now : CheckedAt ?? now;

    /// <summary>The simple look while there's nothing true to show, or null when there is.</summary>
    protected Glance? Placeholder() => CheckedAt != null ? null : Problem?.Glance ?? new Glance("", "checking", Art: new Art.Icon("more"));

    /// <summary>Old numbers shouldn't pass for current ones in the simple look either.</summary>
    protected Glance Aged(Glance g, DateTime now) =>
        Problem != null && CheckedAt is { } at && (now - at).TotalSeconds > 600 ? g with { Caption = $"as of {DateText.Short(at, now)} ago", Alert = false } : g;

    // ---- Services with a key

    /// <summary>Looks again when a key changes on the Accounts page. For constructors.</summary>
    protected void FollowKeys()
    {
        if (IsSample || _followsKeys) return;
        _followsKeys = true;
        Secrets.Changed += () => AppHost.Post(() =>
        {
            if (Kinds.Any(AppHost.IsOn)) RefreshNow(); else _keysChanged = true;
        });
    }

    protected override void ActiveChanged(bool active)
    {
        // A key added while the widget was off: don't wait out the slow pace of "no key".
        if (active && _keysChanged) { _keysChanged = false; RefreshNow(); }
    }
}

public static class OpsText
{
    /// <summary>"3:40 PM", or the person's own clock style. Takes UTC.</summary>
    public static string Time(DateTime utc) => utc.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);

    /// <summary>"Jan 9" or "9 Jan", the way the person's Windows writes it.</summary>
    public static string Day(DateOnly day) => day.ToString(CultureInfo.CurrentCulture.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM"), CultureInfo.CurrentCulture);

    /// <summary>Cuts names that would push everything else off a row.</summary>
    public static string Clip(string s, int n)
    {
        if (s.Length <= n) return s;
        // Never half of an emoji.
        var end = char.IsHighSurrogate(s[n - 2]) ? n - 2 : n - 1;
        return s[..end].TrimEnd() + "…";
    }

    /// <summary>"api" from "acme/api".</summary>
    public static string Repo(string full) => full[(full.TrimEnd('/').LastIndexOf('/') + 1)..];

    public static string Minutes(double seconds)
    {
        if (!(seconds >= 60)) return $"{(long)Math.Max(0, seconds)}s";
        var m = (long)(seconds / 60);
        return m >= 60 ? $"{m / 60}h {m % 60}m" : $"{m}m";
    }

    public static string FirstUpper(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>Text that isn't empty.</summary>
    internal static string? Filled(JsonElement e) => e.Str is { Length: > 0 } s ? s : null;
    /// <summary>A whole number, also when it's sent as text.</summary>
    internal static long? Whole(JsonElement e) => e.Int ?? (long.TryParse(e.Str, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null);
    /// <summary>A time a web header gives as seconds since 1970, when it's still ahead.</summary>
    internal static DateTime? Ahead(string? seconds, DateTime now) =>
        double.TryParse(seconds, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && DateText.FromUnix(n) is { } at && at > now ? at : null;
}
