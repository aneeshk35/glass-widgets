using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using GlassWidgets.Features.Upkeep;

namespace GlassWidgets.Windows.Features.Upkeep;

internal sealed class QuickLaunchView(QuickLaunchStore store) : FeatureView<QuickLaunchStore>(store)
{
    private Button? _start;

    protected override UIElement Build()
    {
        if (Store.NothingInstalled)
            return W.Frame(W.Header("quickLaunch"), W.Hint("Start Claude Code or Codex from here once one of them is installed.", "Get Claude Code", () => OpenIn.Url(CommandTool.Claude.Website)));
        var agent = QuickLaunchStore.TitleOf(Store.Codex);
        UIElement? which = Store.HasClaude == true && Store.HasCodex == true
            ? Parts.Menu(agent, null, "Which agent to start", 110, (QuickLaunchStore.TitleOf(false), () => Store.Pick(false)), (QuickLaunchStore.TitleOf(true), () => Store.Pick(true)))
            : Store.HasClaude != null ? W.Quiet(agent) : null;

        var field = Keep("draft", () =>
        {
            var f = W.Field("What should it do?", _ => { if (Store.CanStart) Store.Begin(); }, Store.Draft);
            f.TextChanged += (_, _) => { Store.Draft = f.Text; if (_start != null) _start.IsEnabled = Store.CanStart; };
            return f;
        });
        if (field.Text != Store.Draft) field.Text = Store.Draft;

        var where = W.Split(Left(Parts.FolderMenu(Store.Folder, Store.Recents, Store.PickFolder)), !Store.Codex && Store.CanBackground
            ? Parts.Menu(Store.InBackground ? "Background" : "Terminal", Store.InBackground ? "moon" : "terminal", "Where it runs", 110, ("In a new terminal window", () => Store.SetBackground(false)), ("In the background", () => Store.SetBackground(true))) : null);

        _start = W.Chip(Store.Starting ? "Starting" : "Start", Store.Begin, Store.Starting ? null : "play", prominent: true);
        _start.IsEnabled = Store.CanStart;
        UIElement state;
        if (Store.Note is { } note)
        {
            var words = Ui.Text(note.Text, 10.5, note.Failed ? Ui.Alert : Ui.Primary);
            words.VerticalAlignment = VerticalAlignment.Center;
            words.ToolTip = note.Text;
            state = note.Attach is { } id ? W.Line(6, words, W.Chip("Open", () => Store.Attach(id))) : words;
        }
        else state = W.Line(6, Icons.Make("shield", 10, Ui.Secondary), W.Quiet(Store.Permission));
        var bottom = W.Split(state, _start);
        bottom.Height = 20;

        var grid = new UniformlySpaced(field, where, bottom);
        return W.Frame(W.Header("quickLaunch", which), grid, 6);
    }

    private static Button Left(Button b) { b.HorizontalAlignment = HorizontalAlignment.Left; return b; }

    public static UIElement Options(QuickLaunchStore store) => O.Stack(
        O.Text("Agents start with the permissions you already use in Claude Code or Codex. This widget never lets Claude Code skip permission checks, even if that's your usual setting."),
        O.Text("In the background, Claude Code may work in its own copy of the project. Find it later with \"claude agents\" in a terminal."),
        store.Folder is { } folder ? O.Note($"Folder: {folder}") : null);
}

/// <summary>A few lines spread over the whole height: the first at the top, the last at the bottom.</summary>
internal sealed class UniformlySpaced : Grid
{
    public UniformlySpaced(params UIElement[] lines)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) RowDefinitions.Add(new RowDefinition());
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            SetRow(lines[i], i * 2);
            Children.Add(lines[i]);
        }
    }
}

internal sealed class PromptQueueView(PromptQueueStore store) : FeatureView<PromptQueueStore>(store)
{
    protected override TimeSpan? Tick => Store.Running != null ? TimeSpan.FromSeconds(30) : null;

