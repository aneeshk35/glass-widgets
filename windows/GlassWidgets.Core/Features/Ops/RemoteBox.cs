using System.Globalization;
using System.Text.RegularExpressions;

namespace GlassWidgets.Features.Ops;

/// <summary>What one server last said.</summary>
/// <param name="Busy">The person just asked for a check.</param>
public sealed record RemoteBox(RemoteReading? Reading = null, DateTime? At = null, RemoteTrouble? Trouble = null, int Failures = 0, DateTime NextTry = default, bool Busy = false)
{
    /// <summary>Whether the reading still counts as now. One from a server that only connects on a click soon doesn't.</summary>
    public bool Fresh(DateTime now) => Reading != null && (Trouble == null || (Trouble == RemoteTrouble.AsksFirst && At is { } at && (now - at).TotalSeconds < 90));

    /// <summary>What's wrong and how old the numbers are, in a few words. Null when all is well.</summary>
    public string? Note(DateTime now)
    {
        if (Trouble is not { } t) return null;
        if (At is not { } at) return t.Short();
        var age = DateText.Short(at, now);
        if (t == RemoteTrouble.AsksFirst) return age == "now" ? "checked just now" : $"checked {age} ago";
        return age == "now" ? t.Short() : $"{t.Short()}, {age} old";
    }
}

/// <summary>
/// GPU, memory, disk and load of up to four servers, read over the person's own SSH set-up.
///
/// Nothing connects until they pick a server. Then one fixed command that only reads runs once a minute while the
/// widget is on screen. BatchMode means SSH never asks for anything, so a server that needs a password, passphrase or
/// first-time check shows up as a state, not a prompt. Some key apps and sign-in commands ask by themselves, whatever
/// SSH says, so those servers only connect on a click.
/// </summary>
public sealed class RemoteBoxStore : WidgetStore
{
    public const int Most = 4;

    public RemoteBoxStore(bool sample) : base(sample, "remoteBox")
    {
        if (!sample) { Hosts = [.. Load<List<string>>("hosts", []).Where(RemoteSsh.IsValid).Distinct().Take(Most)]; return; }
        Hosts = ["gpu-box"];
        static RemoteGpu Gpu(double load, double used) => new("NVIDIA GeForce RTX 4090", load, used, 24_564, 67);
        Boxes = new Dictionary<string, RemoteBox>
        {
            ["gpu-box"] = new(new RemoteReading
            {
                Gpus = [Gpu(0.92, 21_300), Gpu(0.71, 17_050)], Load = 6.4, Cores = 32, MemoryUsed = 48_300_000_000, MemoryTotal = 134_800_000_000,
                DiskUsed = 1_420_000_000_000, DiskTotal = 1_967_000_000_000,
            }, DateTime.UtcNow),
        };
    }

    // Both are replaced, never changed, so Refresh can read them from its own thread.
    public IReadOnlyList<string> Hosts { get; private set; } = [];
    public IReadOnlyDictionary<string, RemoteBox> Boxes { get; private set; } = new Dictionary<string, RemoteBox>();
    /// <summary>The server shown in full when there are several.</summary>
    public string? Open { get; private set; }
    /// <summary>The names in the SSH config. Null until it was read.</summary>
    public IReadOnlyList<string>? Known { get; private set; }

    private readonly Lock _gate = new();
    /// <summary>Servers the person just asked for, who may be asked something in return.</summary>
    private readonly HashSet<string> _clicked = [];

    /// <summary>Windows' SSH can't keep one sign-in open between checks, so every check is a new one, and half as often as on the Mac.</summary>
    private const double Pace = 60;
    public override TimeSpan Interval => TimeSpan.FromSeconds(Pace);

    public RemoteBox BoxOf(string host) => Boxes.GetValueOrDefault(host) ?? new();

    public override async Task Refresh()
    {
        HashSet<string> clicked;
        lock (_gate) { clicked = [.. _clicked]; _clicked.Clear(); }
        var now = DateTime.UtcNow;
        await Task.WhenAll(Hosts.Where(h => IsDue(BoxOf(h), clicked.Contains(h), now)).Select(async host =>
        {
            RemoteAnswer answer;
            try { answer = await RemoteSsh.Read(host, clicked.Contains(host)); }
            catch (Exception e) { Log.Error("RemoteBox", e); answer = new(null, RemoteTrouble.Unreachable); }
            Publish(() => Apply(host, answer, DateTime.UtcNow));
        }));
    }

