using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GlassWidgets.Features.Agents;

namespace GlassWidgets.Windows.Features.Agents;

/// <summary>Claude Code and Codex at work: nine widgets that all read the same sessions.</summary>
internal sealed class AgentsGroup : IFeatureGroup
{
    public AgentsGroup()
    {
        AgentSessions.Processes = new WindowsAgentProcesses();
        DoneNeedsReviewStore.Notifier = App.Notify;
    }

    public IEnumerable<Feature> Features { get; } =
    [
        Feature.Of("aiMonitor", s => new AIMonitorStore(s), s => new AIMonitorView(s), AgentOptions.Monitor),
        Feature.Of("tasks", s => new TasksStore(s, Native.DownloadsFolder), s => new TasksView(s)),
        Feature.Of("doneNeedsReview", s => new DoneNeedsReviewStore(s), s => new DoneNeedsReviewView(s), AgentOptions.Done),
        Feature.Of("agentPlan", s => new AgentPlanStore(s), s => new AgentPlanView(s)),
        Feature.Of("contextGauge", s => new ContextGaugeStore(s), s => new ContextGaugeView(s), AgentOptions.Context),
        Feature.Of("cacheCountdown", s => new CacheCountdownStore(s), s => new CacheCountdownView(s)),
        Feature.Of("aiSpend", s => new AISpendStore(s), s => new AISpendView(s)),
        Feature.Of("runawayAlarm", s => new RunawayAlarmStore(s), s => new RunawayAlarmView(s), AgentOptions.Alarm),
        Feature.Of("liveDiff", s => new LiveDiffStore(s), s => new LiveDiffView(s)),
    ];
}

/// <summary>What the widgets that list sessions share.</summary>
internal abstract class AgentView<TStore>(TStore store) : FeatureView<TStore>(store) where TStore : AgentFeedStore
{
    /// <summary>Shown until it's known what's running, so "none" is only said when it's true. Null once it is.</summary>
    protected UIElement? NotYet(string icon) =>
        Store.Failed ? W.Empty("warning", "Couldn't look for agents", "Windows didn't say what's running. It tries again by itself.") : Store.Loaded ? null : W.Empty(icon, "Looking for agents");

    protected void Go(AgentSession? s) { if (!Store.IsSample && s != null) AgentOpen.Focus(s); }

    /// <summary>Makes a whole block clickable, as wide as it can be.</summary>
    protected static Button Press(UIElement content, Action onClick, string tip)
    {
        var b = W.Flat(content, onClick, tip);
        b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        b.ToolTip = tip;
        return b;
    }

    protected static TextBlock? More(int n) => n > 0 ? W.Quiet($"+{n} more") : null;

    /// <summary>The small widgets' "nothing going on", in the middle.</summary>
    protected static StackPanel Middle(string icon, string title, string? detail)
    {
        var words = detail == null ? null : W.Wrapped(detail, 10.5, Ui.Secondary, 2);
        if (words != null) words.TextAlignment = TextAlignment.Center;
        var s = W.Stack(6, Icons.Make(icon, 28), W.Strong(title), words);
        foreach (FrameworkElement c in s.Children) c.HorizontalAlignment = HorizontalAlignment.Center;
        s.VerticalAlignment = VerticalAlignment.Center;
        return s;
    }
}

/// <summary>How many prompts are being worked on, and where.</summary>
internal sealed class AIMonitorView(AIMonitorStore store) : AgentView<AIMonitorStore>(store)
{
    protected override UIElement Build()
    {
        var header = W.Header("aiMonitor");
        if (NotYet("robot") is { } wait) return W.Frame(header, wait);
        var shown = Store.Shown.ToList();
        if (shown.Count == 0) return W.Frame(header, W.Hint("Nothing to count. Choose Claude Code or Codex in this widget's options."));
        var n = Store.Running;
        var big = W.Number($"{n}", 46, Ui.Primary);
        big.LineHeight = 52;
        big.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        var count = W.Stack(2, big, W.Quiet(n == 1 ? "prompt running" : "prompts running"));
        count.VerticalAlignment = VerticalAlignment.Center;
        var rows = W.Stack(12, [.. shown.Select(Row)]);
        rows.VerticalAlignment = VerticalAlignment.Center;
        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(rows, 1);
        body.Children.Add(count);
        body.Children.Add(rows);
        return W.Frame(header, body);
    }

