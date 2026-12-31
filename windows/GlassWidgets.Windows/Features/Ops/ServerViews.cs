using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GlassWidgets.Features.Ops;

namespace GlassWidgets.Windows.Features.Ops;

internal sealed class CloudContextView(CloudContextStore store) : FeatureView<CloudContextStore>(store)
{
    protected override TimeSpan? Tick => TimeSpan.FromSeconds(30);

    protected override UIElement Build()
    {
        var header = W.Header("cloudContext");
        if (Store.Unreadable) return W.Frame(header, Words("Couldn't read the cloud tools' settings. It will try again by itself."));
        if (Store.Info is not { } info) return W.Frame(header, OpsUi.Waiting("Looking"));
        if (info.Empty) return W.Frame(header, Words("No AWS, Google Cloud, Azure or Kubernetes on this PC yet."));
        var lines = info.Lines(DateTime.UtcNow);
        var list = lines.Count > 3 ? W.Stack(5, [.. lines.Select(Short)]) : W.Stack(lines.Count == 3 ? 5 : 12, [.. lines.Select(Full)]);
        list.VerticalAlignment = VerticalAlignment.Bottom;
        return W.Frame(header, list, 4);
    }

    /// <summary>A sentence needs more lines in a narrow widget than W.Hint gives it.</summary>
    private static UIElement Words(string text)
    {
        var words = W.Wrapped(text, 12, Ui.Secondary, 5);
        words.VerticalAlignment = VerticalAlignment.Center;
        return words;
    }

    private static TextBlock NameOf(CloudLine line)
    {
        var name = W.Strong(line.Name);
        name.Foreground = line.Production ? Ui.Alert : line.IsSet ? Ui.Primary : Ui.Secondary;
        return name;
    }

    private static UIElement Full(CloudLine line)
    {
        var detail = W.Quiet(line.Detail);
        if (line.DetailAlert) detail.Foreground = Ui.Alert;
        var all = W.Stack(1, NameOf(line), detail);
        all.ToolTip = line.Help;
        return all;
    }

    /// <summary>With all four tools there's one line for each.</summary>
    private static UIElement Short(CloudLine line)
    {
        var name = NameOf(line);
        name.VerticalAlignment = VerticalAlignment.Center;
        var tool = W.Quiet(line.Tool);
        if (line.DetailAlert) tool.Foreground = Ui.Alert;
        var row = W.Split(name, tool);
        row.Height = 20;
        row.Background = System.Windows.Media.Brushes.Transparent;
        row.ToolTip = line.Help;
        return row;
    }

    public static UIElement Options(CloudContextStore store)
    {
        UIElement? pick = null;
        if (store.Info?.Aws is { Profiles.Count: > 1 } aws)
        {
            var names = aws.Profiles.Contains(store.AwsProfile) ? aws.Profiles : [store.AwsProfile, .. aws.Profiles];
            pick = O.Pick("AWS profile", names.Select(n => (n, n == "default" && aws.FromVariable is { } v ? $"Same as a terminal ({v})" : n)), store.AwsProfile, store.SetAwsProfile);
        }
        return O.Stack(pick, O.Note("Shows what a new terminal window would use, with AWS_PROFILE, KUBECONFIG and CLOUDSDK_ACTIVE_CONFIG_NAME from Windows' environment variables. " +
            "A window or a PowerShell profile that sets them itself can differ, and widgets can't see that. Names that look like production are highlighted. Keys and tokens are never kept."));
    }
}

internal sealed class RemoteBoxView(RemoteBoxStore store) : FeatureView<RemoteBoxStore>(store)
{
    protected override TimeSpan? Tick => TimeSpan.FromSeconds(30);

    protected override UIElement Build()
    {
        if (Store.Hosts.Count == 0)
            return W.Frame(W.Header("remoteBox"), W.Hint("See how busy your servers are: GPU, memory and disk, over your own SSH keys.", "Pick a server", () =>
            {
                if (FeatureRegistry.Find("remoteBox") is { } me) OptionsWindow.Show(me);
            }));
        return Store.Hosts.Count == 1 ? Detail(Store.Hosts[0]) : Store.Open is { } open && Store.Hosts.Contains(open) ? Detail(open) : List();
    }

    // ---- One server

