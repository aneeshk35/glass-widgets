using System.Buffers.Binary;
using System.Net;

namespace GlassWidgets.Features.LocalCode;

/// <summary>A TCP port something accepts connections on, from Windows' own table.</summary>
public sealed record Listener(int Process, int Port, string Bound)
{
    /// <summary>Null when http://localhost reaches it, otherwise the one address it listens on.</summary>
    public string? Address => Bound is "" or "0.0.0.0" or "::" or "::1" || Bound.StartsWith("127.", StringComparison.Ordinal) ? null
        : Bound.Contains(':') ? $"[{Bound}]" : Bound;

    /// <summary>Reads what GetExtendedTcpTable returns: a count, then rows of numbers (24 bytes for IPv4, 56 for IPv6).</summary>
    public static List<Listener> Parse(ReadOnlySpan<byte> table, bool v6)
    {
        List<Listener> found = [];
        if (table.Length < 4) return found;
        var count = BinaryPrimitives.ReadUInt32LittleEndian(table);
        var size = v6 ? 56 : 24;
        for (var i = 0; i < count && 4 + (i + 1) * size <= table.Length; i++)
        {
            var row = table.Slice(4 + i * size, size);
            var address = new IPAddress(v6 ? row[..16] : row.Slice(4, 4)).ToString();
            // The port is in network order in the lower half of its number.
            var port = BinaryPrimitives.ReadUInt16BigEndian(row.Slice(v6 ? 20 : 8, 2));
            var process = (int)BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(v6 ? 52 : 20, 4));
            var next = new Listener(process, port, address);
            if (port > 0 && process > 4 && !found.Contains(next)) found.Add(next);
        }
        return found;
    }
}

public sealed record LocalServer(int Id, long Start, int Port, string? Address, string Folder, string What, bool IsService)
{
    /// <summary>Quitting it would end more than this row says, or could harm its data, so there's no Stop. This says why.</summary>
    public string? NoStop { get; init; }
    /// <summary>The command that stops it for good, when Windows runs it as a service and may start it again by itself.</summary>
    public string? StopCommand { get; init; }

    public string Process => $"{Id}-{Start}";
    public string Title(string home) => IsService ? What : CodePath.Project(Folder, home) ?? What;
    /// <summary>`Start` is in Windows' own count: tenths of a microsecond since 1601.</summary>
    public DateTime Started => Start > 0 ? DateTime.FromFileTimeUtc(Start) : DateTime.UtcNow;
    public string Url => $"{(IsService ? "" : "http://")}{Address ?? "localhost"}:{Port}";
    /// <summary>What "hide" remembers: survives a restart of the server.</summary>
    public string HideKey => $"{What} {Folder.ToLowerInvariant()}:{Port}";
}

/// <summary>A process that listens, with all there is to know about it.</summary>
public sealed record ServerCandidate(RunningProgram Program, IReadOnlyList<Listener> Sockets);

/// <summary>Tells the servers someone started from everything else on a PC that listens on a port.</summary>
public static class LocalServers
{
    private static readonly Dictionary<string, string> Services = new()
    {
        ["postgres"] = "Postgres", ["mysqld"] = "MySQL", ["mariadbd"] = "MariaDB", ["redis-server"] = "Redis", ["memurai"] = "Memurai", ["valkey-server"] = "Valkey",
        ["mongod"] = "MongoDB", ["memcached"] = "Memcached", ["clickhouse"] = "ClickHouse", ["etcd"] = "etcd", ["nats-server"] = "NATS", ["qdrant"] = "Qdrant", ["sqlservr"] = "SQL Server",
    };

    public static bool IsKnownService(string path) => Services.ContainsKey(RunningProgram.ProgramName(path).ToLowerInvariant());

