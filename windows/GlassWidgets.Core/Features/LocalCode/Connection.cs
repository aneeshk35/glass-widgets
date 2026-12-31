using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace GlassWidgets.Features.LocalCode;

/// <summary>How one check went: a time, lost, or not even tried (which isn't a loss).</summary>
public readonly record struct CheckTime(double? Ms, bool Tried)
{
    public static readonly CheckTime Lost = new(null, true), Skipped = new(null, false);
    public static CheckTime Of(double ms) => new(ms, true);
    /// <summary>The first packet is sent again after a second, so a slower answer means it went missing.</summary>
    public bool Dropped => Tried && (Ms ?? double.MaxValue) >= 1000;
}

/// <summary>One set of checks.</summary>
public sealed record ConnectionRound(CheckTime Cloudflare, CheckTime Microsoft, CheckTime Dns, bool SignInPage = false);

public enum ConnectionWord { Checking, Good, Slow, Patchy, SlowDns, NoDns, SignIn, RouterOnly, Offline }

public sealed record ConnectionState(ConnectionWord Word = ConnectionWord.Checking)
{
    public double? Latency { get; init; }
    public double? Dns { get; init; }
    public double? Loss { get; init; }
    public bool Vpn { get; init; }
    public int Checks { get; init; }
    public IReadOnlyList<double> History { get; init; } = [];

    public string Title => Word switch
    {
        ConnectionWord.Checking => "Checking", ConnectionWord.Good => "Good", ConnectionWord.Slow => "Slow", ConnectionWord.Patchy => "Patchy", ConnectionWord.SlowDns => "Slow DNS",
        ConnectionWord.NoDns => "No DNS", ConnectionWord.SignIn => "Sign in", ConnectionWord.RouterOnly => "Router only", _ => "Offline",
    };

    /// <param name="routerUp">Only looked up when nothing on the internet answers; null when it can't be told.</param>
    public static ConnectionState Judge(IReadOnlyList<ConnectionRound> rounds, bool? routerUp, bool vpn)
    {
        if (rounds.Count == 0) return new();
        var last = rounds[^1];
        var latency = Best(last);
        var dns = Lookup(rounds);
        var loss = LossOf(rounds);
        var recent = Median(rounds.TakeLast(5).Select(Best).OfType<double>()) ?? 0;
        var word = last.SignInPage ? ConnectionWord.SignIn
            : latency == null ? (routerUp == true ? ConnectionWord.RouterOnly : ConnectionWord.Offline)
            : last.Dns == CheckTime.Lost ? ConnectionWord.NoDns
            : rounds.Count >= 5 && loss >= 0.1 ? ConnectionWord.Patchy
            : dns >= 200 ? ConnectionWord.SlowDns
            : recent >= 150 ? ConnectionWord.Slow : ConnectionWord.Good;
        return new(word) { Latency = latency, Dns = dns, Loss = loss, Vpn = vpn, Checks = rounds.Count, History = [.. rounds.Select(Best).OfType<double>()] };
    }

    private static double? Best(ConnectionRound r) => new[] { r.Cloudflare.Ms, r.Microsoft.Ms }.Min();

    /// <summary>Real packet loss hits both hosts alike. Some networks block one of them, so the better one counts.</summary>
    private static double? LossOf(IReadOnlyList<ConnectionRound> rounds) => new[] { rounds.Select(r => r.Cloudflare), rounds.Select(r => r.Microsoft) }.Select(results =>
    {
        var tried = results.Where(r => r.Tried).ToList();
        return tried.Count == 0 ? null : (double?)tried.Count(r => r.Dropped) / tried.Count;
    }).Min();

    /// <summary>The typical lookup of the last few checks. One Windows still remembered takes no time and says nothing.</summary>
    private static double? Lookup(IReadOnlyList<ConnectionRound> rounds)
    {
        var times = rounds.TakeLast(5).Select(r => r.Dns.Ms).OfType<double>().ToList();
        var asked = times.Where(t => t >= 4).ToList();
        return Median(asked.Count == 0 ? times : asked);
    }

    private static double? Median(IEnumerable<double> values) { var v = values.Order().ToList(); return v.Count == 0 ? null : v[(v.Count - 1) / 2]; }
}

/// <summary>Bits per second, and the bytes the test used.</summary>
public sealed record SpeedResult(double Down, double Up, double Bytes, DateTime Date);

