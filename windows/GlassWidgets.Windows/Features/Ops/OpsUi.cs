using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using GlassWidgets.Features.Ops;

namespace GlassWidgets.Windows.Features.Ops;

internal sealed class OpsGroup : IFeatureGroup
{
    public IEnumerable<Feature> Features { get; } =
    [
        Feature.Of("pullRequests", s => new PullRequestsStore(s), s => new PullRequestsView(s), PullRequestsView.Options),
        Feature.Of("ciRadar", s => new CiRadarStore(s), s => new CiRadarView(s)),
        Feature.Of("nextTicket", s => new NextTicketStore(s), s => new NextTicketView(s)),
        Feature.Of("deployBoard", s => new DeployBoardStore(s, DeployBoardView.Tiles), s => new DeployBoardView(s)),
        Feature.Of("errorPulse", s => new ErrorPulseStore(s), s => new ErrorPulseView(s)),
        Feature.Of("cloudContext", s => new CloudContextStore(s), s => new CloudContextView(s), CloudContextView.Options),
        Feature.Of("remoteBox", s => new RemoteBoxStore(s), s => new RemoteBoxView(s), RemoteBoxView.Options),
    ];
}

/// <summary>What the views of the five web services share: a header that says when data is old, and hints with the next step.</summary>
internal abstract class OpsView<TStore>(TStore store) : FeatureView<TStore>(store) where TStore : OpsStore
{
    protected override TimeSpan? Tick => TimeSpan.FromMinutes(1);

    /// <summary>The widget's name, and on the right either what matters or why the data is old.</summary>
    protected FrameworkElement Header(string note = "", bool alert = false, string? tip = null)
    {
        TextBlock? right = null;
        if (Store.Problem is { } p && Store.CheckedAt is { } at)
        {
            var age = DateText.Short(at);
            right = Small($"{p.Short}, {(age == "now" ? "just now" : age + " old")}", p.NeedsYou);
            right.ToolTip = p.Text;
        }
        else if (Store.CheckedAt != null && note.Length > 0)
        {
            right = Small(note, alert);
            right.ToolTip = tip;
        }
        return W.Header(Store.Kinds[0], right);
    }

    /// <summary>Fills a widget that has nothing to show: still loading, or a problem with its next step.</summary>
    protected UIElement Hint(OpsProblem? problem)
    {
        if (problem == null) return OpsUi.Waiting("Checking");
        switch (problem.Kind)
        {
            case OpsKind.SignedOut:
                var command = Ui.Text("gh auth login", 11.5, null, FontWeights.Medium, new FontFamily("Cascadia Mono, Consolas"));
                var hint = W.Stack(9, W.Wrapped(problem.Text, 12, Ui.Secondary), W.Line(8, command, Keep("copy.gh", () => W.Copy("Copy", () => "gh auth login"))));
                hint.VerticalAlignment = VerticalAlignment.Center;
                return hint;
            case OpsKind.NoTool: return W.Hint(problem.Text, "Get GitHub CLI", () => OpenIn.Url(CommandTool.Gh.Website));
            case OpsKind.NeedsKey or OpsKind.BadKey: return W.Hint(problem.Text, "Open Accounts", () => App.ShowMain("accounts"));
            // Asking again before the limit ends can't work, so there's no button.
            case OpsKind.Limited: return W.Hint(problem.Text);
            default: return W.Hint(problem.Text, "Try again", Store.RefreshNow);
        }
    }

    protected static TextBlock Small(string text, bool alert = false)
    {
        var t = W.Quiet(text);
        if (alert) t.Foreground = Ui.Alert;
        return t;
    }
}

/// <summary>Pieces for lists with more in a row than W.Row holds.</summary>
internal static class OpsUi
{
    public static UIElement Waiting(string word)
    {
        var words = W.Body(word);
        words.Foreground = Ui.Secondary;
        var line = W.Line(8, W.PulsingDot(), words);
        line.VerticalAlignment = VerticalAlignment.Center;
        return line;
    }

    /// <summary>A small icon at the start of a row, lit when the row needs the person.</summary>
    public static FrameworkElement Mark(string icon, bool alert = false)
    {
        var i = Icons.Make(icon, 10, alert ? Ui.Alert : Ui.Secondary);
        i.Width = 14;
        if (i is TextBlock glyph) glyph.TextAlignment = TextAlignment.Center;
        return i;
    }