    private FrameworkElement Row(AgentTool tool)
    {
        var s = Store.Of(tool);
        var title = AgentSession.TitleOf(tool);
        var where = W.Quiet(s.Where ?? "");
        where.Margin = new Thickness(14, 0, 0, 0);
        var row = W.Stack(1, W.Row(title, mark: s.Working > 0 ? Mark.Pulsing : Mark.Colored(s.Waiting > 0 ? Ui.Alert : Ui.Tertiary), value: s.Words, alert: s.Waiting > 0), s.Where == null ? null : where);
        // The one that needs the person, or else the one that's busiest.
        if ((Store.Sessions.FirstOrDefault(a => a.Tool == tool && a.State == AgentState.Waiting) ?? Store.Sessions.FirstOrDefault(a => a.Tool == tool)) is not { } target) return row;
        return Press(row, () => Go(target), $"Go to {target.Name}");
    }
}

/// <summary>Sessions and downloads in one short list.</summary>
internal sealed class TasksView(TasksStore store) : AgentView<TasksStore>(store)
{
    protected override UIElement Build()
    {
        var (sessions, downloads) = (Store.Sessions, Store.Downloads);
        // Room for a line that says so when the folder doesn't open.
        var room = Store.FolderOpens == false ? 3 : 4;
        var first = sessions.Take(downloads.Count == 0 ? room : Math.Max(2, room - downloads.Count)).ToList();
        var second = downloads.Take(room - first.Count).ToList();
        var clear = downloads.Any(d => !d.Running) ? W.Flat(W.Quiet("Clear"), Store.ClearFinished, "Clear finished downloads") : null;
        var header = W.Header("tasks", More(sessions.Count - first.Count + downloads.Count - second.Count), clear);
        if (first.Count + second.Count == 0)
        {
            if (Store.Failed) return W.Frame(header, NotYet("checklist")!);
            if (Store.FolderOpens == false) return W.Frame(header, W.Empty("warning", "Couldn't open your Downloads folder", Store.Loaded ? "No Claude Code or Codex session is open." : null));
            if (!Store.Loaded || Store.FolderOpens == null) return W.Frame(header, W.Empty("checklist", "Looking for tasks"));
            return W.Frame(header, W.Hint("Downloads in your Downloads folder and Claude Code or Codex sessions show up here."));
        }
        var rows = first.Select(Row).Concat(second.Select(Row)).ToList<UIElement?>();
        if (Store.FolderOpens == false) rows.Add(W.Quiet("Couldn't open your Downloads folder"));
        return W.Frame(header, W.Stack(5, [.. rows]));
    }

    private FrameworkElement Row(AgentSession s)
    {
        var words = s.State switch { AgentState.Working => s.Helpers > 0 ? $"working · {AgentWords.Count(s.Helpers, "helper", "helpers")}" : "working", AgentState.Waiting => "needs you", _ => "idle" };
        return W.Row(s.Name, mark: new("robot", s.State == AgentState.Idle ? null : Ui.Primary), value: words, alert: s.State == AgentState.Waiting, onClick: () => Go(s), tip: "Go to this session");
    }

    private FrameworkElement Row(Download d)
    {
        var words = d.Done is { } done ? $"done · {Format.Duration((done - d.Started).TotalSeconds)}" : d.Size > 0 ? $"{Format.Size(d.Size)} so far" : "starting";
        return W.Row(d.Name, mark: new(d.Running ? "download" : "check", d.Running ? Ui.Primary : null), value: words, tip: d.Running ? "Open your Downloads folder" : "Show it in File Explorer", onClick: () =>
        {
            if (Store.IsSample) return;
            var folder = Native.DownloadsFolder();
            if (d.Running || !OpenIn.Explorer(Path.Combine(folder, d.Name))) OpenIn.Folder(folder);
        });
    }
}