/// <summary>
/// The checks themselves: a TCP handshake with 1.1.1.1, a name lookup, and the "is this a sign-in page" check at
/// www.msftconnecttest.com, which Windows makes too. Nothing about the person is sent.
/// </summary>
public static class ConnectionProbe
{
    public const string SignInUrl = "http://www.msftconnecttest.com/redirect";
    private const string Host = "www.msftconnecttest.com";

    /// <summary>The connection the internet goes through now, and the router on it (the real one, under a VPN).</summary>
    public sealed record Route(string Key, bool Vpn, IPAddress? Router, bool HasV4);

    /// <summary>VPNs come as several kinds of adapter, and some call themselves plain Ethernet.</summary>
    public static bool IsTunnel(int type, string description)
    {
        // Point-to-point, tunnel, and the virtual kind that WireGuard and others make.
        if (type is 23 or 131 or 53) return true;
        return new[] { "vpn", "wireguard", "wintun", "tap-", "tun adapter", "tailscale", "zerotier", "anyconnect", "fortinet", "globalprotect", "pangp", "juniper", "nordlynx", "cloudflare warp" }
            .Any(w => description.Contains(w, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Null when nothing leads to the internet.</summary>
    public static Route? CurrentRoute()
    {
        // Connecting a UDP socket sends nothing, but makes Windows choose the way out.
        IPAddress? v4 = WayOut("1.1.1.1"), v6 = WayOut("2606:4700:4700::1111");
        if ((v4 ?? v6) is not { } mine) return null;
        try
        {
            var up = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback).Select(n => (Card: n, Ip: n.GetIPProperties())).ToList();
            var main = up.FirstOrDefault(n => n.Ip.UnicastAddresses.Any(a => a.Address.Equals(mine)));
            var vpn = main.Card != null && Tunnel(main.Card);
            var real = !vpn && main.Card != null ? main : up.FirstOrDefault(n => !Tunnel(n.Card) && Router(n.Ip) != null);
            var router = real.Ip == null ? null : Router(real.Ip);
            return new($"{main.Card?.Id} {router}", vpn, router, v4 != null);
        }
        catch (Exception e) when (e is NetworkInformationException or SocketException or InvalidOperationException) { return new($"{mine}", false, null, v4 != null); }

        static bool Tunnel(NetworkInterface n) => IsTunnel((int)n.NetworkInterfaceType, n.Description + " " + n.Name);
        static IPAddress? Router(IPInterfaceProperties p) => p.GatewayAddresses.Select(g => g.Address).Where(a => !a.Equals(IPAddress.Any) && !a.Equals(IPAddress.IPv6Any)).OrderBy(a => a.AddressFamily == AddressFamily.InterNetworkV6).FirstOrDefault();
        static IPAddress? WayOut(string to)
        {
            try
            {
                var address = IPAddress.Parse(to);
                using var s = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                s.Connect(address, 443);
                return (s.LocalEndPoint as IPEndPoint)?.Address is { } a && !IPAddress.IsLoopback(a) && !a.IsIPv6LinkLocal ? a : null;
            }
            catch (SocketException) { return null; }
        }
    }

    public static async Task<ConnectionRound> Round(Route route)
    {
        var one = Connect([IPAddress.Parse(route.HasV4 ? "1.1.1.1" : "2606:4700:4700::1111")], 443, 3);
        var page = Page();
        var (first, (second, dns, signIn)) = ((await one).Time, await page);
        return new(first, second, dns, signIn);
    }

    /// <summary>Looks the name up (timed), connects, and reads the page that says "Microsoft Connect Test" unless a
    /// network's sign-in page is in the way.</summary>
    private static async Task<(CheckTime Time, CheckTime Dns, bool SignIn)> Page()
    {
        IPAddress[] found;
        var clock = Stopwatch.StartNew();
        try { using var stop = new CancellationTokenSource(4000); found = await System.Net.Dns.GetHostAddressesAsync(Host, stop.Token).WaitAsync(stop.Token); }
        catch (Exception e) when (e is SocketException or OperationCanceledException) { return (CheckTime.Skipped, CheckTime.Lost, false); }
        var dns = CheckTime.Of(clock.Elapsed.TotalMilliseconds);
        if (found.Length == 0) return (CheckTime.Skipped, CheckTime.Lost, false);
        var (time, reply) = await Connect(found, 80, 3, $"GET /connecttest.txt HTTP/1.1\r\nHost: {Host}\r\nConnection: close\r\n\r\n");
        return (time, dns, IsSignInPage(reply));
    }

    /// <summary>Times a TCP handshake. With `send`, also returns the start of the answer.</summary>
    private static async Task<(CheckTime Time, string Reply)> Connect(IPAddress[] addresses, int port, double timeout, string? send = null)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
        foreach (var address in addresses.OrderBy(a => a.AddressFamily == AddressFamily.InterNetworkV6).Take(4))
        {
            try
            {
                using var s = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                var clock = Stopwatch.StartNew();
                await s.ConnectAsync(new IPEndPoint(address, port), stop.Token);
                var time = CheckTime.Of(clock.Elapsed.TotalMilliseconds);
                return (time, send == null ? "" : await Ask(s, send));
            }
            catch (SocketException) { }
            catch (OperationCanceledException) { break; }
        }
        return (CheckTime.Lost, "");
    }

    private static async Task<string> Ask(Socket s, string text)
    {
        using var stop = new CancellationTokenSource(3000);
        var data = new byte[8192];
        var length = 0;
        try
        {
            await s.SendAsync(Encoding.ASCII.GetBytes(text), stop.Token);
            for (int n; length < data.Length && (n = await s.ReceiveAsync(data.AsMemory(length), stop.Token)) > 0;) length += n;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException) { }
        return Encoding.UTF8.GetString(data, 0, length);
    }

    /// <summary>Whether something other than Microsoft answered. No answer, or a server error, proves nothing.</summary>
    public static bool IsSignInPage(string reply)
    {
        var parts = reply[..Math.Min(32, reply.Length)].Split(' ');
        if (parts.Length < 2 || !parts[0].StartsWith("HTTP/", StringComparison.Ordinal) || parts[1].Length < 3 || !int.TryParse(parts[1][..3], out var status)) return false;
        // A page that was cut off before its text began proves nothing either.
        return status == 511 || status is >= 300 and < 400 || (status == 200 && reply.Contains("\r\n\r\n") && !reply.EndsWith("\r\n\r\n", StringComparison.Ordinal) && !reply.Contains("Microsoft Connect Test"));
    }

    /// <summary>
    /// Whether the router is alive: it answers a ping itself, or hands back one that may only travel a single step.
    /// Null when there's no router to ask.
    /// </summary>
    public static async Task<bool?> RouterAnswers(Route route)
    {
        if (route.Router is not { } router) return null;
        if (await Ping(router, 128) is IPStatus.Success) return true;
        // Some routers ignore pings to themselves. In a VPN's tunnel the first step isn't the router.
        return !route.Vpn && route.HasV4 && await Ping(IPAddress.Parse("1.1.1.1"), 1) is IPStatus.TtlExpired or IPStatus.TimeExceeded;

        static async Task<IPStatus> Ping(IPAddress to, int steps)
        {
            try { using var p = new Ping(); return (await p.SendPingAsync(to, TimeSpan.FromSeconds(1.5), null, new PingOptions(steps, true))).Status; }
            catch (Exception e) when (e is PingException or InvalidOperationException or SocketException) { return IPStatus.Unknown; }
        }
    }

    // ---- Speed test

    /// <summary>The most a test uses, down and up together.</summary>
    public const long MostDown = 400_000_000, MostUp = 150_000_000;
    private const string Speed = "https://speed.cloudflare.com/";
    private static readonly Lazy<HttpClient> Client = new(() => new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false, MaxConnectionsPerServer = 8, ConnectTimeout = TimeSpan.FromSeconds(10) }) { Timeout = Timeout.InfiniteTimeSpan });

    /// <summary>Moves data to and from Cloudflare's speed test for about 8 seconds each way. Null when it couldn't finish.</summary>
    public static async Task<SpeedResult?> SpeedTest(CancellationToken stop)
    {
        if (AppPaths.IsTemporary) return null;
        var down = await Measure(6, MostDown, async (count, end) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Speed + "__down?bytes=25000000");
            using var reply = await Client.Value.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, end);
            if (!reply.IsSuccessStatusCode) return false;
            await using var body = await reply.Content.ReadAsStreamAsync(end);
            var chunk = new byte[64 << 10];
            for (int n; (n = await body.ReadAsync(chunk, end)) > 0;) count(n);
            return true;
        }, stop);
        if (stop.IsCancellationRequested || down.Rate <= 0) return null;
        var up = await Measure(4, MostUp, async (count, end) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Speed + "__up") { Content = new Filler(10_000_000, count) };
            using var reply = await Client.Value.SendAsync(request, end);
            return reply.IsSuccessStatusCode;
        }, stop);
        return stop.IsCancellationRequested || up.Rate <= 0 ? null : new(down.Rate, up.Rate, down.Bytes + up.Bytes, DateTime.UtcNow);
    }

    /// <summary>Runs `workers` transfers side by side until the time or the data is used up. Bits per second, without the slow start.</summary>
    private static async Task<(double Rate, long Bytes)> Measure(int workers, long most, Func<Action<int>, CancellationToken, Task<bool>> transfer, CancellationToken stop)
    {
        using var end = CancellationTokenSource.CreateLinkedTokenSource(stop);
        end.CancelAfter(TimeSpan.FromSeconds(8));
        long bytes = 0;
        var clock = Stopwatch.StartNew();
        var marks = new List<(double At, long Bytes)> { (0, 0) };
        void Count(int n)
        {
            var now = Interlocked.Add(ref bytes, n);
            lock (marks) if (clock.Elapsed.TotalSeconds - marks[^1].At >= 0.1) marks.Add((clock.Elapsed.TotalSeconds, now));
            if (now >= most) end.Cancel();
        }
        await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Task.Run(async () =>
        {
            try { while (!end.IsCancellationRequested && await transfer(Count, end.Token)) { } }
            catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException or ObjectDisposedException) { }
        }, CancellationToken.None)));
        return (Rate(marks), bytes);
    }

    /// <summary>Bits per second from running totals, leaving out the first second and a half when there's enough after it.</summary>
    public static double Rate(IReadOnlyList<(double At, long Bytes)> marks)
    {
        if (marks.Count < 2) return 0;
        var last = marks[^1];
        var from = last.At > 3 ? marks.Last(m => m.At <= 1.5 || m == marks[0]) : marks[0];
        return last.At > from.At ? (last.Bytes - from.Bytes) * 8 / (last.At - from.At) : 0;
    }

    /// <summary>A body of nothing but zeros that says how much of it has gone out.</summary>
    private sealed class Filler : HttpContent
    {
        private readonly long _length;
        private readonly Action<int> _sent;
        public Filler(long length, Action<int> sent) { (_length, _sent) = (length, sent); Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream"); }
        protected override bool TryComputeLength(out long length) { length = _length; return true; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken stop)
        {
            var chunk = new byte[64 << 10];
            for (var left = _length; left > 0;)
            {
                var n = (int)Math.Min(left, chunk.Length);
                await stream.WriteAsync(chunk.AsMemory(0, n), stop);
                left -= n;
                _sent(n);
            }
        }
    }
}

