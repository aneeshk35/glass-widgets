using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using GlassWidgets.Features.Accounts;

namespace GlassWidgets.Windows.Features.Accounts;

internal sealed class AccountsGroup : IFeatureGroup
{
    public IEnumerable<Feature> Features { get; } = [Feature.Of("aiLimits", Make, s => new AiLimitsView(s))];

    private static AiLimitsStore Make(bool sample)
    {
        // Tests and drawings know nothing of this PC's Codex.
        if (sample || AppPaths.IsTemporary) return new AiLimitsStore(sample, sample ? null : new AiSignIns());
        var home = Environment.GetEnvironmentVariable("CODEX_HOME");
        return new AiLimitsStore(false, new AiSignIns(), Path.IsPathFullyQualified(home ?? "") ? home : Path.Combine(AppPaths.Home, ".codex"));
    }
}

/// <summary>
/// Signs in to the AI services with the app's own sign-in window. Usage is asked for from inside a page of the service
/// itself, so a sign-in never leaves the web engine and only ever goes to its own site.
/// </summary>
internal sealed class AiSignIns : IAiSignIns
{
    /// <summary>One profile for each service, so signing out of one clears exactly that one.</summary>
    private static string Profile(AiSite s) => "ai-" + s.Id().ToLowerInvariant();

    public bool Available => WebSignIn.Installed;

    public async Task<bool> SignIn(AiSite site, bool again)
    {
        // A sign-in the service no longer accepts would look like a finished one.
        if (again && !await WebSignIn.SignOut(Profile(site))) throw new InvalidOperationException("couldn't clear the old sign-in");
        return await WebSignIn.SignIn(Profile(site), site.SignInPage(), $"Sign in to {(site == AiSite.GrokBot ? "Cursor for Grok Bot" : site.Title())}", all => all.Keys.Any(c => site.IsSessionCookie(c)), site.Origin(),
            "This window closes by itself once you're signed in. Glass Widgets only reads your usage. If Google won't sign you in here, use your email instead.");
    }

    public Task Visit(AiSite site) =>
        WebSignIn.SignIn(Profile(site), site.Origin(), site.Title(), _ => false, note: "If the site asks for a check, answer it here. Then close this window.");

    public Task<bool> SignOut(AiSite site) => WebSignIn.SignOut(Profile(site));

    public async Task<CheckOutcome> Check(AiSite site)
    {
        if (!WebSignIn.Installed) return CheckOutcome.Failed;
        try
        {
            return await WebSignIn.Hidden(Profile(site), async page =>
            {
                if (!(await page.Cookies(site.Origin())).Keys.Any(c => site.IsSessionCookie(c))) return CheckOutcome.SignedOut;
                // The smallest page every site has. Requests made from it count as the site's own.
                await page.Open(site.Origin() + "robots.txt");
                return await UsageClient.Check(site, async request => UsageClient.ReadReply(await page.Run(UsageClient.Script(request))));
            });
        }
        catch (OperationCanceledException) { return CheckOutcome.Failed; }
    }
}

internal sealed class AiLimitsView(AiLimitsStore store) : FeatureView<AiLimitsStore>(store)
{
    /// <summary>Keeps reset times and passed windows right between checks.</summary>
    protected override TimeSpan? Tick => TimeSpan.FromSeconds(60);

