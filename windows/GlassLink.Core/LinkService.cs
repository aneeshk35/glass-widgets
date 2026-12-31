using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GlassLink;

/// <summary>
/// Finds other computers running Glass Widgets, pairs with them, keeps paired ones connected, and moves
/// clipboard items, files and status between them. Mirrors the Mac's LinkService. All state is guarded by
/// one lock; <see cref="Changed"/> fires on a background thread, so UI code must marshal to its own thread.
/// </summary>
public sealed class LinkService : ILinkConnectionHost, IDisposable
{
    public event Action? Changed;
    public event Action? PairingRequested;
    public event Action<ClipItem>? ClipReceived;

    public DeviceIdentity Identity { get; }
    public LinkOptions Options { get; }

    private readonly object _gate = new();
    private readonly List<PairedDevice> _devices = [];
    private readonly Dictionary<string, NearbyDevice> _nearby = [];
    private readonly Dictionary<string, PeerStatus> _statuses = [];
    private readonly List<ClipItem> _clips = [];
    private readonly List<Transfer> _transfers = [];
    private readonly Dictionary<string, LinkConnection> _active = [];
    private readonly Dictionary<string, LinkConnection> _dialing = [];
    private readonly Dictionary<string, (DateTime At, double Delay)> _nextDial = [];
    private readonly Dictionary<string, int> _dialAttempt = [];
    private readonly HashSet<LinkConnection> _handshaking = [];
    private readonly Dictionary<string, (DateTime Until, double Delay)> _pairBackoff = [];
    private DateTime _lastPairingPopup = DateTime.MinValue;
    private DateTime _lastNearbyNotify = DateTime.MinValue;
    private bool _nearbyPending;
    private Timer? _nearbyTimer;
    private readonly Queue<Outgoing> _outgoing = new();
    private readonly Dictionary<Guid, Incoming> _incoming = [];
    private LinkConnection? _pairingConnection;
    private PairingState _pairing = PairingState.Idle;
    private Outgoing? _sending;
    private TcpListener? _listener;
    private Beacon? _beacon;
    private readonly List<Timer> _timers = [];
    private readonly string _storePath;
    private readonly CancellationTokenSource _cts = new();

    private const int MaxNearby = 32;
    private const int MaxNearbyPerHost = 2;
    private const int MaxHandshaking = 16;
    private const int MaxClipText = 4 * 1024 * 1024;
    private const int MaxClipImage = 8 * 1024 * 1024;

    private sealed class Outgoing
    {
        public required Guid Id; public required string File; public required string Name; public required long Size;
        public required string DeviceId; public string? Cleanup; public TaskCompletionSource<bool>? Done;
        // The connection the transfer started on. It fails with that connection, even after a newer one replaces it.
        public LinkConnection? Conn;
        public readonly CancellationTokenSource Cancel = new();
        public bool Finished;
    }

    private sealed class Incoming
    {
        public required Guid Id; public required string DeviceId; public required string Name; public required long Size;
        public required string Temp; public required FileStream Stream; public long Received;
        public required LinkConnection Conn;
        public IncrementalHash Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    }

    public LinkService(LinkOptions options)
    {
        Options = options;
        Identity = DeviceIdentity.LoadOrCreate(options.DataDirectory, options.DeviceName, options.KeyProtector);
        _storePath = Path.Combine(options.DataDirectory, "paired-devices.json");
        LoadDevices();
    }

    public bool Listening { get; private set; }

    // ---- Snapshots for the UI

    public IReadOnlyList<PairedDevice> Devices { get { lock (_gate) return [.. _devices]; } }
    public IReadOnlyList<NearbyDevice> Nearby { get { lock (_gate) return [.. _nearby.Values.Where(n => !_devices.Any(d => d.Id == n.Id))]; } }
    public bool IsOnline(string id) { lock (_gate) return _active.ContainsKey(id); }
    public bool AnyOnline { get { lock (_gate) return _active.Count > 0; } }
    public PeerStatus? StatusOf(string id) { lock (_gate) return _statuses.GetValueOrDefault(id); }
    public IReadOnlyList<ClipItem> Clips { get { lock (_gate) return [.. _clips]; } }
    public IReadOnlyList<Transfer> Transfers { get { lock (_gate) return [.. _transfers]; } }
    public PairingState Pairing { get { lock (_gate) return _pairing; } }

    // ---- Lifecycle

    public void Start()
    {
        try
        {
            _listener = new TcpListener(IPAddress.Any, Options.LinkPort);
            _listener.Start();
            Listening = true;
            _ = Task.Run(AcceptLoop);
        }
        catch (Exception e) { Log($"couldn't listen on {Options.LinkPort}: {e.Message}"); }

        _beacon = new Beacon(Options.BeaconPort, Options.Log);
        _beacon.Seen += OnBeacon;
        var beacon = _beacon;
        _nearbyTimer = new Timer(_ => Safe(FlushNearby), null, Timeout.Infinite, Timeout.Infinite);
        _timers.Add(_nearbyTimer);
        _timers.Add(new Timer(_ => Safe(() => beacon.Announce(Identity.Id, Identity.Name, Options.Os, Options.LinkPort)), null, 0, 5000));
        _timers.Add(new Timer(_ => Safe(BroadcastStatus), null, 3000, 3000));
        _timers.Add(new Timer(_ => Safe(MaintainConnections), null, 1000, 2000));
    }

