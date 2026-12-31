using System;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using GlassLink;

namespace GlassWidgets.Windows;

/// <summary>Pair with Macs and other PCs, see paired devices, and confirm pairing codes.</summary>
internal sealed class DevicesPage : ContentControl
{
    private readonly LinkService _link;
    private readonly StackPanel _panel = new();
    private readonly TextBox _address;
    private bool _queued;

    public DevicesPage(LinkService link)
    {
        _link = link;
        Focusable = false;
        _address = O.Field("192.168.1.20", onEnter: _ => PairAddress());
        Content = _panel;
        // With no other computer around the link has no news, but "Last seen 2m ago" still gets old.
        var clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        clock.Tick += (_, _) => Rebuild();
        Loaded += (_, _) => { _link.Changed += Queue; clock.Start(); Rebuild(); };
        Unloaded += (_, _) => { _link.Changed -= Queue; clock.Stop(); };
        Rebuild();
    }

    private void Queue()
    {
        if (_queued) return;
        _queued = true;
        Dispatcher.BeginInvoke(() => { _queued = false; Rebuild(); });
    }

    private string _shown = "";

    /// <summary>Status updates arrive every few seconds; only rebuild when something on screen changes,
    /// so a rebuild never swallows a click.</summary>
    private string Signature() =>
        $"{_link.Pairing}|{_link.Listening}|" +
        string.Join(",", _link.Devices.Select(d => $"{d.Id}:{d.Name}:{_link.IsOnline(d.Id)}:{(_link.IsOnline(d.Id) || d.LastSeen is not { } s ? "" : Ui.Ago(s))}")) + "|" +
        string.Join(",", _link.Nearby.Select(n => $"{n.Id}:{n.Name}:{n.Host}"));

    private void Rebuild()
    {
        var signature = Signature();
        if (signature == _shown) return;
        _shown = signature;
        var keepFocus = _address.IsKeyboardFocused;
        _panel.Children.Clear();
        var pairing = _link.Pairing;
        if (pairing.Phase != PairingPhase.Idle) _panel.Children.Add(PairingCard(pairing));

        Section("This PC");
        _panel.Children.Add(Row(Environment.MachineName,
            _link.Listening ? $"Your other computer can reach this PC at {string.Join(", ", LocalAddresses())}" : "Couldn't start. Is another copy running?", null));

        Section("Paired");
        var devices = _link.Devices;
        if (devices.Count == 0) _panel.Children.Add(Muted("No paired devices yet."));
        foreach (var d in devices)
        {
            var online = _link.IsOnline(d.Id);
            _panel.Children.Add(Row(d.Name, online ? "Connected" : d.LastSeen is { } s ? $"Last seen {Ui.Ago(s)}" : "Not connected",
                Ui.Pill("Unpair", () => _link.Unpair(d.Id), primary: false), online ? Brushes.LightGreen : null));
        }

        Section("Nearby");
        var nearby = _link.Nearby;
        if (nearby.Count == 0)
            _panel.Children.Add(Muted("Open Glass Widgets on your other computer. It shows up here when both are on the same Wi-Fi or network."));
        foreach (var n in nearby)
            _panel.Children.Add(Row(n.Name, n.Host, Ui.Pill("Pair", () => _link.Pair(n))));

        Section("Connect by address");
        var line = new DockPanel();
        var pair = Ui.Pill("Pair", PairAddress);
        pair.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(pair, Dock.Right);
        line.Children.Add(pair);
        if (_address.Parent is Panel old) old.Children.Remove(_address);
        line.Children.Add(_address);
        _panel.Children.Add(line);
        _panel.Children.Add(Muted("Use this if your network blocks discovery. On the Mac, the address is in System Settings → Wi-Fi → Details."));
        if (keepFocus) _address.Focus();
    }

    private void PairAddress()
    {
        if (string.IsNullOrWhiteSpace(_address.Text)) return;
        _link.Pair(_address.Text);
    }

    private Border PairingCard(PairingState p)
    {
        var stack = new StackPanel();
        void Buttons(params Border[] pills)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
            foreach (var pill in pills) { pill.Margin = new Thickness(8, 0, 0, 0); row.Children.Add(pill); }
            stack.Children.Add(row);
        }
        switch (p.Phase)
        {
            case PairingPhase.Connecting:
                stack.Children.Add(Ui.Text($"Connecting to {p.Device}…", 13));
                Buttons(Ui.Pill("Cancel", _link.CancelPairing, primary: false));
                break;
            case PairingPhase.Confirm:
                stack.Children.Add(Ui.Text(p.Incoming ? $"{p.Device} wants to pair" : $"Pair with {p.Device}?", 15, Ui.Primary, FontWeights.SemiBold));
                stack.Children.Add(Code(p.Code!));
                stack.Children.Add(Muted($"Make sure {p.Device} shows the same code. Only pair computers you own."));
                Buttons(Ui.Pill("Cancel", _link.CancelPairing, primary: false), Ui.Pill("Pair", _link.ConfirmPairing));
                break;
            case PairingPhase.Waiting:
                stack.Children.Add(Code(p.Code!));
                stack.Children.Add(Muted($"Waiting for you to confirm on {p.Device}…"));
                Buttons(Ui.Pill("Cancel", _link.CancelPairing, primary: false));
                break;
            case PairingPhase.Done:
                stack.Children.Add(Ui.Text($"✓  Paired with {p.Device}", 14, Brushes.LightGreen, FontWeights.SemiBold));
                Buttons(Ui.Pill("Done", _link.DismissPairingResult));
                break;
            case PairingPhase.Failed:
                var msg = Ui.Text($"⚠  {p.Message}", 13, Brushes.Orange);
                msg.TextWrapping = TextWrapping.Wrap;
                stack.Children.Add(msg);
                Buttons(Ui.Pill("OK", _link.DismissPairingResult));
                break;
        }
        return new Border
        {
            Child = stack, Padding = new Thickness(16), CornerRadius = new CornerRadius(14), Margin = new Thickness(0, 0, 0, 22),
            Background = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)),
        };
    }

    private static TextBlock Code(string code)
    {
        var t = Ui.Text($"{code[..3]} {code[3..]}", 40, Ui.Primary, FontWeights.SemiBold, Ui.Display);
        t.HorizontalAlignment = HorizontalAlignment.Center;
        t.Margin = new Thickness(0, 8, 0, 8);
        return t;
    }

    private void Section(string title)
    {
        var t = Ui.Text(title, 12, Ui.Secondary, FontWeights.SemiBold);
        t.Margin = new Thickness(0, _panel.Children.Count == 0 ? 0 : 20, 0, 8);
        _panel.Children.Add(t);
    }

    private static TextBlock Muted(string text)
    {
        var t = Ui.Text(text, 12, Ui.Secondary);
        t.TextWrapping = TextWrapping.Wrap;
        t.Margin = new Thickness(0, 4, 0, 0);
        return t;
    }

    private static DockPanel Row(string title, string subtitle, Border? action, Brush? subtitleColor = null)
    {
        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
        if (action != null)
        {
            action.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(action, Dock.Right);
            row.Children.Add(action);
        }
        var text = new StackPanel();
        text.Children.Add(Ui.Text(title, 13.5, Ui.Primary, FontWeights.SemiBold));
        var sub = Ui.Text(subtitle, 11.5, subtitleColor ?? Ui.Secondary);
        sub.TextWrapping = TextWrapping.Wrap;
        text.Children.Add(sub);
        row.Children.Add(text);
        return row;
    }

    private static string[] LocalAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254."))
            .Select(a => a.Address.ToString())
            .Distinct()
            .ToArray();
}