    /// <summary>A click always counts: a check that was still under way may have put off the next one since. A little early
    /// is fine, as the timer isn't exact.</summary>
    internal static bool IsDue(RemoteBox box, bool clicked, DateTime now) => clicked || box.NextTry <= now.AddSeconds(4);

    internal void Apply(string host, RemoteAnswer answer, DateTime now)
    {
        if (!Hosts.Contains(host)) return;
        Put(host, After(BoxOf(host), answer, now));
    }

    internal static RemoteBox After(RemoteBox old, RemoteAnswer answer, DateTime now)
    {
        // A server that may ask the person something was read because they clicked, and waits for the next click.
        if (answer.Reading != null) return new(answer.Reading, now, answer.Trouble, NextTry: answer.Trouble == null ? default : DateTime.MaxValue);
        var trouble = answer.Trouble ?? RemoteTrouble.Unreachable;
        var failures = old.Failures + 1;
        // A server that refuses a key would refuse it again, and many ban an address that keeps trying.
        return old with
        {
            Trouble = trouble, Failures = failures, Busy = false,
            NextTry = trouble.WaitsForPerson() ? DateTime.MaxValue : now.AddSeconds(Math.Min(Pace * Math.Pow(2, Math.Min(failures, 10) - 1), 300)),
        };
    }

    private void Put(string host, RemoteBox box) => Boxes = new Dictionary<string, RemoteBox>(Boxes) { [host] = box };

    // ---- Actions. UI thread.

    public bool Add(string host)
    {
        if (IsSample || !RemoteSsh.IsValid(host) || Hosts.Contains(host) || Hosts.Count >= Most) return false;
        lock (_gate) _clicked.Add(host);
        Publish(() => Hosts = [.. Hosts, host]);
        Save("hosts", Hosts);
        RefreshNow();
        return true;
    }

    public void Remove(string host)
    {
        if (IsSample) return;
        Publish(() =>
        {
            Hosts = [.. Hosts.Where(h => h != host)];
            Boxes = Boxes.Where(b => b.Key != host).ToDictionary();
            if (Open == host) Open = null;
        });
        Save("hosts", Hosts);
    }

    public void Retry(string host)
    {
        if (IsSample || !Hosts.Contains(host)) return;
        lock (_gate) _clicked.Add(host);
        Publish(() => Put(host, BoxOf(host) with { NextTry = default, Failures = 0, Busy = true }));
        RefreshNow();
    }

    public void Show(string? host) => Publish(() => Open = host);

    /// <summary>Reads the names in the SSH config again, for the options.</summary>
    public void ReadConfig()
    {
        if (IsSample || AppPaths.IsTemporary) return;
        _ = Task.Run(() =>
        {
            var names = RemoteSsh.ConfigHosts(AppPaths.Home);
            if (Known == null || !Known.SequenceEqual(names)) Publish(() => Known = names);
        });
    }

    /// <summary>For tests.</summary>
    internal void ShowBoxes(Dictionary<string, RemoteBox> boxes) => Publish(() => { Hosts = [.. boxes.Keys]; Boxes = boxes; });

    // ---- The simple look

