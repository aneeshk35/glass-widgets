using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GlassWidgets.Features.LocalCode;

namespace GlassWidgets.Windows.Features.LocalCode;

internal sealed class MyCommandView(MyCommandStore store) : FeatureView<MyCommandStore>(store)
{
    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas");
    protected override TimeSpan? Tick => TimeSpan.FromSeconds(30);

    /// <summary>A longer output in the simple look.</summary>
    public static object Words(string text)
    {
        var t = W.Wrapped(text, 13, lines: 4);
        t.TextAlignment = TextAlignment.Center;
        t.VerticalAlignment = VerticalAlignment.Center;
        return t;
    }

    protected override UIElement Build()
    {
        Button? again = null;
        if (!Store.Setup.IsEmpty)
        {
            again = W.IconButton("refresh", "Run it now", Store.RunAgain);
            again.IsEnabled = !Store.Running;
        }
        UIElement body;
        if (Store.Setup.IsEmpty) body = W.Hint("Shows the output of any command you type.", "Set a command", () => LocalParts.ShowOptions("myCommand"));
        else if (Store.Result is not { } r) body = W.Hint("Running…");
        else body = CommandResult.StillShown(Store.Good, r) is { } old ? Show(old, r) : Show(r);
        return W.Frame(W.HeaderNamed(Store.Title, "terminal", again), body, 6);
    }

    private DockPanel Show(CommandResult r, CommandResult? failed = null)
    {
        var parts = new List<UIElement?>();
        var isLong = r.Hero.Length > 12;
        if (r.Problem != null) parts.Add(LocalParts.Fit(W.Number(r.Problem, 20, Ui.Alert)));
        else if (r.Hero.Length == 0) parts.Add(W.Quiet("No output"));
        else
        {
            var color = r.Alert ? Ui.Alert : Ui.Primary;
            UIElement hero;
            if (isLong) { var t = W.Wrapped(r.Hero, 15, color, 2); t.FontWeight = FontWeights.SemiBold; t.FontFamily = Ui.Display; hero = t; }
            else
            {
                var unit = Ui.Text(Store.Setup.Unit, 12, Ui.Secondary);
                unit.VerticalAlignment = VerticalAlignment.Bottom;
                unit.Margin = new Thickness(0, 0, 0, 6);
                hero = LocalParts.Fit(W.Line(3, W.Number(r.Hero, 32, color), Store.Setup.Unit.Length > 0 ? unit : null));
            }
            if (failed != null) hero.Opacity = 0.5;
            parts.Add(hero);
        }
        if (failed?.Problem is { } problem) parts.Add(Ui.Text(problem, 10.5, Ui.Alert));
        foreach (var line in (failed ?? r).Rest.TakeLast(failed != null ? 1 : isLong ? 2 : 3)) parts.Add(Ui.Text(line, 9.5, Ui.Secondary, family: Mono));
        var content = W.Stack(2, [.. parts]);
        content.VerticalAlignment = VerticalAlignment.Center;

        var ago = DateText.Short(r.At);
        var age = Ui.Text(ago == "now" ? "just now" : $"{ago} ago", 9.5, Ui.Tertiary);
        DockPanel.SetDock(age, Dock.Bottom);
        var all = new DockPanel { LastChildFill = true, Background = Brushes.Transparent, ToolTip = string.Join("\n", (failed ?? r).Rest.Prepend(failed?.Problem ?? r.Problem ?? r.Hero).Where(l => l.Length > 0)) };
        if (all.ToolTip is "") all.ToolTip = null;
        all.Children.Add(age);
        all.Children.Add(content);
        return all;
    }

    // ---- Options

    private static readonly (int Seconds, string Title)[] Times =
        [(5, "5 seconds"), (10, "10 seconds"), (30, "30 seconds"), (60, "minute"), (300, "5 minutes"), (900, "15 minutes"), (1800, "30 minutes"), (3600, "hour")];

    private sealed class Draft { public required CommandSetup Setup; }
    private static DraftOptions<Draft>? _options;

    public static UIElement Options(MyCommandStore store) => (_options ??= new(() => new Draft { Setup = store.Setup }, (d, draw) => Form(store, d, draw))).Make();

    private static StackPanel Form(MyCommandStore store, Draft d, Action draw)
    {
        var save = O.Button("Save and run", () => { store.Change(d.Setup); draw(); }, primary: true);
        var state = O.Note("");
        state.VerticalAlignment = VerticalAlignment.Center;
        void Edit(CommandSetup next)
        {
            d.Setup = next;
            var changed = store.Setup != next;
            state.Text = changed ? "Not saved" : "";
            save.IsEnabled = changed && !(next.IsEmpty && store.Setup.IsEmpty);
        }
        Edit(d.Setup);

        var command = O.Field("Get-Date", d.Setup.Command, t => Edit(d.Setup with { Command = t }));
        command.AcceptsReturn = true;
        command.TextWrapping = TextWrapping.Wrap;
        command.FontFamily = Mono;
        command.FontSize = 12;
        command.MinHeight = 52;
        command.MaxHeight = 110;
        command.MaxLength = 8000;
        var unit = O.Field("Unit", d.Setup.Unit, t => Edit(d.Setup with { Unit = t.Trim() }));
        unit.Width = 90;
        unit.MaxLength = 12;
        var label = O.Field("Label", d.Setup.Label, t => Edit(d.Setup with { Label = t.Trim() }));
        label.MaxLength = 40;
        var alert = O.Field("error", d.Setup.Alert, t => Edit(d.Setup with { Alert = t }));
        alert.Width = 150;
        return O.Stack(
            W.Stack(5, O.Note("Command"), command, O.Note("Runs in PowerShell, from your home folder. The first line it prints is the big value.")),
            W.Split(label, unit),
            O.Pick("Run every", Times, d.Setup.Seconds, s => Edit(d.Setup with { Seconds = s })),
            O.Setting("Alert when it contains", null, alert),
            O.Pick("Start from", CommandSetup.Presets.Select(p => ((CommandSetup?)p.Setup, p.Name)).Prepend((null, "Choose…")), null, p => { if (p != null) { d.Setup = p; draw(); } }),
            W.Split(save, state),
            O.Note("Nothing runs until you save. A command is stopped after 30 seconds. It's kept in this app's settings, so leave passwords out of it."));
    }
}