    protected override UIElement Build()
    {
        if (Store.Installed == false)
            return W.Frame(W.Header("promptQueue"), W.Hint("Line up prompts for Claude Code to work through while you're away.", "Get Claude Code", () => OpenIn.Url(CommandTool.Claude.Website)));
        var field = Keep("add", () =>
        {
            TextBox? f = null;
            return f = W.Field("Add a prompt", text => { if (Store.Add(text)) f!.Text = ""; });
        });
        var body = W.Stack(0, W.Split(field, Parts.FolderMenu(Store.Folder, Store.Recents, Store.PickFolder, 110)), new Border { Height = 4 });
        if (Store.Untrusted is { } folder)
            body.Children.Add(W.Row($"Open {Words.Cut(Folders.Name(folder), 20)} in Claude Code first", mark: new Mark("warning", Ui.Alert), strong: false,
                tip: "Claude Code asks once whether you trust a folder. Answer it there, then press Start here.", trailing: W.Chip("Open", Store.OpenUntrusted)));
        var all = Store.Listed;
        if (all.Count == 0)
        {
            if (Store.Untrusted == null) body.Children.Add(new Border { Child = W.Wrapped("They run one after another in the folder you choose, once you press Start. Steps that need your OK are skipped.", 12, Ui.Secondary, 4), Margin = new Thickness(0, 6, 0, 0) });
            return W.Frame(W.Header("promptQueue", [.. Controls()]), body, 4);
        }
        var room = Store.Untrusted == null ? 4 : 3;
        var cut = all.Count > room;
        foreach (var item in all.Take(cut ? room - 1 : room)) body.Children.Add(Line(item));
        if (cut) body.Children.Add(Parts.More($"+{all.Count - room + 1} more", () => Parts.ShowOptions("promptQueue")));
        return W.Frame(W.Header("promptQueue", [.. Controls()]), body, 4);
    }

    private IEnumerable<UIElement> Controls()
    {
        if (Store.Running != null)
        {
            if (Store.Stopping) yield return W.Quiet("Stopping");
            else if (Store.Outside)
            {
                var words = W.Quiet("Still running from before");
                words.ToolTip = "Glass Widgets quit unexpectedly while this ran. Nothing new starts until it ends.";
                yield return words;
                yield return Low(Confirm("stop", "Stop", Store.StopNow));
            }
            else if (Store.Going) yield return Low(W.Chip("Pause", Store.Pause, "pause"));
            else
            {
                yield return W.Quiet("Pausing");
                yield return Low(W.Chip("Resume", Store.Resume, "play"));
                yield return Low(Confirm("stop", "Stop now", Store.StopNow));
            }
            yield break;
        }
        if (Store.Problem is { } problem) yield return Ui.Text(problem, 10.5, Ui.Alert);
        else if (Store.Waiting.Count > 0) yield return W.Quiet(Cli.PermissionText(Store.Mode, unattended: true));
        if (Store.Waiting.Count > 0) yield return Low(W.Chip("Start", Store.Begin, "play", prominent: true));
    }

    /// <summary>A header is 16 high.</summary>
    private static Button Low(Button b) { b.Height = 16; return b; }

    private static string Skipped(int n) => Words.Count(n, "step", "steps") + " skipped";

    private FrameworkElement Line(PromptQueueStore.Item item)
    {
        var (detail, news) = item.State switch
        {
            PromptQueueStore.ItemState.Running => (item.Started is { } s ? Words.Elapsed(s, DateTime.UtcNow) : null, null),
            PromptQueueStore.ItemState.Waiting => (Store.Folder is { } f && Folders.Same(f, item.Folder) ? null : Folders.Name(item.Folder), null),
            PromptQueueStore.ItemState.Done => ((item.Refused > 0 ? $"{item.Refused} skipped · " : "") + item.Result, null),
            PromptQueueStore.ItemState.NeedsOk => ((string?)null, Skipped(item.Refused)),
            _ => (null, Words.Cut(item.Result ?? "Failed", 26)),
        };
        UIElement? up = item.State == PromptQueueStore.ItemState.Waiting && Store.Waiting[0].Id != item.Id ? W.IconButton("up", "Move up", () => Store.Move(item, -1), 9) : null;
        UIElement? remove = item.State != PromptQueueStore.ItemState.Running ? W.IconButton("x", "Remove", () => Store.Remove(item), 9) : null;
        var mark = item.State switch
        {
            PromptQueueStore.ItemState.Running => Mark.Pulsing, PromptQueueStore.ItemState.Waiting => Mark.Colored(Ui.Tertiary),
            PromptQueueStore.ItemState.Done => Mark.Of("check"), _ => new Mark("warning", Ui.Alert),
        };
        var row = W.Row(item.Finished ? Words.Cut(item.Line, 26) : item.Line, detail, mark, news, alert: true, strong: item.State == PromptQueueStore.ItemState.Running,
            onClick: item.Session != null ? () => Store.Open(item) : null, tip: Tip(item), trailing: [.. Buttons(Store, item), up, remove]);
        return Parts.OnHover(row, up, remove);
    }

    private static string Tip(PromptQueueStore.Item item) => string.Join("\n", new[]
    {
        Words.Start(item.Prompt, 600), item.Folder, item.Result,
        item.Refused > 0 ? $"{Words.Count(item.Refused, "step", "steps")} needed your OK and {(item.Refused == 1 ? "was" : "were")} skipped." : null,
    }.Where(s => !string.IsNullOrEmpty(s)));

