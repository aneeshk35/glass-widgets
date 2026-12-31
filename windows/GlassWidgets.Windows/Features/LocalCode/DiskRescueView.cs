using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using GlassWidgets.Features.LocalCode;

namespace GlassWidgets.Windows.Features.LocalCode;

internal sealed class DiskRescueView(DiskRescueStore store) : FeatureView<DiskRescueStore>(store)
{
    private const int PerPage = 3;
    private int _page;
    protected override TimeSpan? Tick => TimeSpan.FromSeconds(60);

    protected override UIElement Build()
    {
        List<UIElement?> side = [];
        if (Store.Scanning is { } scanning)
        {
            side.Add(W.Quiet($"Checking {scanning}"));
            side.Add(W.IconButton("x", "Stop looking for today", Store.StopLooking, 9));
        }
        else if (Store.Clearing == null)
        {
            if (Store.ScannedAt is { } at) side.Add(Ui.Text(DateText.Short(at) is var age && age == "now" ? "Checked now" : $"Checked {age} ago", 10.5, Ui.Tertiary));
            side.Add(W.IconButton("refresh", "Look again", () => Store.Look(byHand: true)));
        }
        var all = new DockPanel { LastChildFill = true };
        var space = Space();
        DockPanel.SetDock(space, Dock.Top);
        all.Children.Add(space);
        all.Children.Add(Folders());
        return W.Frame(W.HeaderNamed("Disk Space Rescue", "disk", [.. side]), all, 3);
    }

    private StackPanel Space()
    {
        var free = W.Number(Store.Free is { } f ? DiskRescueStore.Size(f) : "–", 20, Store.IsLow ? Ui.Alert : Ui.Primary);
        var note = Store.Note;
        var of = W.Quiet(Store.Total is not { } total ? "" : note is { Text: not null, Alert: true } ? "free" : $"free of {DiskRescueStore.Size(total)}");
        of.Margin = new Thickness(5, 0, 0, 3);
        of.VerticalAlignment = VerticalAlignment.Bottom;
        var line = new DockPanel { LastChildFill = true, Height = 27 };
        line.Children.Add(free);
        line.Children.Add(of);
        var right = note.Text is { } said ? Ui.Text(said, 10.5, note.Alert ? Ui.Alert : Ui.Primary) : W.Quiet(Store.Clearable > 0 ? $"{DiskRescueStore.Size(Store.Clearable)} to clear" : "");
        right.HorizontalAlignment = HorizontalAlignment.Right;
        right.VerticalAlignment = VerticalAlignment.Bottom;
        right.Margin = new Thickness(8, 0, 0, 3);
        right.ToolTip = note.Text != null && Store.Recycled ? "Empty the Recycle Bin to get the space back" : note.Text;
        line.Children.Add(right);
        return W.Stack(3, line, W.MeterBar(Store.Used ?? 0));
    }

    private UIElement Folders()
    {
        var all = Store.Items;
        if (all.Count == 0)
        {
            UIElement calm = Store.Scanning != null ? Ui.Text("Adding up the big folders", 12, Ui.Secondary) : Store.ScannedAt != null ? Ui.Text("Nothing big to clear", 12, Ui.Secondary)
                : W.Chip("Look for big folders", () => Store.Look(byHand: true), prominent: true);
            ((FrameworkElement)calm).VerticalAlignment = VerticalAlignment.Center;
            return calm;
        }
        int pages = (all.Count + PerPage - 1) / PerPage, at = Math.Min(_page, pages - 1), more = all.Count - (at + 1) * PerPage;
        var body = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 4, 0, 0) };
        if (pages > 1)
        {
            var next = W.Flat(W.Quiet(more > 0 ? $"+{more} more" : "Back to the biggest"), () => { _page = (at + 1) % pages; Rebuild(); }, "Next page");
            next.Height = 13;
            next.HorizontalAlignment = HorizontalAlignment.Left;
            DockPanel.SetDock(next, Dock.Bottom);
            body.Children.Add(next);
        }
        var rows = W.Stack(1, [.. all.Skip(at * PerPage).Take(PerPage).Select(Row)]);
        rows.VerticalAlignment = VerticalAlignment.Top;
        body.Children.Add(rows);
        return body;
    }

    private FrameworkElement Row(CleanupItem item)
    {
        var t = item.Target;
        // Keeps the word that says what will be cleared when a project has a long name.
        var title = t.Title.Length > 30 ? $"{t.Title[..17]}…{t.Title[^12..]}" : t.Title;
        UIElement? action = Store.Clearing == t.Id ? W.Quiet("Clearing") : t.IsClearable ? Clear(item) : t.Kind == CleanupKind.Settings ? W.Chip("Open Settings", () => { if (!Store.IsSample) OpenIn.Settings("storagesense"); }) : null;
        return W.Row(title, t.Kind == CleanupKind.ShowOnly ? "download again if removed" : null, value: DiskRescueStore.Size(item.Bytes), strong: false,
            onClick: t.Kind == CleanupKind.Docker ? null : () => { if (!Store.IsSample) OpenIn.Explorer(t.Path); }, tip: t.About + ".", trailing: action);
    }

    private Button Clear(CleanupItem item)
    {
        var b = Confirm("clear." + item.Target.Id, "Clear", () => Store.Clear(item), item.Target.Kind is CleanupKind.Recycle or CleanupKind.Project ? "Recycle?" : "Delete?", item.Target.About + ".");
        b.IsEnabled = Store.Clearing == null;
        return b;
    }

    // ---- Options

    private static string? _problem;

    public static UIElement Options(DiskRescueStore store)
    {
        List<UIElement?> parts = [O.Title("Old projects")];
        foreach (var project in store.Projects)
        {
            var name = Ui.Text(CodePath.Short(CodePath.Tidy(project, AppPaths.Home), 44), 12.5);
            name.ToolTip = project;
            name.VerticalAlignment = VerticalAlignment.Center;
            parts.Add(W.Split(name, LocalParts.SmallIcon("x", $"Take {CodePath.Name(project)} off the list", () => store.RemoveProject(project))));
        }
        var problem = O.Text("", 11.5, Ui.Alert);
        void Say() { problem.Text = _problem ?? ""; problem.Visibility = _problem == null ? Visibility.Collapsed : Visibility.Visible; }
        Say();
        problem.Unloaded += (_, _) => _problem = null;
        parts.Add(O.Button("Add a project folder", () =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose a project you don't work on now. Only its node_modules folder can be cleared." };
            if (dialog.ShowDialog() != true) return;
            _problem = store.AddProject(dialog.FolderName);
            Say();
        }));
        parts.Add(problem);
        parts.Add(O.Note("Looks through a fixed list of caches once a day while the widget is visible, or when you press the arrow. Clear asks the tool to empty its own cache, which deletes it right away, or moves the folder to the Recycle Bin. Tools download or make those things again. Models are only listed."));
        return O.Stack([.. parts]);
    }
}
