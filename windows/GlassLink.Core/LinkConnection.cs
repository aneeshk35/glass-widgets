using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace GlassLink;

public sealed record PeerHello(string Id, string Name, string Os, string KeyBase64, ECDiffieHellman IdentityKey, ECDiffieHellman EphemeralKey, bool WantsPairing);

public enum LinkTrust { Trusted, Pair, Reject }

internal interface ILinkConnectionHost
{
    LinkTrust Trust(LinkConnection c, PeerHello peer);
    void PairingCode(LinkConnection c, string code);
    void Ready(LinkConnection c, bool newlyPaired);
    void Message(LinkConnection c, JsonElement message);
    void FileData(LinkConnection c, Guid transfer, ReadOnlyMemory<byte> data);
    void Closed(LinkConnection c, string? reason);
}

/// <summary>
/// One TCP connection to another device, carrying the Glass Link protocol (docs/PROTOCOL.md).
/// Frames are read on a background task; the host serialises its own state with a lock.
/// </summary>
public sealed class LinkConnection
{
    public enum ConnectionRole { Initiator, Responder }
    public enum ConnectionPhase { Connecting, Handshaking, Pairing, Ready, Closed }

    public const int MaxFrame = 12 * 1024 * 1024 + 64;
    /// <summary>Hello, commit and pairing messages. Small, so an unauthenticated peer can't make us allocate much.</summary>
    public const int MaxHandshakeFrame = 16 * 1024;
    public const int ChunkSize = 256 * 1024;

    private static readonly TimeSpan HandshakeLimit = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PairingLimit = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan PingEvery = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(45);

    public ConnectionRole Role { get; }
    public bool WantsPairing { get; }
    public ConnectionPhase Phase { get; private set; } = ConnectionPhase.Connecting;
    public PeerHello? Peer { get; private set; }
    public string? PairingCodeValue { get; private set; }
    public string? RemoteHost { get; private set; }
    public int DialedPort { get; }

    /// <summary>The paired record this connection belongs to, set by the host once ready. Not the id from the hello.</summary>
    internal string? DeviceId { get; set; }
    internal bool EverReady { get; private set; }
    /// <summary>True once this side has sent pair-ok, so the user has confirmed the code.</summary>
    internal bool LocallyConfirmed => _localPairOk;

    private readonly ILinkConnectionHost _host;
    private readonly DeviceIdentity _identity;
    private readonly string _os;
    private readonly ECDiffieHellman _ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly object _stateLock = new();
    private TcpClient? _client;
    private NetworkStream? _stream;
    private readonly string? _dialHost;
    private byte[] _myHello = [];
    private bool _sentHello;
    private byte[]? _commitHash;
    private FrameCipher? _cipher;
    private LinkTrust _trust = LinkTrust.Reject;
    private volatile bool _localPairOk;
    private bool _remotePairOk, _remoteReady;
    private readonly DateTime _startedAt = DateTime.UtcNow;
    private DateTime _pairingDeadline = DateTime.MaxValue;
    private DateTime _lastHeard = DateTime.UtcNow;
    private DateTime _lastPing = DateTime.UtcNow;
    private Timer? _keepAlive;
    // Set once the host has taken this connection as ready. Pairing can finish on the UI thread while the
    // read loop already has the peer's first messages, which the host would drop before it knows the connection.
    private readonly TaskCompletionSource _hostReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _closeReason;
    private int _closed;

    internal LinkConnection(ILinkConnectionHost host, DeviceIdentity identity, string os, TcpClient accepted)
    {
        _host = host; _identity = identity; _os = os;
        Role = ConnectionRole.Responder;
        _client = accepted;
        RemoteHost = (accepted.Client.RemoteEndPoint as IPEndPoint) is { } ep ? HostOf(ep.Address) : null;
    }

    internal LinkConnection(ILinkConnectionHost host, DeviceIdentity identity, string os, string dialHost, int port, bool wantsPairing)
    {
        _host = host; _identity = identity; _os = os;
        Role = ConnectionRole.Initiator;
        WantsPairing = wantsPairing;
        _dialHost = dialHost;
        DialedPort = port;
        RemoteHost = dialHost;
    }