    protected override UIElement Build()
    {
        var now = DateTime.UtcNow;
        var header = W.Header("aiLimits");
        if (Store.Shown.Count == 0) return W.Frame(header, W.Hint("No services shown. Choose them in Accounts.", "Open Accounts", OpenAccounts));
        var all = new Grid();
        all.Children.Add(W.Stack(7, [.. Store.Shown.Select(s => Row(s, Store.Line(s, now), now))]));
        if (Store.Message is { } message)
            all.Children.Add(new Border
            {
                Child = Ui.Text(message, 10.5, Ui.Alert), Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(210, 0, 0, 0)), CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 2, 10, 3),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            });
        return W.Frame(header, all);
    }

    internal static void OpenAccounts() => App.ShowMain("accounts");

    private Grid Row(AiSite site, LimitLine line, DateTime now)
    {
        var g = new Grid { Height = 20 };
        foreach (var w in new[] { new GridLength(62), new GridLength(1, GridUnitType.Star), new GridLength(162) }) g.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        var name = Ui.Text(site.Title(), 12, line.Used == null ? Ui.Secondary : Ui.Primary);
        name.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(name);
        if (line.Used is { } used)
        {
            var bar = W.MeterBar(used, 3);
            Grid.SetColumn(bar, 1);
            g.Children.Add(bar);
        }
        FrameworkElement end;
        if (line.SignIn) end = W.Chip(line.Text, () => { if (Store.Available) _ = Store.SignIn(site); else OpenAccounts(); }, tip: $"{line.Text} to {site.Title()}");
        else
        {
            var words = Ui.Text(line.Text, 10.5, line.Tone switch { LineTone.Strong => Ui.Primary, LineTone.Normal => Ui.Secondary, _ => Ui.Tertiary }, FontWeights.Medium);
            // A long one ("Codex limit hit · until 11:30 PM") is drawn a little smaller instead of being cut.
            end = new Viewbox { Child = words, StretchDirection = StretchDirection.DownOnly, MaxWidth = 152 };
        }
        end.HorizontalAlignment = HorizontalAlignment.Right;
        end.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(end, 2);
        g.Children.Add(end);
        var (windows, at, codex) = Store.Numbers(site, now);
        var tip = windows.Count > 0 ? string.Join("\n", windows.Select(w => $"{w.Label}: {Usage.Describe(w, now)}").Append(Checked(at, codex, now)))
            : AiLimitsStore.LongProblem(site, Store.Account(site).State == AiAccountState.SignedIn ? Store.Account(site).Problem : null);
        if (tip != null) g.ToolTip = tip;
        AutomationProperties.SetName(g, $"{site.Title()}, {line.Text}");
        return g;
    }

    /// <summary>"Checked 3m ago", or where else the numbers are from.</summary>
    internal static string Checked(DateTime? at, bool codex, DateTime now)
    {
        var age = at is { } t ? DateText.Short(t, now) : "now";
        age = age == "now" ? "just now" : age + " ago";
        return codex ? $"From Codex on this PC, {age}" : $"Checked {age}";
    }
}

/// <summary>The AI services on the Accounts page: what each one says, signing in and out, and hiding the ones that aren't used.</summary>
internal sealed class AiAccountsCard : IAccountCard
{
    private static AiLimitsStore Store => (AiLimitsStore)FeatureRegistry.Find("aiLimits")!.Shared;
    private DateTime _looked;

    public int Order => 10;
    /// <summary>Whatever changes the numbers changes this card.</summary>
    public event Action? Changed { add => Store.Changed += value; remove => Store.Changed -= value; }

    public UIElement Build()
    {
        var store = Store;
        var now = DateTime.UtcNow;
        var parts = new List<UIElement?> { O.Title("AI services"), O.Text("Sign in once, and your limits show up in the AI widgets. Don't use one of these? Switch it off.") };
        if (!store.Available)
        {
            parts.Add(O.Text(WebSignIn.MissingText, 12.5, Ui.Alert));
            parts.Add(W.Line(8, O.Button("Get WebView2", () => OpenIn.Url(WebSignIn.DownloadPage), primary: true), O.Button("Check again", () => store.CheckNow())));
        }
        if (store.Message is { } message) parts.Add(O.Text(message, 12.5, Ui.Alert));
        foreach (var site in AiSites.All)
        {
            parts.Add(new Border { Height = 1, Background = O.Line });
            parts.Add(Row(store, site, now));
        }
        parts.Add(O.Note("Your sign-ins stay on this PC, apart from your browser. Each one goes only to its own site, claude.ai, chatgpt.com, grok.com or cursor.com, and only to ask for your usage. If you use Codex on this PC, its limits are read from its own files."));
        var card = O.CardOf(O.Stack([.. parts]));
        // Fresh numbers when the page is opened, not every time it's drawn again.
        card.Loaded += (_, _) => { if (DateTime.UtcNow - _looked < TimeSpan.FromMinutes(1)) return; _looked = DateTime.UtcNow; store.RefreshNow(); };
        return card;
    }