    /// <summary>What npm packages are called, by the folder in node_modules that's running.</summary>
    private static readonly Dictionary<string, string> Packages = new()
    {
        ["next"] = "Next.js", ["nuxt"] = "Nuxt", ["nuxi"] = "Nuxt", ["@nuxt/cli"] = "Nuxt", ["astro"] = "Astro", ["storybook"] = "Storybook", ["@remix-run/dev"] = "Remix",
        ["@remix-run/serve"] = "Remix", ["@react-router/dev"] = "React Router", ["@react-router/serve"] = "React Router", ["vitepress"] = "VitePress", ["vite"] = "Vite",
        ["webpack"] = "webpack", ["webpack-cli"] = "webpack", ["webpack-dev-server"] = "webpack", ["@angular/cli"] = "Angular", ["gatsby"] = "Gatsby", ["gatsby-cli"] = "Gatsby",
        ["expo"] = "Expo", ["@expo/cli"] = "Expo", ["metro"] = "Metro", ["wrangler"] = "Wrangler", ["parcel"] = "Parcel", ["@11ty/eleventy"] = "Eleventy", ["@docusaurus/core"] = "Docusaurus",
        ["firebase-tools"] = "Firebase", ["http-server"] = "http-server", ["json-server"] = "json-server", ["serve"] = "serve", ["react-scripts"] = "React",
    };

    /// <summary>Matched against the names of the scripts and modules in a process's words, in this order.</summary>
    private static readonly (string Word, string Title)[] Frameworks =
    [
        ("next", "Next.js"), ("nuxt", "Nuxt"), ("nuxi", "Nuxt"), ("astro", "Astro"), ("storybook", "Storybook"), ("remix", "Remix"), ("remix-serve", "Remix"), ("react-router", "React Router"),
        ("react-router-serve", "React Router"), ("vitepress", "VitePress"), ("vite", "Vite"), ("webpack", "webpack"), ("webpack-dev-server", "webpack"), ("ng", "Angular"), ("gatsby", "Gatsby"),
        ("expo", "Expo"), ("metro", "Metro"), ("wrangler", "Wrangler"), ("parcel", "Parcel"), ("eleventy", "Eleventy"), ("docusaurus", "Docusaurus"), ("firebase", "Firebase"),
        ("http-server", "http-server"), ("json-server", "json-server"), ("serve", "serve"), ("runserver", "Django"), ("uvicorn", "Uvicorn"), ("waitress-serve", "Waitress"), ("hypercorn", "Hypercorn"),
        ("fastapi", "FastAPI"), ("flask", "Flask"), ("streamlit", "Streamlit"), ("jupyter-lab", "Jupyter"), ("jupyter-notebook", "Jupyter"), ("jupyter", "Jupyter"), ("http.server", "Python"),
        ("mkdocs", "MkDocs"), ("tensorboard", "TensorBoard"), ("mlflow", "MLflow"), ("puma", "Puma"), ("rails", "Rails"), ("jekyll", "Jekyll"),
    ];

    private static readonly Dictionary<string, string> Programs = new()
    {
        ["node"] = "Node", ["bun"] = "Bun", ["deno"] = "Deno", ["python"] = "Python", ["ruby"] = "Ruby", ["php"] = "PHP", ["java"] = "Java", ["javaw"] = "Java", ["dotnet"] = ".NET", ["hugo"] = "Hugo",
        ["caddy"] = "Caddy", ["nginx"] = "nginx", ["httpd"] = "Apache", ["erl"] = "Erlang", ["workerd"] = "Wrangler", ["go"] = "Go", ["perl"] = "Perl",
    };

    /// <summary>Where languages and databases get installed. Everything else in the folders for installed apps is an app's own part.</summary>
    private static readonly string[] Runtimes =
    [
        "nodejs", "nvm", "nvm4w", "fnm", "fnm_multishells", "volta", "pnpm", "bun", "deno", "dotnet", "python", "pythonsoftwarefoundation", "uv", "mise", "pyenv", "miniconda3", "anaconda3", "postgresql", "mysql", "mariadb",
        "mongodb", "redis", "memurai", "microsoft sql server", "java", "eclipse adoptium", "amazon corretto", "zulu", "go", "go-build", "ruby", "php", "nginx", "apache software foundation", "apache24",
        "erlang otp", "caddy", "hugo", "chocolatey", "wsl",
    ];

