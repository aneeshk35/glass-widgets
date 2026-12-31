using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GlassWidgets.Features.Upkeep;

namespace GlassWidgets.Windows.Features.Upkeep;

internal sealed class KeepAwakeView(KeepAwakeStore store) : FeatureView<KeepAwakeStore>(store)
{
    protected override UIElement Build()
    {
        var alert = Store.Reason is KeepAwakeStore.Why.LowBattery or KeepAwakeStore.Why.Failed;
        var words = W.Stack(2, Ui.Text(Store.Headline, Store.Awake ? 22 : 15, alert ? Ui.Alert : Ui.Primary, FontWeights.SemiBold, Ui.Display), W.Quiet(Store.Detail));
        words.VerticalAlignment = VerticalAlignment.Center;

        var modes = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (mode, title, help) in KeepAwakeStore.Modes)
        {
            var on = Store.Chosen == mode;
            var b = W.Flat(Ui.Text(title, 10, on ? Ui.Ink : Ui.Secondary, FontWeights.SemiBold), () => Store.Set(mode), help);
            (b.Width, b.Height, b.ToolTip, b.Background) = (mode == KeepAwakeStore.Mode.Agents ? 45 : 28, 18, help, on ? Ui.White(0.9) : Brushes.Transparent);
            modes.Children.Add(b);
        }
        var bar = new Border { Child = modes, Background = Ui.Chip, CornerRadius = new CornerRadius(9), HorizontalAlignment = HorizontalAlignment.Left };
        var body = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(bar, Dock.Bottom);
        body.Children.Add(bar);
        body.Children.Add(words);
        return W.Frame(W.Header("agentKeepAwake"), body);
    }

    public static UIElement Options(KeepAwakeStore store) => O.Stack(
        O.Text("Leave the lid open. Closing it puts most laptops to sleep, and this widget can't prevent that.", 12.5, Ui.Primary),
        O.Text("\"Agents\" keeps your PC awake while Claude Code or Codex is working, and lets go the moment they finish or wait for you. The screen can still turn off."),
        O.Text("On battery power it stops below 15%, so a long run can't drain your PC."),
        O.Note("Some newer laptops go to sleep on battery a few minutes after the screen turns off, whatever an app asks for. Plug yours in for long runs."));
}

internal sealed class McpHealthView(McpHealthStore store) : FeatureView<McpHealthStore>(store)
{
    protected override TimeSpan? Tick => TimeSpan.FromSeconds(60);

    private static Mark MarkOf(McpHealthStore.Server s) => Mark.Colored(s.Problem ? Ui.Alert : s.State == McpHealthStore.ServerState.Connected ? Ui.Primary : Ui.Tertiary);

    protected override UIElement Build()
    {
        var header = W.Header("mcpHealth", Store.Servers != null && !Store.Checking ? W.IconButton("refresh", "Check again", Store.Check, 10) : null);
        if (Store.Installed == false) return W.Frame(header, W.Hint("Shows the tools Claude Code can reach.", "Get Claude Code", () => OpenIn.Url(CommandTool.Claude.Website)));
        if (Store.Servers is not { } servers)
        {
            var failed = Store.Problem != null && !Store.Checking;
            var s = W.Stack(9, W.Wrapped(Store.Checking ? "Checking. This can take a minute." : Store.Problem ?? "Not checked yet", 12, failed ? Ui.Alert : Ui.Secondary),
                Store.Checking ? null : W.Chip(failed ? "Try again" : "Check", Store.Check, prominent: true, tip: "Starts your tool servers for a moment to see if they connect"));
            s.VerticalAlignment = VerticalAlignment.Center;
            return W.Frame(header, s);
        }
        var foot = Ui.Text(Store.Footer(DateTime.UtcNow), 10.5, Store.Problem != null && !Store.Checking ? Ui.Alert : Ui.Secondary);
        foot.ToolTip = foot.Text;
        var body = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(foot, Dock.Bottom);
        body.Children.Add(foot);
        body.Children.Add(servers.Count == 0 ? Parts.Centered("Claude Code has no tool servers in this folder.")
            : W.Stack(0, [.. servers.Take(4).Select(s => W.Row(s.Name, null, MarkOf(s), s.Word.Length > 0 ? s.Word : null, s.Problem, s.Problem, tip: s.Detail.Length == 0 ? s.Id : $"{s.Id}\n{s.Detail}"))]));
        return W.Frame(header, body);
    }

