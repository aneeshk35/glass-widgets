using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using GlassLink;
using GlassWidgets.Features.LocalCode;

namespace GlassWidgets.Windows;

/// <summary>This PC's CPU, memory, battery and network, sent to the Mac every few seconds.</summary>
internal sealed class WindowsStatus : IStatusProvider
{
    private long _idle, _kernel, _user;
    private Dictionary<string, (long Rx, long Tx)> _net = [];
    private DateTime? _netAt;

    public PeerStatus Sample()
    {
        double cpu = 0;
        if (Native.GetSystemTimes(out var idle, out var kernel, out var user))
        {
            long dIdle = idle - _idle, dTotal = (kernel - _kernel) + (user - _user);   // kernel time includes idle
            if (_kernel != 0 && dTotal > 0) cpu = Math.Clamp(1 - (double)dIdle / dTotal, 0, 1);
            (_idle, _kernel, _user) = (idle, kernel, user);
        }

        var mem = new Native.MEMORYSTATUSEX { dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Native.MEMORYSTATUSEX>() };
        Native.GlobalMemoryStatusEx(ref mem);

        double? battery = null;
        var charging = false;
        var power = System.Windows.Forms.SystemInformation.PowerStatus;
        if (!power.BatteryChargeStatus.HasFlag(System.Windows.Forms.BatteryChargeStatus.NoSystemBattery)
            && power.BatteryChargeStatus != System.Windows.Forms.BatteryChargeStatus.Unknown
            && power.BatteryLifePercent is >= 0 and <= 1)
        {
            battery = power.BatteryLifePercent;
            charging = power.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online;
        }

        double down = 0, up = 0;
        // Per-interface deltas: an adapter that comes up (VPN, vEthernet, Wi-Fi reconnect) would otherwise add
        // its whole lifetime byte count to one sample. Only interfaces seen in both samples count, and one
        // adapter that throws is skipped instead of discarding the sample.
        var counters = new Dictionary<string, (long Rx, long Tx)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n =>
                         n.OperationalStatus == OperationalStatus.Up &&
                         n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) &&
                         // What goes through a VPN or a virtual switch also goes through the real adapter, and would count twice.
                         !ConnectionProbe.IsTunnel((int)n.NetworkInterfaceType, n.Description + " " + n.Name) &&
                         !n.Description.Contains("Hyper-V Virtual Ethernet", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    var s = nic.GetIPStatistics();
                    counters[nic.Id] = (s.BytesReceived, s.BytesSent);
                }
                catch { }
            }
        }
        catch { }
        var now = DateTime.UtcNow;
        var dt = _netAt is { } at ? (now - at).TotalSeconds : 0;
        if (dt > 0.2)
        {
            long rx = 0, tx = 0;
            foreach (var (id, c) in counters)
            {
                if (!_net.TryGetValue(id, out var prev)) continue;
                // A counter that went backwards was reset (driver reload); it contributes nothing this time.
                rx += Math.Max(0, c.Rx - prev.Rx);
                tx += Math.Max(0, c.Tx - prev.Tx);
            }
            down = rx / dt;
            up = tx / dt;
        }
        _net = counters;
        _netAt = now;

        // Fan speed and temperature need a kernel driver on Windows, so they're left out.
        return new PeerStatus(cpu, mem.ullTotalPhys - mem.ullAvailPhys, mem.ullTotalPhys, battery, charging, null, null, null, down, up, DateTime.UtcNow);
    }
}