/// <summary>
/// Tells a working internet connection from one that only looks connected. A round of checks every 20 seconds while it's
/// on screen; when nothing answers, a ping tells a dead router from a dead line.
/// </summary>
public sealed class ConnectionStore : WidgetStore
{
    public enum TestStep { Hidden, Asking, Running, Done, Failed }

    private List<ConnectionRound> _rounds = [];
    private DateTime _lastRound;
    private string _lastRoute = "";
    private CancellationTokenSource? _tester;

    public ConnectionState State { get; private set; } = new();
    public TestStep Test { get; private set; }
    public SpeedResult? Speed { get; private set; }

    public ConnectionStore(bool sample) : base(sample, "connection")
    {
        Speed = Load<SpeedResult?>("speed", null);
        if (sample) State = new(ConnectionWord.Good) { Latency = 14, Dns = 21, Loss = 0, Checks = 20, History = [15, 14, 17, 15, 13, 14, 22, 18, 15, 14, 14, 16, 31, 19, 15, 14, 13, 15, 16, 14] };
    }

    public override TimeSpan Interval => TimeSpan.FromSeconds(20);

    protected override void ActiveChanged(bool active)
    {
        NetworkChange.NetworkAddressChanged -= OnChange;
        NetworkChange.NetworkAvailabilityChanged -= OnAvailability;
        if (!active) return;
        NetworkChange.NetworkAddressChanged += OnChange;
        NetworkChange.NetworkAvailabilityChanged += OnAvailability;
    }