    public static FrameworkElement Pulse() => new Grid { Width = 14, Children = { W.PulsingDot() } };

    /// <summary>A number that keeps its room in a row.</summary>
    public static TextBlock Value(string text, bool alert = false, double width = double.NaN)
    {
        var t = W.Number(text, 10.5, alert ? Ui.Alert : Ui.Secondary);
        t.Width = width;
        if (!double.IsNaN(width)) t.TextAlignment = TextAlignment.Right;
        return t;
    }

    /// <summary>
    /// One clickable line, 20 high. `first` takes the room `right` leaves, or only its own when there's a `detail` after
    /// it, which then gives way. `after` has a click of its own.
    /// </summary>
    public static FrameworkElement Row(FrameworkElement? mark, TextBlock first, string? detail, Action open, string tip, UIElement? after, params UIElement?[] right)
    {
        var left = new DockPanel { LastChildFill = true };
        if (mark != null) { mark.Margin = new Thickness(0, 0, 7, 0); left.Children.Add(mark); }
        first.VerticalAlignment = VerticalAlignment.Center;
        left.Children.Add(first);
        if (detail != null)
        {
            var d = W.Quiet(detail);
            d.VerticalAlignment = VerticalAlignment.Center;
            d.Margin = new Thickness(7, 1, 0, 0);
            left.Children.Add(d);
        }
        var button = W.Flat(W.Split(left, right), open, tip);
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.ToolTip = tip;
        if (after == null) { button.Height = 20; return button; }
        var row = W.Split(button, after);
        row.Height = 20;
        return row;
    }

    /// <summary>The first of these that's no wider than `width`, or the last. They have to set their own fonts, as all of W's do.</summary>
    public static FrameworkElement FirstThatFits(double width, params Func<FrameworkElement>[] choices)
    {
        FrameworkElement? made = null;
        foreach (var make in choices)
        {
            made = make();
            made.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (made.DesiredSize.Width <= width) break;
        }
        return made!;
    }
}

internal sealed class PullRequestsView(PullRequestsStore store) : OpsView<PullRequestsStore>(store)
{
    protected override UIElement Build()
    {
        var rows = Store.Top(4);
        var note = Store.Partial ? "Some are hidden" : Store.All > rows.Count ? $"+{Store.All - rows.Count} more" : "";
        if (Store.CheckedAt == null) return W.Frame(Header(), Hint(Store.Problem));
        if (rows.Count == 0 && Store.Notice == null)
            return W.Frame(Header(note), W.Empty("check", "Nothing needs you", Store.Partial ? "But GitHub hid some repositories. An organization may want you to sign in again."
                : "No reviews waiting, no failed checks, nothing to merge."));
        var words = W.Quiet(Store.Notice ?? Store.Summary);
        if (Store.Notice != null) words.Foreground = Ui.Primary;
        words.Height = 14;
        words.Margin = new Thickness(0, 7, 0, 5);
        words.ToolTip = words.Text;
        var now = DateTime.UtcNow;
        return W.Frame(Header(note), W.Stack(0, [words, .. rows.Select(i => Row(i, now))]), 0);
    }

    private FrameworkElement Row(PullItem item, DateTime now)
    {
        // Merging needs a fresh view of the pull request, so it's offered only while GitHub answers.
        var busy = Store.IsMerging(item);
        var merges = item.Method != null && (Store.Problem == null || busy);
        UIElement? after = busy ? Small("Merging") : !merges ? null : Confirm($"{item.Id} {item.Head}", "Merge", () => Store.Merge(item),
            item.Method switch { "SQUASH" => "Squash and merge?", "REBASE" => "Rebase and merge?", _ => "Merge now?" });
        return OpsUi.Row(OpsUi.Mark(item.Icon, item.Alert), W.Strong(item.Title), null, () => OpenIn.Url(item.Url), $"{item.Repo} #{item.Number}: {item.Title}\n{item.Help}", after,
            Small(OpsText.Clip(OpsText.Repo(item.Repo), 14)), merges ? null : Small(item.Need == PullNeed.Review ? DateText.Short(item.Updated, now) : item.Reason, item.Alert));
    }

