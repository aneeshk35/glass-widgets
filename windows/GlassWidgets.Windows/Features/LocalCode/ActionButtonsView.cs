using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using GlassWidgets.Features.LocalCode;

namespace GlassWidgets.Windows.Features.LocalCode;

internal sealed class ActionButtonsView(ActionButtonsStore store) : FeatureView<ActionButtonsStore>(store)
{
    protected override UIElement Build()
    {
        UIElement? side = null;
        if (Store.Problem is { } problem)
        {
            var text = Ui.Text(problem, 10.5, Ui.Alert);
            text.MaxWidth = 230;
            text.ToolTip = problem;
            side = text;
        }
        else if (Store.Items.Count > 0) side = W.IconButton("edit", "Edit buttons", () => { if (!Store.IsSample) LocalParts.ShowOptions("actionButtons"); });
        return W.Frame(W.HeaderNamed("Actions", "apps", side),
            Store.Items.Count == 0 ? W.Hint("Make buttons for the programs, files, links and commands you use most.", "Add buttons", () => LocalParts.ShowOptions("actionButtons")) : Tiles());
    }

    private Grid Tiles()
    {
        int columns = ActionButtons.Columns(Store.Items.Count), rows = (Store.Items.Count + columns - 1) / columns;
        var grid = new Grid();
        for (var i = 0; i < columns * 2 - 1; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = i % 2 == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(6) });
        for (var i = 0; i < rows * 2 - 1; i++) grid.RowDefinitions.Add(new RowDefinition { Height = i % 2 == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(6) });
        for (var i = 0; i < Store.Items.Count; i++)
        {
            var tile = Tile(Store.Items[i]);
            Grid.SetColumn(tile, i % columns * 2);
            Grid.SetRow(tile, i / columns * 2);
            grid.Children.Add(tile);
        }
        return grid;
    }

    private Button Tile(ActionItem item)
    {
        var step = Store.StepOf(item);
        var asking = step == ActionButtonsStore.Step.Asking;
        var color = asking ? Ui.Ink : Ui.Primary;
        FrameworkElement icon = step switch
        {
            ActionButtonsStore.Step.Running => W.PulsingDot(),
            ActionButtonsStore.Step.Worked => Icons.Make("check", 14),
            ActionButtonsStore.Step.Failed => Icons.Make("x", 14, Ui.Alert),
            _ => Icons.Make(item.Icon, 15, color),
        };
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        var name = Ui.Text(asking ? "Sure?" : item.Name.Length == 0 ? ActionItem.TitleOf(item.Kind) : item.Name, 10.5, color, FontWeights.Medium);
        name.HorizontalAlignment = HorizontalAlignment.Center;
        // Kept, so a press isn't lost when the tile changes under the mouse.
        var tile = Keep("tile." + item.Id, () =>
        {
            Button? made = null;
            made = W.Flat(new Border(), () => Store.Press((ActionItem)made!.Tag), "");
            made.HorizontalAlignment = HorizontalAlignment.Stretch;
            made.VerticalAlignment = VerticalAlignment.Stretch;
            made.Padding = new Thickness(5, 0, 5, 0);
            return made;
        });
        tile.Tag = item;
        tile.Content = W.Stack(4, new Border { Height = 18, Child = icon }, name);
        tile.Background = asking ? Ui.White(0.9) : Ui.Chip;
        tile.Opacity = item.Ready ? 1 : 0.45;
        tile.ToolTip = item.Ready ? item.Name : $"{item.Name} isn't finished. Edit it in the options.";
        AutomationProperties.SetName(tile, asking ? $"{item.Name}, press again to run" : item.Name);
        return tile;
    }

    /// <summary>Up to four of the icons, for the simple look.</summary>
    public static object Mark(IReadOnlyList<string> icons)
    {
        var grid = new UniformGrid { Columns = 2, Rows = icons.Count > 2 ? 2 : 1 };
        foreach (var i in icons) grid.Children.Add(Icons.Make(i, 24));
        return grid;
    }

    // ---- Options

    private sealed class Draft { public ActionItem? Item; public bool IsNew; }
    private static DraftOptions<Draft>? _options;

    public static UIElement Options(ActionButtonsStore store) => (_options ??= new(() => new Draft(), (d, draw) =>
    {
        // A steady height, so the window doesn't jump between the list and the form.
        return new Border { MinHeight = 390, Child = d.Item == null ? List(store, d, draw) : Form(store, d, draw) };
    })).Make();

    private static StackPanel List(ActionButtonsStore store, Draft d, Action draw)
    {
        List<UIElement?> parts = [O.Note("Up to eight buttons. Click one to change it.")];
        var items = store.Items;
        for (var n = 0; n < items.Count; n++)
        {
            var (i, item) = (n, items[n]);
            var icon = Icons.Make(item.Icon, 14);
            icon.Width = 20;
            var name = item.Name.Length == 0 ? "Untitled" : item.Name;
            var edit = W.Flat(W.Line(8, icon, Ui.Text(CodePath.Short(name, 24), 13), O.Note(ActionItem.TitleOf(item.Kind))), () => { (d.Item, d.IsNew) = (item, false); draw(); }, $"Edit {name}");
            edit.HorizontalContentAlignment = HorizontalAlignment.Left;
            void Move(int by) { var next = store.Items.ToList(); if (i >= next.Count || i + by < 0 || i + by >= next.Count) return; (next[i], next[i + by]) = (next[i + by], next[i]); store.Set(next); draw(); }
            var row = W.Split(edit, LocalParts.SmallIcon("chevronUp", $"Move {name} up", () => Move(-1), i > 0), LocalParts.SmallIcon("chevronDown", $"Move {name} down", () => Move(1), i < items.Count - 1),
                LocalParts.SmallIcon("x", $"Remove {name}", () => { store.Set(store.Items.Where(x => x.Id != item.Id)); draw(); }));
            row.Height = 24;
            parts.Add(row);
        }
        parts.Add(O.Button("Add button", () => { (d.Item, d.IsNew) = (new ActionItem(), true); draw(); }, enabled: items.Count < ActionButtons.Most));
        return O.Stack([.. parts]);
    }

    private static StackPanel Form(ActionButtonsStore store, Draft d, Action draw)
    {
        var item = d.Item!;
        var note = O.Note("");
        var save = O.Button(d.IsNew ? "Add" : "Save", Save, primary: true);
        void Edit(ActionItem next)
        {
            d.Item = next;
            save.IsEnabled = next.Ready;
            note.Text = next.Kind switch
            {
                ActionKind.Command => "Runs in PowerShell, from your home folder, for up to 5 minutes. It's kept in this app's settings, so leave passwords out of it.",
                ActionKind.Link => next.Value.Length > 0 && !next.Ready ? "That address doesn't look right." : "Links into apps work too.",
                _ => "A program starts, and a file opens in its app.",
            };
        }
        Edit(item);

        void Save()
        {
            var result = d.Item!;
            if (!result.Ready) return;
            result = result with { Name = result.Name.Trim() is { Length: > 0 } name ? name : result.Shown ?? ActionItem.TitleOf(result.Kind) };
            store.Set(store.Items.Any(i => i.Id == result.Id) ? store.Items.Select(i => i.Id == result.Id ? result : i) : store.Items.Append(result));
            d.Item = null;
            draw();
        }

        var title = O.Field("Name", item.Name, t => Edit(d.Item! with { Name = t }));
        title.MaxLength = 40;
        var icons = new UniformGrid { Columns = 8 };
        foreach (var icon in ActionButtons.Icons)
        {
            var b = W.Flat(Icons.Make(icon, 14), () => { Edit(d.Item! with { Icon = icon }); draw(); }, icon);
            b.Background = Ui.White(item.Icon == icon ? 0.22 : 0.05);
            b.Height = 28;
            b.Margin = new Thickness(2);
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            icons.Children.Add(b);
        }

        UIElement target;
        if (item.Kind == ActionKind.Program)
        {
            var shown = Ui.Text(item.Shown ?? "", 12.5, Ui.Secondary);
            shown.VerticalAlignment = VerticalAlignment.Center;
            shown.ToolTip = item.Value.Length > 0 ? item.Value : null;
            var choose = O.Button(item.Value.Length == 0 ? "Choose…" : "Change…", () => { Choose(d); draw(); });
            var line = new DockPanel();
            choose.Margin = new Thickness(0, 0, 10, 0);
            line.Children.Add(choose);
            line.Children.Add(shown);
            target = line;
        }
        else
        {
            var isCommand = item.Kind == ActionKind.Command;
            var field = O.Field(isCommand ? "git -C code\\shop pull" : "https://example.com", item.Value, t => Edit(d.Item! with { Value = t }));
            field.MaxLength = 8000;
            if (isCommand) { field.AcceptsReturn = true; field.TextWrapping = TextWrapping.Wrap; field.FontFamily = new("Cascadia Mono, Consolas"); field.FontSize = 12; field.MinHeight = 44; field.MaxHeight = 92; }
            target = field;
        }
        var kinds = new[] { ActionKind.Program, ActionKind.Link, ActionKind.Command }.Select(k => (k, ActionItem.TitleOf(k)));
        return O.Stack(title, icons,
            O.Pick("Does", kinds, item.Kind, k => { Edit(d.Item! with { Kind = k, Value = "", Shown = null }); draw(); }),
            W.Stack(5, target, note),
            O.Toggle("Ask before running", item.Confirm, on => Edit(d.Item! with { Confirm = on })),
            W.Line(8, save, O.Button("Cancel", () => { d.Item = null; draw(); })));
    }

    private static void Choose(Draft d)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a program or file", InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), Filter = "Everything|*.*", CheckFileExists = true,
            // The shortcut itself, which knows how its program likes to be started.
            DereferenceLinks = false,
        };
        if (dialog.ShowDialog() != true || d.Item is not { } item) return;
        var name = Path.GetFileNameWithoutExtension(dialog.FileName);
        d.Item = item with { Value = dialog.FileName, Shown = name, Name = item.Name.Length == 0 || item.Name == item.Shown ? name : item.Name };
    }
}
