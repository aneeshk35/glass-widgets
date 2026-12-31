using System.Globalization;

namespace GlassWidgets.Features.Accounts;

/// <summary>Signs in to AI services and asks them things. The Windows app has the real one (AiSignIns).</summary>
public interface IAiSignIns
{
    /// <summary>False when the PC lacks what the sign-in window needs.</summary>
    bool Available { get; }
    /// <summary>Shows the service's own sign-in page, from a click. True once the person is signed in, false when they closed it.
    /// With `again`, an earlier sign-in that stopped working is forgotten first.</summary>
    Task<bool> SignIn(AiSite site, bool again);
    /// <summary>Shows the service's site in the same window, so the person can answer a check it asks for.</summary>
    Task Visit(AiSite site);
    /// <summary>Clears everything stored for the service. False when that didn't work.</summary>
    Task<bool> SignOut(AiSite site);
    Task<CheckOutcome> Check(AiSite site);
}

/// <summary>Signed in, or was until the service said otherwise.</summary>
public enum AiAccountState { SignedOut, SignedIn, SignInAgain }

/// <summary>What's known about one service.</summary>
public sealed record AiAccount(AiAccountState State = AiAccountState.SignedOut, string? Plan = null)
{
    public IReadOnlyList<UsageWindow> Windows { get; init; } = [];
    /// <summary>When Windows was read. Null before the first good check.</summary>
    public DateTime? Updated { get; init; }
    public string? Note { get; init; }
    /// <summary>Why the last check didn't work, or null.</summary>
    public CheckResult? Problem { get; init; }
    public bool Checking { get; init; }
    public DateTime NextCheck { get; init; }
    public int Failures { get; init; }
}

public enum LineTone { Strong, Normal, Faint }

/// <summary>One row of the widget. Used is null when there's no number to draw. SignIn: a button instead of words.</summary>
public sealed record LimitLine(double? Used, string Text, LineTone Tone, bool SignIn = false);

/// <summary>
/// How much of each AI service is used up, from the accounts the person signed in to here and from what Codex on this PC
/// wrote down. Accounts are asked every 5 minutes, and only while the widget is in view.
/// </summary>
public sealed class AiLimitsStore : WidgetStore
{
    /// <summary>Account numbers this old aren't shown once a check has failed.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan Between = TimeSpan.FromMinutes(5), Longest = TimeSpan.FromSeconds(100);

    private readonly IAiSignIns? _signIns;
    private readonly string? _codexHome;
    private readonly Dictionary<AiSite, AiAccount> _accounts = [];
    /// <summary>Raised by signing in and out, so a check that was already running can't bring old results back. UI thread.</summary>
    private readonly Dictionary<AiSite, int> _turn = [];
    private readonly HashSet<AiSite> _signingIn = [];

    /// <summary>What Codex on this PC last heard, or null.</summary>
    public CodexLog.Found? Codex { get; private set; }
    public string? Message { get; private set; }
    public bool Available => IsSample || _signIns?.Available == true;

    public AiLimitsStore(bool sample, IAiSignIns? signIns = null, string? codexHome = null) : base(sample, "aiLimits")
    {
        (_signIns, _codexHome) = (signIns, codexHome);
        if (sample) { LoadSample(); return; }
        foreach (var s in AiSites.All)
            _accounts[s] = Load(s.Id() + ".status", "") switch { "signedIn" => new(AiAccountState.SignedIn, SavedPlan(s)), "attention" => new(AiAccountState.SignInAgain), _ => new() };
        AiSites.ShownChanged += () => { Publish(() => { }); if (Active) RefreshNow(); };
    }

    private string? SavedPlan(AiSite s) => Load(s.Id() + ".plan", "") is { Length: > 0 } p ? p : null;

    public IReadOnlyList<AiSite> Shown => IsSample ? AiSites.All : [.. AiSites.All.Where(AiSites.Shows)];
    public AiAccount Account(AiSite s) => _accounts.GetValueOrDefault(s) ?? new AiAccount();
    public bool Busy(AiSite s) => _signingIn.Contains(s) || Account(s).Checking;