    private static IEnumerable<UIElement> Buttons(PromptQueueStore store, PromptQueueStore.Item item)
    {
        if (item.State == PromptQueueStore.ItemState.Failed) yield return W.Chip("Retry", () => store.Retry(item));
        if (item.State == PromptQueueStore.ItemState.NeedsOk && item.Session != null) yield return W.Chip("Open", () => store.Open(item));
    }

    public static UIElement Options(PromptQueueStore store)
    {
        UIElement Entry(PromptQueueStore.Item item)
        {
            List<UIElement> buttons = [];
            if (item.State == PromptQueueStore.ItemState.Waiting) buttons.AddRange([W.IconButton("up", "Move up", () => store.Move(item, -1)), W.IconButton("down", "Move down", () => store.Move(item, 1))]);
            buttons.AddRange(Buttons(store, item));
            if (item.State != PromptQueueStore.ItemState.Running) buttons.Add(W.IconButton("x", "Remove", () => store.Remove(item)));
            return Parts.Entry(item.Line, item.Result ?? $"{(item.State == PromptQueueStore.ItemState.Running ? "Running" : "Waiting")} in {Folders.Name(item.Folder)}", item.Attention, Tip(item), [.. buttons]);
        }
        return O.Stack(
            O.Text("Each prompt is its own Claude Code run and uses your plan or credits. The queue stops if one fails or has to skip a step, and it's paused whenever Glass Widgets starts."),
            O.Text("Nobody is there to answer questions, so steps that need your OK are skipped. Your own Claude Code permission rules still apply, and permission checks are never turned off. Prompts only run in folders you've told Claude Code to trust."),
            O.Setting("New prompts run in", null, Parts.FolderMenu(store.Folder, store.Recents, store.PickFolder)),
            store.Items.Count > 0 ? Parts.Divider() : null,
            store.Items.Count > 0 ? Parts.List(220, store.Listed.Select(Entry)) : null,
            store.Finished.Count > 0 ? O.Button("Clear finished", store.ClearFinished) : null);
    }
}

internal sealed class PromptShelfView(PromptShelfStore store) : FeatureView<PromptShelfStore>(store)
{
    private ContentControl? _list;
    private string? _copied;

    protected override UIElement Build()
    {
        var header = W.Header("promptShelf", W.IconButton("plus", "Add a prompt", () => Parts.ShowOptions("promptShelf")));
        var count = Store.Entries.Count;
        if (count == 0) return W.Frame(header, Store.Looked ? W.Hint("Keep the prompts you use again and again. One click copies them.", "Add a prompt", () => Parts.ShowOptions("promptShelf")) : Parts.Centered("Looking"));
        var field = Keep("search", () =>
        {
            TextBox? f = null;
            f = W.Field("", _ => { if (Store.Shown.FirstOrDefault() is { } first && Copy(first)) f!.Text = ""; }, Store.Query);
            // Only the list changes while someone types, never the field itself.
            f.TextChanged += (_, _) => { Store.Query = f.Text; if (_list != null) _list.Content = List(); };
            return f;
        });
        field.Tag = count > 1 ? $"Search {count} prompts and skills" : "Search";
        _list = new ContentControl { Content = List(), Focusable = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        return W.Frame(header, W.Stack(4, field, _list), 4);
    }

    private UIElement List()
    {
        var shown = Store.Shown;
        if (shown.Count == 0) return W.Wrapped("Nothing matches.", 12, Ui.Secondary);
        var cut = shown.Count > 4;
        var list = W.Stack(0, [.. shown.Take(cut ? 3 : 4).Select(Line)]);
        if (cut) list.Children.Add(Parts.More($"+{shown.Count - 3} more, search to find them"));
        return list;
    }

    private FrameworkElement Line(PromptShelfStore.Entry e)
    {
        var (own, pinned) = (e.Kind == PromptShelfStore.Kind.Own, Store.IsPinned(e));
        var copied = _copied == e.Id;
        var source = copied ? Ui.Text("Copied", 10.5) : Ui.Text(e.Source, 10.5, Ui.Tertiary);
        var pin = W.IconButton(pinned ? "unpin" : "pin", pinned ? "Unpin" : "Pin to the top", () => Store.TogglePin(e), 9, lit: pinned);
        var row = W.Row(e.Name, e.Detail, Mark.Of(e.Icon), onClick: () => Copy(e), tip: own ? "Click to copy" : $"{e.Detail}\nClick to copy {e.Name}".TrimStart('\n'), trailing: [source, pin]);
        return Parts.Tall(Parts.OnHover(row, own && !copied ? source : null, pinned ? null : pin), 19);
    }

    private bool Copy(PromptShelfStore.Entry e)
    {
        if (Store.IsSample || !GlassWidgets.Windows.Clip.Copy(e.Text)) return false;
        _copied = e.Id;
        Queue();
        W.Later(1.5, () => { if (_copied == e.Id) { _copied = null; Queue(); } });
        return true;
    }
}

internal static class PromptShelfOptions
{
    /// <summary>What's being typed. Kept here because options are redrawn whenever the widget's data changes.</summary>
    private static string? _editing;
    private static string _name = "", _text = "";