    public override Glance Glance(DateTime now)
    {
        var icon = new Art.Icon("server");
        if (Hosts.Count == 0) return new("", "pick a server", Art: icon);
        // What needs the person comes first, then the busiest server.
        if (Hosts.FirstOrDefault(h => BoxOf(h).Trouble is { } t && t != RemoteTrouble.AsksFirst) is { } bad)
            return new("", BoxOf(bad).Trouble == RemoteTrouble.NoSsh ? "SSH isn't installed" : $"{Name(bad)} {BoxOf(bad).Trouble!.Value.Short()}", Art: icon, Alert: true);
        List<(string Name, RemoteReading Reading)> read = [.. Hosts.Where(h => BoxOf(h).Fresh(now)).Select(h => (Name(h), BoxOf(h).Reading!))];
        if (read.Count == 0) return new("", Hosts.FirstOrDefault(h => BoxOf(h).Trouble != null) is { } asks ? $"{Name(asks)} {RemoteTrouble.AsksFirst.Short()}" : "connecting", Art: icon);
        foreach (var (name, r) in read) if (r.Disk >= RemoteReading.FullDisk) return Share(name, "disk", r.Disk.Value, true);
        if (read.Where(r => r.Reading.GpuLoad != null).OrderByDescending(r => r.Reading.GpuLoad).FirstOrDefault() is { Reading.GpuLoad: { } gpu } busiest) return Share(busiest.Name, "gpu", gpu);
        if (read.Where(r => r.Reading.Memory != null).OrderByDescending(r => r.Reading.Memory).FirstOrDefault() is { Reading.Memory: { } memory } fullest) return Share(fullest.Name, "memory", memory);
        return new("", $"{read[0].Name} is up", Art: new Art.Icon("check"));

        static string Name(string host) => OpsText.Clip(RemoteSsh.ShortName(host), 14);
        static Glance Share(string name, string what, double v, bool alert = false) => new($"{Math.Round(v * 100)}", $"{name} {what}", "%", new Art.Ring(v), alert);
    }
}

/// <summary>AsksFirst: connecting may make a key app or a web page ask the person something, so it waits for a click.</summary>
public enum RemoteTrouble { Unreachable, UnknownName, KeyNeeded, NewServer, ChangedServer, Unreadable, AsksFirst, NoSsh, BadConfig }

public static class RemoteTroubles
{
    /// <summary>Trying again by itself can't help.</summary>
    public static bool WaitsForPerson(this RemoteTrouble t) =>
        t is RemoteTrouble.KeyNeeded or RemoteTrouble.NewServer or RemoteTrouble.ChangedServer or RemoteTrouble.Unreadable or RemoteTrouble.AsksFirst or RemoteTrouble.BadConfig;

    /// <summary>A terminal window shows what's wrong, or lets SSH ask its question.</summary>
    public static bool TerminalHelps(this RemoteTrouble t) => t is RemoteTrouble.KeyNeeded or RemoteTrouble.NewServer or RemoteTrouble.Unreadable or RemoteTrouble.BadConfig;

    public static string Short(this RemoteTrouble t) => t switch
    {
        RemoteTrouble.UnknownName => "not found", RemoteTrouble.KeyNeeded => "needs a key", RemoteTrouble.NewServer => "is new", RemoteTrouble.ChangedServer => "has changed",
        RemoteTrouble.Unreadable => "can't be read", RemoteTrouble.AsksFirst => "isn't connected", RemoteTrouble.NoSsh => "needs SSH", RemoteTrouble.BadConfig => "SSH config problem",
        _ => "can't be reached",
    };

    public static string Sentence(this RemoteTrouble t, string name) => t switch
    {
        RemoteTrouble.UnknownName => $"There's no server called {name}. Check the name, or your connection.",
        RemoteTrouble.KeyNeeded => $"{name} didn't accept a key. Sign in once in a terminal, or load the key with ssh-add.",
        RemoteTrouble.NewServer => $"Your PC hasn't met {name} yet. Connect once in a terminal to confirm it.",
        RemoteTrouble.ChangedServer => $"{name} isn't the server your PC remembers. Check why before you connect again.",
        RemoteTrouble.Unreadable => $"{name} answered, but doesn't let this widget run its check.",
        RemoteTrouble.AsksFirst => $"Signing in to {name} may ask you to approve it, so it only connects when you click.",
        RemoteTrouble.NoSsh => "SSH isn't on this PC. Add OpenSSH Client under Optional features in Windows Settings.",
        RemoteTrouble.BadConfig => "SSH won't use your config file on this PC. Connect once in a terminal to see why.",
        _ => $"{name} can't be reached. It may be off, or on another network.",
    };
}

/// <param name="Load">0 to 1.</param>
/// <param name="Used">MiB, like Total.</param>
public sealed record RemoteGpu(string Name, double? Load, double? Used, double? Total, int? Temperature);

public sealed class RemoteReading
{
    public const double FullDisk = 0.9;

    /// <summary>Empty without an NVIDIA GPU.</summary>
    public List<RemoteGpu> Gpus { get; init; } = [];
    /// <summary>There is one, but its driver isn't answering.</summary>
    public bool GpuSilent { get; private init; }
    public double? Load { get; init; }
    public int? Cores { get; init; }
    /// <summary>Bytes, like the rest.</summary>
    public double? MemoryUsed { get; init; }
    public double? MemoryTotal { get; init; }
    public double? DiskUsed { get; init; }
    public double? DiskTotal { get; init; }