    private static readonly HashSet<string> Tools =
    [
        "claude", "codex", "gemini", "copilot", "glasswidgets", "adb", "watchman", "gopls", "rust-analyzer", "clangd", "omnisharp", "syncthing", "tailscaled", "epmd", "ollama",
        // They carry the ports of every container.
        "gvproxy", "win-sshproxy", "com.docker.backend", "com.docker.proxy", "vpnkit", "rancher-desktop", "electron",
    ];

    /// <summary>The program through which Windows passes on the ports of everything in Linux (WSL).</summary>
    public static bool IsLinuxRelay(string path) => RunningProgram.ProgramName(path).Equals("wslrelay", StringComparison.OrdinalIgnoreCase);
    private static bool IsSsh(string path) => RunningProgram.ProgramName(path).Equals("ssh", StringComparison.OrdinalIgnoreCase);

    /// <summary>Parts of Windows and of apps (editors, sync tools, Docker's own proxy) rather than servers someone started.</summary>
    public static bool IsHelper(string path)
    {
        if (path.Length == 0) return true;
        if (IsLinuxRelay(path) || IsSsh(path)) return false;
        var name = RunningProgram.ProgramName(path).ToLowerInvariant();
        if (Tools.Contains(name)) return true;
        var (_, parts) = CodePath.Split(path.ToLowerInvariant());
        if (parts.Count == 0 || parts[0] == "windows") return true;
        // Editors run servers for their extensions, and Claude Code listens on a port of its own.
        if (parts.Contains("extensions") && parts.Any(p => p.StartsWith('.')) || parts.Contains(".vscode-server")) return true;
        if (parts.IndexOf("claude") is >= 0 and var c && c + 1 < parts.Count && parts[c + 1] == "versions") return true;
        var app = InstallFolder(parts);
        if (app < 0) return false;
        // Windows Store packages have the maker's name in front: "pythonsoftwarefoundation.python.3.12_3.12.2800.0_x64__…".
        var maker = parts.Skip(app).Take(2).ToList();
        // Microsoft makes much more than Java.
        if (maker[0] == "microsoft") return !(maker.Count > 1 && maker[1].StartsWith("jdk", StringComparison.Ordinal));
        return !maker.Any(m => Runtimes.Any(r => m == r || m.StartsWith(r + ".", StringComparison.Ordinal) || m.StartsWith(r + "-", StringComparison.Ordinal) || IsVersionOf(m, r)));

        // "python312", "mysql server 8.4", "ruby34-x64", "mariadb 11.4"
        static bool IsVersionOf(string folder, string name) => folder.Length > name.Length && folder.StartsWith(name, StringComparison.Ordinal) && (char.IsAsciiDigit(folder[name.Length]) || folder[name.Length] == ' ');
    }

    /// <summary>Where the app's own folder starts in a path below Program Files and the like; -1 for a path anywhere else.</summary>
    private static int InstallFolder(List<string> parts)
    {
        if (parts[0] is "program files" or "program files (x86)" or "programdata") return parts.Count > 2 && parts[1] is "windowsapps" ? 2 : 1;
        var i = parts.IndexOf("appdata");
        if (i < 0 || i + 2 >= parts.Count) return -1;
        // go run builds into the folder for temporary files.
        return i + 3 < parts.Count && parts[i + 2] is "programs" or "temp" ? i + 3 : i + 2;
    }