/// <summary>Finished work, until it's been looked at.</summary>
internal sealed class DoneNeedsReviewView(DoneNeedsReviewStore store) : AgentView<DoneNeedsReviewStore>(store)
{
    protected override TimeSpan? Tick => TimeSpan.FromSeconds(30);

    protected override UIElement Build()
    {
        var items = Store.Items;
        var all = items.Count > 1 ? W.Chip("All seen", Store.SeenAll) : null;
        if (all != null) all.Height = 16;
        var header = W.Header("doneNeedsReview", More(items.Count - 3), all);
        if (items.Count > 0) return W.Frame(header, W.Stack(6, [.. items.Take(3).Select(Row)]));
        var n = Store.Working.Count();
        return W.Frame(header, NotYet("eye") ?? W.Empty("check", "All caught up", n > 0 ? $"{AgentWords.Count(n, "agent is", "agents are")} still working." : "When an agent finishes, it waits here until you've looked."));
    }

    private FrameworkElement Row(DoneNeedsReviewStore.Item item)
    {
        var words = item.FailureWords ?? Store.SessionOf(item)?.LastMessage ?? "Finished";
        var text = W.Stack(0, W.Split(W.Strong(Store.NameOf(item)), W.Number(DateText.Short(item.At))), W.Quiet(words));
        var open = Press(text, () =>
        {
            if (Store.SessionOf(item) is { } s) Go(s); else if (!Store.IsSample) OpenIn.Folder(item.Folder);
            Store.Seen(item);
        }, "Open it");
        var row = W.Split(open, W.IconButton("check", "Mark as seen", () => Store.Seen(item), 12));
        row.Height = 30;
        return row;
    }
}

/// <summary>Which step each agent is on.</summary>
internal sealed class AgentPlanView(AgentPlanStore store) : AgentView<AgentPlanStore>(store)
{
    protected override TimeSpan? Tick => TimeSpan.FromSeconds(15);

    protected override UIElement Build()
    {
        var rows = Store.Rows;
        var header = W.Header("agentPlan", More(rows.Count - 4));
        if (rows.Count == 0)
        {
            var n = Store.Sessions.Count;
            return W.Frame(header, NotYet("list") ?? W.Empty("moon", "No agents working", n > 0 ? $"{AgentWords.Count(n, "session is", "sessions are")} open and idle." : "Start Claude Code or Codex and its steps show up here."));
        }
        var now = DateTime.UtcNow;
        return W.Frame(header, W.Stack(rows.Count > 2 ? 5 : 12, [.. rows.Take(4).Select(r => Press(rows.Count > 2 ? Slim(r, now) : Roomy(r, now), () => Go(r.Session), "Go to this session"))]));
    }

    private static UIElement?[] Figures(AgentPlanStore.Row r, DateTime now) =>
        [r.Started is { } s ? W.Number(AgentWords.Elapsed(now - s)) : null, r.Session.Steps.Count > 0 ? W.Number($"{r.Position}/{r.Session.Steps.Count}", 10.5, Ui.Primary) : null];

    private static StackPanel Roomy(AgentPlanStore.Row r, DateTime now)
    {
        var doing = W.Quiet(r.Now);
        doing.Margin = new Thickness(14, 0, 0, 0);
        var name = W.Row(r.Session.Name, mark: Mark.Pulsing, trailing: Figures(r, now));
        name.Height = 17;
        return W.Stack(4, name, doing, Segments(r));
    }

    private static StackPanel Slim(AgentPlanStore.Row r, DateTime now)
    {
        var name = W.Row(AgentWords.Cut(r.Session.Name, 20), r.Now, Mark.Pulsing, trailing: Figures(r, now));
        name.Height = 16;
        return W.Stack(3, name, Segments(r));
    }

