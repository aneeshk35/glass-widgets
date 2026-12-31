using System.Globalization;

namespace GlassWidgets.Features.LocalCode;

/// <summary>A published port: `Host` on the machine Docker runs on leads to `Inside` in the container.</summary>
public sealed record ContainerPort(int Host, int Inside)
{
    /// <summary>Databases and queues have nothing to show in a browser.</summary>
    public bool IsWeb => Inside is not (1433 or 1521 or 2181 or 3306 or 4222 or 5432 or 5672 or 6379 or 9042 or 9092 or 11211 or 26257 or 27017);
}

/// <param name="State">"running", "exited", "paused", "restarting", "created", "dead"</param>
/// <param name="Health">"healthy", "unhealthy", "starting" or ""</param>
/// <param name="Status">Docker's own words: "Up 3 hours (healthy)", "Exited (1) 2 hours ago".</param>
public sealed record Container(string Id, string Name, string Image, string State, string Health, string Status, IReadOnlyList<ContainerPort> Ports, string? Project = null)
{
    public string? Cpu { get; init; }
    public string? Memory { get; init; }
    /// <summary>Started with --rm, so Docker deletes it and its data when it stops. Null until its page is opened.</summary>
    public bool? DeletesItself { get; init; }

    public bool Running => State is "running" or "paused" or "restarting";
    public bool Troubled => Health == "unhealthy" || State is "restarting" or "dead";
    public int? ExitCode => Status.StartsWith("Exited (", StringComparison.Ordinal) && Status.IndexOf(')') is > 8 and var end && int.TryParse(Status[8..end], CultureInfo.InvariantCulture, out var code) ? code : null;

    /// <summary>A few words for the row.</summary>
    public string Summary
    {
        get
        {
            if (Health == "unhealthy") return "unhealthy";
            if (State == "running") return Health == "starting" ? "starting" : $"up {Age(Status)}".TrimEnd();
            if (State != "exited") return State;
            var ago = Age(Status) is { } a ? $" {a} ago" : "";
            // 0 is done; 137 and 143 are how "stop" ends a container.
            return ExitCode is { } code and not (0 or 137 or 143) ? $"failed ({code}){ago}" : "stopped" + ago;
        }
    }

    private static readonly (string Word, string Unit)[] Units = [("second", "s"), ("minute", "m"), ("hour", "h"), ("day", "d"), ("week", "w"), ("month", "mo"), ("year", "y")];

    /// <summary>"3h" out of "Up 3 hours (healthy)" or "Exited (0) 3 hours ago".</summary>
    public static string? Age(string status)
    {
        var words = status.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w[0] != '(' && w[^1] != ')').ToList();
        for (var i = 1; i < words.Count; i++)
            if (Units.FirstOrDefault(u => words[i].StartsWith(u.Word, StringComparison.Ordinal)).Unit is { } unit)
                // "About a minute", "About an hour", "Less than a second"
                return (int.TryParse(words[i - 1], CultureInfo.InvariantCulture, out var n) ? n : 1) + unit;
        return null;
    }
}

/// <summary>What the Docker command line says, and what it's asked to do.</summary>
public static class Docker
{
    public enum Trouble { None, NotRunning, Failed }

    /// <summary>The command line's full path. Docker Desktop's is used even when it isn't on the PATH.</summary>
    public static string? Tool()
    {
        if (Shell.Which("docker") is { } path) return path;
        if (!OperatingSystem.IsWindows()) return null;
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new[] { Path.Combine(programs, "Docker", "Docker", "resources", "bin", "docker.exe"), Path.Combine(local, "Programs", "Rancher Desktop", "resources", "resources", "win32", "bin", "docker.exe") }.FirstOrDefault(File.Exists);
    }

    /// <summary>Docker Desktop or another app that runs Docker here.</summary>
    public static string? App()
    {
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new[]
        {
            Path.Combine(programs, "Docker", "Docker", "Docker Desktop.exe"), Path.Combine(local, "Programs", "DockerDesktop", "Docker Desktop.exe"),
            Path.Combine(local, "Programs", "Rancher Desktop", "Rancher Desktop.exe"), Path.Combine(programs, "Rancher Desktop", "Rancher Desktop.exe"),
            Path.Combine(local, "Programs", "podman-desktop", "Podman Desktop.exe"),
        }.FirstOrDefault(File.Exists);
    }