    private UIElement Detail(string host)
    {
        var (box, name, now) = (Store.BoxOf(host), RemoteSsh.ShortName(host), DateTime.UtcNow);
        FrameworkElement header = W.HeaderNamed(name, Icons.Of("remoteBox"), Note(box, now));
        if (Store.Hosts.Count > 1)
        {
            var back = W.IconButton("chevronLeft", "All servers", () => Store.Show(null), 10);
            back.Height = 16;
            back.Margin = new Thickness(-5, 0, 3, 0);
            header = new DockPanel { Children = { back, header } };
        }
        if (box.Reading is { } reading)
        {
            var body = new DockPanel();
            if (box.Trouble is { } wrong)
            {
                var chips = Repairs(host, box, wrong);
                DockPanel.SetDock(chips, Dock.Bottom);
                body.Children.Add(chips);
            }
            var meters = Meters(reading, box.Trouble == null ? 11 : 7);
            meters.Opacity = box.Fresh(now) ? 1 : 0.55;
            meters.VerticalAlignment = VerticalAlignment.Center;
            body.Children.Add(meters);
            return W.Frame(header, body, box.Trouble == null ? 0 : 6);
        }
        if (box.Trouble is not { } trouble) return W.Frame(header, OpsUi.Waiting("Connecting"));
        var hint = W.Stack(9, W.Wrapped(trouble.Sentence(name), 12, Ui.Secondary), Repairs(host, box, trouble));
        hint.VerticalAlignment = VerticalAlignment.Center;
        return W.Frame(header, hint);
    }

    private FrameworkElement Repairs(string host, RemoteBox box, RemoteTrouble trouble)
    {
        if (box.Busy) return W.Line(7, W.PulsingDot(), W.Quiet("Connecting"));
        var never = box.Reading == null;
        var click = trouble == RemoteTrouble.AsksFirst;
        return W.Line(6,
            trouble == RemoteTrouble.NoSsh ? W.Chip("Open Settings", () => OpenIn.Settings("optionalfeatures"), prominent: never) : null,
            trouble.TerminalHelps() ? W.Chip("Open in a terminal", () => OpenTerminal(host), prominent: never) : null,
            W.Chip(click ? never ? "Connect" : "Check again" : "Try again", () => Store.Retry(host), prominent: click || (never && trouble is RemoteTrouble.Unreachable or RemoteTrouble.UnknownName)));
    }

    /// <summary>A terminal window signed in to the server, where SSH can ask its questions.</summary>
    private static void OpenTerminal(string host)
    {
        if (RemoteSsh.IsValid(host) && RemoteSsh.Program is { } ssh) OpenIn.Terminal(AppPaths.Home, [ssh, .. RemoteSsh.Address(host)]);
    }

    private static TextBlock? Note(RemoteBox box, DateTime now)
    {
        var alert = box.Trouble is { } t ? t != RemoteTrouble.AsksFirst : box.Reading?.GpuSilent == true;
        var text = box.Trouble != null ? box.Reading == null ? null : OpsText.FirstUpper(box.Note(now)!)
            : box.Reading is not { } r ? null : r.GpuSilent ? "GPU isn't answering" : r.Gpus.Count == 0 ? "No NVIDIA GPU" : r.LoadText;
        if (text == null) return null;
        var note = W.Quiet(text);
        if (alert) note.Foreground = Ui.Alert;
        return note;
    }

    private static StackPanel Meters(RemoteReading r, double gap)
    {
        var rows = new List<UIElement?>();
        if (r.Gpus.Count > 0)
        {
            var many = r.Gpus.Count > 1;
            var heat = r.Gpus.Max(g => g.Temperature);
            var gpu = Gauge(many ? $"{r.Gpus.Count} GPUs" : "GPU", many ? [.. r.Gpus.Take(8).Select(g => g.Load ?? 0)] : [r.GpuLoad ?? 0],
                (r.GpuLoad is { } load ? Format.Percent(load) : "–") + (heat is { } h ? $"  {h}°" : ""));
            gpu.ToolTip = r.Gpus[0].Name;
            rows.Add(gpu);
            rows.Add(Gauge("VRAM", [r.GpuMemory is { } m ? m.Used / m.Total : 0], r.GpuMemory is { } v ? $"{RemoteReading.Few(v.Used / 1024)} of {RemoteReading.Few(v.Total / 1024)} GB" : "–"));
        }
        else rows.Add(Gauge("CPU", [r.Load / (r.Cores ?? 1) ?? 0], r.LoadText ?? "–"));
        rows.Add(Gauge("RAM", [r.Memory ?? 0], RemoteReading.Amount(r.MemoryUsed, r.MemoryTotal)));
        rows.Add(Gauge("Disk", [r.Disk ?? 0], RemoteReading.Amount(r.DiskUsed, r.DiskTotal), r.Disk >= RemoteReading.FullDisk));
        return W.Stack(gap, [.. rows]);
    }