    /// <summary>One piece per step; long plans become a plain bar.</summary>
    private static FrameworkElement? Segments(AgentPlanStore.Row r)
    {
        var steps = r.Session.Steps;
        if (steps.Count == 0) return null;
        FrameworkElement bar = steps.Count > 16 ? W.MeterBar((double)r.Done / steps.Count, 3)
            : W.Columns(3, [.. steps.Select(s => new Border { Height = 3, CornerRadius = new CornerRadius(1.5), Background = s.State switch { AgentStepState.Done => Ui.White(0.88), AgentStepState.Doing => Ui.White(0.45), _ => Ui.Track } })]);
        bar.Margin = new Thickness(14, 0, 0, 0);
        return bar;
    }
}

/// <summary>How full each session is.</summary>
internal sealed class ContextGaugeView(ContextGaugeStore store) : AgentView<ContextGaugeStore>(store)
{
    protected override UIElement Build()
    {
        var rows = Store.Rows;
        Button? copy = null;
        if (rows.Exists(r => r.Session.Tool == AgentTool.Claude))
        {
            // Kept, so "Copied" isn't lost to a redraw.
            copy = Keep("copy", () => W.Copy("Copy /compact", () => "/compact"));
            copy.Height = 16;
        }
        var header = W.Header("contextGauge", copy);
        if (rows.Count == 0)
            return W.Frame(header, NotYet("gauge") ?? (Store.Sessions.Count == 0 ? W.Empty("gauge", "No sessions open", "Each open Claude Code or Codex session shows how full it is.")
                : W.Empty("gauge", "Nothing to measure yet", "The open sessions haven't logged how full they are.")));
        var top = rows[0];
        var number = W.Stack(-2, W.Number(Format.Percent(top.Fraction), 20, Ui.Primary), W.Number(Format.Compact(top.Used), 10));
        foreach (FrameworkElement c in number.Children) c.HorizontalAlignment = HorizontalAlignment.Center;
        number.VerticalAlignment = VerticalAlignment.Center;
        var ring = Press(new Grid { Width = 94, Height = 94, Children = { W.Ring(top.Fraction, 94, 7, top.Full ? Ui.Alert : null), number } }, () => Go(top.Session), $"Go to {top.Session.Name}");
        ring.VerticalAlignment = VerticalAlignment.Center;
        var lines = rows.Take(rows.Count > 4 ? 3 : 4).Select(Line).ToList<UIElement?>();
        if (rows.Count > 4) lines.Add(More(rows.Count - 3));
        var list = W.Stack(rows.Count > 3 ? 5 : 9, [.. lines]);
        list.VerticalAlignment = VerticalAlignment.Center;
        list.Margin = new Thickness(16, 0, 0, 0);
        var body = new DockPanel();
        body.Children.Add(ring);
        body.Children.Add(list);
        return W.Frame(header, body);
    }

    private Button Line(ContextGaugeStore.Row r)
    {
        var words = W.Split(W.Body(r.Session.Name), W.Number($"{Format.Percent(r.Fraction)} of {r.LimitWords}", 10.5, r.Full ? Ui.Alert : null));
        words.Height = 16;
        return Press(W.Stack(3, words, W.MeterBar(r.Fraction, 3, r.Full ? Ui.Alert : null)), () => Go(r.Session), "Go to this session");
    }
}

/// <summary>Counts down to when the prompt cache goes cold.</summary>
internal sealed class CacheCountdownView(CacheCountdownStore store) : AgentView<CacheCountdownStore>(store)
{
    protected override TimeSpan? Tick => CacheCountdownStore.Ticks(Store.At(DateTime.UtcNow)) ?? TimeSpan.FromSeconds(30);

