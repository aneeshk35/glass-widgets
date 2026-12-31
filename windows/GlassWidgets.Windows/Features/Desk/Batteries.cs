using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using GlassWidgets.Features.Desk;
using Bluetooth = global::Windows.Devices.Bluetooth;
using DeviceInfo = global::Windows.Devices.Enumeration.DeviceInformation;

namespace GlassWidgets.Windows.Features.Desk;

/// <summary>How full this PC's battery and those of connected Bluetooth devices are.</summary>
internal sealed class BatteriesStore : WidgetStore
{
    public PcBattery? Pc { get; private set; }
    public IReadOnlyList<DeviceBattery> Devices { get; private set; } = [];
    public bool Loaded { get; private set; }
    /// <summary>Windows wouldn't list the Bluetooth devices.</summary>
    public bool Unread { get; private set; }

    public BatteriesStore(bool sample) : base(sample, "batteries")
    {
        if (!sample) return;
        Pc = new PcBattery(0.82, false, false);
        Devices = [new("Headphones", 0.64, "headphones"), new("Keyboard", 0.37, "keyboard"), new("Mouse", 0.91, "mouse")];
        Loaded = true;
    }

    public override TimeSpan Interval => TimeSpan.FromSeconds(60);

    public override async Task Refresh()
    {
        var pc = DeskNative.PcBattery();
        // The PC's own level is quick; Bluetooth can take a second.
        Publish(() => Pc = pc);
        List<DeviceBattery>? devices = null;
        try { devices = Batteries.Match(await Connected(), DeskNative.BatteryNodes()); }
        catch (Exception e) { Log.Error("Batteries", e); }
        Publish(() => { (Devices, Unread, Loaded) = (devices ?? [], devices == null, true); });
    }

    private static async Task<List<ConnectedDevice>> Connected()
    {
        const string address = "System.Devices.Aep.DeviceAddress", category = "System.Devices.Aep.Category";
        var found = new List<ConnectedDevice>();
        foreach (var selector in new[]
        {
            Bluetooth.BluetoothDevice.GetDeviceSelectorFromConnectionStatus(Bluetooth.BluetoothConnectionStatus.Connected),
            Bluetooth.BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(Bluetooth.BluetoothConnectionStatus.Connected),
        })
            foreach (var d in await DeviceInfo.FindAllAsync(selector, [address, category]).AsTask().WaitAsync(TimeSpan.FromSeconds(20)))
                found.Add(new(d.Properties.GetValueOrDefault(address) as string ?? "", d.Name, d.Properties.GetValueOrDefault(category) switch { string[] all => string.Join(' ', all), string one => one, _ => "" }));
        return found;
    }

    public override Glance Glance(DateTime now) => Batteries.Glance(Pc, Devices, Loaded, Unread);
}

internal sealed class BatteriesView(BatteriesStore store) : FeatureView<BatteriesStore>(store)
{
    protected override UIElement Build()
    {
        var rows = new List<UIElement>();
        if (Store.Pc is { } pc) rows.Add(Row("computer", "This PC", pc.Level, pc.PluggedIn, pc.Level < 0.15 && !pc.PluggedIn));
        foreach (var d in Store.Devices.Take(Store.Pc == null ? 4 : 3)) rows.Add(Row(d.Icon, d.Name, d.Level, false, d.Level < 0.15));
        UIElement body = rows.Count > 0 ? W.Stack(7, [.. rows])
            : W.Hint(!Store.Loaded ? "Looking for batteries…" : Store.Unread ? "Windows didn't list your Bluetooth devices." : "No batteries connected");
        return W.Frame(W.Header("batteries"), body);
    }

    private static Grid Row(string icon, string name, double level, bool plugged, bool low)
    {
        var g = new Grid { Height = 20, ToolTip = name };
        foreach (var w in new[] { new GridLength(20), new GridLength(1, GridUnitType.Star), new GridLength(48) }) g.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        g.Children.Add(Icons.Make(icon, 12));
        var bar = W.MeterBar(level, 4, low ? Ui.Alert : null);
        bar.Margin = new Thickness(7, 0, 0, 0);
        var value = W.Line(2, plugged ? Icons.Make("bolt", 8) : null, W.Number(Format.Percent(level), 11, low ? Ui.Alert : Ui.Primary));
        value.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(bar, 1);
        Grid.SetColumn(value, 2);
        g.Children.Add(bar);
        g.Children.Add(value);
        System.Windows.Automation.AutomationProperties.SetName(g, $"{name}, {Format.Percent(level)}");
        return g;
    }
}