    public static UIElement Options(PullRequestsStore store) => O.Toggle("Include reviews asked of your team", store.TeamReviews, store.SetTeamReviews);
}

internal sealed class CiRadarView(CiRadarStore store) : OpsView<CiRadarStore>(store)
{
    // Bars creep forward while something runs. Otherwise only the ages change.
    protected override TimeSpan? Tick => TimeSpan.FromSeconds(Store.Runs.Any(r => r.Phase == BuildPhase.Running) ? 5 : 60);

    protected override UIElement Build()
    {
        var note = Store.Hidden > 0 ? Store.Hidden == 1 ? "1 repo hidden" : $"{Store.Hidden} repos hidden" : Store.Cut ? "Only the latest builds"
            : Store.Runs.Count > 4 ? $"+{Store.Runs.Count - 4} more" : "";
        if (Store.CheckedAt == null) return W.Frame(Header(), Hint(Store.Problem));
        TextBlock? notice = null;
        if (Store.Notice != null) { notice = Small(Store.Notice); notice.Foreground = Ui.Primary; notice.ToolTip = Store.Notice; }
        if (Store.Runs.Count == 0) return W.Frame(Header(note), notice ?? W.Empty("moon", "No builds today", Store.Quiet));
        var now = DateTime.UtcNow;
        return W.Frame(Header(note), W.Stack(5, [.. Store.Runs.Take(notice == null ? 4 : 3).Select(r => Row(r, now)), notice]));
    }

    private FrameworkElement Row(BuildRun run, DateTime now)
    {
        var mark = run.Phase switch
        {
            BuildPhase.Failed => OpsUi.Mark("x", true), BuildPhase.Approval => OpsUi.Mark("shield", true), BuildPhase.Running => OpsUi.Pulse(),
            BuildPhase.Queued => OpsUi.Mark("clock"), _ => OpsUi.Mark("check"),
        };
        UIElement? bar = null, value;
        switch (run.Phase)
        {
            case BuildPhase.Running:
                var clock = Store.Clock(now);
                var elapsed = (clock - run.Started).TotalSeconds;
                if (run.Progress(clock) is { } p && run.Typical is { } typical)
                {
                    bar = W.MeterBar(p);
                    ((FrameworkElement)bar).Width = 54;
                    value = OpsUi.Value(elapsed > typical ? $"{OpsText.Minutes(elapsed)}, slow" : $"{OpsText.Minutes(elapsed)} of {OpsText.Minutes(typical)}");
                }
                else value = OpsUi.Value(OpsText.Minutes(elapsed));
                break;
            case BuildPhase.Queued: value = OpsUi.Value("Queued"); break;
            case BuildPhase.Approval: value = Small("Needs approval", true); break;
            default: value = OpsUi.Value(DateText.Short(run.Updated, now)); break;
        }
        UIElement? after = run is not { Phase: BuildPhase.Failed, BrokenFile: false } || Store.Problem != null ? null
            : Store.IsRerunning(run) ? Small("Starting") : Confirm($"{run.Id} {run.Attempt}", "Rerun", () => Store.Rerun(run), "Rerun failed?");
        return OpsUi.Row(mark, W.Strong(OpsText.Clip(OpsText.Repo(run.Repo), 16)), run.Detail, () => OpenIn.Url(run.Url), run.Help, after, bar, value);
    }
}

internal sealed class NextTicketView(NextTicketStore store) : OpsView<NextTicketStore>(store)
{
    protected override UIElement Build()
    {
        if (Store.CheckedAt == null) return W.Frame(Header(), Hint(Store.Problem));
        var note = Store.Missing is { } m ? $"{m.Service}: {char.ToLowerInvariant(m.Short[0])}{m.Short[1..]}" : Store.Partial ? "Some are hidden" : Store.Total > 1 ? $"{Store.Total}{(Store.More ? "+" : "")} open" : "";
        var header = Header(note, Store.Missing?.NeedsYou == true, Store.Missing?.Text);
        if (Store.Tickets.Count == 0) return W.Frame(header, Store.Missing != null ? Hint(Store.Missing) : W.Empty("check", "Nothing assigned to you",
            Store.Partial ? "But GitHub hid some repositories. An organization may want you to sign in again." : "New issues show up here when someone assigns them."));
        var now = DateTime.UtcNow;
        var body = new DockPanel { LastChildFill = false };
        var first = First(Store.Tickets[0], now);
        DockPanel.SetDock(first, Dock.Top);
        body.Children.Add(first);
        var rest = W.Stack(0, [.. Store.Tickets.Skip(1).Take(3).Select(t => Row(t, now))]);
        DockPanel.SetDock(rest, Dock.Bottom);
        body.Children.Add(rest);
        return W.Frame(header, body);
    }

