using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace GlassLink;

/// <summary>UDP discovery: announce this device every 5 s and listen for others (docs/PROTOCOL.md).</summary>
internal sealed class Beacon : IDisposable
{
    private readonly UdpClient? _udp;
    private readonly int _port;
    private readonly CancellationTokenSource _cts = new();

    public event Action<NearbyDevice>? Seen;

    public Beacon(int port, Action<string>? log)
    {
        _port = port;
        try
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.EnableBroadcast = true;
            socket.Bind(new IPEndPoint(IPAddress.Any, port));
            _udp = new UdpClient { Client = socket };
            _ = Task.Run(ReceiveLoop);
        }
        catch (Exception e)
        {
            log?.Invoke($"discovery unavailable: {e.Message}");
        }
    }

    /// <summary>Runs on a timer thread, where an exception would end the process, so it never throws.</summary>
    public void Announce(string id, string name, string os, int linkPort)
    {
        if (_udp == null) return;
        try
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(new { gw = 2, id, name, os, port = linkPort });
            // Interface enumeration throws while adapters change (VPN up/down), so take a snapshot or fall back.
            IPAddress[] targets;
            try { targets = [.. BroadcastAddresses()]; }
            catch { targets = [IPAddress.Broadcast, IPAddress.Loopback]; }
            foreach (var target in targets)
            {
                try { _udp.Send(payload, payload.Length, new IPEndPoint(target, _port)); } catch { }
            }
        }
        catch { }
    }

    private static IEnumerable<IPAddress> BroadcastAddresses()
    {
        var seen = new HashSet<IPAddress> { IPAddress.Broadcast };
        yield return IPAddress.Broadcast;
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var ip = ua.Address.GetAddressBytes();
                var mask = ua.IPv4Mask.GetAddressBytes();
                if (mask.Length != 4) continue;
                var b = new byte[4];
                for (var i = 0; i < 4; i++) b[i] = (byte)(ip[i] | ~mask[i]);
                var addr = new IPAddress(b);
                if (seen.Add(addr)) yield return addr;
            }
        }
        yield return IPAddress.Loopback;
    }

    private async Task ReceiveLoop()
    {
        while (!_cts.IsCancellationRequested && _udp != null)
        {
            try
            {
                var result = await _udp.ReceiveAsync(_cts.Token);
                using var doc = JsonDocument.Parse(result.Buffer);
                var m = doc.RootElement;
                if (m.Num("gw") != 2 || m.Str("id") is not { } id || m.Num("port") is not { } port || port <= 0 || port > 65535) continue;
                var name = m.Str("name") ?? "Device";
                Seen?.Invoke(new NearbyDevice(id, name.Length > 64 ? name[..64] : name, m.Str("os") ?? "unknown",
                    LinkConnection.HostOf(result.RemoteEndPoint.Address), (int)port, DateTime.UtcNow));
            }
            catch (OperationCanceledException) { break; }
            catch { /* ignore malformed packets */ }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _udp?.Dispose();
    }
}