    public override TimeSpan Interval => TimeSpan.FromMinutes(1);

    // ---- Checking

    /// <summary>Off the UI thread, but the accounts belong to it: read there what's due.</summary>
    private static Task<T> OnUi<T>(Func<T> work)
    {
        if (AppHost.OnUi()) return Task.FromResult(work());
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        AppHost.Post(() => { try { done.SetResult(work()); } catch (Exception e) { done.SetException(e); } });
        return done.Task;
    }

    public override async Task Refresh()
    {
        if (_codexHome != null && AiSites.Shows(AiSite.ChatGpt))
        {
            var found = CodexLog.Read(_codexHome, DateTime.UtcNow);
            Publish(() => Codex = found);
        }
        if (_signIns == null) return;
        // One at a time: each check opens a web page in the background, which takes memory while it lasts.
        while (await OnUi(NextDue) is var (site, turn))
        {
            CheckOutcome outcome;
            try { outcome = await _signIns.Check(site).WaitAsync(Longest); }
            catch (TimeoutException) { outcome = CheckOutcome.Failed; }
            catch (Exception e) { Log.Error("AiLimits", e); outcome = CheckOutcome.Failed; }
            Publish(() => { if (_turn.GetValueOrDefault(site) == turn) Apply(site, outcome, DateTime.UtcNow); });
        }
    }

    private (AiSite Site, int Turn)? NextDue()
    {
        var now = DateTime.UtcNow;
        foreach (var s in Shown)
        {
            if (Account(s) is not { State: AiAccountState.SignedIn, Checking: false } a || a.NextCheck > now) continue;
            _accounts[s] = a with { Checking = true };
            Publish(() => { });
            return (s, _turn.GetValueOrDefault(s));
        }
        return null;
    }

    /// <summary>What a finished check changes. UI thread.</summary>
    internal void Apply(AiSite site, CheckOutcome o, DateTime now)
    {
        var old = Account(site) with { Checking = false };
        AiAccount BackOff(CheckResult why)
        {
            // 2, 4, 8 minutes and so on, at most an hour.
            var n = Math.Min(old.Failures + 1, 6);
            return old with { Problem = why, Failures = n, NextCheck = now.AddMinutes(Math.Min(Math.Pow(2, n), 60)) };
        }
        var plan = o.PlanKnown ? o.Plan : old.Plan;
        var next = o.Result switch
        {
            CheckResult.Ok => old with { State = AiAccountState.SignedIn, Plan = plan, Windows = o.Windows ?? [], Updated = now, Note = o.Note, Problem = null, Failures = 0, NextCheck = now + Between },
            CheckResult.Unreadable => BackOff(o.Result) with { State = AiAccountState.SignedIn, Plan = plan },
            CheckResult.SignedOut => new AiAccount(AiAccountState.SignInAgain),
            _ => BackOff(o.Result),
        };
        _accounts[site] = next;
        SaveState(site);
    }

    private void SaveState(AiSite site)
    {
        var a = Account(site);
        Save(site.Id() + ".status", a.State switch { AiAccountState.SignedIn => "signedIn", AiAccountState.SignInAgain => "attention", _ => "" });
        Save(site.Id() + ".plan", a.Plan ?? "");
    }

    // ---- From clicks. UI thread.

    public void CheckNow(params AiSite[] sites)
    {
        if (IsSample) return;
        foreach (var s in sites.Length > 0 ? sites : AiSites.All) if (Account(s).State == AiAccountState.SignedIn) _accounts[s] = Account(s) with { NextCheck = DateTime.MinValue };
        RefreshNow();
    }

