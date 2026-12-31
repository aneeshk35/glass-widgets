using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using GlassLink;

namespace GlassWidgets.Windows;

internal sealed class SystemGroup : IFeatureGroup
{
    public IEnumerable<Feature> Features { get; } =
    [
        Feature.Of("vitals", s => new SystemStore(s, "vitals"), s => new VitalsView(s)),
        Feature.Of("network", s => new SystemStore(s, "network"), s => new NetworkView(s)),
    ];
}

/// <summary>CPU, memory, disk and network speed, read every 2 seconds.</summary>
internal sealed class SystemStore(bool sample, string kind) : WidgetStore(sample, kind)
{
    private readonly WindowsStatus _reader = new();
    public double Cpu { get; private set; } = sample ? 0.34 : 0;
    public double MemoryUsed { get; private set; } = sample ? 11.2 * 1073741824 : 0;
    public double MemoryTotal { get; private set; } = sample ? 16.0 * 1073741824 : 0;
    public double DiskUsed { get; private set; } = sample ? 0.58 : 0;
    public double Down { get; private set; } = sample ? 5.9e6 : 0;
    public double Up { get; private set; } = sample ? 4.1e5 : 0;
    public List<double> History { get; } = sample ? [2, 3, 2.4, 4, 6, 5.2, 7, 6.1, 4.4, 5, 8, 7.2, 6, 6.8, 5.9] : [];

    public override TimeSpan Interval => TimeSpan.FromSeconds(2);
    public override TimeSpan GlanceInterval => TimeSpan.FromSeconds(60);

    public override Task Refresh()
    {
        var s = _reader.Sample();
        var disk = 0.0;
        try { var d = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!); disk = 1 - (double)d.AvailableFreeSpace / d.TotalSize; } catch (IOException) { }
        Publish(() =>
        {
            (Cpu, MemoryUsed, MemoryTotal, DiskUsed, Down, Up) = (s.Cpu, s.MemUsed, s.MemTotal, disk, s.Down, s.Up);
            History.Add(Down);
            if (History.Count > 40) History.RemoveAt(0);
        });
        return Task.CompletedTask;
    }

    public override Glance Glance(DateTime now)
    {
        if (Kinds[0] == "vitals") return new($"{Math.Round(Cpu * 100)}", "cpu", "%", new Art.Ring(Cpu), Cpu > 0.9);
        var (value, unit) = Format.Bits(Down);
        return new(value, $"{unit} down", Art: new Art.Line([.. History]));
    }
}

internal sealed class VitalsView(SystemStore store) : FeatureView<SystemStore>(store)
{
    protected override UIElement Build()
    {
        static StatRow Row(string name, double fraction, string value) { var r = new StatRow(); r.Set(name, fraction, value); return r; }
        return W.Frame(W.HeaderNamed("System vitals", "chip"), W.Stack(5,
            Row("CPU", Store.Cpu, Format.Percent(Store.Cpu)),
            Row("RAM", Store.MemoryTotal > 0 ? Store.MemoryUsed / Store.MemoryTotal : 0, NumberFormat.Gb(Store.MemoryUsed)),
            Row("Disk", Store.DiskUsed, Format.Percent(Store.DiskUsed))));
    }
}

internal sealed class NetworkView(SystemStore store) : FeatureView<SystemStore>(store)
{
    protected override UIElement Build()
    {
        static UIElement Speed(string icon, double bytes, double size)
        {
            var (value, unit) = Format.Bits(bytes);
            return W.Line(5, Icons.Make(icon, 10, Ui.Secondary), W.Number(value, size, Ui.Primary), W.Quiet(unit));
        }
        var spark = W.SparkLine(Store.History);
        spark.Height = 30;
        return W.Frame(W.Header("network"), W.Stack(4, Speed("down", Store.Down, 20), Speed("up", Store.Up, 12), spark), 6);
    }
}