    /// <summary>Names the context, so what's shown and what a button does are always the same Docker, even right after `docker context use`.</summary>
    public static string[] On(string? context) => context == null ? [] : ["--context", context];

    /// <summary>The command line's words when nothing answers differ between versions.</summary>
    public static (Trouble Kind, string Text) Problem(Shell.Output o)
    {
        if (o.TimedOut) return (Trouble.Failed, "Docker isn't answering");
        var text = o.Err.ToLowerInvariant();
        if (text.Contains("daemon running") || text.Contains("daemon is running") || text.Contains("daemon is not running") || text.Contains("cannot connect to the docker") || text.Contains("docker api at")
            || (text.Contains("pipe") && text.Contains("cannot find the file"))) return (Trouble.NotRunning, "Docker isn't running");
        if (text.Contains("permission denied") || text.Contains("access is denied")) return (Trouble.Failed, "Docker won't let you in: permission denied");
        return (Trouble.Failed, LastLine(o.Err) ?? "Docker reported a problem");
    }

    public static string? LastLine(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();

    public static List<Container> Parse(string text)
    {
        List<Container> list = [];
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var o = J.Parse(line);
            if (o.Get("ID").Str is not { } id || o.Get("Names").Str is not { } names) continue;
            var status = o.Get("Status").Str ?? "";
            var project = (o.Get("Labels").Str ?? "").Split(',').FirstOrDefault(l => l.StartsWith("com.docker.compose.project=", StringComparison.Ordinal))?[27..];
            list.Add(new(id, names.Split(',')[0], o.Get("Image").Str ?? "", (o.Get("State").Str ?? (status.StartsWith("Up", StringComparison.Ordinal) ? "running" : "exited")).ToLowerInvariant(),
                HealthOf(o.Get("HealthStatus").Str, status), status, Ports(o.Get("Ports").Str ?? ""), string.IsNullOrEmpty(project) ? null : project));
        }
        return list;
    }

    /// <summary>Older versions only say it inside Status: "Up 2 hours (unhealthy)", "Up 3 seconds (health: starting)".</summary>
    private static string HealthOf(string? field, string status) => field is "healthy" or "unhealthy" or "starting" ? field
        : status.Contains("(unhealthy)") ? "unhealthy" : status.Contains("(healthy)") ? "healthy" : status.Contains("(health: starting)") ? "starting" : "";

    /// <summary>Published TCP ports from "0.0.0.0:8080->80/tcp, [::]:8080->80/tcp, 0.0.0.0:9000-9001->9000-9001/tcp, 443/tcp".</summary>
    public static List<ContainerPort> Ports(string text)
    {
        List<ContainerPort> found = [];
        foreach (var part in text.Split(", "))
        {
            var arrow = part.IndexOf("->", StringComparison.Ordinal);
            if (arrow < 0 || !part.EndsWith("/tcp", StringComparison.Ordinal)) continue;
            var colon = part.LastIndexOf(':', arrow);
            if (colon < 0) continue;
            List<int> outside = Numbers(part[(colon + 1)..arrow]), inside = Numbers(part[(arrow + 2)..^4]);
            if (outside.Count == 0 || inside.Count == 0) continue;
            for (var i = 0; i <= Math.Clamp(outside[^1] - outside[0], 0, 15); i++)
                if (found.All(p => p.Host != outside[0] + i)) found.Add(new(outside[0] + i, inside[0] + i));
        }
        // Pages first, so the button opens something.
        return [.. found.OrderBy(p => !p.IsWeb).ThenBy(p => p.Host)];

        static List<int> Numbers(string s) => [.. s.Split('-').Select(n => int.TryParse(n, CultureInfo.InvariantCulture, out var v) ? v : -1).Where(v => v is >= 0 and <= 65535)];
    }