    private FrameworkElement First(Ticket t, DateTime now)
    {
        var title = Ui.Text(t.Title, 14.5, null, FontWeights.SemiBold);
        var name = $"{t.Place} {t.Number}: {t.Title}";
        var open = W.Flat(title, () => OpenIn.Url(t.Url), name);
        open.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        open.Height = 20;
        open.ToolTip = name;

        // Kept, so it can go on saying "Copied" through a redraw.
        var copy = Keep("copy.branch", () => { Button? me = null; return me = W.Copy("Copy branch name", () => (string)me!.Tag); });
        copy.Tag = copy.ToolTip = t.Branch;
        copy.IsEnabled = t.Branch.Length > 0;

        var reasons = NextTicketStore.Reasons(t, now);
        FrameworkElement Meta(string place, int count)
        {
            var why = Small(string.Join(", ", reasons.Take(count)), NextTicketStore.Pressing(t, now));
            if (!NextTicketStore.Pressing(t, now)) why.Foreground = Ui.Primary;
            return W.Line(6, W.Quiet(place), why);
        }
        // The place and then the last reason give way when the line gets long.
        var meta = OpsUi.FirstThatFits(200, () => Meta($"{t.Number}  {OpsText.Clip(t.Place, 16)}", 3), () => Meta(t.Number, 3), () => Meta(t.Number, 2), () => Meta(t.Number, 1));
        var line = W.Split(meta, copy);
        line.Height = 18;
        return W.Stack(3, open, line);
    }

    private static FrameworkElement Row(Ticket t, DateTime now)
    {
        var number = OpsUi.Value(t.Number);
        return OpsUi.Row(number, W.Body(t.Title), null, () => OpenIn.Url(t.Url), $"{t.Place} {t.Number}: {t.Title}", null,
            Small(NextTicketStore.Reasons(t, now).FirstOrDefault() ?? DateText.Short(t.Updated, now), NextTicketStore.Pressing(t, now)));
    }
}

internal sealed class DeployBoardView(DeployBoardStore store) : OpsView<DeployBoardStore>(store)
{
    protected override TimeSpan? Tick => TimeSpan.FromSeconds(Store.Deploys.Any(d => d.Phase == DeployPhase.Building) ? 10 : 60);

    protected override UIElement Build()
    {
        if (Store.CheckedAt == null) return W.Frame(Header(), Hint(Store.Problem));
        var note = Store.ClosedTeams > 0 ? DeployBoardStore.HiddenText(Store.ClosedTeams) : Store.Deploys.Count > 5 ? $"+{Store.Deploys.Count - 5} more" : "";
        if (Store.Deploys.Count == 0)
            return W.Frame(Header(note), W.Empty("package", "No production deploys yet", Store.ClosedTeams > 0 ? "One of your teams wants you to sign in to Vercel again." : "Projects show up here after their first one."));
        var now = DateTime.UtcNow;
        return W.Frame(Header(note), W.Stack(1, [.. Store.Deploys.Take(5).Select(d => Row(d, now))]));
    }

    private FrameworkElement Row(Deploy d, DateTime now)
    {
        var mark = d.Phase switch
        {
            DeployPhase.Building => OpsUi.Pulse(), DeployPhase.Failed => OpsUi.Mark("x", true), DeployPhase.Blocked => OpsUi.Mark("shield", true),
            DeployPhase.Staged => OpsUi.Mark("pause"), DeployPhase.Live => OpsUi.Mark("check"), _ => OpsUi.Mark("minus"),
        };
        var message = d.Message?.Split('\n', '\r')[0];
        var tip = string.Join("\n", new[] { d.Project, string.IsNullOrEmpty(message) ? null : OpsText.Clip(message, 90), $"Deployed {OpsText.Day(DateOnly.FromDateTime(d.Created.ToLocalTime()))}, {OpsText.Time(d.Created)}" }.OfType<string>());
        return OpsUi.Row(mark, W.Strong(OpsText.Clip(d.Project, 20)), string.Join(", ", new[] { d.Branch, d.Who }.OfType<string>()), () => OpenIn.Url(d.Url), tip, null, OpsUi.Value(Store.State(d, now), d.Alert));
    }