    /// <summary>Null for tools that only listen for themselves.</summary>
    public static (string What, bool Service)? Describe(RunningProgram p)
    {
        var file = p.Name;
        var name = file.ToLowerInvariant();
        if (IsLinuxRelay(p.Path)) return ("Linux (WSL)", false);
        var args = CommandLine.Words(p.Command, 12);
        if (IsSsh(p.Path)) return (Tunnel(args).Host is { } host ? $"SSH to {host}" : "SSH", true);
        if (Services.TryGetValue(name, out var service)) return (service, true);

        var paths = args.Select(a => a.Replace('\\', '/').ToLowerInvariant()).ToList();
        if (paths.Any(a => new[] { "/claude-code/", "@openai/codex", "language-server", "/tsserver", "language_server" }.Any(a.Contains))) return null;
        foreach (var a in paths) if (Package(a) is { } package && Packages.TryGetValue(package, out var known)) return (known, false);
        var words = paths.Select(a =>
        {
            var word = a[(a.LastIndexOf('/') + 1)..];
            foreach (var end in new[] { ".js", ".mjs", ".cjs", ".ts", ".py", ".exe" }) if (word.EndsWith(end, StringComparison.Ordinal)) return word[..^end.Length];
            return word;
        }).ToList();
        foreach (var (word, title) in Frameworks) if (words.Contains(word)) return (title, false);
        var plain = new[] { "python", "ruby", "php" }.FirstOrDefault(l => name.StartsWith(l, StringComparison.Ordinal)) ?? name;
        if (Programs.TryGetValue(plain, out var program)) return (program, false);
        var path = p.Path.Replace('\\', '/').ToLowerInvariant();
        if (path.Contains("/go-build")) return ("Go", false);
        if (path.Contains("/target/debug/") || path.Contains("/target/release/")) return ("Rust", false);
        if (path.Contains("/bin/debug/net") || path.Contains("/bin/release/net")) return (".NET", false);
        return (file.Length == 0 ? "Server" : file, false);
    }

    /// <summary>"@angular/cli" out of "c:/x/node_modules/.bin/../@angular/cli/bin/ng.js"</summary>
    private static string? Package(string path)
    {
        var (_, parts) = CodePath.Split(path);
        var i = parts.LastIndexOf("node_modules");
        if (i < 0 || i + 1 >= parts.Count) return null;
        return parts[i + 1].StartsWith('@') && i + 2 < parts.Count ? $"{parts[i + 1]}/{parts[i + 2]}" : parts[i + 1];
    }

    /// <summary>The server an `ssh` command names, and whether it does nothing but pass ports on. Without a clear yes it
    /// may be someone's session.</summary>
    public static (string? Host, bool Only) Tunnel(IReadOnlyList<string> args)
    {
        string? host = null;
        var only = false;
        for (var i = 1; i < args.Count; i++)
        {
            var word = args[i];
            if (word.Length == 0) continue;
            if (word[0] != '-' || word.Length == 1)
            {
                if (host != null) return (host, false);     // a command to run there
                host = word[(word.LastIndexOf('@') + 1)..];
                continue;
            }
            if (word == "--") continue;
            for (var n = 1; n < word.Length; n++)
            {
                if (word[n] == 'N') only = true;
                if (!"BbcDEeFIiJLlmOoPpQRSWw".Contains(word[n])) continue;
                var value = n + 1 < word.Length ? word[(n + 1)..] : ++i < args.Count ? args[i] : "";
                if (word[n] == 'o' && value.Replace(' ', '=').Equals("sessiontype=none", StringComparison.OrdinalIgnoreCase)) only = true;
                break;
            }
        }
        return (host, only && host != null);
    }