    public static UIElement Options(McpHealthStore store) => O.Stack(
        O.Text("A check asks Claude Code to connect to each tool server, which starts the ones that run on your PC for a moment."),
        O.Toggle("Check every 30 minutes while the widget is on screen", store.EveryHalfHour, store.SetEveryHalfHour),
        O.Setting("Check from", null, Parts.FolderMenu(store.Folder ?? store.Recents.FirstOrDefault(), store.Recents, store.PickFolder)),
        store.Folder != null ? O.Button("Use latest project", () => store.PickFolder(null)) : null,
        O.Note("Projects can have their own tools. \"Unchecked\" means Claude Code hasn't been opened in that folder yet."),
        store.Servers is { Count: > 0 } ? Parts.Divider() : null,
        store.Servers is { Count: > 0 } servers ? Parts.List(200, servers.Select(s => W.Row(s.Name, s.State == McpHealthStore.ServerState.Failed ? s.Detail : null, MarkOf(s), s.Word.Length > 0 ? s.Word : "connected", s.Problem, false, tip: s.Detail.Length > 0 ? s.Detail : null))) : null);
}

internal sealed class JanitorView(JanitorStore store) : FeatureView<JanitorStore>(store)
{
    /// <summary>Names exactly these processes, so another list is another question.</summary>
    private static string Key(IEnumerable<JanitorStore.Leftover> list) => string.Join(",", list.Select(l => $"{l.Id.Pid}:{l.Id.Start}"));

    protected override UIElement Build()
    {
        var header = W.Header("agentJanitor");
        if (!Store.Looked) return W.Frame(header, Parts.Centered("Looking"));
        if (Store.Leftovers.Count == 0)
        {
            var check = Icons.Make("check", 20);
            check.HorizontalAlignment = HorizontalAlignment.Left;
            var quiet = W.Stack(6, check, W.Wrapped("Nothing left over from closed agents", 10.5, Ui.Secondary));
            quiet.VerticalAlignment = VerticalAlignment.Center;
            return W.Frame(header, quiet);
        }
        var all = Store.Leftovers;
        var cut = all.Count > (Store.Note == null ? 3 : 2);
        var shown = all.Take(cut ? 2 : 3).ToList();
        // Only ones whose names are on show. The next ones move up for another look.
        var ends = shown.Where(l => l.Kept == null).ToList();
        var list = W.Stack(0, [.. shown.Select(l => Parts.Tall(W.Row(l.Name, value: l.Why ?? Format.Size(l.Memory), strong: false,
            tip: $"{l.Name}{(l.Project.Length > 0 ? " in " + l.Project : "")}\n{l.Path}{(l.Kept == null ? "" : "\nMay be running on purpose, so Clean up leaves it alone")}"), 19))]);
        if (Store.Note is { } note) list.Children.Add(Parts.Tall(Ui.Text(note, 10.5, Ui.Alert), 16));
        else if (cut) list.Children.Add(Parts.More($"+{all.Count - 2} more"));

        UIElement act = Store.Cleaning ? W.Quiet("Cleaning up")
            : ends.Count == 0 ? W.Chip("Review", () => Parts.ShowOptions("agentJanitor"))
            : Parts.Sure("janitor." + Key(ends), "Clean up", () => Store.CleanUp(ends), ends.Count == shown.Count && !cut ? $"End {ends.Count}?" : $"End these {ends.Count}?");
        var foot = W.Split(act, ends.Count > 0 && !Store.Cleaning ? W.IconButton("list", "See them all", () => Parts.ShowOptions("agentJanitor")) : null);
        foot.Height = 20;
        var body = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(foot, Dock.Bottom);
        body.Children.Add(foot);
        body.Children.Add(list);
        return W.Frame(header, body);
    }