    protected override UIElement Build()
    {
        var header = W.Header("cacheCountdown");
        switch (Store.At(DateTime.UtcNow))
        {
            case CacheCountdownStore.Phase.Unknown u: return Shown(Middle("stopwatch", "No cache yet", u.Name), "Go to this session");
            case CacheCountdownStore.Phase.Compacted c: return Shown(Middle("stopwatch", "Compacted", "New cache with your next message"), $"Compacting {c.Name} ended its old cache.");
            case CacheCountdownStore.Phase.Cold c:
                return Shown(Middle("snow", "Cache is cold", c.Since < TimeSpan.FromDays(1) ? $"{c.Name}, {AgentWords.Elapsed(c.Since)} ago" : c.Name), "The next message reads the whole conversation again, so it's slower and uses more.");
            case CacheCountdownStore.Phase.Warm w:
                var (value, unit) = CacheCountdownStore.Clock(w.Left);
                var number = W.Stack(-3, W.Number(value, 20, w.Low ? Ui.Alert : Ui.Primary), unit == null ? null : W.Quiet(unit));
                foreach (FrameworkElement c in number.Children) c.HorizontalAlignment = HorizontalAlignment.Center;
                number.VerticalAlignment = VerticalAlignment.Center;
                var name = W.Quiet(w.Name);
                name.HorizontalAlignment = HorizontalAlignment.Center;
                var all = W.Stack(6, new Grid { Width = 76, Height = 76, Children = { W.Ring(w.Left / w.Life, 76, 5, w.Low ? Ui.Alert : null), number } }, name);
                all.VerticalAlignment = VerticalAlignment.Center;
                return Shown(all, $"Send a message before this runs out and the conversation is read from the {(w.Life > TimeSpan.FromMinutes(10) ? "one-hour" : "five-minute")} cache.");
            default:
                if (Store.Failed) return W.Frame(header, Middle("warning", "Couldn't look", "It tries again by itself"));
                return W.Frame(header, Store.Loaded ? Middle("stopwatch", "No Claude session", "Open one to see its cache") : Middle("stopwatch", "Looking for agents", null));
        }

        DockPanel Shown(FrameworkElement content, string tip) => W.Frame(header, Press(content, () => Go(Store.Session), tip));
    }
}

/// <summary>One agent that looks out of hand, or that none does.</summary>
internal sealed class RunawayAlarmView(RunawayAlarmStore store) : AgentView<RunawayAlarmStore>(store)
{
    private const double Settle = 0.7;
    private string? _flag;
    private DateTime _since;

    protected override UIElement Build()
    {
        var header = W.Header("runawayAlarm");
        if (Store.Failed) return W.Frame(header, Middle("warning", "Couldn't look", "It tries again by itself"));
        if (Store.Current is not { } f)
        {
            _flag = null;
            var n = Store.Working.Count();
            return W.Frame(header, !Store.Loaded ? Middle("eye", "Looking for agents", null) : n > 0 ? Middle("check", "Nothing out of hand", $"{AgentWords.Count(n, "agent", "agents")} working") : Middle("moon", "All quiet", "No agents working"));
        }
        // Another agent can slide in under the pointer, so nothing here can be pressed for a moment.
        var now = DateTime.UtcNow;
        if (_flag != f.Id) { (_flag, _since) = (f.Id, now); W.Later(Settle + 0.05, Queue); }
        var card = Card(f);
        card.IsHitTestVisible = (now - _since).TotalSeconds >= Settle;
        return W.Frame(header, card);
    }

