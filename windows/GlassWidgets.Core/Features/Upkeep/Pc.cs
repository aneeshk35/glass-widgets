using System.Text;

namespace GlassWidgets.Features.Upkeep;

/// <summary>A process told apart by its id and when it started, since Windows reuses ids.</summary>
/// <param name="Start">100-nanosecond steps since 1601, UTC, the way Windows counts.</param>
public readonly record struct ProcId(int Pid, long Start)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTime Started => Start > 0 && Start < 2650467743999999999 ? DateTime.FromFileTimeUtc(Start) : DateTime.UnixEpoch;
}

/// <summary>One look at a process.</summary>
/// <param name="Parent">The id of what started it. That one can be long gone, and its id taken by a stranger.</param>
/// <param name="Name">Without ".exe".</param>
/// <param name="Mine">Runs as this user, in this sign-in session. Only these have a path.</param>
/// <param name="Memory">What only it uses, like Task Manager counts.</param>
public sealed record Proc(ProcId Id, int Parent, string Name, bool Mine, string Path, TimeSpan Cpu, long Memory);

/// <summary>What these widgets need from Windows. The app brings the real one; tests bring made-up ones.</summary>
public interface IPc
{
    /// <summary>Every process, other people's too. Empty when Windows wouldn't say.</summary>
    IReadOnlyList<Proc> Processes();
    /// <summary>How a process of this user was started, or "" when that can't be read. Never kept or shown whole: it can hold keys.</summary>
    string CommandLine(ProcId id);
    bool IsAlive(ProcId id);
    /// <summary>Processes with a window on screen, and ones that at least have a hidden one.</summary>
    (HashSet<int> Visible, HashSet<int> Any) WindowOwners();
    /// <summary>Asks a program to close its windows, so it can offer to save. False when it isn't exactly this one any more.</summary>
    bool AskToClose(ProcId id, string path);
    /// <summary>Ends a process right away. False when it isn't exactly this one any more, isn't this user's, or belongs to Windows.</summary>
    bool End(ProcId id, string path);
    /// <summary>Ends a process this app started, and everything below it.</summary>
    bool EndTree(ProcId id);
    /// <summary>Brings the window a process lives in to the front. False when there's none to be found.</summary>
    bool Focus(ProcId id);
    /// <summary>A program's own name for itself: "Google Chrome".</summary>
    string? AppName(string path);
    /// <summary>Processor time of the whole PC so far, memory in use, and memory there is.</summary>
    (TimeSpan Cpu, long Memory, long Total)? Whole();
    /// <summary>0 to 1 on battery power; null when plugged in or without a battery.</summary>
    double? Battery();
    /// <summary>Stops the PC from going to sleep by itself, or lets it. False when Windows refused.</summary>
    bool StayAwake(bool on);
    /// <summary>Opens a terminal in a folder, running a program and its arguments if there are any.</summary>
    bool Terminal(string folder, params string[] command);
}

public static class Pc
{
    public static IPc Now { get; set; } = new Nothing();

    private sealed class Nothing : IPc
    {
        public IReadOnlyList<Proc> Processes() => [];
        public string CommandLine(ProcId id) => "";
        public bool IsAlive(ProcId id) => false;
        public (HashSet<int>, HashSet<int>) WindowOwners() => ([], []);
        public bool AskToClose(ProcId id, string path) => false;
        public bool End(ProcId id, string path) => false;
        public bool EndTree(ProcId id) => false;
        public bool Focus(ProcId id) => false;
        public string? AppName(string path) => null;
        public (TimeSpan, long, long)? Whole() => null;
        public double? Battery() => null;
        public bool StayAwake(bool on) => false;
        public bool Terminal(string folder, params string[] command) => false;
    }
}

/// <summary>Who started whom, and what may be touched.</summary>
public sealed class ProcTree
{
    public IReadOnlyList<Proc> All { get; }
    private readonly Dictionary<int, Proc> _byPid = [];

    public ProcTree(IReadOnlyList<Proc> all) { All = all; foreach (var p in all) _byPid[p.Id.Pid] = p; }

    public Proc? Find(ProcId id) => _byPid.TryGetValue(id.Pid, out var p) && p.Id == id ? p : null;

    /// <summary>Null when it's gone. A "parent" younger than its child only got the old one's id.</summary>
    public Proc? Parent(Proc p) => _byPid.TryGetValue(p.Parent, out var above) && above.Id.Pid != p.Id.Pid && above.Id.Start <= p.Id.Start ? above : null;

    /// <summary>Nearest first.</summary>
    public IEnumerable<Proc> Above(Proc p)
    {
        for (var (at, steps) = (Parent(p), 0); at != null && steps < 40; at = Parent(at), steps++) yield return at;
    }

    public IEnumerable<Proc> Children(Proc p) => All.Where(c => c.Parent == p.Id.Pid && Parent(c) == p);

    /// <summary>A process and all below it, itself first.</summary>
    public List<Proc> Family(Proc p)
    {
        List<Proc> all = [p];
        for (var i = 0; i < all.Count && all.Count < 2000; i++) all.AddRange(Children(all[i]).Where(c => !all.Contains(c)));
        return all;
    }
}

