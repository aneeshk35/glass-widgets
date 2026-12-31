using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using GlassWidgets.Features.Upkeep;

namespace GlassWidgets.Windows.Features.Upkeep;

/// <summary>Small pieces these widgets and their options share.</summary>
internal static class Parts
{
    // ---- Asking twice

    private static string? _armed;
    private static long _since;

    /// <summary>
    /// Like FeatureView.Confirm, for lists whose lines come and go and for options. What's being asked is remembered by
    /// `key`, which has to name the exact thing (its process id and start time, say), so a second click can never land on
    /// something that moved up. Only one question is open at a time.
    /// </summary>
    public static Button Sure(string key, string title, Action action, string sure = "Sure?", string? tip = null)
    {
        var chip = W.Chip(title, () => { }, tip: tip);
        bool Armed() => _armed == key && Environment.TickCount64 - _since < 3500;
        void Show()
        {
            var lit = Armed();
            chip.Background = lit ? Ui.White(0.9) : Ui.Chip;
            var label = (TextBlock)chip.Content;
            label.Text = lit ? sure : title;
            label.Foreground = lit ? Ui.Ink : Ui.Primary;
            AutomationProperties.SetName(chip, lit ? sure : tip ?? title);
            if (lit) W.Later((3550 - (Environment.TickCount64 - _since)) / 1000.0, Show);
        }
        chip.Click += (_, _) =>
        {
            if (!Armed()) { (_armed, _since) = (key, Environment.TickCount64); Show(); return; }
            // The second half of a double-click isn't an answer.
            if (Environment.TickCount64 - _since < 700) return;
            _armed = null;
            Show();
            action();
        };
        if (Armed()) Show();
        return chip;
    }

    // ---- Menus

    /// <summary>Words with a small arrow that open a menu. A null item is a line between the others.</summary>
    public static Button Menu(string title, string? icon, string tip, double maxWidth, params (string Title, Action Do)?[] items)
    {
        var label = Ui.Text(title, 11, null, FontWeights.SemiBold);
        label.MaxWidth = maxWidth - (icon == null ? 14 : 30);
        Button? b = null;
        b = W.Flat(W.Line(4, icon == null ? null : Icons.Make(icon, 10, Ui.Secondary), label, Icons.Make("chevronDown", 7, Ui.Tertiary)), () =>
        {
            var menu = new ContextMenu { PlacementTarget = b, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            foreach (var item in items)
            {
                if (item is not { } i) { menu.Items.Add(new Separator()); continue; }
                // As a TextBlock, or an underscore in a folder's name would be taken for a shortcut key.
                var m = new MenuItem { Header = new TextBlock { Text = i.Title } };
                m.Click += (_, _) => i.Do();
                menu.Items.Add(m);
            }
            menu.IsOpen = true;
        }, tip);
        b.ToolTip = tip;
        b.VerticalAlignment = VerticalAlignment.Center;
        b.Height = 20;
        return b;
    }

    /// <summary>Recent project folders, plus any other.</summary>
    public static Button FolderMenu(string? folder, IReadOnlyList<string> recents, Action<string> choose, double maxWidth = 170)
    {
        List<(string, Action)?> items = [];
        foreach (var r in recents) items.Add((Folders.Name(r), () => choose(r)));
        if (recents.Count > 0) items.Add(null);
        items.Add(("Other folder…", () =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose a folder" };
            if (folder != null && System.IO.Directory.Exists(folder)) dialog.InitialDirectory = folder;
            if (dialog.ShowDialog() == true) choose(dialog.FolderName);
        }));
        return Menu(folder == null ? "Choose a folder" : Folders.Name(folder), "folder", folder ?? "Where the agent works", maxWidth, [.. items]);
    }

    // ---- Rows

    /// <summary>Shows `extra` only while the pointer is on the row.</summary>
    public static FrameworkElement OnHover(FrameworkElement row, params UIElement?[] extra)
    {
        if (row is System.Windows.Controls.Panel p) p.Background = Brushes.Transparent;
        void Show(bool on) { foreach (var e in extra) if (e != null) e.Visibility = on ? Visibility.Visible : Visibility.Collapsed; }
        Show(false);
        row.MouseEnter += (_, _) => Show(true);
        row.MouseLeave += (_, _) => Show(false);
        return row;
    }

    public static FrameworkElement Tall(FrameworkElement e, double height) { e.Height = height; return e; }

    /// <summary>"+3 more", as a line or a button.</summary>
    public static FrameworkElement More(string text, Action? onClick = null)
    {
        var t = Ui.Text(text, 10.5, Ui.Tertiary);
        t.VerticalAlignment = VerticalAlignment.Center;
        if (onClick == null) return Tall(t, 16);
        var b = W.Flat(t, onClick, text);
        b.HorizontalAlignment = HorizontalAlignment.Left;
        return Tall(b, 16);
    }

    public static void ShowOptions(string kind) { if (FeatureRegistry.Find(kind) is { } f) OptionsWindow.Show(f); }

    /// <summary>Text over the middle of what's left of a widget.</summary>
    public static TextBlock Centered(string text, int lines = 4)
    {
        var t = W.Wrapped(text, 12, Ui.Secondary, lines);
        t.VerticalAlignment = VerticalAlignment.Center;
        return t;
    }

    // ---- Options

    /// <summary>A list in options that scrolls when it's long.</summary>
    public static UIElement List(double most, IEnumerable<UIElement> rows)
    {
        var s = new StackPanel();
        foreach (var r in rows) s.Children.Add(r);
        return new ScrollViewer { Content = s, MaxHeight = most, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
    }

    /// <summary>Two lines of text with buttons on the right, 36 high.</summary>
    public static FrameworkElement Entry(string title, string detail, bool alert, string tip, params UIElement?[] buttons)
    {
        var text = W.Stack(1, W.Strong(title), Ui.Text(detail, 11, alert ? Ui.Alert : Ui.Secondary));
        text.VerticalAlignment = VerticalAlignment.Center;
        var row = W.Split(text, buttons);
        row.ToolTip = tip;
        return Tall(row, 36);
    }

    public static UIElement Divider() => new Border { Height = 1, Background = O.Line };

    public static TextBlock Mono(string text, double size) { var t = Ui.Text(text, size, null, null, MonoFont); t.TextTrimming = TextTrimming.None; return t; }
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas");
}