    private DockPanel Card(RunawayAlarmStore.Flag f)
    {
        var session = Store.SessionOf(f);
        var name = new DockPanel();
        var dot = W.Dot(Ui.Alert);
        dot.Margin = new Thickness(0, 1, 6, 0);
        name.Children.Add(dot);
        name.Children.Add(W.Strong(f.Name));
        var words = W.Wrapped(Store.Note is { } note && note.Id == f.Id ? note.Text : f.Words, 12, Ui.Secondary, 2);
        var about = Press(W.Stack(3, name, words), () => Go(session), "Go to this session");
        var more = Store.Flags.Count > 1 ? W.Flat(W.Quiet($"+{Store.Flags.Count - 1} more"), Store.ShowNext, "Show the next one") : null;
        if (more != null) more.HorizontalAlignment = HorizontalAlignment.Left;
        UIElement second = !Store.CanStop(f) ? W.Chip("Open", () => Go(session)) : Store.Stopping == f.Id ? W.Quiet("Stopping")
            : Confirm("stop." + f.Id, "Stop", () => Store.Stop(f), "Stop it?", "Stops this background session. The chat is kept.");
        var buttons = W.Line(6, W.Chip("Fine", () => Store.MarkFine(f), tip: "Don't flag this turn again"), second);
        var all = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(buttons, Dock.Bottom);
        all.Children.Add(buttons);
        var top = W.Stack(3, about, more);
        top.VerticalAlignment = VerticalAlignment.Top;
        all.Children.Add(top);
        return all;
    }
}

/// <summary>Today's cost by model, beside the last seven days.</summary>
internal sealed class AISpendView(AISpendStore store) : FeatureView<AISpendStore>(store)
{
    protected override UIElement Build()
    {
        var note = W.Quiet(Store.Now != null && Store.Problem != AISpendStore.Trouble.None ? "Couldn't read the logs" : "Estimate, not a bill");
        note.ToolTip = "What today's Claude Code and Codex work on this PC would cost at API prices. A subscription doesn't charge this.";
        var header = W.Header("aiSpend", note);
        if (Store.Now is not { } s)
            return W.Frame(header, Store.Problem switch
            {
                AISpendStore.Trouble.None => W.Empty("card", "Adding up today's work", "The first time takes a moment."),
                AISpendStore.Trouble.NothingHere => W.Empty("card", "No agent work on this PC yet", "Claude Code and Codex sessions are counted from their own logs."),
                _ => W.Empty("warning", "Couldn't read the logs", "Claude Code's and Codex's folders didn't open."),
            });
        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(142) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        var chart = Chart(s);
        Grid.SetColumn(chart, 2);
        body.Children.Add(Left(s));
        body.Children.Add(chart);
        return W.Frame(header, body);
    }

    private static DockPanel Left(AISpendStore.Summary s)
    {
        StackPanel top;
        if (s.Today > 0)
        {
            var money = W.Number(Format.Money(s.Today), 32, Ui.Primary);
            money.LineHeight = 38;
            money.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            top = W.Stack(0, money, W.Quiet("at API prices"));
        }
        // Work without a known price isn't work that cost nothing.
        else top = W.Stack(3, Ui.Text(s.Gaps == null ? "Nothing yet today" : "No price for today", 14, null, FontWeights.SemiBold), s.Gaps == null ? W.Wrapped("Agent work shows up here as it happens.", 10.5, Ui.Secondary, 2) : null);
        top.VerticalAlignment = VerticalAlignment.Top;
        var room = s.Gaps == null ? 3 : 2;
        var cut = s.Models.Count > room ? room - 1 : s.Models.Count;
        var lines = s.Models.Take(cut).Select(m => Line(m.Name, m.Cost)).ToList<UIElement?>();
        if (s.Models.Count > cut) lines.Add(Line($"{s.Models.Count - cut} more", s.Models.Skip(cut).Sum(m => m.Cost)));
        if (s.Gaps != null) lines.Add(W.Quiet(s.Gaps));
        var bottom = W.Stack(2, [.. lines]);
        var all = new DockPanel();
        DockPanel.SetDock(bottom, Dock.Bottom);
        all.Children.Add(bottom);
        all.Children.Add(top);
        return all;
    }

    private static DockPanel Line(string name, double cost) => W.Split(Ui.Text(name, 10.5), W.Number(cost is > 0 and < 0.01 ? "<$0.01" : Format.Money(cost)));

    private const double Tall = 70;