    /// <summary>
    /// How a host is stored: IPv4-mapped IPv6 as IPv4, other IPv6 as is (MapToIPv4 would just take its last
    /// 32 bits), and no zone/scope suffix.
    /// </summary>
    internal static string HostOf(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) return address.MapToIPv4().ToString();
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0)
            address = new IPAddress(address.GetAddressBytes());
        return address.ToString();
    }

    public void Start()
    {
        // Created before connecting so a peer that accepts and then goes quiet still hits the handshake limit.
        _keepAlive = new Timer(_ => TickKeepAlive(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        _ = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        try
        {
            if (_client == null)
            {
                _client = new TcpClient();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, _cts.Token);
                await _client.ConnectAsync(_dialHost!, DialedPort, linked.Token);
                RemoteHost = (_client.Client.RemoteEndPoint as IPEndPoint) is { } ep ? HostOf(ep.Address) : _dialHost;
            }
            _client.NoDelay = true;
            // Lets the OS notice a peer that vanished without a FIN, on top of our own pings.
            try { _client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true); } catch { }
            _stream = _client.GetStream();
            lock (_stateLock)
            {
                if (Phase == ConnectionPhase.Closed) return;
                Phase = ConnectionPhase.Handshaking;
            }
            _myHello = Json.HandshakeBytes(new Dictionary<string, object>
            {
                ["t"] = "hello", ["v"] = 2, ["id"] = _identity.Id, ["name"] = _identity.Name, ["os"] = _os,
                ["key"] = _identity.PublicKeyBase64,
                ["eph"] = Convert.ToBase64String(LinkCrypto.ExportX963(_ephemeral)),
                ["pair"] = WantsPairing,
            });
            // The responder speaks only after the initiator's first frame, so it knows whether pairing is wanted.
            // When pairing, the initiator commits to its hello and reveals it only after seeing the responder's.
            if (Role == ConnectionRole.Initiator)
            {
                if (WantsPairing)
                    await WritePlainAsync(Json.HandshakeBytes(new { t = "commit", v = 2, h = Convert.ToBase64String(SHA256.HashData(_myHello)) }));
                else
                    await SendHelloAsync();
            }
            while (Phase != ConnectionPhase.Closed)
            {
                var frame = await ReadFrameAsync(_cts.Token);
                if (frame == null)
                {
                    Close(Phase == ConnectionPhase.Handshaking ? "The other device refused the connection" : "Connection closed");
                    break;
                }
                _lastHeard = DateTime.UtcNow;
                await HandleAsync(frame);
            }
        }
        catch (OperationCanceledException) { Close(_closeReason ?? "Couldn't reach the device"); }
        catch (SocketException e) { Close($"Couldn't connect: {e.Message}"); }
        catch (IOException) { Close("Connection closed"); }
        catch (Exception e) { Close($"Connection error: {e.Message}"); }
    }

    public void Close(string? reason = null)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 1) return;
        _closeReason ??= reason;
        lock (_stateLock) Phase = ConnectionPhase.Closed;
        _keepAlive?.Dispose();
        _hostReady.TrySetResult();
        try { _cts.Cancel(); } catch { }
        try { _client?.Close(); } catch { }
        _host.Closed(this, _closeReason);
    }

    // ---- Pairing

    public void ConfirmPairing()
    {
        if (Phase != ConnectionPhase.Pairing) return;
        _localPairOk = true;
        _ = SendAsync(new { t = "pair-ok" });
        FinishPairingIfReady();
    }

    /// <summary>Cancels in any phase. A connection still connecting or handshaking is closed too, so the
    /// other device never sees a pairing request the user already gave up on.</summary>
    public async Task DeclinePairingAsync()
    {
        if (Phase == ConnectionPhase.Pairing) await SendAsync(new { t = "pair-no" });
        Close("Pairing cancelled");
    }

    private void FinishPairingIfReady()
    {
        // Runs on both the read loop (pair-ok arrived) and the UI thread (user confirmed).
        lock (_stateLock)
        {
            if (!_localPairOk || !_remotePairOk || Phase != ConnectionPhase.Pairing) return;
            Phase = ConnectionPhase.Ready;
            EverReady = true;
        }
        // Nothing was pinged while pairing, so the last frame may be older than the silence limit.
        _lastHeard = _lastPing = DateTime.UtcNow;
        try { _host.Ready(this, true); }
        finally { _hostReady.TrySetResult(); }
    }

    // ---- Sending

    /// <summary>False when the message was not sent: the link isn't up, or the frame would exceed the peer's limit.</summary>
    public Task<bool> SendAsync(object message) => SendJsonAsync(Json.Bytes(message));

    internal Task<bool> SendJsonAsync(byte[] json)
    {
        if (!Fits(json.Length + 1)) return Task.FromResult(false);
        var payload = new byte[json.Length + 1];
        payload[0] = 0x01;
        json.CopyTo(payload, 1);
        return SendEncryptedAsync(payload);
    }

    /// <summary>Whether a plaintext of this size, once sealed, fits the frame limit the other side applies now.</summary>
    internal bool Fits(int plaintextLength) =>
        plaintextLength + 16 <= (Phase == ConnectionPhase.Ready ? MaxFrame : MaxHandshakeFrame);

    public Task SendFileDataAsync(Guid transfer, ReadOnlySpan<byte> data)
    {
        var payload = new byte[1 + 16 + data.Length];
        payload[0] = 0x02;
        transfer.TryWriteBytes(payload.AsSpan(1, 16), bigEndian: true, out _);   // RFC 4122 byte order, same as Swift's uuid tuple
        data.CopyTo(payload.AsSpan(17));
        return SendEncryptedAsync(payload);
    }

    private async Task<bool> SendEncryptedAsync(byte[] payload)
    {
        if (Phase == ConnectionPhase.Closed || _cipher == null) return false;
        await _sendLock.WaitAsync();
        try
        {
            // Seal inside the lock so the nonce counter matches the order frames hit the wire.
            var sealedFrame = _cipher.Seal(payload);
            await WriteFrameUnlockedAsync(sealedFrame);
            return true;
        }
        catch (Exception e) { Close($"Send failed: {e.Message}"); return false; }
        finally { _sendLock.Release(); }
    }

    private async Task SendHelloAsync()
    {
        _sentHello = true;
        await WritePlainAsync(_myHello);
    }

    private async Task WritePlainAsync(byte[] frame)
    {
        await _sendLock.WaitAsync();
        try { await WriteFrameUnlockedAsync(frame); }
        finally { _sendLock.Release(); }
    }

    private async Task WriteFrameUnlockedAsync(byte[] body)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)body.Length);
        await _stream!.WriteAsync(header);
        await _stream.WriteAsync(body);
    }

    // ---- Receiving

    private async Task<byte[]?> ReadFrameAsync(CancellationToken ct)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(header, ct)) return null;
        var length = BinaryPrimitives.ReadUInt32BigEndian(header);
        // Once we've sent pair-ok the peer may become ready and send large frames before our own phase flips.
        var max = Phase == ConnectionPhase.Ready || _localPairOk ? MaxFrame : MaxHandshakeFrame;
        if (length == 0 || length > max) throw new IOException("Invalid frame");
        var body = new byte[length];
        if (!await ReadExactAsync(body, ct)) return null;
        return body;
    }

    private async Task<bool> ReadExactAsync(byte[] buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await _stream!.ReadAsync(buffer.AsMemory(read), ct);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    private async Task HandleAsync(byte[] frame)
    {
        if (_cipher == null)
        {
            await HandlePlainAsync(frame);
            return;
        }
        byte[] plain;
        try { plain = _cipher.Open(frame); }
        catch
        {
            Close("Couldn't decrypt data from the other device");
            return;
        }
        if (plain.Length == 0) return;
        switch (plain[0])
        {
            case 0x01:
                JsonElement root;
                using (var doc = JsonDocument.Parse(plain.AsMemory(1))) root = doc.RootElement.Clone();
                if (root.Str("t") is not { } t) break;
                if (Phase == ConnectionPhase.Ready) await _hostReady.Task;
                HandleMessage(t, root);
                break;
            case 0x02:
                if (Phase != ConnectionPhase.Ready || plain.Length < 17) return;
                await _hostReady.Task;
                var id = new Guid(plain.AsSpan(1, 16), bigEndian: true);
                _host.FileData(this, id, plain.AsMemory(17));
                break;
        }
    }

    private async Task HandlePlainAsync(byte[] frame)
    {
        const string incompatible = "The other device isn't running a compatible version";
        JsonElement m;
        try
        {
            using var doc = JsonDocument.Parse(frame);
            m = doc.RootElement.Clone();
        }
        catch (JsonException) { Close(incompatible); return; }
        if (m.ValueKind != JsonValueKind.Object || m.Num("v") != 2) { Close(incompatible); return; }

        if (m.Str("t") == "commit")
        {
            // Only a responder's very first frame may be a commit.
            if (Role != ConnectionRole.Responder || _commitHash != null || _sentHello
                || m.Str("h") is not { } h || !TryBase64(h, out var hash) || hash.Length != 32)
            {
                Close(incompatible);
                return;
            }
            _commitHash = hash;
            await SendHelloAsync();
            return;
        }

        var hello = ParseHello(m);
        if (hello == null) { Close(incompatible); return; }
        if (Role == ConnectionRole.Responder)
        {
            if (_commitHash != null)
            {
                // Checked before any key or code exists, so the initiator can't swap hellos after seeing ours.
                if (!hello.WantsPairing || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(frame), _commitHash))
                {
                    Close("Pairing request didn't match its commitment");
                    return;
                }
            }
            else if (hello.WantsPairing)
            {
                Close("Pairing request without a commitment");
                return;
            }
            if (!_sentHello) await SendHelloAsync();
        }
        else
        {
            // The responder's hello never asks to pair; an initiator decides that itself.
            hello = hello with { WantsPairing = false };
            if (!_sentHello) await SendHelloAsync();
        }
        if (Phase == ConnectionPhase.Closed) return;
        Establish(hello, frame);
    }

    private PeerHello? ParseHello(JsonElement m)
    {
        if (m.Str("t") == "hello" && m.Str("id") is { } id && id != _identity.Id
            && m.Str("key") is { } key && m.Str("eph") is { } eph
            && LinkCrypto.ImportX963(key) is { } idKey && LinkCrypto.ImportX963(eph) is { } ephKey)
        {
            var name = m.Str("name") ?? "Device";
            return new PeerHello(id, name.Length > 64 ? name[..64] : name, m.Str("os") ?? "unknown", key, idKey, ephKey, m.Bool("pair") ?? false);
        }
        return null;
    }

    private static bool TryBase64(string s, out byte[] bytes)
    {
        try { bytes = Convert.FromBase64String(s); return true; }
        catch (FormatException) { bytes = []; return false; }
    }

    private void Establish(PeerHello hello, byte[] frame)
    {
        Peer = hello;
        var transcript = Role == ConnectionRole.Initiator ? LinkCrypto.Transcript(_myHello, frame) : LinkCrypto.Transcript(frame, _myHello);
        var (i2r, r2i) = LinkCrypto.SessionKeys(_ephemeral, _identity.Key, hello.EphemeralKey, hello.IdentityKey, transcript);
        _cipher = Role == ConnectionRole.Initiator ? new FrameCipher(i2r, r2i) : new FrameCipher(r2i, i2r);

        _trust = _host.Trust(this, hello);
        switch (_trust)
        {
            case LinkTrust.Reject:
                Close($"Not paired with {hello.Name}");
                break;
            case LinkTrust.Trusted:
                _ = SendAsync(new { t = "ready" });
                if (_remoteReady) BecomeReady();
                break;
            case LinkTrust.Pair:
                PairingCodeValue = LinkCrypto.PairingCode(transcript);
                _pairingDeadline = DateTime.UtcNow + PairingLimit;
                lock (_stateLock)
                {
                    if (Phase == ConnectionPhase.Closed) return;
                    Phase = ConnectionPhase.Pairing;
                }
                _host.PairingCode(this, PairingCodeValue);
                break;
        }
    }

    private void BecomeReady()
    {
        lock (_stateLock)
        {
            if (Phase != ConnectionPhase.Handshaking) return;
            Phase = ConnectionPhase.Ready;
            EverReady = true;
        }
        _lastHeard = _lastPing = DateTime.UtcNow;
        try { _host.Ready(this, false); }
        finally { _hostReady.TrySetResult(); }
    }

    private void HandleMessage(string t, JsonElement m)
    {
        switch (t)
        {
            case "ready":
                _remoteReady = true;
                if (_trust == LinkTrust.Trusted) BecomeReady();
                break;
            case "pair-ok":
                _remotePairOk = true;
                FinishPairingIfReady();
                break;
            case "pair-no":
                Close($"{Peer?.Name ?? "The other device"} declined pairing");
                break;
            case "ping":
                if (Phase == ConnectionPhase.Ready) _ = SendAsync(new { t = "pong" });
                break;
            case "pong":
                break;
            default:
                if (Phase == ConnectionPhase.Ready) _host.Message(this, m);
                break;
        }
    }

    private void TickKeepAlive()
    {
        // A timer callback that throws ends the process.
        try
        {
            var now = DateTime.UtcNow;
            switch (Phase)
            {
                case ConnectionPhase.Connecting or ConnectionPhase.Handshaking:
                    if (now - _startedAt > HandshakeLimit) Close("Handshake timed out");
                    break;
                case ConnectionPhase.Pairing:
                    // Absolute: frames don't extend it, and nobody pings while pairing.
                    if (now > _pairingDeadline) Close("Pairing timed out");
                    break;
                case ConnectionPhase.Ready:
                    if (now - _lastHeard > SilenceLimit) Close("Connection timed out");
                    else if (now - _lastPing >= PingEvery)
                    {
                        _lastPing = now;
                        _ = SendAsync(new { t = "ping" });
                    }
                    break;
            }
        }
        catch { }
    }
}