    /// <summary>One tile per project: solid when it's live, lit when it failed, an outline while it builds.</summary>
    public static object Tiles(IReadOnlyList<DeployPhase> phases)
    {
        var shown = phases.Take(9).ToList();
        var columns = shown.Count <= 1 ? 1 : shown.Count <= 4 ? 2 : 3;
        double size = columns switch { 1 => 44, 2 => 30, _ => 21 };
        Rectangle Tile(DeployPhase phase)
        {
            var r = new Rectangle { Width = size, Height = size, RadiusX = size * 0.27, RadiusY = size * 0.27 };
            if (phase == DeployPhase.Building) { r.Stroke = Ui.White(0.9); r.StrokeThickness = 1.4; r.StrokeDashArray = [2.2, 1.8]; }
            else r.Fill = phase switch { DeployPhase.Failed or DeployPhase.Blocked => Ui.Alert, DeployPhase.Live => Ui.White(0.88), _ => Ui.White(0.3) };
            return r;
        }
        var all = W.Stack(7, [.. shown.Chunk(columns).Select(row => W.Line(7, [.. row.Select(Tile)]))]);
        all.HorizontalAlignment = HorizontalAlignment.Center;
        all.VerticalAlignment = VerticalAlignment.Center;
        return all;
    }
}

internal sealed class ErrorPulseView(ErrorPulseStore store) : OpsView<ErrorPulseStore>(store)
{
    private const double EventsWidth = 40, UsersWidth = 36;

    protected override UIElement Build()
    {
        if (Store.CheckedAt == null) return W.Frame(Header(), Hint(Store.Problem));
        var header = Header(Store.Trends, Store.Count(ErrorTrend.Rising) + Store.Count(ErrorTrend.New) > 0);
        if (Store.Issues.Count == 0)
            return W.Frame(header, Store.Blank ? W.Empty("question", "No issues found", "Sentry has none from the last 90 days for this token. If you expected some, check what it can see.")
                : W.Empty("check", "No errors in 24 hours", "Nothing unresolved happened in any project this token can see."));
        static TextBlock Title(string text, double width = double.NaN) =>
            new() { Text = text, FontSize = 10.5, FontFamily = Ui.Font, Foreground = Ui.Tertiary, Width = width, TextAlignment = double.IsNaN(width) ? TextAlignment.Left : TextAlignment.Right, TextTrimming = TextTrimming.CharacterEllipsis };
        var titles = W.Split(Title(Store.Range), W.Line(0, Title("Events", EventsWidth), Title("Users", UsersWidth)));
        titles.Height = 14;
        titles.Margin = new Thickness(0, 7, 0, 3);
        var now = DateTime.UtcNow;
        return W.Frame(header, W.Stack(0, [titles, .. Store.Issues.Take(4).Select(i => Row(i, now))]), 0);
    }

    private static FrameworkElement Row(ErrorIssue i, DateTime now)
    {
        var mark = i.Trend switch { ErrorTrend.Rising => OpsUi.Mark("up", true), ErrorTrend.New => OpsUi.Mark("plus", true), ErrorTrend.Back => OpsUi.Mark("undo"), _ => OpsUi.Mark("minus") };
        var spark = W.SparkLine(i.Hours, 1.2);
        (spark.Width, spark.Height) = (40, 13);
        return OpsUi.Row(mark, i.Trend == ErrorTrend.Steady ? W.Body(i.Title) : W.Strong(i.Title), null, () => OpenIn.Url(i.Url), i.Help(now), null,
            W.Line(0, spark, OpsUi.Value(Format.Compact(i.Events), width: EventsWidth), OpsUi.Value(Format.Compact(i.Users), width: UsersWidth)));
    }
}