    private void OnChange(object? sender, EventArgs e) => AppHost.Post(() => { if (Active) RefreshNow(); });
    private void OnAvailability(object? sender, NetworkAvailabilityEventArgs e) => OnChange(sender, e);

    public override async Task Refresh()
    {
        // A speed test fills the line, so a check made now would say it's slow. Tests and drawings never use the network.
        if (Test == TestStep.Running || AppPaths.IsTemporary) return;
        var route = ConnectionProbe.CurrentRoute();
        var now = DateTime.UtcNow;
        // Old checks say nothing about a new network, or about now if the PC was asleep in between.
        if (route?.Key != _lastRoute || (now - _lastRound).TotalSeconds > 150) _rounds = [];
        _lastRoute = route?.Key ?? "";
        if (route == null) { _rounds = []; Publish(() => State = new(ConnectionWord.Offline)); return; }
        var round = await ConnectionProbe.Round(route);
        if (Test == TestStep.Running) return;
        _rounds = [.. _rounds.Append(round).TakeLast(20)];
        _lastRound = now;
        // Only matters once nothing else answers.
        var routerUp = round.Cloudflare.Ms == null && round.Microsoft.Ms == null ? await ConnectionProbe.RouterAnswers(route) : null;
        var next = ConnectionState.Judge(_rounds, routerUp, route.Vpn);
        Publish(() => State = next);
    }