    public double? GpuLoad => Gpus.Average(g => g.Load);
    public (double Used, double Total)? GpuMemory
    {
        get
        {
            var known = Gpus.Where(g => g.Used != null && g.Total > 0).ToList();
            return known.Count == 0 ? null : (known.Sum(g => g.Used!.Value), known.Sum(g => g.Total!.Value));
        }
    }
    public double? Memory => MemoryTotal > 0 ? MemoryUsed / MemoryTotal : null;
    public double? Disk => DiskTotal > 0 ? DiskUsed / DiskTotal : null;

    private static double? Number(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : null;

    /// <summary>Reads the output of RemoteSsh.Command. Null when it isn't there, as when a server only allows its own commands.</summary>
    public static RemoteReading? Parse(string output)
    {
        var parts = new Dictionary<string, List<string>>();
        List<string>? part = null;
        foreach (var raw in output.Split('\n', '\r'))
        {
            var line = raw.Trim();
            // A server's greeting may come first, so only what follows the first mark counts.
            if (line.StartsWith("@@glass ", StringComparison.Ordinal)) parts[line[8..]] = part = [];
            else if (line.Length > 0) part?.Add(line);
        }
        if (!parts.ContainsKey("end")) return null;
        List<string> Lines(string name) => parts.GetValueOrDefault(name) ?? [];

        var gpus = new List<RemoteGpu>();
        foreach (var line in Lines("gpu"))
        {
            var f = line.Split(',', StringSplitOptions.TrimEntries);
            // Shared-memory and split GPUs answer "[N/A]" for some of these.
            if (f.Length >= 5) gpus.Add(new(f[0], Number(f[1]) is { } load ? Math.Clamp(load / 100, 0, 1) : null, Number(f[2]), Number(f[3]), (int?)Number(f[4])));
        }

        // "0.52 0.58 0.59 1/467 1234", or the end of `uptime`, which has commas on some systems.
        var loads = Lines("load").FirstOrDefault() ?? "";
        var words = loads.IndexOf("load average", StringComparison.Ordinal);
        var first = Regex.Match(words >= 0 ? loads[words..] : loads, words >= 0 ? @"\d+(\.\d+)?" : @"^\d+(\.\d+)?");

        double? memoryUsed = null, memoryTotal = null;
        if (Lines("memory").FirstOrDefault(l => l.StartsWith("Mem:", StringComparison.Ordinal)) is { } memory)
        {
            var n = memory.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(Number).OfType<double>().ToList();
            // total used free shared buff/cache available. Caches are given back when needed, so they don't count as used.
            if (n.Count >= 6) (memoryTotal, memoryUsed) = (n[0], Math.Max(0, n[0] - n[5]));
            else if (n.Count >= 2) (memoryTotal, memoryUsed) = (n[0], n[1]);
        }

        // The fuller of the system disk and the one the home folder is on.
        double? diskUsed = null, diskTotal = null;
        foreach (var line in Lines("disk"))
        {
            var w = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var percent = Array.FindLastIndex(w, x => x.EndsWith('%') && Number(x[..^1]) != null);
            if (percent < 3 || Number(w[percent - 2]) is not { } used || Number(w[percent - 1]) is not { } free || used + free <= 0) continue;
            // Like df itself, leaves out the slice kept for root.
            if (diskTotal is { } t && used / (used + free) <= diskUsed!.Value / t) continue;
            (diskUsed, diskTotal) = (used * 1024, (used + free) * 1024);
        }
        return new()
        {
            Gpus = gpus, GpuSilent = gpus.Count == 0 && Lines("gpu").Contains("failed"), Load = first.Success ? Number(first.Value) : null,
            Cores = int.TryParse(Lines("cores").FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var c) && c > 0 ? c : null,
            MemoryUsed = memoryUsed, MemoryTotal = memoryTotal, DiskUsed = diskUsed, DiskTotal = diskTotal,
        };
    }

    // ---- Numbers

    /// <summary>"6.4", "32"</summary>
    public static string Few(double v) => v.ToString(v < 9.95 ? "0.0" : "0", CultureInfo.InvariantCulture);

    /// <summary>"45 of 126 GB", counted the way Windows does.</summary>
    public static string Amount(double? used, double? total)
    {
        if (used is not { } u || total is not { } t) return "–";
        var unit = t >= 1000.0 * (1 << 30) ? (Size: 1024.0 * (1 << 30), Name: "TB") : (Size: 1 << 30, Name: "GB");
        return $"{Few(u / unit.Size)} of {Few(t / unit.Size)} {unit.Name}";
    }

    public string? LoadText => Load is { } l ? $"Load {Few(l)}{(Cores is { } c ? $" of {c}" : "")}" : null;
}

/// <summary>Both when a server was read but only connects on a click.</summary>
public readonly record struct RemoteAnswer(RemoteReading? Reading, RemoteTrouble? Trouble);

/// <summary>Everything that touches SSH.</summary>
public static class RemoteSsh
{
    /// <summary>Runs on the server. Fixed text, only reads, and nothing from this PC is ever put into it.</summary>
    internal const string Command =
        "sh -c 'export LC_ALL=C; t=; command -v timeout >/dev/null 2>&1 && t=\"timeout 8\"; " +
        "echo \"@@glass gpu\"; if command -v nvidia-smi >/dev/null 2>&1; then " +
        "$t nvidia-smi --query-gpu=name,utilization.gpu,memory.used,memory.total,temperature.gpu --format=csv,noheader,nounits 2>/dev/null || echo failed; " +
        "else echo none; fi; " +
        "echo \"@@glass load\"; cat /proc/loadavg 2>/dev/null || uptime; " +
        "echo \"@@glass cores\"; getconf _NPROCESSORS_ONLN 2>/dev/null; " +
        "echo \"@@glass memory\"; free -b 2>/dev/null; " +
        "echo \"@@glass disk\"; $t df -Pk / \"$HOME\" 2>/dev/null; " +
        "echo \"@@glass end\"'";

