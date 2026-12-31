using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GlassWidgets.Features.LocalCode;

namespace GlassWidgets.Windows.Features.LocalCode;

internal sealed class ContainersView(ContainersStore store) : FeatureView<ContainersStore>(store)
{
    private int _page;

    protected override UIElement Build()
    {
        if (Store.HasList && Store.Containers.FirstOrDefault(c => c.Id == Store.Open) is { } open) return Page(open);
        var list = Store.Containers;
        var up = list.Count(c => c.State == "running");
        return W.Frame(W.HeaderNamed("Containers", "package", Store.HasList && list.Count > 0 ? W.Quiet($"{up} of {list.Count} running{(Store.Place is { } p ? " " + p : "")}") : null), Body(), 7);
    }

    private UIElement Body() => Store.State switch
    {
        ContainersStore.Phase.Loading => W.Hint("Asking Docker…"),
        ContainersStore.Phase.Missing => W.Hint("Docker isn't installed. This widget shows the containers of Docker Desktop and anything else with the docker command.", "Get Docker", () => OpenIn.Url(CommandTool.Docker.Website)),
        ContainersStore.Phase.NotRunning when Store.Note.Text is { } said => W.Hint(said + "."),
        ContainersStore.Phase.NotRunning => W.Hint("Docker isn't running. Your containers show up here once it is.", Store.App == null ? null : "Start Docker", Store.StartDocker),
        ContainersStore.Phase.Failed when Store.Containers.Count == 0 => W.Hint(Store.Why + ".", "Try again", Store.RefreshNow),
        _ when Store.Containers.Count == 0 => W.Empty("package", "No containers", "They show up here when you run one."),
        _ => LocalParts.Rows(Store.Containers, _page, p => { _page = p; Rebuild(); }, Row, Footer, Store.Note.Text != null ? Store.Note.Alert : Store.State != ContainersStore.Phase.Ready),
    };

    private string? Footer
    {
        get
        {
            if (Store.Note.Text is { } note) return note;
            if (Store.State != ContainersStore.Phase.Failed) return null;
            var age = Store.Updated is { } at ? DateText.Short(at) : "now";
            return age == "now" ? Store.Why : $"{Store.Why}. This is from {age} ago";
        }
    }

    private static Brush Light(Container c) => c.Troubled ? Ui.Alert : c.State == "running" ? Ui.Primary : Ui.Tertiary;
    private void Open(ContainerPort p) { if (!Store.IsSample) OpenIn.Url("http://" + Store.Address(p)); }

    private FrameworkElement Row(Container c)
    {
        UIElement? button = null;
        if (Store.Busy(c) == null)
        {
            if (!c.Running) button = W.Chip("Start", () => Store.Perform("start", c));
            else if (c.Ports.Count > 0)
            {
                var port = c.Ports[0];
                button = port.IsWeb ? W.Chip($":{port.Host}", () => Open(port), tip: $"Open http://{Store.Address(port)}") : LocalParts.CopyChip($":{port.Host}", Store.Address(port), $"Copy {Store.Address(port)}");
            }
        }
        void Show() => Store.Show(c.Id);
        return W.Row(c.Name, Store.Busy(c) ?? c.Summary, Mark.Colored(Light(c)), strong: c.Running, onClick: Show, tip: $"{c.Name}\n{c.Image}\n{c.Status}",
            trailing: [button, W.Flat(Icons.Make("chevronRight", 8, Ui.Tertiary), Show, $"More about {c.Name}")]);
    }

    private DockPanel Page(Container c)
    {
        var back = W.Flat(W.Line(6, Icons.Make("chevronLeft", 10, Ui.Secondary), Ui.Label("Containers")), () => Store.Show(null), "Back to all containers");
        back.HorizontalAlignment = HorizontalAlignment.Left;
        var header = W.Split(back, (Store.Busy(c) ?? Store.Place) is { } text ? W.Quiet(text) : null);
        header.Height = 16;

        var name = new DockPanel();
        var dot = W.Dot(Light(c));
        dot.Margin = new Thickness(0, 1, 7, 0);
        name.Children.Add(dot);
        name.Children.Add(Ui.Text(c.Name, 14, null, FontWeights.SemiBold));

        List<string> facts = [c.Summary];
        if (c is { State: "running", Cpu: { } cpu }) facts.Add(cpu + " cpu");
        if (c is { State: "running", Memory: { } memory }) facts.Add(memory);
        facts.Add(c.Image);

        List<UIElement?> actions = [];
        if (c.Running)
        {
            if (c.Ports.Count > 0)
            {
                var port = c.Ports[0];
                actions.Add(port.IsWeb ? W.Chip($"Open :{port.Host}", () => Open(port), prominent: true) : LocalParts.CopyChip("Copy " + Store.Address(port), Store.Address(port), $"Copy {Store.Address(port)}"));
            }
            actions.Add(Confirm("restart." + c.Id, "Restart", () => Store.Perform("restart", c)));
            actions.Add(c.DeletesItself == true
                ? Confirm("delete." + c.Id, "Stop and delete", () => Store.Perform("stop", c), "Delete it?", "Started with --rm, so Docker deletes it and its data when it stops")
                : Confirm("stop." + c.Id, "Stop", () => Store.Perform("stop", c)));
        }
        else actions.Add(W.Chip("Start", () => Store.Perform("start", c), prominent: true));

        string[] logs = ["docker", .. Store.Place == null ? [] : Docker.On(Store.ContextName), "logs", "-f", "--tail", "200", c.Name];
        var more = new DockPanel { LastChildFill = true };
        var copy = W.Line(6, W.Chip("Copy logs", () => Store.CopyLogs(c), tip: "Copies the last 200 lines"), LocalParts.CopyChip("Copy logs command", string.Join(" ", logs.Select(Shell.Quote)), "Follows the logs in a terminal"));
        more.Children.Add(copy);
        var note = Ui.Text(Store.Note.Text ?? "", 10.5, Store.Note.Alert ? Ui.Alert : Ui.Secondary);
        note.Margin = new Thickness(8, 0, 0, 0);
        note.VerticalAlignment = VerticalAlignment.Center;
        note.ToolTip = Store.Note.Text;
        more.Children.Add(note);

        var buttons = W.Stack(7, W.Line(6, [.. actions]), more);
        DockPanel.SetDock(buttons, Dock.Bottom);
        var body = new DockPanel { LastChildFill = true };
        body.Children.Add(buttons);
        var top = W.Stack(5, name, W.Quiet(string.Join(" · ", facts)));
        top.VerticalAlignment = VerticalAlignment.Top;
        body.Children.Add(top);
        return W.Frame(header, body, 7);
    }
}