    private static DockPanel Chart(AISpendStore.Summary s)
    {
        var peak = Math.Max(s.Days.Max(d => d.Cost), 0.01);
        var days = W.Columns(7, [.. s.Days.Select((d, i) =>
        {
            var today = i == s.Days.Count - 1;
            var bar = new Border { Height = d.Cost > 0 ? Math.Max(3, Tall * d.Cost / peak) : 2, CornerRadius = new CornerRadius(d.Cost > 0 ? 3 : 1), Background = d.Cost > 0 ? Ui.White(today ? 0.92 : 0.36) : Ui.Track };
            var letter = Ui.Text(d.Letter, 9, today ? Ui.Primary : Ui.Secondary, today ? FontWeights.SemiBold : null);
            letter.HorizontalAlignment = HorizontalAlignment.Center;
            var day = W.Stack(4, bar, letter);
            day.VerticalAlignment = VerticalAlignment.Bottom;
            // With a background, the space above the bar shows the tip too.
            day.Background = Brushes.Transparent;
            if (!s.Filling || today) day.ToolTip = Format.Money(d.Cost);
            return (UIElement)day;
        })]);
        days.VerticalAlignment = VerticalAlignment.Bottom;
        var top = W.Split(W.Quiet(s.Filling ? "Reading earlier days" : "7 days"), s.Filling ? null : W.Number(Format.Money(s.Week)));
        DockPanel.SetDock(top, Dock.Top);
        var all = new DockPanel();
        all.Children.Add(top);
        all.Children.Add(days);
        return all;
    }
}

/// <summary>Lines added and removed in each project an agent is in.</summary>
internal sealed class LiveDiffView(LiveDiffStore store) : FeatureView<LiveDiffStore>(store)
{
    protected override UIElement Build()
    {
        if (Store.NoGit) return W.Frame(W.Header("liveDiff"), W.Hint("This needs Git, a free tool. Once it's installed, changes show up here by themselves.", "Get Git", () => OpenIn.Url(CommandTool.Git.Website)));
        if (Store.Failed) return W.Frame(W.Header("liveDiff"), W.Empty("warning", "Couldn't look for agents", "Windows didn't say what's running. It tries again by itself."));
        if (Store.Projects is not { } projects) return W.Frame(W.Header("liveDiff"), W.Empty("code", "Looking for agents"));
        var total = Store.Total;
        var header = W.Header("liveDiff", projects.Count > 1 && total.Files > 0 ? Numbers(total, 10.5) : null);
        if (projects.Count == 0) return W.Frame(header, W.Hint("No agents are running. When one is, the lines it adds and removes show up here."));
        var (cut, few) = (projects.Count > 5, projects.Count < 4);
        var most = projects.Max(p => p.Lines is { } c ? c.Added + c.Removed : 0);
        var rows = projects.Take(cut ? 4 : 5).Select(p => Row(p, few, most)).ToList<UIElement?>();
        if (cut) rows.Add(W.Quiet($"+{projects.Count - 4} more"));
        return W.Frame(header, W.Stack(few ? 7 : 1, [.. rows]));
    }

    private FrameworkElement Row(LiveDiffStore.Project p, bool tall, long most)
    {
        var tip = p.Trouble == LiveDiffStore.Trouble.NotTrusted ? $"{p.Folder}\nThis folder belongs to another Windows user. Git reads it once it's in git's safe.directory setting." : $"{p.Folder}\nClick to open in your editor";
        var row = W.Row(p.Name, p.Lines != null && p.Name.Length > 16 ? null : p.Detail, p.Working ? Mark.Pulsing : Mark.Colored(Ui.Tertiary), tip: tip,
            onClick: () => { if (!Store.IsSample) OpenIn.Editor(p.Folder); }, trailing: p.Lines is { Files: > 0 } c ? Numbers(c, 12) : null);
        return tall && p.Lines != null ? W.Stack(3, row, Bar(p.Lines, most)) : row;
    }

    private static StackPanel Numbers(LiveDiffStore.Count c, double size)
    {
        var s = W.Line(6, W.Number($"+{c.Added.ToString("N0", CultureInfo.CurrentCulture)}{(c.Capped ? "+" : "")}", size, Ui.Primary), W.Number($"−{c.Removed.ToString("N0", CultureInfo.CurrentCulture)}", size));
        s.Background = Brushes.Transparent;
        s.ToolTip = c.Capped ? "At least this many. Very big new files aren't counted." : "Lines since the last commit";
        return s;
    }