    /// <summary>Timer callbacks run on the thread pool, where an unhandled exception ends the process.</summary>
    private void Safe(Action action)
    {
        try { action(); }
        catch (Exception e)
        {
            try { Log($"background task failed: {e.Message}"); } catch { }
        }
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested && _listener != null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                bool full;
                lock (_gate) full = _handshaking.Count >= MaxHandshaking;
                if (full)
                {
                    client.Dispose();
                    continue;
                }
                var conn = new LinkConnection(this, Identity, Options.Os, client);
                lock (_gate) _handshaking.Add(conn);
                conn.Start();
            }
            catch (OperationCanceledException) { break; }
            catch (Exception e) { Log($"accept failed: {e.Message}"); }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        foreach (var t in _timers) t.Dispose();
        _beacon?.Dispose();
        _listener?.Stop();
        List<LinkConnection> all;
        lock (_gate)
        {
            all = [.. _active.Values, .. _dialing.Values, .. _handshaking];
            if (_pairingConnection != null) all.Add(_pairingConnection);
        }
        foreach (var c in all.Distinct()) c.Close("Quitting");
    }

    // ---- Pairing

    public void Pair(NearbyDevice device) => StartPairing(device.Host, device.Port, device.Name);

    /// <summary>Accepts "192.168.1.20", "my-mac.local" or "host:port".</summary>
    public void Pair(string address)
    {
        var a = address.Trim();
        if (a.Length == 0) return;
        var host = a;
        var port = 47812;
        var colon = a.LastIndexOf(':');
        if (colon > 0 && a.Count(c => c == ':') == 1 && int.TryParse(a[(colon + 1)..], out var p) && p is > 0 and < 65536)
        {
            host = a[..colon];
            port = p;
        }
        StartPairing(host, port, host);
    }

    private void StartPairing(string host, int port, string label)
    {
        LinkConnection conn;
        LinkConnection? cancel = null;
        lock (_gate)
        {
            if (_pairingConnection is { } current)
            {
                // An incoming request the user hasn't confirmed gives way to the user's own Pair click,
                // so an unpaired device can't hold the only pairing slot.
                if (current.Role != LinkConnection.ConnectionRole.Responder || current.LocallyConfirmed) return;
                cancel = current;
            }
            conn = new LinkConnection(this, Identity, Options.Os, host, port, wantsPairing: true);
            _pairingConnection = conn;
            _handshaking.Add(conn);
            _pairing = new PairingState(PairingPhase.Connecting, label);
        }
        if (cancel != null) _ = cancel.DeclinePairingAsync();
        Notify();
        conn.Start();
    }

    public void ConfirmPairing()
    {
        LinkConnection? conn;
        lock (_gate)
        {
            conn = _pairingConnection;
            if (conn == null || _pairing.Phase != PairingPhase.Confirm) return;
            _pairing = _pairing with { Phase = PairingPhase.Waiting };
        }
        Notify();
        conn.ConfirmPairing();
    }

    public void CancelPairing()
    {
        LinkConnection? conn;
        lock (_gate)
        {
            conn = _pairingConnection;
            _pairingConnection = null;
            _pairing = PairingState.Idle;
        }
        if (conn != null) _ = conn.DeclinePairingAsync();
        Notify();
    }

    public void DismissPairingResult()
    {
        lock (_gate)
        {
            if (_pairing.Phase is PairingPhase.Done or PairingPhase.Failed) _pairing = PairingState.Idle;
        }
        Notify();
    }

    public void Unpair(string deviceId)
    {
        LinkConnection? conn;
        lock (_gate)
        {
            _active.TryGetValue(deviceId, out conn);
            _devices.RemoveAll(d => d.Id == deviceId);
            _statuses.Remove(deviceId);
            _nextDial.Remove(deviceId);
            _dialAttempt.Remove(deviceId);
            SaveDevices();
        }
        if (conn != null) _ = conn.SendAsync(new { t = "unpair" }).ContinueWith(_ => conn.Close("Unpaired"));
        Notify();
    }

    // ---- Clipboard

    public enum ClipResult { Sent, NoDevice, TooLarge, Empty }

    public ClipResult SendClip(string? text, byte[]? png)
    {
        List<LinkConnection> targets;
        string names;
        lock (_gate)
        {
            if (_active.Count == 0) return ClipResult.NoDevice;
            targets = [.. _active.Values];
            names = string.Join(", ", _active.Keys.Select(id => _devices.FirstOrDefault(d => d.Id == id)?.Name).Where(n => n != null));
        }
        if (png == null && string.IsNullOrEmpty(text)) return ClipResult.Empty;
        if (png != null && png.Length > MaxClipImage) return ClipResult.TooLarge;
        // The limit is in UTF-8 bytes, as on the Mac; UTF-16 length undercounts non-ASCII text.
        if (png == null && Encoding.UTF8.GetByteCount(text!) > MaxClipText) return ClipResult.TooLarge;
        var id = Guid.NewGuid().ToString().ToLowerInvariant();
        object msg = png != null
            ? new { t = "clip", id, kind = "image", png = Convert.ToBase64String(png) }
            : new { t = "clip", id, kind = "text", text };
        // Check the real frame, so a clip the other side would reject (and drop the link over) is never sent.
        var json = Json.Bytes(msg);
        if (json.Length + 1 + 16 > LinkConnection.MaxFrame) return ClipResult.TooLarge;
        foreach (var c in targets) _ = c.SendJsonAsync(json);
        AddClip(new ClipItem(id, false, names, text, png, DateTime.UtcNow));
        return ClipResult.Sent;
    }

    private void AddClip(ClipItem item)
    {
        lock (_gate)
        {
            _clips.Insert(0, item);
            if (_clips.Count > 12) _clips.RemoveRange(12, _clips.Count - 12);
        }
        Notify();
    }

    // ---- Files

    /// <summary>Queues files (folders are zipped first) for a paired device. The returned task completes when all are done.</summary>
    public Task SendFiles(IEnumerable<string> paths, string deviceId)
    {
        string deviceName;
        lock (_gate) deviceName = _devices.FirstOrDefault(d => d.Id == deviceId)?.Name ?? "device";
        var tasks = new List<Task>();
        foreach (var path in paths)
        {
            var transfer = new Transfer { Id = Guid.NewGuid(), Name = Path.GetFileName(path.TrimEnd('\\', '/')), Device = deviceName, State = TransferState.Waiting };
            lock (_gate) { _transfers.Insert(0, transfer); TrimTransfers(); }
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            tasks.Add(done.Task);
            _ = Task.Run(() =>
            {
                string file = path, name = transfer.Name;
                string? cleanup = null;
                try
                {
                    if (Directory.Exists(path))
                    {
                        cleanup = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}-{transfer.Name}.zip");
                        ZipFile.CreateFromDirectory(path, cleanup, CompressionLevel.Fastest, includeBaseDirectory: true);
                        file = cleanup;
                        name = transfer.Name + ".zip";
                    }
                    var size = new FileInfo(file).Length;
                    lock (_gate)
                    {
                        transfer.Name = name;
                        transfer.Size = size;
                        _outgoing.Enqueue(new Outgoing { Id = transfer.Id, File = file, Name = name, Size = size, DeviceId = deviceId, Cleanup = cleanup, Done = done });
                    }
                    Notify();
                    PumpOutgoing();
                }
                catch (Exception e)
                {
                    Fail(transfer.Id, $"Couldn't read the file: {e.Message}");
                    done.TrySetResult(false);
                }
            });
        }
        Notify();
        return Task.WhenAll(tasks);
    }

    private void PumpOutgoing()
    {
        Outgoing job;
        LinkConnection? conn;
        lock (_gate)
        {
            if (_sending != null || _outgoing.Count == 0) return;
            job = _outgoing.Dequeue();
            _sending = job;
            _active.TryGetValue(job.DeviceId, out conn);
            job.Conn = conn;
        }
        _ = Task.Run(() => SendJob(job, conn));
    }

    private async Task SendJob(Outgoing job, LinkConnection? conn)
    {
        var cancel = job.Cancel.Token;
        try
        {
            if (conn == null)
            {
                FinishSending(job, false, "Device is offline");
                return;
            }
            Update(job.Id, t => t.State = TransferState.Active);
            if (!await conn.SendAsync(new { t = "file-offer", xfer = job.Id.ToString(), name = job.Name, size = job.Size }))
                throw new IOException("Connection lost");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var stream = File.OpenRead(job.File);
            var buffer = new byte[LinkConnection.ChunkSize];
            long sent = 0;
            int n;
            while ((n = await stream.ReadAsync(buffer, cancel)) > 0)
            {
                // An early file-done (rejected) or a closed connection finishes the job; stop streaming it.
                if (cancel.IsCancellationRequested) return;
                if (conn.Phase != LinkConnection.ConnectionPhase.Ready) throw new IOException("Connection lost");
                hash.AppendData(buffer, 0, n);
                await conn.SendFileDataAsync(job.Id, buffer.AsSpan(0, n));
                var before = sent;
                sent += n;
                if (Percent(before, job.Size) != Percent(sent, job.Size)) { var s = sent; Update(job.Id, t => t.Done = s); }
            }
            if (cancel.IsCancellationRequested) return;
            await conn.SendAsync(new { t = "file-end", xfer = job.Id.ToString(), sha256 = LinkCrypto.HexSha256(hash) });
            // Completes when the receiver answers with file-done.
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception e)
        {
            FinishSending(job, false, e.Message);
        }
        finally
        {
            // Here rather than in FinishSending: the stream is disposed by now, and Windows can't delete an open file.
            if (job.Cleanup != null) try { File.Delete(job.Cleanup); } catch { }
        }
    }

    private void FinishSending(Outgoing job, bool ok, string? error)
    {
        lock (_gate)
        {
            if (job.Finished) return;
            job.Finished = true;
            if (_sending == job) _sending = null;
        }
        try { job.Cancel.Cancel(); } catch { }
        if (ok) Update(job.Id, t => { t.Done = job.Size; t.State = TransferState.Done; });
        else Fail(job.Id, error ?? "Failed");
        job.Done?.TrySetResult(ok);
        PumpOutgoing();
    }

    private static long Percent(long done, long size) => size > 0 ? done * 100 / size : 0;

    private void Update(Guid id, Action<Transfer> change)
    {
        lock (_gate)
        {
            var t = _transfers.FirstOrDefault(x => x.Id == id);
            if (t == null) return;
            change(t);
        }
        Notify();
    }

    private void Fail(Guid id, string reason) => Update(id, t => { t.State = TransferState.Failed; t.Error = reason; });

    private void TrimTransfers()
    {
        if (_transfers.Count > 20) _transfers.RemoveRange(20, _transfers.Count - 20);
    }

    public void ClearFinishedTransfers()
    {
        lock (_gate) _transfers.RemoveAll(t => t.State is TransferState.Done or TransferState.Failed);
        Notify();
    }

    // Windows opens the device instead of a file for these names, with or without an extension.
    private static readonly Regex ReservedName = new(@"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³])$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly HashSet<char> InvalidNameChars = [.. Path.GetInvalidFileNameChars(), '\\', '/', ':', '*', '?', '"', '<', '>', '|'];

    internal static string SafeFileName(string raw)
    {
        var last = raw.Replace('\\', '/').Split('/').Last();
        var sb = new StringBuilder(last.Length);
        foreach (var ch in last)
        {
            // Bidi overrides and other invisible characters can disguise an extension ("invoice\u202Efdp.exe").
            if (char.GetUnicodeCategory(ch) is UnicodeCategory.Format or UnicodeCategory.Control) continue;
            sb.Append(InvalidNameChars.Contains(ch) ? '-' : ch);
        }
        var name = sb.ToString().Trim(' ', '.');
        if (name.Length == 0) name = "file";
        if (ReservedName.IsMatch(name.Split('.')[0].TrimEnd(' '))) name = "_" + name;
        return CutUtf8(name, 200);
    }

    /// <summary>Shortens a name to at most <paramref name="max"/> UTF-8 bytes on a character boundary, keeping a short extension.</summary>
    private static string CutUtf8(string name, int max)
    {
        if (Encoding.UTF8.GetByteCount(name) <= max) return name;
        var ext = Path.GetExtension(name);
        if (Encoding.UTF8.GetByteCount(ext) > 32) ext = "";
        var budget = max - Encoding.UTF8.GetByteCount(ext);
        var sb = new StringBuilder();
        var used = 0;
        foreach (var rune in name[..^ext.Length].EnumerateRunes())
        {
            if (used + rune.Utf8SequenceLength > budget) break;
            used += rune.Utf8SequenceLength;
            sb.Append(rune.ToString());
        }
        var stem = sb.ToString().TrimEnd(' ', '.');
        return (stem.Length == 0 ? "file" : stem) + ext;
    }

    private static string UniquePath(string dir, string name)
    {
        var path = Path.Combine(dir, name);
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        // A folder with the same name blocks the move just like a file does.
        for (var i = 2; File.Exists(path) || Directory.Exists(path); i++) path = Path.Combine(dir, $"{stem} {i}{ext}");
        return path;
    }

    /// <summary>Marks a received file as coming from another computer, so SmartScreen and Office treat it like a download.</summary>
    private static void MarkFromNetwork(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        // FAT and exFAT volumes have no alternate data streams; the file is still saved.
        try { File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); } catch { }
    }

    private void BeginIncoming(JsonElement m, string deviceId, LinkConnection conn)
    {
        if (m.Str("xfer") is not { } xs || !Guid.TryParse(xs, out var id) || m.Num("size") is not { } size || size < 0) return;
        var name = SafeFileName(m.Str("name") ?? "file");
        var dir = Options.ReceivedFilesDirectory;
        var temp = Path.Combine(dir, $".{id}.part");
        try
        {
            Directory.CreateDirectory(dir);
            var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None);
            string deviceName;
            lock (_gate)
            {
                _incoming[id] = new Incoming { Id = id, DeviceId = deviceId, Name = name, Size = (long)size, Temp = temp, Stream = stream, Conn = conn };
                deviceName = _devices.FirstOrDefault(d => d.Id == deviceId)?.Name ?? "device";
                _transfers.Insert(0, new Transfer { Id = id, Name = name, Size = (long)size, Incoming = true, Device = deviceName, State = TransferState.Active });
                TrimTransfers();
            }
            Notify();
        }
        catch
        {
            _ = conn.SendAsync(new { t = "file-done", xfer = xs, ok = false, error = "Couldn't save to Downloads" });
        }
    }

    private void ReceiveData(Guid id, ReadOnlyMemory<byte> data, LinkConnection conn)
    {
        Incoming? job;
        lock (_gate) _incoming.TryGetValue(id, out job);
        if (job == null || job.Conn != conn) return;
        var before = job.Received;
        job.Received += data.Length;
        if (job.Received > job.Size) { AbortIncoming(id, "Received more data than expected", conn); return; }
        try { job.Stream.Write(data.Span); }
        catch { AbortIncoming(id, "Couldn't write the file (disk full?)", conn); return; }
        job.Hash.AppendData(data.Span);
        if (Percent(before, job.Size) != Percent(job.Received, job.Size)) { var r = job.Received; Update(id, t => t.Done = r); }
    }

    private void FinishIncoming(JsonElement m, LinkConnection conn)
    {
        if (m.Str("xfer") is not { } xs || !Guid.TryParse(xs, out var id)) return;
        Incoming? job;
        lock (_gate)
        {
            if (!_incoming.TryGetValue(id, out job) || job.Conn != conn) return;
            _incoming.Remove(id);
        }
        job.Stream.Dispose();
        var hex = LinkCrypto.HexSha256(job.Hash);
        if (job.Received != job.Size || !string.Equals(hex, m.Str("sha256"), StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(job.Temp); } catch { }
            Fail(id, "File arrived damaged");
            _ = conn.SendAsync(new { t = "file-done", xfer = xs, ok = false, error = "Checksum mismatch" });
            return;
        }
        try
        {
            var final = UniquePath(Options.ReceivedFilesDirectory, job.Name);
            File.Move(job.Temp, final);
            MarkFromNetwork(final);
            Update(id, t => { t.Done = job.Size; t.State = TransferState.Done; t.SavedPath = final; });
            Log($"file received: {Path.GetFileName(final)} {job.Size} bytes, sha256 ok");
            _ = conn.SendAsync(new { t = "file-done", xfer = xs, ok = true });
        }
        catch
        {
            try { File.Delete(job.Temp); } catch { }
            Fail(id, "Couldn't save the file");
            _ = conn.SendAsync(new { t = "file-done", xfer = xs, ok = false, error = "Couldn't save" });
        }
    }

    private void AbortIncoming(Guid id, string reason, LinkConnection? conn)
    {
        Incoming? job;
        lock (_gate) _incoming.Remove(id, out job);
        if (job == null) return;
        job.Stream.Dispose();
        try { File.Delete(job.Temp); } catch { }
        Fail(id, reason);
        if (conn != null) _ = conn.SendAsync(new { t = "file-done", xfer = id.ToString(), ok = false, error = reason });
    }

    // ---- Discovery and upkeep

    private void OnBeacon(NearbyDevice device)
    {
        if (device.Id == Identity.Id) return;
        bool changed;
        lock (_gate)
        {
            changed = ExpireNearby(device.Seen);
            if (_nearby.TryGetValue(device.Id, out var old))
            {
                // The first source keeps the entry until it expires, so spoofed beacons can't redirect a Pair click.
                if (old.Host == device.Host)
                {
                    changed |= old.Name != device.Name || old.Port != device.Port || old.Os != device.Os;
                    _nearby[device.Id] = device;
                }
            }
            // Bounded, so a flood of random ids can't grow the list (and the UI) without limit.
            else if (_nearby.Count < MaxNearby && _nearby.Values.Count(n => n.Host == device.Host) < MaxNearbyPerHost)
            {
                _nearby[device.Id] = device;
                changed = true;
            }
            // Beacons are unauthenticated hints: they never touch a paired record. Only Ready does.
        }
        if (changed) NotifyNearby();
    }

    private bool ExpireNearby(DateTime now)
    {
        var stale = _nearby.Where(kv => now - kv.Value.Seen > TimeSpan.FromSeconds(20)).Select(kv => kv.Key).ToList();
        foreach (var id in stale) _nearby.Remove(id);
        return stale.Count > 0;
    }

    /// <summary>Nearby changes reach the UI at most about once a second; the rest are folded into a later Notify.</summary>
    private void NotifyNearby()
    {
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            var wait = _lastNearbyNotify + TimeSpan.FromSeconds(1) - now;
            if (wait > TimeSpan.Zero)
            {
                if (!_nearbyPending)
                {
                    _nearbyPending = true;
                    try { _nearbyTimer?.Change(wait, Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { }
                }
                return;
            }
            _lastNearbyNotify = now;
        }
        Notify();
    }

    private void FlushNearby()
    {
        lock (_gate)
        {
            _nearbyPending = false;
            _lastNearbyNotify = DateTime.UtcNow;
        }
        Notify();
    }

    private void MaintainConnections()
    {
        var now = DateTime.UtcNow;
        var toStart = new List<LinkConnection>();
        bool expired;
        lock (_gate)
        {
            expired = ExpireNearby(now);
            foreach (var d in _devices)
            {
                if (_active.ContainsKey(d.Id) || _dialing.ContainsKey(d.Id)) continue;
                if (_nextDial.TryGetValue(d.Id, out var next) && next.At > now) continue;
                // The last authenticated address first, then whatever a beacon reports for this id (a hint, never stored).
                _nearby.TryGetValue(d.Id, out var seen);
                var addresses = new List<(string Host, int Port)>();
                if (d.Host != null) addresses.Add((d.Host, d.Port ?? (seen?.Host == d.Host ? seen.Port : 47812)));
                if (seen != null && !addresses.Contains((seen.Host, seen.Port))) addresses.Add((seen.Host, seen.Port));
                if (addresses.Count == 0) continue;
                var attempt = _dialAttempt.GetValueOrDefault(d.Id);
                _dialAttempt[d.Id] = attempt + 1;
                var (host, port) = addresses[attempt % addresses.Count];
                var conn = new LinkConnection(this, Identity, Options.Os, host, port, wantsPairing: false);
                _dialing[d.Id] = conn;
                _handshaking.Add(conn);
                var prevDelay = next.Delay > 0 ? next.Delay : 1;
                // Back off once every known address has had a try; until then the next one goes on the next tick.
                if ((attempt + 1) % addresses.Count == 0)
                {
                    var delay = Math.Min(prevDelay * 2, 60);
                    _nextDial[d.Id] = (now.AddSeconds(delay), delay);
                }
                else _nextDial[d.Id] = (now, prevDelay);
                toStart.Add(conn);
            }
        }
        foreach (var c in toStart) c.Start();
        if (expired) NotifyNearby();
    }

    private void BroadcastStatus()
    {
        List<LinkConnection> targets;
        lock (_gate) targets = [.. _active.Values];
        if (targets.Count == 0) return;
        var s = Options.Status.Sample();
        var msg = new Dictionary<string, object?>
        {
            ["t"] = "status", ["cpu"] = s.Cpu, ["mem_used"] = s.MemUsed, ["mem_total"] = s.MemTotal,
            ["battery"] = s.Battery, ["charging"] = s.Charging, ["fan"] = s.Fan, ["temp"] = s.Temp, ["gpu"] = s.Gpu,
            ["down"] = s.Down, ["up"] = s.Up,
        };
        foreach (var c in targets) _ = c.SendAsync(msg);
    }

    // ---- Persistence

    private static readonly JsonSerializerOptions StoreJson = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private void LoadDevices()
    {
        try
        {
            if (File.Exists(_storePath))
                _devices.AddRange(JsonSerializer.Deserialize<List<PairedDevice>>(File.ReadAllText(_storePath), StoreJson) ?? []);
        }
        catch (Exception e) { Log($"couldn't read paired devices: {e.Message}"); }
    }

    private void SaveDevices()
    {
        try
        {
            var tmp = _storePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_devices, StoreJson));
            File.Move(tmp, _storePath, overwrite: true);
        }
        catch (Exception e) { Log($"couldn't save paired devices: {e.Message}"); }
    }

    private void Notify() => Changed?.Invoke();
    private void Log(string message) => Options.Log?.Invoke(message);

    // ---- ILinkConnectionHost

    LinkTrust ILinkConnectionHost.Trust(LinkConnection c, PeerHello peer)
    {
        lock (_gate)
        {
            // A connection that already closed must not take the pairing slot after Closed has run.
            if (c.Phase == LinkConnection.ConnectionPhase.Closed) return LinkTrust.Reject;
            if (c.Role == LinkConnection.ConnectionRole.Initiator)
            {
                // An initiator pairs only when the user asked; a background reconnect never does.
                if (c.WantsPairing) return c == _pairingConnection ? LinkTrust.Pair : LinkTrust.Reject;
                return _devices.Any(d => d.Key == peer.KeyBase64) ? LinkTrust.Trusted : LinkTrust.Reject;
            }
            // LinkConnection only lets a responder see pair: true after a matching commit.
            if (peer.WantsPairing)
            {
                if (_pairingConnection != null) return LinkTrust.Reject;
                if (InPairingBackoff(c.RemoteHost))
                {
                    Log($"refused pairing from {c.RemoteHost}: too many recent attempts");
                    return LinkTrust.Reject;
                }
                _pairingConnection = c;
                return LinkTrust.Pair;
            }
            return _devices.Any(d => d.Key == peer.KeyBase64) ? LinkTrust.Trusted : LinkTrust.Reject;
        }
    }

    private bool InPairingBackoff(string? host) =>
        host != null && _pairBackoff.TryGetValue(host, out var b) && b.Until > DateTime.UtcNow;

    /// <summary>After an incoming pairing fails, refuse pair: true from that IP for 30 s, doubling up to 10 minutes.</summary>
    private void BackOffPairing(string host)
    {
        var now = DateTime.UtcNow;
        var delay = _pairBackoff.TryGetValue(host, out var b) && now - b.Until < TimeSpan.FromMinutes(10) ? Math.Min(b.Delay * 2, 600) : 30;
        _pairBackoff[host] = (now.AddSeconds(delay), delay);
    }

    void ILinkConnectionHost.PairingCode(LinkConnection c, string code)
    {
        if (c.Peer is not { } peer) return;
        Log($"pairing code {code} with {peer.Name}");
        var popUp = false;
        var current = true;
        lock (_gate)
        {
            _handshaking.Remove(c);
            if (c != _pairingConnection || c.Phase == LinkConnection.ConnectionPhase.Closed) current = false;
            else
            {
                _pairing = new PairingState(PairingPhase.Confirm, peer.Name, code, c.Role == LinkConnection.ConnectionRole.Responder);
                var now = DateTime.UtcNow;
                if (c.Role == LinkConnection.ConnectionRole.Responder && now - _lastPairingPopup >= TimeSpan.FromSeconds(30))
                {
                    popUp = true;
                    _lastPairingPopup = now;
                }
            }
        }
        if (!current)
        {
            c.Close("Pairing cancelled");
            return;
        }
        Notify();
        if (popUp) PairingRequested?.Invoke();
        if (Options.AutoAcceptPairing) ConfirmPairing();
    }

    void ILinkConnectionHost.Ready(LinkConnection c, bool newlyPaired)
    {
        if (c.Peer is not { } peer) return;
        var toClose = new List<(LinkConnection Conn, string Reason)>();
        lock (_gate)
        {
            _handshaking.Remove(c);
            foreach (var kv in _dialing.Where(kv => kv.Value == c).ToList()) _dialing.Remove(kv.Key);
            if (c.Phase == LinkConnection.ConnectionPhase.Closed) return;
            PairedDevice? record;
            if (newlyPaired)
            {
                if (c != _pairingConnection)
                {
                    toClose.Add((c, "Pairing cancelled"));
                    record = null;
                }
                else
                {
                    // A confirmed pairing replaces any record with this id (the other device was reset) or this key.
                    foreach (var old in _devices.Where(d => d.Id == peer.Id || d.Key == peer.KeyBase64).ToList())
                    {
                        _devices.Remove(old);
                        if (old.Id != peer.Id) ForgetDeviceState(old.Id, peer.Id, toClose);
                    }
                    record = new PairedDevice { Id = peer.Id, Name = peer.Name, Os = peer.Os, Key = peer.KeyBase64, PairedAt = DateTime.UtcNow };
                    _devices.Add(record);
                    _pairingConnection = null;
                    _pairing = new PairingState(PairingPhase.Done, peer.Name);
                }
            }
            else
            {
                // Trust is by key, so the record is found by key. The hello's id is a label, not proof.
                record = _devices.FirstOrDefault(d => d.Key == peer.KeyBase64);
                if (record != null && record.Id != peer.Id)
                {
                    if (_devices.Any(d => d.Id == peer.Id))
                    {
                        toClose.Add((c, $"{peer.Name} claims another paired device's id"));
                        record = null;
                    }
                    else MoveDeviceId(record, peer.Id);
                }
                else if (record == null) toClose.Add((c, $"Not paired with {peer.Name}"));
            }
            if (record != null)
            {
                record.Name = peer.Name;
                record.LastSeen = DateTime.UtcNow;
                if (c.RemoteHost is { } host && (host != "127.0.0.1" || record.Host == null)) record.Host = host;
                if (c.Role == LinkConnection.ConnectionRole.Initiator) record.Port = c.DialedPort;
                SaveDevices();
                _nextDial.Remove(record.Id);
                _dialAttempt.Remove(record.Id);

                // One connection per device: keep the one opened by the device with the smaller id.
                // A fresh pairing always wins, since the old connection belongs to the record it replaced.
                if (_active.TryGetValue(record.Id, out var existing) && existing != c)
                {
                    var preferMine = CompareUtf8(Identity.Id, record.Id) < 0;
                    var keepNew = newlyPaired || (c.Role == LinkConnection.ConnectionRole.Initiator) == preferMine;
                    if (keepNew)
                    {
                        _active[record.Id] = c;
                        c.DeviceId = record.Id;
                        toClose.Add((existing, "Replaced by a newer connection"));
                    }
                    else toClose.Add((c, "Already connected"));
                }
                else
                {
                    _active[record.Id] = c;
                    c.DeviceId = record.Id;
                }
            }
        }
        if (!toClose.Any(x => x.Conn == c)) Log($"ready with {peer.Name} ({peer.Os}) newlyPaired={newlyPaired} role={c.Role}");
        foreach (var (conn, reason) in toClose) conn.Close(reason);
        Notify();
        BroadcastStatus();
    }

    private static int CompareUtf8(string a, string b) =>
        Encoding.UTF8.GetBytes(a).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(b));

    /// <summary>The peer kept its key but has a new id (its settings were reset): carry its record and state over.</summary>
    private void MoveDeviceId(PairedDevice record, string newId)
    {
        var oldId = record.Id;
        Log($"device id changed for {record.Name}");
        record.Id = newId;
        if (_active.Remove(oldId, out var a)) { _active[newId] = a; a.DeviceId = newId; }
        if (_dialing.Remove(oldId, out var dial)) _dialing[newId] = dial;
        if (_nextDial.Remove(oldId, out var next)) _nextDial[newId] = next;
        if (_dialAttempt.Remove(oldId, out var attempt)) _dialAttempt[newId] = attempt;
        if (_statuses.Remove(oldId, out var status)) _statuses[newId] = status;
        RetargetTransfers(oldId, newId);
    }

    /// <summary>A record dropped by a fresh pairing with the same key: its connections go, queued files follow the new record.</summary>
    private void ForgetDeviceState(string oldId, string newId, List<(LinkConnection Conn, string Reason)> toClose)
    {
        if (_active.Remove(oldId, out var a)) toClose.Add((a, "Replaced by a newer connection"));
        if (_dialing.Remove(oldId, out var dial)) toClose.Add((dial, "Replaced by a newer connection"));
        _nextDial.Remove(oldId);
        _dialAttempt.Remove(oldId);
        _statuses.Remove(oldId);
        RetargetTransfers(oldId, newId);
    }

    private void RetargetTransfers(string oldId, string newId)
    {
        foreach (var job in _outgoing) if (job.DeviceId == oldId) job.DeviceId = newId;
        if (_sending?.DeviceId == oldId) _sending.DeviceId = newId;
        foreach (var job in _incoming.Values) if (job.DeviceId == oldId) job.DeviceId = newId;
    }

    void ILinkConnectionHost.Message(LinkConnection c, JsonElement m)
    {
        if (c.Peer is not { } peer) return;
        // Everything is keyed by the record this connection was matched to, never the id in its hello.
        string deviceId;
        lock (_gate)
        {
            if (c.DeviceId is not { } id || !_active.TryGetValue(id, out var a) || a != c) return;
            deviceId = id;
        }
        switch (m.Str("t"))
        {
            case "status":
                var status = new PeerStatus(m.Num("cpu") ?? 0, m.Num("mem_used") ?? 0, m.Num("mem_total") ?? 0, m.Num("battery"),
                    m.Bool("charging") ?? false, m.Num("fan"), m.Num("temp"), m.Num("gpu"), m.Num("down") ?? 0, m.Num("up") ?? 0, DateTime.UtcNow);
                bool first;
                lock (_gate) { first = !_statuses.ContainsKey(deviceId); _statuses[deviceId] = status; }
                if (first) Log($"first status from {peer.Name}: cpu={status.Cpu:0.00} fan={status.Fan?.ToString() ?? "-"}");
                Notify();
                break;
            case "clip":
                var id = m.Str("id") ?? Guid.NewGuid().ToString();
                ClipItem? item = null;
                if (m.Str("kind") == "image")
                {
                    try { if (m.Str("png") is { } b64) item = new ClipItem(id, true, peer.Name, null, Convert.FromBase64String(b64), DateTime.UtcNow); } catch { }
                }
                else if (m.Str("text") is { Length: > 0 } text)
                {
                    item = new ClipItem(id, true, peer.Name, text, null, DateTime.UtcNow);
                    Log($"clip from {peer.Name}: {text}");
                }
                if (item != null) { AddClip(item); ClipReceived?.Invoke(item); }
                break;
            case "file-offer":
                BeginIncoming(m, deviceId, c);
                break;
            case "file-end":
                FinishIncoming(m, c);
                break;
            case "file-done":
                Outgoing? job;
                lock (_gate) job = _sending;
                if (job == null || job.Conn != c || !string.Equals(m.Str("xfer"), job.Id.ToString(), StringComparison.OrdinalIgnoreCase)) return;
                var ok = m.Bool("ok") == true;
                if (ok) Log($"file delivered: {job.Name}");
                FinishSending(job, ok, m.Str("error") ?? "The other device couldn't save it");
                break;
            case "unpair":
                lock (_gate)
                {
                    _devices.RemoveAll(d => d.Id == deviceId);
                    _statuses.Remove(deviceId);
                    _nextDial.Remove(deviceId);
                    _dialAttempt.Remove(deviceId);
                    SaveDevices();
                }
                c.Close($"{peer.Name} removed this computer");
                Notify();
                break;
        }
    }

    void ILinkConnectionHost.FileData(LinkConnection c, Guid transfer, ReadOnlyMemory<byte> data) => ReceiveData(transfer, data, c);

    void ILinkConnectionHost.Closed(LinkConnection c, string? reason)
    {
        Log($"closed {c.Peer?.Name ?? "unknown"}: {reason ?? "-"}");
        Outgoing? failJob = null;
        List<Guid> abort;
        lock (_gate)
        {
            _handshaking.Remove(c);
            if (c == _pairingConnection)
            {
                _pairingConnection = null;
                if (_pairing.Phase != PairingPhase.Done) _pairing = new PairingState(PairingPhase.Failed, Message: reason ?? "Pairing failed");
            }
            // An incoming pairing that showed a code and didn't finish was declined, cancelled or timed out.
            if (c.Role == LinkConnection.ConnectionRole.Responder && c.PairingCodeValue != null && !c.EverReady && c.RemoteHost is { } ip)
                BackOffPairing(ip);
            foreach (var kv in _dialing.Where(kv => kv.Value == c).ToList()) _dialing.Remove(kv.Key);
            if (c.DeviceId is { } id && _active.TryGetValue(id, out var a) && a == c) _active.Remove(id);
            // Transfers belong to the connection, which may no longer be the active one if a newer one replaced it.
            abort = [.. _incoming.Values.Where(j => j.Conn == c).Select(j => j.Id)];
            if (_sending?.Conn == c) failJob = _sending;
        }
        foreach (var id in abort) AbortIncoming(id, "Connection lost", null);
        if (failJob != null) FinishSending(failJob, false, "Connection lost");
        Notify();
    }
}