    public static UIElement Build(PromptShelfStore store)
    {
        var holder = new ContentControl { Focusable = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        void Fill() => holder.Content = Content(store, Fill);
        Fill();
        return holder;
    }

    private static UIElement Content(PromptShelfStore store, Action redraw)
    {
        void Reset() { (_editing, _name, _text) = (null, "", ""); redraw(); }
        Button keep = O.Button(_editing == null ? "Add prompt" : "Save changes", () => { store.Put(_editing, _name, _text); Reset(); }, primary: true, enabled: _text.Trim().Length > 0);
        var name = O.Field("Name (optional)", _name, t => _name = t);
        var text = W.Field("Prompt", null, _text, lines: true);
        (text.MinHeight, text.MaxHeight, text.BorderThickness, text.VerticalScrollBarVisibility) = (84, 180, new Thickness(0), ScrollBarVisibility.Auto);
        text.TextChanged += (_, _) => { _text = text.Text; keep.IsEnabled = _text.Trim().Length > 0; };

        UIElement Entry(PromptShelfStore.Saved item) => Parts.Tall(W.Row(item.Name.Length > 0 ? item.Name : Words.Start(item.Text, 200), item.Name.Length > 0 ? Words.Start(item.Text, 200) : null, strong: false, trailing:
        [
            W.IconButton("edit", "Edit", () => { (_editing, _name, _text) = (item.Id, item.Name, item.Text); redraw(); }),
            Parts.Sure("options.shelf." + item.Id, "Delete", () => { if (_editing == item.Id) (_editing, _name, _text) = (null, "", ""); store.Delete(item); }),
        ]), 26);

        return O.Stack(name, new Border { Child = text, Background = O.Control, CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 4, 8, 4) },
            W.Line(8, keep, _editing != null ? O.Button("Cancel", Reset) : null),
            store.Own.Count > 0 ? Parts.Divider() : null,
            store.Own.Count > 0 ? Parts.List(182, store.Own.Select(Entry)) : null,
            Parts.Divider(),
            O.Toggle("Show my commands and skills too", store.ShowFound, store.SetShowFound),
            O.Note("Prompts are kept on this PC, so don't save passwords or keys here."));
    }
}

internal sealed class SessionFinderView(SessionFinderStore store) : FeatureView<SessionFinderStore>(store)
{
    private ContentControl? _list;
    private TextBlock? _count;

    protected override TimeSpan? Tick => TimeSpan.FromSeconds(60);

    protected override UIElement Build()
    {
        _count = W.Quiet("");
        var header = W.Header("sessionFinder", _count);
        if (Store.Chats is not { } all) return W.Frame(header, Parts.Centered("Looking for your chats"));
        if (all.Count == 0) return W.Frame(header, Parts.Centered("Your Claude Code and Codex chats show up here once you start one."));
        var field = Keep("search", () =>
        {
            var f = W.Field("", _ => { if (Store.Shown.FirstOrDefault() is { } first) Store.Open(first); }, Store.Query);
            f.TextChanged += (_, _) => { Store.Query = f.Text; Fill(); };
            return f;
        });
        field.Tag = all.Count == 1 ? "Search" : $"Search {all.Count} recent chats";
        _list = new ContentControl { Focusable = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        Fill();
        return W.Frame(header, W.Stack(4, field, _list), 4);
    }

    private void Fill()
    {
        var shown = Store.Shown;
        if (_count != null) (_count.Text, _count.Foreground) = Store.Note is { } note ? (note, Ui.Primary) : (Store.Query.Length > 0 ? Words.Count(shown.Count, "chat", "chats") : "", Ui.Secondary);
        if (_list != null) _list.Content = shown.Count == 0 ? W.Wrapped("No chat matches that. Only titles and first lines are searched.", 12, Ui.Secondary) : W.Stack(0, [.. shown.Take(4).Select(Line)]);
    }

    private FrameworkElement Line(PastChat c)
    {
        var age = W.Number(DateText.Short(c.Updated, DateTime.UtcNow));
        (age.Width, age.TextAlignment) = (30, TextAlignment.Right);
        return Parts.Tall(W.Row(c.Title, onClick: () => Store.Open(c), tip: $"{c.Title}\n{(c.Folder.Length > 0 ? c.Folder : "Codex")}\nClick to continue in a terminal", trailing: [W.Quiet(SessionFinderStore.Place(c)), age]), 19);
    }
}