    public static Container WithStats(Container c, string stats)
    {
        foreach (var line in stats.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var o = J.Parse(line);
            if (o.Get("ID").Str is { Length: > 0 } id && c.Id.StartsWith(id, StringComparison.Ordinal)) return c with { Cpu = o.Get("CPUPerc").Str, Memory = o.Get("MemUsage").Str?.Split(" / ")[0] };
        }
        return c;
    }

    /// <summary>The context's name, and its host when that's another computer.</summary>
    public static (string Name, string? Host)? Context(string text)
    {
        var c = J.Parse(text).At(0);
        if (c.Get("Name").Str is not { } name) return null;
        var endpoint = c.Get("Endpoints", "docker", "Host").Str ?? "";
        return Uri.TryCreate(endpoint, UriKind.Absolute, out var u) && u.Scheme is "tcp" or "ssh" or "http" or "https" && u.Host is { Length: > 0 } and not ("localhost" or "127.0.0.1" or "[::1]") ? (name, u.Host) : (name, null);
    }

    public static List<Container> Sorted(IEnumerable<Container> list) =>
        // Docker lists the newest first; keep that within each group.
        [.. list.OrderBy(c => c.Troubled ? 0 : c.Running ? 1 : 2)];

    /// <summary>Null when Docker can't say.</summary>
    public static async Task<bool?> DeletesItself(string docker, string[] on, string id) =>
        await Shell.Run(docker, [.. on, "inspect", "--format", "{{.HostConfig.AutoRemove}}", id], timeout: 10) is { Ok: true } o && bool.TryParse(o.Out.Trim(), out var b) ? b : null;

    /// <summary>
    /// Makes sure the id still belongs to the container that was clicked, then asks Docker. Returns what went wrong.
    /// `mayDelete` is whether the button said that stopping deletes it.
    /// </summary>
    public static async Task<string?> Do(string action, Container c, string[] on, bool mayDelete)
    {
        if (Tool() is not { } docker || await Shell.Run(docker, [.. on, "ps", "-a", "--no-trunc", "--filter", "id=" + c.Id, "--format", "{{json .}}"], timeout: 15) is not { } now) return "Docker isn't there any more";
        if (!now.Ok) return Problem(now).Kind == Trouble.NotRunning ? "Docker isn't running" : "Docker couldn't answer";
        if (Parse(now.Out).FirstOrDefault(x => x.Id == c.Id) is not { } current) return $"{c.Name} is gone";
        if (current.Name != c.Name) return $"{c.Name} has changed since";
        if (action == "stop")
        {
            if (!current.Running) return null;
            if (!mayDelete)
            {
                if (await DeletesItself(docker, on, c.Id) is not { } deletes) return "Docker couldn't answer";
                if (deletes) return $"Stopping {c.Name} would delete it";
            }
        }
        // Docker asks the container to quit and waits ten seconds (or what the container set) before forcing it.
        if (await Shell.Run(docker, [.. on, action, c.Id], timeout: 90) is not { } o) return "Docker isn't there any more";
        if (o.TimedOut) return $"{c.Name} is taking long to {action}";
        return o.Ok ? null : LastLine(o.Err) ?? $"Docker couldn't {action} {c.Name}";
    }
}

/// <param name="copy">Puts text on the clipboard; false when that didn't work. Called on the UI thread.</param>
/// <param name="open">Starts a program by its path. Called on the UI thread.</param>
public sealed class ContainersStore : WidgetStore
{
    public enum Phase { Loading, Missing, NotRunning, Ready, Failed }

    private readonly Func<string, bool> _copy, _open;
    private readonly Dictionary<string, string> _busy = [];
    private Phase _paced;

    public IReadOnlyList<Container> Containers { get; private set; } = [];
    public Phase State { get; private set; }
    /// <summary>What went wrong, when State is Failed.</summary>
    public string Why { get; private set; } = "";
    public DateTime? Updated { get; private set; }
    /// <summary>Where Docker runs, when that isn't this PC.</summary>
    public string? RemoteHost { get; private set; }
    public string? ContextName { get; private set; }
    /// <summary>The app that runs Docker here, when there is one.</summary>
    public string? App { get; private set; }
    public PassingNote Note { get; }
    /// <summary>The container whose page is showing. Only that one is measured.</summary>
    public string? Open { get; private set; }