    public async Task SignIn(AiSite site)
    {
        if (IsSample || _signIns == null || !_signingIn.Add(site)) return;
        Publish(() => Message = null);
        try
        {
            if (!await _signIns.SignIn(site, Account(site).State == AiAccountState.SignInAgain)) return;
            _turn[site] = _turn.GetValueOrDefault(site) + 1;
            _accounts[site] = new AiAccount(AiAccountState.SignedIn);
            SaveState(site);
        }
        catch (Exception e) { Log.Error("AiLimits sign in", e); Tell("The sign-in window couldn't open. Try again."); }
        finally { _signingIn.Remove(site); Publish(() => { }); }
        RefreshNow();
    }

    /// <summary>For a site that turned the check away: the person can see why, and answer it there.</summary>
    public async Task Visit(AiSite site)
    {
        if (IsSample || _signIns == null || !_signingIn.Add(site)) return;
        Publish(() => { });
        try { await _signIns.Visit(site); }
        catch (Exception e) { Log.Error("AiLimits visit", e); Tell("The sign-in window couldn't open. Try again."); }
        finally { _signingIn.Remove(site); Publish(() => { }); }
        // A check that began before the person answered would only bring the old answer.
        _turn[site] = _turn.GetValueOrDefault(site) + 1;
        _accounts[site] = Account(site) with { Checking = false };
        CheckNow(site);
    }

    public async Task SignOut(AiSite site)
    {
        if (IsSample || _signIns == null) return;
        _turn[site] = _turn.GetValueOrDefault(site) + 1;
        _accounts[site] = new AiAccount();
        // Saved as signed out only once it's cleared: if the app quits before that, the sign-in is still there.
        Save(site.Id() + ".status", "attention");
        Publish(() => Message = null);
        var ok = false;
        try { ok = await _signIns.SignOut(site); }
        catch (Exception e) { Log.Error("AiLimits sign out", e); }
        // The numbers are gone either way, but a sign-in that's still stored has to be said.
        if (ok) { SaveState(site); return; }
        Publish(() => { _accounts[site] = new AiAccount(AiAccountState.SignInAgain); SaveState(site); });
        Tell($"Couldn't clear the {site.Title()} sign-in from this PC. Try Sign out again.");
    }

    /// <summary>Says something for a little while.</summary>
    private void Tell(string text)
    {
        Publish(() => Message = text);
        _ = Task.Delay(TimeSpan.FromSeconds(12)).ContinueWith(_ => Publish(() => { if (Message == text) Message = null; }), TaskScheduler.Default);
    }

    // ---- What to show

    /// <summary>
    /// The windows that count for a service, when they were read and whether Codex on this PC wrote them down. Fresher
    /// numbers win, and an empty account reply doesn't hide what Codex knows.
    /// </summary>
    public (IReadOnlyList<UsageWindow> Windows, DateTime? At, bool FromCodex) Numbers(AiSite site, DateTime now)
    {
        var a = Account(site);
        var account = a.State == AiAccountState.SignedIn && a.Updated is { } at && (a.Problem == null || now - at < StaleAfter) ? a.Windows : [];
        if (site == AiSite.ChatGpt && Codex is { } log && (account.Count == 0 || log.At > a.Updated))
        {
            var live = log.Windows.Where(w => !w.HasReset(now)).ToList();
            if (live.Count > 0) return (live, log.At, true);
        }
        return (account, account.Count > 0 ? a.Updated : null, false);
    }