    private static UIElement Row(AiLimitsStore store, AiSite site, DateTime now)
    {
        var shown = AiSites.Shows(site);
        var a = store.Account(site);
        var (windows, at, codex) = store.Numbers(site, now);
        var controls = new List<UIElement?>();
        if (shown)
        {
            var busy = store.Busy(site);
            controls.Add(a.State switch
            {
                AiAccountState.SignInAgain => O.Pill("Sign in again", false),
                AiAccountState.SignedIn when a.Problem == CheckResult.Blocked => O.Pill("Blocked", false),
                AiAccountState.SignedIn when a.Problem != null => O.Pill("Couldn't check", false),
                AiAccountState.SignedIn when a.Updated == null => O.Pill("Checking"),
                AiAccountState.SignedIn => O.Pill(a.Plan ?? "Signed in", true),
                _ => codex ? O.Pill("From this PC", true) : O.Pill("Signed out"),
            });
            if (a.State != AiAccountState.SignedIn) controls.Add(O.Button("Sign in", () => _ = store.SignIn(site), primary: true, enabled: store.Available && !busy));
            if (a is { State: AiAccountState.SignedIn, Problem: not null }) controls.Add(O.Button("Open", () => _ = store.Visit(site), enabled: store.Available && !busy));
            if (a.State != AiAccountState.SignedOut) controls.Add(O.Button("Sign out", () => _ = store.SignOut(site)));
        }
        var hide = O.Switch(shown, on => AiSites.SetShows(site, on), $"Show {site.Title()}");
        hide.ToolTip = shown ? $"Hide {site.Title()} from the AI widgets" : $"Show {site.Title()} in the AI widgets";
        controls.Add(hide);

        var name = Ui.Text(site.Title(), 13.5, shown ? Ui.Primary : Ui.Secondary, FontWeights.SemiBold);
        var words = W.Stack(2, name, O.Note(shown ? site.Summary() : "Hidden from the AI widgets, and not checked."));
        var top = W.Split(words, W.Line(8, [.. controls]));
        if (!shown) return top;
        var under = new List<UIElement?> { top };
        foreach (var w in windows)
        {
            var bar = W.MeterBar(w.Fraction(now) ?? 0, 4);
            var line = new Grid { Height = 20 };
            foreach (var c in new[] { new GridLength(120), new GridLength(1, GridUnitType.Star), new GridLength(170) }) line.ColumnDefinitions.Add(new ColumnDefinition { Width = c });
            var label = Ui.Text(w.Label, 12, Ui.Secondary);
            var text = Ui.Text(Usage.Describe(w, now), 12, Ui.Secondary);
            (label.VerticalAlignment, text.VerticalAlignment, text.HorizontalAlignment) = (VerticalAlignment.Center, VerticalAlignment.Center, HorizontalAlignment.Right);
            Grid.SetColumn(bar, 1);
            Grid.SetColumn(text, 2);
            line.Children.Add(label);
            line.Children.Add(bar);
            line.Children.Add(text);
            under.Add(line);
        }
        if (windows.Count > 0) under.Add(O.Note(AiLimitsView.Checked(at, codex, now) + "."));
        else if (a is { State: AiAccountState.SignedIn, Problem: null, Updated: not null }) under.Add(O.Note(a.Note ?? (site == AiSite.ChatGpt ? "This account has no Codex meter." : "No usage yet.")));
        if (a.State == AiAccountState.SignedIn && AiLimitsStore.LongProblem(site, a.Problem) is { } why) under.Add(O.Note(why));
        return W.Stack(8, [.. under]);
    }
}