    public ContainersStore(bool sample, Func<string, bool> copy, Func<string, bool> open) : base(sample, "containers")
    {
        (_copy, _open) = (copy, open);
        Note = new(this);
        if (sample) LoadSample();
    }

    public override TimeSpan Interval => TimeSpan.FromSeconds(State switch { Phase.Missing => 300, Phase.NotRunning => 30, _ => 15 });

    public string? Busy(Container c) => _busy.GetValueOrDefault(c.Id);
    /// <summary>Docker answered, or stopped answering a while after it did.</summary>
    public bool HasList => State == Phase.Ready || (State == Phase.Failed && Containers.Count > 0);
    /// <summary>"on prod" when Docker runs on another computer.</summary>
    public string? Place => RemoteHost != null && ContextName != null ? "on " + ContextName : null;

    public void Show(string? id)
    {
        Publish(() => Open = id);
        if (id != null) RefreshNow();
    }

    public override async Task Refresh()
    {
        if (Docker.Tool() is not { } docker) { Set(Phase.Missing); return; }
        // Reads a small file, so asking first each time costs little.
        if (await Shell.Run(docker, ["context", "inspect"], timeout: 10) is not { } c) { Set(Phase.Missing); return; }
        if (c.TimedOut) { Set(Phase.Failed, "Docker isn't answering"); return; }
        var context = c.Ok ? Docker.Context(c.Out) : null;
        var on = Docker.On(context?.Name);
        if (await Shell.Run(docker, [.. on, "ps", "-a", "--no-trunc", "--format", "{{json .}}"], timeout: 15) is not { } o) { Set(Phase.Missing); return; }
        if (!o.Ok)
        {
            // Another Docker's containers under this one's name would be a lie.
            Publish(() => { if (context?.Name != ContextName) (Containers, ContextName, RemoteHost) = ([], context?.Name, context?.Host); });
            var (kind, text) = Docker.Problem(o);
            Set(kind == Docker.Trouble.NotRunning ? Phase.NotRunning : Phase.Failed, text, kind == Docker.Trouble.NotRunning ? Docker.App() : null);
            return;
        }
        var list = Docker.Sorted(Docker.Parse(o.Out));
        Publish(() =>
        {
            for (var n = 0; n < list.Count; n++)
                if (list[n].Id == Open && Containers.FirstOrDefault(x => x.Id == Open) is { } before)
                    list[n] = list[n].State == "running" ? list[n] with { DeletesItself = before.DeletesItself, Cpu = before.Cpu, Memory = before.Memory } : list[n] with { DeletesItself = before.DeletesItself };
            (Containers, ContextName, RemoteHost, Updated) = (list, context?.Name, context?.Host, DateTime.UtcNow);
        });
        Set(Phase.Ready);

        var id = Open;
        if (list.FirstOrDefault(x => x.Id == id) is not { Running: true } shown) return;
        var deletes = shown.DeletesItself ?? await Docker.DeletesItself(docker, on, shown.Id);
        var measured = shown.State == "running" && await Shell.Run(docker, [.. on, "stats", "--no-stream", "--no-trunc", "--format", "{{json .}}", shown.Id], timeout: 15) is { Ok: true } stats ? Docker.WithStats(shown, stats.Out) : shown;
        Publish(() => Containers = [.. Containers.Select(x => x.Id == shown.Id ? x with { DeletesItself = deletes, Cpu = measured.Cpu, Memory = measured.Memory } : x)]);
    }

    private void Set(Phase next, string why = "", string? app = null) => Publish(() =>
    {
        (State, Why, App) = (next, why, app);
        if (_paced == next) return;
        _paced = next;
        UpdateActive();     // the time between looks depends on it
    });

    // ---- Doing