    private static Grid Gauge(string name, double[] values, string text, bool alert = false)
    {
        var g = new Grid { Height = 15, Background = System.Windows.Media.Brushes.Transparent };
        g.ColumnDefinitions.Add(new() { Width = new GridLength(50) });
        g.ColumnDefinitions.Add(new());
        g.ColumnDefinitions.Add(new() { Width = new GridLength(110) });
        var label = W.Quiet(name);
        label.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(label);
        var bars = W.Columns(3, [.. values.Select(v => W.MeterBar(v))]);
        Grid.SetColumn(bars, 1);
        g.Children.Add(bars);
        var value = W.Number(text, 11, alert ? Ui.Alert : Ui.Primary);
        (value.TextAlignment, value.VerticalAlignment) = (TextAlignment.Right, VerticalAlignment.Center);
        Grid.SetColumn(value, 2);
        g.Children.Add(value);
        return g;
    }

    // ---- Several

    private const double Column = 46;

    private UIElement List()
    {
        var now = DateTime.UtcNow;
        static TextBlock Title(string t) { var b = W.Quiet(t); (b.Foreground, b.Width, b.TextAlignment) = (Ui.Tertiary, Column, TextAlignment.Right); return b; }
        static TextBlock Cell(double? v, bool alert = false)
        {
            var b = W.Number(v is { } n ? Format.Percent(n) : "–", 11, alert ? Ui.Alert : v == null ? Ui.Tertiary : Ui.Primary);
            (b.Width, b.TextAlignment) = (Column, TextAlignment.Right);
            return b;
        }
        var rows = Store.Hosts.Select(host =>
        {
            var box = Store.BoxOf(host);
            var fresh = box.Fresh(now);
            var mark = box.Busy || (box.Reading == null && box.Trouble == null) ? Mark.Pulsing
                : Mark.Colored(fresh ? Ui.Primary : box.Trouble == RemoteTrouble.AsksFirst ? Ui.Tertiary : Ui.Alert);
            var cells = fresh && box.Reading is { } r ? W.Line(0, Cell(r.GpuLoad), Cell(r.Memory), Cell(r.Disk, r.Disk >= RemoteReading.FullDisk)) : null;
            return W.Row(RemoteSsh.ShortName(host), fresh ? null : box.Note(now), mark, onClick: () => Store.Show(host), tip: host, trailing: cells);
        });
        return W.Frame(W.Header("remoteBox", W.Line(0, Title("GPU"), Title("RAM"), Title("Disk"))), W.Stack(4, [.. rows]));
    }

    // ---- Options

    public static UIElement Options(RemoteBoxStore store)
    {
        var known = store.Known ?? [];
        List<string> names = [.. known, .. store.Hosts.Where(h => !known.Contains(h))];
        var full = store.Hosts.Count >= RemoteBoxStore.Most;
        UIElement? list = null;
        if (names.Count > 0)
        {
            var switches = W.Stack(10, [.. names.Select(host =>
            {
                var on = store.Hosts.Contains(host);
                var line = O.Toggle(host, on, now => { if (now) store.Add(host); else store.Remove(host); });
                line.IsEnabled = on || !full;
                line.Opacity = on || !full ? 1 : 0.5;
                return line;
            })]);
            list = new ScrollViewer { Content = switches, MaxHeight = 200, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
        }
        else if (store.Known != null) list = O.Text("There are no servers in your SSH config, so type one below.");

        TextBox? field = null;
        void Add()
        {
            var host = field!.Text.Trim();
            if (!RemoteSsh.IsValid(host)) return;
            // The list isn't redrawn while someone types in it.
            Keyboard.ClearFocus();
            store.Add(host);
        }
        var button = O.Button("Add", Add, enabled: false);
        field = O.Field("user@server or user@server:2222", onChange: t => button.IsEnabled = !full && RemoteSsh.IsValid(t.Trim()), onEnter: _ => Add());
        field.IsEnabled = !full;
        var all = O.Stack(list, W.Split(field, button), full ? O.Note("That's the most this widget fits.") : null,
            O.Note("Signs in with your own SSH keys. While the widget is visible it runs one check a minute that only reads: GPU, memory, disk and load. " +
                "If signing in may ask you to approve it, with a security key, a key app or a web page, it checks only when you click."));
        // Reads the config again each time this is shown; nothing changes, and nothing is redrawn, when it's the same.
        all.Loaded += (_, _) => store.ReadConfig();
        return all;
    }
}