    public LimitLine Line(AiSite site, DateTime now, CultureInfo? culture = null, TimeZoneInfo? zone = null)
    {
        var a = Account(site);
        var (windows, at, _) = Numbers(site, now);
        if (Usage.Tightest(windows, now) is { } w)
        {
            var used = w.Fraction(now) ?? 0;
            var text = Usage.Describe(w, now, culture, zone);
            // A limit that's hit until a known time still is; without one, nobody knows.
            if (now - at >= Usage.Old && (used < 0.999 || w.ResetsAt == null) && !w.HasReset(now)) text = $"{(w.Used == null || used >= 0.999 ? text : Format.Percent(used))} · {DateText.Short(at!.Value, now)} ago";
            // Every ChatGPT number comes from Codex; ChatGPT chat itself has no meter.
            if (site == AiSite.ChatGpt) text = "Codex " + (text.StartsWith("Limit") || text.StartsWith("Just") ? char.ToLowerInvariant(text[0]) + text[1..] : text);
            return new LimitLine(used, text, used >= 0.999 ? LineTone.Strong : LineTone.Normal);
        }
        if (_signingIn.Contains(site)) return new LimitLine(null, "Signing in…", LineTone.Faint);
        if (a.State != AiAccountState.SignedIn) return new LimitLine(null, a.State == AiAccountState.SignInAgain ? "Sign in again" : "Sign in", LineTone.Normal, SignIn: true);
        var why = a.Problem is { } p ? ShortProblem(p) : a.Updated == null ? "Checking…" : a.Note ?? (site == AiSite.ChatGpt ? "No usage meter" : "No usage yet");
        return new LimitLine(null, why, LineTone.Faint);
    }

    private static string ShortProblem(CheckResult p) => p switch { CheckResult.Blocked => "Blocked · VPN?", CheckResult.Failed => "Couldn't connect", _ => "Couldn't read usage" };

    /// <summary>For the Accounts page, where there's room to say more.</summary>
    public static string? LongProblem(AiSite site, CheckResult? p) => p switch
    {
        null => null,
        CheckResult.Blocked => $"{site.Domain()} turned the request away with a check of its own. This often happens on a VPN. Turn it off, or click Open and answer the check there.",
        CheckResult.Failed => $"Couldn't connect to {site.Domain()}. It's tried again soon.",
        CheckResult.Throttled => $"{site.Domain()} asked to slow down. It's tried again soon.",
        _ => $"Signed in, but {site.Domain()} answered in a way this version doesn't know.",
    };

    public override Glance Glance(DateTime now)
    {
        var worst = Shown.Select(s => (Site: s, Window: Usage.Tightest(Numbers(s, now).Windows.Where(w => !w.HasReset(now)), now))).Where(x => x.Window != null).OrderByDescending(x => x.Window!.Fraction(now)).FirstOrDefault();
        if (worst.Window?.Fraction(now) is { } used)
        {
            // Like the detailed look, old numbers say so.
            var old = Numbers(worst.Site, now).At is { } at && now - at >= Usage.Old ? $" · {DateText.Short(at, now)} ago" : " used";
            return new($"{Math.Round(used * 100, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture)}", worst.Site.Title() + old, "%", new Art.Ring(used), used >= 0.85);
        }
        var signedIn = Shown.Where(s => Account(s).State == AiAccountState.SignedIn).ToList();
        var caption = Shown.Count == 0 ? "no services shown" : signedIn.Count == 0 ? "sign in for limits" : signedIn.Any(s => Account(s).Problem != null) ? "couldn't read usage" : signedIn.Any(s => Account(s).Updated == null) ? "checking" : "no usage yet";
        return new("", caption, Art: new Art.Icon("gauge"));
    }

    private void LoadSample()
    {
        var now = DateTime.UtcNow;
        AiAccount In(string? plan, params UsageWindow[] windows) => new(AiAccountState.SignedIn, plan) { Windows = windows, Updated = now.AddMinutes(-2) };
        _accounts[AiSite.Claude] = In("Max plan", new("five_hour", "Session", 0.62, ResetsAt: now.AddHours(2.4)), new("seven_day", "Weekly", 0.31, ResetsAt: now.AddDays(3)));
        _accounts[AiSite.ChatGpt] = In("Plus plan", new("codex_primary", "Codex 5-hour", 0.28, ResetsAt: now.AddHours(3.6)), new("codex_secondary", "Codex weekly", 0.44, ResetsAt: now.AddDays(4)));
        _accounts[AiSite.Grok] = In(null, new UsageWindow("grok_auto", "Auto", null, 31, 50));
        _accounts[AiSite.GrokBot] = In("Pro plan", new UsageWindow("grokbot_weekly", "Weekly", 0.17, ResetsAt: now.AddDays(5)));
    }
}