    // ---- Speed test

    public void AskSpeedTest() => Publish(() => Test = Speed == null ? TestStep.Asking : TestStep.Done);
    public void ConfirmSpeedTest() => Publish(() => Test = TestStep.Asking);
    public void CloseSpeedTest() => Publish(() => Test = TestStep.Hidden);

    /// <summary>Only ever started by the button that says it uses data.</summary>
    public void RunSpeedTest()
    {
        if (IsSample || _tester != null) return;
        var tester = _tester = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Publish(() => Test = TestStep.Running);
        _ = Task.Run(async () =>
        {
            SpeedResult? result = null;
            try { result = await ConnectionProbe.SpeedTest(tester.Token); } catch (Exception e) { Log.Error("SpeedTest", e); }
            Publish(() =>
            {
                if (_tester != tester) return;      // stopped
                _tester = null;
                if (result != null) { Speed = result; Save("speed", result); }
                Test = result == null ? TestStep.Failed : TestStep.Done;
                RefreshNow();
            });
        });
    }

    public void StopSpeedTest()
    {
        _tester?.Cancel();
        _tester = null;
        Publish(() => Test = TestStep.Hidden);
        RefreshNow();
    }

    // ---- Looks

    /// <summary>The line under the word.</summary>
    public static string Detail(ConnectionState s)
    {
        static string? Ms(double? v, string before = "") => v is { } n ? $"{before}{(int)Math.Round(n)} ms" : null;
        return s.Word switch
        {
            ConnectionWord.Checking => "One moment", ConnectionWord.Offline => "Not connected to the internet",
            ConnectionWord.RouterOnly => s.Vpn ? "Your VPN isn't getting through" : "Your router answers, the internet doesn't",
            ConnectionWord.SignIn => "This network wants you to sign in", ConnectionWord.NoDns => "Connected, but website names can't be looked up",
            _ => string.Join(", ", new[] { Ms(s.Latency), Ms(s.Dns, "DNS ") }.OfType<string>()),
        };
    }

    public override Glance Glance(DateTime now) => State.Word switch
    {
        ConnectionWord.Checking => new("", "Checking", Art: new Art.Icon("wifi")),
        ConnectionWord.Offline => new("", "Offline", Art: new Art.Icon("wifi"), Alert: true),
        ConnectionWord.RouterOnly => new("", "Router only", Art: new Art.Icon("wifi"), Alert: true),
        ConnectionWord.SignIn => new("", "Network sign-in", Art: new Art.Icon("lock"), Alert: true),
        ConnectionWord.NoDns => new("", "Names don't load", Art: new Art.Icon("question"), Alert: true),
        var word => new(State.Latency is { } ms ? $"{(int)Math.Round(ms)}" : "–", State.Title.ToLowerInvariant(), "ms", new Art.Line(State.History), word != ConnectionWord.Good),
    };
}