public static class Procs
{
    private static readonly HashSet<string> SystemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Registry", "Idle", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "svchost", "dwm", "explorer", "sihost", "fontdrvhost",
        "RuntimeBroker", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "ApplicationFrameHost", "TextInputHost", "ctfmon", "taskhostw", "conhost", "MsMpEng",
    };

    /// <summary>Part of Windows, someone else's, or this app: never offered for quitting.</summary>
    public static bool IsProtected(Proc p, int self, string? selfPath, string windows)
    {
        if (p.Id.Pid <= 4 || p.Id.Pid == self || !p.Mine || p.Path.Length == 0 || SystemNames.Contains(p.Name)) return true;
        return IsSelf(p, self, selfPath) || Folders.Inside(p.Path, windows);
    }

    public static bool IsProtected(Proc p) => IsProtected(p, Environment.ProcessId, Environment.ProcessPath, WindowsFolder);
    public static bool IsSelf(Proc p) => IsSelf(p, Environment.ProcessId, Environment.ProcessPath);
    private static bool IsSelf(Proc p, int self, string? selfPath) => p.Id.Pid == self || (selfPath != null && Folders.Same(p.Path, selfPath));

    private static readonly string WindowsFolder = Environment.GetFolderPath(Environment.SpecialFolder.Windows) is { Length: > 0 } w ? w : @"C:\Windows";

    // ---- What a runner runs

    private static readonly HashSet<string> Runners = new(StringComparer.OrdinalIgnoreCase) { "node", "bun", "deno", "python", "pythonw", "py", "ruby", "java", "javaw", "uv", "uvx", "npm", "npx" };

    /// <summary>"vite" rather than "node", and its project when that shows in the script's path.</summary>
    public static (string Name, string Project) Label(Proc p, Func<ProcId, string> commandLine)
    {
        if (!Runners.Contains(p.Name)) return (p.Name, "");
        var args = SplitCommandLine(commandLine(p.Id));
        return (Script(args) ?? p.Name, Project(args));
    }

    private static readonly HashSet<string> Plain = new(StringComparer.OrdinalIgnoreCase) { "index", "cli", "main", "server", "app", "__main__", "start" };
    private static readonly HashSet<string> Layers = new(StringComparer.OrdinalIgnoreCase) { "dist", "bin", "build", "lib", "src", "out", "cli" };

    /// <summary>The script a runner was given. Only file names are used, never other arguments, which can hold keys.</summary>
    public static string? Script(IReadOnlyList<string> args)
    {
        for (var i = 1; i < args.Count; i++)
        {
            var a = args[i];
            if (a == "-m" && i + 1 < args.Count) return args[i + 1];
            if (ScriptPath(a) is not { } path) continue;
            var parts = path.Split('/');
            var file = parts[^1];
            var dot = file.LastIndexOf('.');
            var bare = dot > 0 ? file[..dot] : file;
            // "…/some-package/dist/index.js" says more as "some-package".
            if (Plain.Contains(bare)) return parts[..^1].LastOrDefault(s => s.Length > 0 && s[^1] != ':' && !Layers.Contains(s)) ?? file;
            return dot > 0 ? bare : file;
        }
        return null;
    }

    private static string? ScriptPath(string a)
    {
        if (a.StartsWith('-') || a.Contains("://")) return null;
        var path = a.Replace('\\', '/');
        var isScript = new[] { ".js", ".mjs", ".cjs", ".ts", ".py", ".rb", ".jar" }.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));
        return isScript || path.Contains("/bin/") || path.Contains("/.bin/") ? path : null;
    }

    /// <summary>"storefront" for C:\code\storefront\node_modules\vite\bin\vite.js. "" when the path doesn't say.</summary>
    public static string Project(IReadOnlyList<string> args)
    {
        foreach (var path in args.Skip(1).Select(ScriptPath).OfType<string>())
        {
            var i = path.IndexOf("/node_modules/", StringComparison.OrdinalIgnoreCase);
            if (i > 0 && path[..i] is var root && !root.EndsWith("/npm", StringComparison.OrdinalIgnoreCase) && !root.Contains("npm-cache", StringComparison.OrdinalIgnoreCase)
                && !root.Contains("/nodejs", StringComparison.OrdinalIgnoreCase) && root.LastIndexOf('/') is > 0 and var s) return root[(s + 1)..];
            return "";
        }
        return "";
    }

    /// <summary>Takes a command line apart by the rules Windows programs use.</summary>
    public static List<string> SplitCommandLine(string line, int max = 24)
    {
        List<string> args = [];
        var i = 0;
        while (i < line.Length && args.Count < max)
        {
            while (i < line.Length && line[i] is ' ' or '\t') i++;
            if (i >= line.Length) break;
            var arg = new StringBuilder();
            var quoted = false;
            for (; i < line.Length && (quoted || line[i] is not (' ' or '\t')); i++)
            {
                // The program's own path has no escapes, and backslashes only count in front of a quote.
                if (line[i] == '\\' && args.Count > 0)
                {
                    var n = 0;
                    while (i < line.Length && line[i] == '\\') { n++; i++; }
                    if (i < line.Length && line[i] == '"') { arg.Append('\\', n / 2); if (n % 2 == 1) arg.Append('"'); else i--; }
                    else { arg.Append('\\', n); i--; }
                }
                else if (line[i] == '"') quoted = !quoted;
                else arg.Append(line[i]);
            }
            args.Add(arg.ToString());
        }
        return args;
    }
}