    public void Perform(string action, Container c)
    {
        if (IsSample || _busy.ContainsKey(c.Id)) return;
        var on = Docker.On(ContextName);
        Publish(() => _busy[c.Id] = action switch { "start" => "Starting", "stop" => "Stopping", _ => "Restarting" });
        _ = Task.Run(async () =>
        {
            string? problem;
            try { problem = await Docker.Do(action, c, on, c.DeletesItself == true); }
            catch (Exception e) { Log.Error("Containers.Perform", e); problem = "Docker couldn't answer"; }
            Publish(() => { _busy.Remove(c.Id); Note.Say(problem); RefreshNow(); });
        });
    }

    public string Address(ContainerPort p) => $"{RemoteHost ?? "localhost"}:{p.Host}";

    /// <summary>Copies the last 200 lines a container printed.</summary>
    public void CopyLogs(Container c)
    {
        if (IsSample || _busy.ContainsKey(c.Id)) return;
        var on = Docker.On(ContextName);
        Publish(() => _busy[c.Id] = "Reading logs");
        _ = Task.Run(async () =>
        {
            // The newest lines matter most, so those are kept when it's a lot.
            var o = Docker.Tool() is { } docker ? await Shell.Run(docker, [.. on, "logs", "--tail", "200", c.Id], limit: 1 << 20, keepEnd: true) : null;
            // Programs print to both; most servers use the second for everything.
            var text = o is { Ok: true } ? string.Join("\n", new[] { o.Out, o.Err }.Where(s => s.Length > 0)) : null;
            Publish(() =>
            {
                _busy.Remove(c.Id);
                if (text == null) Note.Say($"Couldn't read the logs of {c.Name}");
                else if (text.Length == 0) Note.Say($"{c.Name} hasn't printed anything", false);
                else if (_copy(text)) Note.Say($"Copied the last lines of {c.Name}", false);
                else Note.Say("The clipboard is busy. Try again");
            });
        });
    }

    public void StartDocker()
    {
        if (IsSample || App is not { } app) return;
        if (!_open(app)) { Note.Say("Docker didn't start"); return; }
        Note.Say("Starting Docker takes a minute", false, 40);
        foreach (var wait in new[] { 10, 25, 45 }) _ = Again(wait);
        async Task Again(int seconds) { await Task.Delay(TimeSpan.FromSeconds(seconds)); if (Active) RefreshNow(); }
    }

    // ---- Looks

    private void LoadSample()
    {
        Containers =
        [
            new("a", "orders-worker-1", "orders-worker", "running", "unhealthy", "Up 12 minutes (unhealthy)", [], "orders"), new("b", "orders-api-1", "orders-api", "running", "healthy", "Up 3 hours (healthy)", [new(8080, 8080)], "orders"),
            new("c", "orders-db-1", "postgres:17", "running", "", "Up 3 hours", [new(5432, 5432)], "orders"), new("d", "mailpit", "axllent/mailpit", "exited", "", "Exited (0) 2 days ago", []),
            new("e", "old-import", "python:3.14", "exited", "", "Exited (1) 3 weeks ago", []),
        ];
        (State, Updated) = (Phase.Ready, DateTime.UtcNow);
    }

    public override Glance Glance(DateTime now)
    {
        switch (State)
        {
            case Phase.Loading: return new("", "Looking…", Art: new Art.Icon("package"));
            case Phase.Missing: return new("", "Docker isn't installed", Art: new Art.Icon("package"));
            case Phase.NotRunning: return new("", "Docker isn't running", Art: new Art.Icon("moon"));
            case Phase.Failed: return new("", "Couldn't check Docker", Art: new Art.Icon("warning"));
        }
        var up = Containers.Count(c => c.State == "running");
        if (Containers.FirstOrDefault(c => c.Troubled) is { } bad)
            return new($"{up}", $"{CodePath.Short(bad.Name, 14)} {(bad.Health == "unhealthy" ? "unhealthy" : bad.State)}", Art: new Art.Dots(up, Containers.Count), Alert: true);
        if (Containers.Count == 0) return new("", "No containers", Art: new Art.Icon("package"));
        if (up == 0) return new("", "All stopped", Art: new Art.Icon("moon"));
        return new($"{up}", up == 1 ? "container running" : "containers running", Art: new Art.Dots(up, Containers.Count));
    }
}