    /// <summary>Added bright, removed dim, as long as the project's share of the biggest change.</summary>
    private static Grid Bar(LiveDiffStore.Count c, long most)
    {
        var g = new Grid { Height = 3, Children = { new Border { CornerRadius = new CornerRadius(1.5), Background = Ui.Track } } };
        var parts = new Grid();
        void Part(double size, Brush? color)
        {
            if (size <= 0) return;
            parts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(size, GridUnitType.Star), MinWidth = color == null ? 0 : 3 });
            if (color == null) return;
            var b = new Border { CornerRadius = new CornerRadius(1.5), Background = color, Margin = new Thickness(parts.Children.Count > 0 ? 1.5 : 0, 0, 0, 0) };
            Grid.SetColumn(b, parts.ColumnDefinitions.Count - 1);
            parts.Children.Add(b);
        }
        Part(c.Added, Ui.White(0.88));
        Part(c.Removed, Ui.White(0.38));
        Part(most - c.Added - c.Removed, null);
        g.Children.Add(parts);
        return g;
    }
}

/// <summary>What can be set for these widgets.</summary>
internal static class AgentOptions
{
    public static UIElement Monitor(AIMonitorStore s) => O.Stack(
        [.. Enum.GetValues<AgentTool>().Select(t => O.Toggle(AgentSession.TitleOf(t), s.Shows(t), on => s.SetShows(t, on))),
         O.Note("Counts the prompts Claude Code and Codex are working on, in a terminal, an editor or their own apps. Chats in a browser and in other apps aren't counted, and neither are sessions inside WSL.")]);

    public static UIElement Done(DoneNeedsReviewStore s) => O.Stack(
        O.Toggle("Notify me when an agent finishes", s.Notify, s.SetNotify),
        O.Note("The notification names the session, not what it said. If none show up, check that Windows allows them for Glass Widgets."),
        O.Link("Open notification settings", () => OpenIn.Settings("notifications")));

    public static UIElement Context(ContextGaugeStore s) => O.Toggle("Measure up to auto-compact", s.ToCompact, s.SetToCompact,
        "Claude Code normally compacts sessions with a 1M window near 400k tokens. Turn this on to see how close they are to that, instead of to the full window.");

    public static UIElement Alarm(RunawayAlarmStore s)
    {
        var r = s.Limits;
        return O.Stack(
            O.Text("Flag an agent when", 12, Ui.Secondary),
            Rule($"the same step fails {r.Fails} times in a row", r.FailsOn, on => s.SetRules(s.Limits with { FailsOn = on }), by => s.SetRules(s.Limits with { Fails = Math.Clamp(s.Limits.Fails + by, 3, 12) })),
            Rule($"one turn takes {r.Minutes} minutes", r.LongOn, on => s.SetRules(s.Limits with { LongOn = on }), by => s.SetRules(s.Limits with { Minutes = Math.Clamp(s.Limits.Minutes + 10 * by, 10, 480) })),
            Rule($"it uses tokens {r.Burn}x faster than usual", r.BurnOn, on => s.SetRules(s.Limits with { BurnOn = on }), by => s.SetRules(s.Limits with { Burn = Math.Clamp(s.Limits.Burn + by, 2, 20) })),
            O.Note("Usual is learned from about an hour of your agents' own work on this PC. The alarm never stops anything by itself."));
    }

    private static UIElement Rule(string words, bool on, Action<bool> set, Action<int> step)
    {
        var less = W.IconButton("minus", "Less", () => step(-1));
        var more = W.IconButton("plus", "More", () => step(1));
        less.IsEnabled = more.IsEnabled = on;
        return O.Setting(words, null, W.Line(8, less, more, O.Switch(on, set, words)));
    }
}
