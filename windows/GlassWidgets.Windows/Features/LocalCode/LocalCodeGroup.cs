using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GlassWidgets.Features.LocalCode;

namespace GlassWidgets.Windows.Features.LocalCode;

/// <summary>What runs and lives on this PC: servers, projects, containers, commands, disk space and the connection.</summary>
internal sealed class LocalCodeGroup : IFeatureGroup
{
    public IEnumerable<Feature> Features { get; } =
    [
        Feature.Of("localhost", s => new LocalhostStore(s), s => new LocalhostView(s), LocalhostView.Options),
        Feature.Of("worktrees", s => new WorktreesStore(s, Programs.Present, FolderTree.Unlink), s => new WorktreesView(s), _ => ProjectFolders.Options()),
        Feature.Of("unpushed", s => new UnpushedStore(s, Programs.Present), s => new UnpushedView(s), _ => ProjectFolders.Options()),
        Feature.Of("containers", s => new ContainersStore(s, Clip.Copy, LocalOpen.File), s => new ContainersView(s)),
        Feature.Of("myCommand", s => new MyCommandStore(s, MyCommandView.Words), s => new MyCommandView(s), MyCommandView.Options),
        Feature.Of("actionButtons", s => new ActionButtonsStore(s, LocalOpen.Item, ActionButtonsView.Mark), s => new ActionButtonsView(s), ActionButtonsView.Options),
        Feature.Of("diskRescue", s => new DiskRescueStore(s, new(Programs.All, FolderTree.Recycle, Programs.Quietly)), s => new DiskRescueView(s), DiskRescueView.Options),
        Feature.Of("connection", s => new ConnectionStore(s), s => new ConnectionView(s)),
    ];
}

/// <summary>Opens what the person picked for one of their own buttons. (OpenIn only opens web pages and folders, since what it
/// gets can come from the web.)</summary>
internal static class LocalOpen
{
    private static bool Start(ProcessStartInfo info)
    {
        if (AppPaths.IsTemporary) return false;
        info.UseShellExecute = true;
        try { using var p = Process.Start(info); return true; }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException or InvalidOperationException) { return false; }
    }

    /// <summary>A program starts in its own folder, like from the Start menu; any other file opens in its app.</summary>
    public static bool File(string path) => Path.IsPathFullyQualified(path) && System.IO.File.Exists(path) && Start(new(path) { WorkingDirectory = Path.GetDirectoryName(path)! });

    public static string? Item(ActionItem item)
    {
        if (item.Kind == ActionKind.Program) return File(item.Value) ? null : System.IO.File.Exists(item.Value) ? "It couldn't be opened" : "It isn't there any more";
        return ActionButtons.Address(item.Value) is { } link && Start(new(link.AbsoluteUri)) ? null : "No app opens that link";
    }
}

/// <summary>Pieces the widgets in this folder share.</summary>
internal static class LocalParts
{
    /// <summary>Rows of 20 that page instead of scrolling, with one quiet line of 14 under them.</summary>
    public static UIElement Rows<T>(IReadOnlyList<T> items, int page, Action<int> turn, Func<T, UIElement> row, string? note = null, bool alert = false, Action? noteAction = null, int perPage = 4)
    {
        var pages = Math.Max(1, (items.Count + perPage - 1) / perPage);
        var at = Math.Min(page, pages - 1);
        var shown = items.Skip(at * perPage).Take(perPage).ToList();
        var after = items.Count - at * perPage - shown.Count;

        UIElement words = new Border();
        if (note != null)
        {
            var text = Ui.Text(note, 10.5, alert ? Ui.Alert : Ui.Tertiary);
            text.ToolTip = note;
            words = noteAction == null ? text : W.Flat(text, noteAction, note);
        }
        var foot = W.Split(words, pages > 1 ? W.Flat(W.Quiet(after > 0 ? $"+{after} more" : "Back to first"), () => turn(after > 0 ? at + 1 : 0), "Next page") : null);
        foot.Height = 14;
        DockPanel.SetDock(foot, Dock.Bottom);
        var all = new DockPanel { LastChildFill = true };
        all.Children.Add(foot);
        var list = W.Stack(3, [.. shown.Select(row)]);
        list.VerticalAlignment = VerticalAlignment.Top;
        all.Children.Add(list);
        return all;
    }

    /// <summary>A copy icon that turns into a tick for a moment.</summary>
    public static Button CopyIcon(string tip, string text)
    {
        Button? b = null;
        return b = W.IconButton("copy", tip, () =>
        {
            b!.Content = Icons.Make(Clip.Copy(text) ? "check" : "x", 10, Ui.Primary);
            W.Later(1.5, () => b.Content = Icons.Make("copy", 10, Ui.Secondary));
        }, 10);
    }

    public static Button CopyChip(string title, string text, string tip) { var b = W.Copy(title, () => text); b.ToolTip = tip; return b; }

    /// <summary>Shrinks to fit the width there is, but never grows.</summary>
    public static Viewbox Fit(UIElement content) => new() { Child = content, StretchDirection = StretchDirection.DownOnly, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left };

    public static void ShowOptions(string kind) { if (FeatureRegistry.Find(kind) is { } f) OptionsWindow.Show(f); }

    public static UIElement Line() => new Border { Height = 1, Background = O.Line };

    public static Button SmallIcon(string icon, string tip, Action onClick, bool enabled = true) { var b = W.IconButton(icon, tip, onClick); b.IsEnabled = enabled; return b; }
}

/// <summary>
/// Options with something half filled in. The options window makes its content anew whenever the widget's data changes, so
/// the draft is kept here, until the window closes. `build` gets the draft and a way to draw again.
/// </summary>
internal sealed class DraftOptions<T>(Func<T> start, Func<T, Action, UIElement> build) where T : class
{
    private T? _draft;
    private ContentControl? _shown;

    public UIElement Make()
    {
        var root = new ContentControl { Focusable = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var draft = _draft ??= start();
        _shown = root;
        // A newer one may have taken its place by then, and carries on with the draft.
        root.Unloaded += (_, _) => { if (_shown == root) (_shown, _draft) = (null, null); };
        void Draw() => root.Content = build(draft, Draw);
        Draw();
        return root;
    }
}