    public static List<LocalServer> From(IReadOnlyList<ServerCandidate> candidates, string home)
    {
        var byPort = new Dictionary<int, List<(ServerCandidate C, Listener L)>>();
        foreach (var c in candidates)
        {
            var several = c.Sockets.Select(s => s.Port).Distinct().Count() > 1;
            foreach (var s in c.Sockets)
            {
                // Node's debugger sits next to the real port.
                if (s.Port is >= 9229 and <= 9240 && several) continue;
                if (!byPort.TryGetValue(s.Port, out var list)) byPort[s.Port] = list = [];
                list.Add((c, s));
            }
        }
        List<LocalServer> result = [];
        foreach (var (port, group) in byPort)
        {
            // Workers share their parent's socket: show the parent, since stopping it stops them all.
            var ids = group.Select(g => g.C.Program.Id).ToHashSet();
            var top = group.Where(g => !ids.Contains(g.C.Program.Parent)).ToList();
            // Two servers can have the same port on different addresses, such as 127.0.0.1 and ::1.
            List<(ServerCandidate C, List<Listener> Sockets)> owners = [];
            foreach (var (c, _) in (top.Count == 0 ? group : top).OrderBy(g => g.C.Program.Start).ThenBy(g => g.C.Program.Id))
            {
                var mine = group.Where(g => g.C.Program.Id == c.Program.Id).Select(g => g.L).ToList();
                if (owners.Any(o => o.C.Program.Id == c.Program.Id || o.Sockets.Any(a => mine.Any(b => a.Bound == b.Bound)))) continue;
                owners.Add((c, mine));
            }
            foreach (var (c, mine) in owners)
            {
                if (Describe(c.Program) is not var (what, service)) continue;
                var address = mine.Any(m => m.Address == null) ? null : mine[0].Address;
                if (address == null && owners.Count > 1)
                    address = Loopback([.. mine.Select(m => m.Bound)], [.. owners.Where(o => o.C != c).SelectMany(o => o.Sockets).Select(s => s.Bound)]);
                string? noStop = null;
                if (IsSsh(c.Program.Path))
                {
                    if (!Tunnel(CommandLine.Words(c.Program.Command)).Only || c.Sockets.Select(s => s.Port).Distinct().Count() > 1) noStop = "Other things may use this connection, so it can't be stopped here";
                }
                else if (IsLinuxRelay(c.Program.Path)) noStop = "It runs in Linux, so stop it there";
                // Windows has no polite way to ask another program's process to quit, and a database that's cut off may lose data.
                else if (service) noStop = "Stop it with its own tools, so its data stays in order";
                result.Add(new(c.Program.Id, c.Program.Start, port, address, c.Program.Folder.Length > 0 && !IsLinuxRelay(c.Program.Path) ? CodePath.Clean(c.Program.Folder) : "", what, service) { NoStop = noStop });
            }
        }
        return [.. result.OrderBy(s => s.IsService).ThenBy(s => CodePath.Project(s.Folder, home) == null).ThenByDescending(s => s.Start).ThenBy(s => s.Port)];
    }

    /// <summary>The address on this PC that leads to one of several servers with the same port. Null when only "localhost" is left.</summary>
    private static string? Loopback(List<string> bound, List<string> others)
    {
        if (bound.Contains("127.0.0.1")) return "127.0.0.1";
        if (bound.Contains("::1")) return "[::1]";
        if (bound.Contains("::") && !others.Contains("::1")) return "[::1]";
        return (bound.Contains("0.0.0.0") || bound.Contains("::")) && !others.Contains("127.0.0.1") ? "127.0.0.1" : null;
    }

    /// <summary>For PowerShell. Services need an administrator's window, which the button's tip says.</summary>
    public static string StopCommand(string service) => "Stop-Service " + Shell.Quote(service);

    /// <summary>The processes that end together with a server: itself, and the workers of the same program it started.</summary>
    public static List<RunningProgram> WithWorkers(RunningProgram server, IReadOnlyList<RunningProgram> all)
    {
        List<RunningProgram> found = [server];
        for (var i = 0; i < found.Count && found.Count < 200; i++)
            found.AddRange(all.Where(p => p.Parent == found[i].Id && p.Start >= found[i].Start && p.Name.Equals(server.Name, StringComparison.OrdinalIgnoreCase) && found.All(f => f.Id != p.Id)).ToList());
        return found;
    }
}