    /// <summary>The same ssh a terminal would run, or the one Windows comes with. Null when there's none.</summary>
    public static string? Program => Shell.Which("ssh")
        ?? (OperatingSystem.IsWindows() ? Shell.Which(Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe")) : null);

    /// <summary>`name`, `user@name`, either with `:port`, or an IPv6 address. Never something SSH would read as an option.</summary>
    public static bool IsValid(string host)
    {
        if (host.Length is 0 or > 255) return false;
        var parts = host.Split('@');
        if (parts.Length > 2 || parts.Any(p => p.Length == 0 || p[0] == '-')) return false;
        static bool Only(string s, string extra) => s.All(c => char.IsAsciiLetterOrDigit(c) || extra.Contains(c));
        if (parts.Length == 2 && !Only(parts[0], "._-+")) return false;
        var name = parts[^1];
        if (!Only(name, "._-:") || !name.Any(char.IsAsciiLetterOrDigit)) return false;
        if (name.Count(c => c == ':') != 1) return true;
        return name[0] != ':' && int.TryParse(name[(name.IndexOf(':') + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535;
    }

    /// <summary>The arguments that name the server. `--` ends the options.</summary>
    public static string[] Address(string host)
    {
        var colon = host.IndexOf(':');
        return colon >= 0 && host.LastIndexOf(':') == colon ? ["-p", host[(colon + 1)..], "--", host[..colon]] : ["--", host];
    }

    public static string ShortName(string host)
    {
        var name = host[(host.IndexOf('@') + 1)..];
        // Addresses stay whole; "gpu1.lab.example.edu" becomes "gpu1".
        if (!name.Any(char.IsAsciiLetter) || name.Count(c => c == ':') > 1) return name;
        return name.Split('.', ':') is [{ Length: > 0 } first, ..] ? first : name;
    }

    internal static readonly string[] Options =
    [
        "-T", .. new[]
        {
            "BatchMode=yes", "ConnectTimeout=5", "ServerAliveInterval=5", "ServerAliveCountMax=2", "LogLevel=ERROR",
            // Things the person's config may switch on for a real session, none of which belong here.
            "RemoteCommand=none", "RequestTTY=no", "PermitLocalCommand=no", "ForwardAgent=no", "ForwardX11=no", "ClearAllForwardings=yes",
            // Windows' SSH can't share connections and fails when a config copied from elsewhere asks it to.
            "ControlMaster=no", "ControlPath=none",
        }.SelectMany(o => new[] { "-o", o }),
    ];

    internal static async Task<RemoteAnswer> Read(string host, bool clicked)
    {
        if (!IsValid(host)) return new(null, RemoteTrouble.UnknownName);
        if (Program is not { } ssh) return new(null, RemoteTrouble.NoSsh);
        var (asks, broken) = await MayAsk(ssh, host, 0);
        if (broken) return new(null, RemoteTrouble.BadConfig);
        if (asks && !clicked) return new(null, RemoteTrouble.AsksFirst);
        if (await Shell.Run(ssh, [.. Options, .. Address(host), Command], timeout: 25, limit: 256 << 10) is not { } r) return new(null, RemoteTrouble.NoSsh);
        return Judge(r, asks);
    }

    internal static RemoteAnswer Judge(Shell.Output r, bool asks)
    {
        if (RemoteReading.Parse(r.Out) is { } reading) return new(reading, asks ? RemoteTrouble.AsksFirst : null);
        if (r.TimedOut) return new(null, asks ? RemoteTrouble.AsksFirst : RemoteTrouble.Unreachable);
        // 255 is SSH's own failure; anything else came from the server.
        return new(null, r.Status == 255 ? TroubleIn(r.Err) : RemoteTrouble.Unreadable);
    }

    /// <summary>Whether signing in could make something other than SSH ask the person: a key app, a security key, or a command that opens a web page.</summary>
    private static async Task<(bool Asks, bool Broken)> MayAsk(string ssh, string host, int depth)
    {
        if (!IsValid(host) || depth > 3) return (true, false);
        var r = await Shell.Run(ssh, ["-G", .. Address(host)], timeout: 10);
        if (r is not { Ok: true }) return (true, r is { TimedOut: false } && TroubleIn(r.Err) == RemoteTrouble.BadConfig);
        var (asks, jumps) = Asking(r.Out, await KeyAppAnswers(), AppPaths.Home);
        if (asks) return (true, false);
        foreach (var jump in jumps) if (await MayAsk(ssh, jump, depth + 1) is { Asks: true } on) return on;
        return (false, false);
    }

    private const string AgentPipe = "openssh-ssh-agent";
    private static bool IsUsualAgent(string path) => path.Replace('/', '\\').TrimStart('\\').Equals(@".\pipe\" + AgentPipe, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads what `ssh -G` prints. The servers it goes through on the way have settings of their own. `keyApp` is whether
    /// SSH's usual place for keys is held by an app that may want a fingerprint or a click.
    /// </summary>
    internal static (bool Asks, List<string> Jumps) Asking(string settings, bool keyApp, string home)
    {
        List<string> jumps = [];
        foreach (var line in settings.Split('\n'))
        {
            if (line.Trim().Split(' ', 2) is not [var key, var value]) continue;
            switch (key.ToLowerInvariant())
            {
                case "proxycommand" or "pkcs11provider" when value != "none": return (true, []);
                case "proxyjump" when value != "none": jumps = [.. value.Split(',')]; break;
                case "identityagent" when value != "SSH_AUTH_SOCK":
                    if (value == "none") keyApp = false;
                    else if (!IsUsualAgent(value)) keyApp = true;
                    break;
                // The usual names are listed whether or not there is such a key.
                case "identityfile" when value.EndsWith("_sk", StringComparison.Ordinal):
                    if (File.Exists(value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith(@"~\", StringComparison.Ordinal) ? Path.Combine(home, value[2..].Replace('\\', '/')) : value)) return (true, []);
                    break;
            }
        }
        return (keyApp, jumps);
    }

    /// <summary>
    /// Whether something other than Windows' own agent hands out the keys. That agent never asks; 1Password and others
    /// that take its place may want Windows Hello.
    /// </summary>
    private static async Task<bool> KeyAppAnswers()
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (Environment.GetEnvironmentVariable("SSH_AUTH_SOCK") is { Length: > 0 } other && !IsUsualAgent(other)) return true;
        // Listed, not opened: opening it would already be a request.
        try { if (!Directory.EnumerateFiles(@"\\.\pipe\").Any(p => p.EndsWith(AgentPipe, StringComparison.OrdinalIgnoreCase))) return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return true; }
        return await Shell.Run(Path.Combine(Environment.SystemDirectory, "sc.exe"), ["query", "ssh-agent"], timeout: 5) is not { } r || !ServiceRuns(r.Out);
    }

    /// <summary>"STATE : 4  RUNNING". Only the number is the same in every language.</summary>
    internal static bool ServiceRuns(string sc) => Regex.IsMatch(sc, @":\s*4\s");

    internal static RemoteTrouble TroubleIn(string message)
    {
        var m = message.ToLowerInvariant();
        if (m.Contains("identification has changed")) return RemoteTrouble.ChangedServer;
        if (m.Contains("host key verification failed") || m.Contains("host key is known for")) return RemoteTrouble.NewServer;
        // Windows' SSH is strict about who else may write to the config file.
        if (m.Contains("bad owner or permissions") || m.Contains("bad configuration option")) return RemoteTrouble.BadConfig;
        if (m.Contains("permission denied") || m.Contains("too many authentication failures") || m.Contains("no supported authentication methods")) return RemoteTrouble.KeyNeeded;
        return m.Contains("could not resolve hostname") ? RemoteTrouble.UnknownName : RemoteTrouble.Unreachable;
    }

    // ---- The SSH config

    /// <summary>The names on `Host` lines, without patterns. Follows `Include`.</summary>
    internal static List<string> ConfigHosts(string home)
    {
        var dir = Path.Combine(home, ".ssh");
        var names = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Read(string path, int depth)
        {
            if (depth > 3 || visited.Count >= 100 || !visited.Add(Path.GetFullPath(path)) || !File.Exists(path)) return;
            string text;
            try
            {
                using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var data = new byte[(int)Math.Min(s.Length, 1 << 20)];
                using var reader = new StreamReader(new MemoryStream(data, 0, s.ReadAtLeast(data, data.Length, throwOnEndOfStream: false)));
                text = reader.ReadToEnd();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
            foreach (var (key, words) in Lines(text))
            {
                if (key == "host") names.AddRange(words.Where(w => w.IndexOfAny(['*', '?', '!']) < 0 && IsValid(w) && !names.Contains(w)).Distinct());
                else if (key == "include")
                    foreach (var w in words)
                        foreach (var file in Expand(w.StartsWith("~/", StringComparison.Ordinal) || w.StartsWith(@"~\", StringComparison.Ordinal) ? Path.Combine(home, w[2..]) : Path.Combine(dir, w))) Read(file, depth + 1);
            }
        }
        Read(Path.Combine(dir, "config"), 0);
        return names;
    }

    internal static IEnumerable<(string Key, List<string> Words)> Lines(string text)
    {
        foreach (var raw in text.Split('\n', '\r'))
        {
            var line = raw.Trim();
            var end = line.IndexOfAny([' ', '\t', '=']);
            if (end <= 0 || line[0] == '#') continue;
            var words = new List<string>();
            var word = "";
            var quoted = false;
            foreach (var c in line[end..].TrimStart(' ', '\t', '='))
            {
                if (c == '"') { quoted = !quoted; continue; }
                if (!quoted && c == '#' && word.Length == 0) break;
                if (!quoted && c is ' ' or '\t') { if (word.Length > 0) words.Add(word); word = ""; continue; }
                word += c;
            }
            if (word.Length > 0) words.Add(word);
            yield return (line[..end].ToLowerInvariant(), words);
        }
    }

    /// <summary>The files a path with * and ? in it means, in order.</summary>
    private static List<string> Expand(string pattern)
    {
        if (pattern.IndexOfAny(['*', '?']) < 0) return [pattern];
        var full = pattern.Replace('\\', '/');
        var root = Path.GetPathRoot(pattern) ?? "";
        List<string> found = [root];
        var steps = full[root.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        try
        {
            for (var i = 0; i < steps.Length; i++)
            {
                var (step, last) = (steps[i], i == steps.Length - 1);
                found = step.IndexOfAny(['*', '?']) < 0 ? [.. found.Select(f => Path.Combine(f, step))]
                    : [.. found.Where(Directory.Exists).SelectMany(f => last ? Directory.EnumerateFiles(f, step) : Directory.EnumerateDirectories(f, step)).Order(StringComparer.OrdinalIgnoreCase).Take(100)];
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
        return found;
    }
}