    public static UIElement Options(JanitorStore store) => O.Stack(
        O.Text("Dev servers, tool servers and hidden browsers that an agent started and left running after it closed. Only processes this widget saw under a Claude Code, Codex or Gemini session that has since quit are listed."),
        !store.Looked ? O.Note("Looking.") : store.Leftovers.Count == 0 ? O.Note("Nothing is left over right now.") : Parts.List(220, store.Leftovers.Select(l =>
            Parts.Entry(l.Name, string.Join(" · ", new[] { l.Project, l.Why ?? "", Format.Size(l.Memory), "running " + DateText.Short(l.Id.Started, DateTime.UtcNow) }.Where(s => s.Length > 0)), false, l.Path,
                store.Cleaning ? null : Parts.Sure("options.janitor." + Key([l]), "End", () => store.CleanUp([l]))))),
        O.Note("Clean up only ends what's named in the widget, and leaves databases, other services, anything busy and anything with a window alone. End those here one by one."),
        O.Note("Windows has no way to ask a program without a window to quit, so these are ended right away and can't save anything first. Leftovers from before this widget was turned on aren't listed."));
}

internal sealed class ProcessKillerView(ProcessKillerStore store) : FeatureView<ProcessKillerStore>(store)
{
    /// <summary>The rows under the pointer. They keep their places, so a click lands on what was read.</summary>
    private List<string>? _frozen;

    protected override UIElement Build()
    {
        var header = W.Header("processKiller", W.Tabs([(false, "Processor"), (true, "Memory")], Store.ByMemory, m => { _frozen = null; Store.Show(m); }));
        if (!Store.Looked) return W.Frame(header, Parts.Centered("Measuring"));
        var limit = Store.Note == null ? 5 : 4;
        if (!IsMouseOver) _frozen = null;
        var rows = (_frozen is { } f ? f.Select(id => Store.Rows.Find(r => r.Id == id)).OfType<ProcessKillerStore.Row>() : Store.Sorted).Take(limit).ToList();
        var list = W.Stack(1, [.. rows.Select(Line)]);
        list.Background = Brushes.Transparent;
        List<string> ids = [.. rows.Select(r => r.Id)];
        list.MouseEnter += (_, _) => _frozen = ids;
        // Not a redraw: that would replace the rows, which counts as leaving them again.
        list.MouseLeave += (_, _) => _frozen = null;
        if (Store.Note is not { } note) return W.Frame(header, list, 6);
        return W.Frame(header, W.Stack(5, list, Ui.Text(note, 10.5)), 6);
    }

    private UIElement Line(ProcessKillerStore.Row r)
    {
        UIElement act;
        if (r.CanQuit)
        {
            var app = r.Kind == ProcessKillerStore.Kind.App;
            var b = Parts.Sure($"killer.{r.Id}.{string.Join(",", r.Targets.Select(t => $"{t.Pid}:{t.Start}"))}", app ? "Quit" : "End", () => Store.Quit(r), tip: app ? "Asks it to close, so it can still save" : "Ends it right away, without saving");
            b.HorizontalAlignment = HorizontalAlignment.Right;
            act = b;
        }
        else
        {
            var i = Icons.Make("lock", 9, Ui.Tertiary);
            i.HorizontalAlignment = HorizontalAlignment.Right;
            i.ToolTip = r.Kind == ProcessKillerStore.Kind.Rest ? "Task Manager can show what this is" : r.Id == "self" ? "Quit it from its icon next to the clock" : "Part of Windows, so it can't be quit here";
            act = i;
        }
        return W.Row(r.Name, r.Detail, tip: r.Path.Length > 0 ? $"{r.Name}\n{r.Path}" : r.Name, trailing: [W.Number(Store.Value(r), 11.5, Ui.Primary), new Border { Child = act, Width = 48 }]);
    }

    public static UIElement Options(ProcessKillerStore store) => O.Stack(
        O.Text("100% is one full processor core, so a busy app can go above that. Task Manager counts all cores together, so its numbers are smaller."),
        O.Text("Quit asks an app to close, like clicking its X, so it can still ask you to save. A few apps then stay next to the clock. End is for programs without a window: it stops them right away, and they can't save anything first."),
        O.Text("Parts of Windows can't be quit here. What Windows, security tools and other users take is added up as \"Everything else\"."));
}
