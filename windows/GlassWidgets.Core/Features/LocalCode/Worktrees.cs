namespace GlassWidgets.Features.LocalCode;

/// <summary>Whether a worktree's folder can go. Safe means deleting it loses nothing; the text says why.</summary>
public sealed record Verdict(bool Safe, string Text)
{
    public static Verdict Go(string why) => new(true, why);
    public static Verdict Keep(string why) => new(false, why);
}

public sealed record WorktreeRow(string Path, string Repo, string Main, string GitDir, string Name, string? Branch, string Head, bool IsMain, bool Agent, Verdict Verdict);

/// <summary>Who is working where, taken at one moment.</summary>
/// <param name="Held">Whether some program, even an administrator's, has a folder open as its own.</param>
public sealed record Presence(IReadOnlyList<string> Agents, IReadOnlyList<(string Folder, string Name)> Others, Func<string, bool>? Held = null)
{
    public static readonly Presence Nobody = new([], []);

    public bool Agent(string folder) => Agents.Any(a => CodePath.IsInside(a, folder));
    public string? Process(string folder) => Others.FirstOrDefault(o => CodePath.IsInside(o.Folder, folder)) is { Name: not null } o ? o.Name : null;

    private static readonly HashSet<string> AgentNames = new(StringComparer.OrdinalIgnoreCase) { "claude", "codex", "gemini", "copilot", "opencode", "aider" };

    /// <summary>Sorts what's running into agents and everything else, leaving out this app and the git commands it runs itself.</summary>
    public static Presence From(IReadOnlyList<RunningProgram> programs, IReadOnlyList<string> busy, int me, Func<string, bool>? held)
    {
        var byId = new Dictionary<int, RunningProgram>();
        foreach (var p in programs) byId[p.Id] = p;
        bool Mine(RunningProgram p)
        {
            for (var hops = 0; hops < 8; hops++)
            {
                if (p.Id == me) return true;
                if (p.Name.ToLowerInvariant() is not ("git" or "gh" or "conhost" or "git-remote-https")) return false;
                if (p.Parent == me) return true;
                if (!byId.TryGetValue(p.Parent, out var up) || up.Start > p.Start) return false;
                p = up;
            }
            return false;
        }
        List<string> agents = [.. busy];
        List<(string, string)> others = [];
        foreach (var p in programs)
        {
            if (p.Folder.Length == 0 || Mine(p)) continue;
            if (IsAgent(p)) agents.Add(p.Folder); else others.Add((p.Folder, p.Name));
        }
        return new(agents, others, held);
    }

    public static bool IsAgent(RunningProgram p) => AgentNames.Contains(p.Name)
        || p.Command.Replace('\\', '/') is var c && (c.Contains("/@anthropic-ai/claude-code/", StringComparison.OrdinalIgnoreCase) || c.Contains("/@openai/codex", StringComparison.OrdinalIgnoreCase) || c.Contains("/@google/gemini-cli/", StringComparison.OrdinalIgnoreCase));
}

public static class Worktrees
{
    private static readonly HashSet<string> Terminals = new(StringComparer.OrdinalIgnoreCase) { "cmd", "powershell", "pwsh", "bash", "zsh", "sh", "fish", "nu", "WindowsTerminal", "conhost", "OpenConsole" };

    /// <summary>Whether deleting this folder would lose anything git knows about. When in doubt, keep.</summary>
    public static Verdict Judge(CodeTree tree, CodeRepo repo, Presence who)
    {
        if (tree.IsGone) return Verdict.Keep("folder is gone");
        if (who.Agent(tree.Path)) return Verdict.Keep("agent working here");
        if (tree.IsMain) return Verdict.Keep(tree.Changes > 0 ? $"main folder · {tree.Changes} changed" : "main folder");
        if (tree.IsLocked) return Verdict.Keep("locked");
        if (!tree.Checked) return Verdict.Keep("couldn't check");
        if (tree.Operation is { } op) return Verdict.Keep($"{op} not finished");
        if (tree.Changes > 0) return Verdict.Keep($"{tree.Changes} {(tree.Changes == 1 ? "file" : "files")} changed");
        if (!tree.HasCommits) return Verdict.Keep("no commits yet");
        if (who.Process(tree.Path) is { } name) return Verdict.Keep(Terminals.Contains(name) ? "open in a terminal" : $"in use by {name}");
        // Windows can't delete a folder some program works in, and would stop halfway.
        if (who.Held?.Invoke(tree.Path) == true) return Verdict.Keep("in use");
        if (tree is { PullMerged: true, Pull: { } pull }) return Verdict.Go($"#{pull.Number} merged");
        if (tree.InDefault) return Verdict.Go($"in {repo.DefaultBranch ?? "main"}");
        if (tree.Ahead == 0) return Verdict.Go(tree.Pull is { } p ? $"pushed · #{p.Number} open" : "pushed, not merged");
        return Verdict.Keep(tree.Ahead is { } ahead ? $"{ahead} not pushed" : "not merged");
    }

    public static List<WorktreeRow> Sorted(IEnumerable<WorktreeRow> rows) =>
        [.. rows.OrderBy(r => r.IsMain ? 3 : r.Verdict.Safe ? 0 : r.Agent ? 1 : 2).ThenBy(r => r.Repo, StringComparer.CurrentCultureIgnoreCase).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)];

    // ---- Files git ignores

    /// <summary>Things a build or an install makes again, so losing them is fine. Only names that can't mean anything else:
    /// "out", "logs" or "build" may just as well hold results that took days.</summary>
    private static readonly HashSet<string> Remade =
    [
        "node_modules", ".build", ".next", ".nuxt", ".svelte-kit", ".turbo", ".cache", ".parcel-cache", ".vite", "__pycache__", ".pytest_cache", ".mypy_cache", ".ruff_cache", ".venv", "venv", ".tox",
        ".nyc_output", "deriveddata", "pods", ".gradle", ".dart_tool", ".terraform", ".idea", ".vs", ".swiftpm", ".expo", ".output", "xcuserdata", ".ds_store", "next-env.d.ts", ".eslintcache", "thumbs.db",
        "desktop.ini", "settings.local.json", "npm-debug.log", "yarn-debug.log", "yarn-error.log", "pnpm-debug.log", "lerna-debug.log",
    ];
    /// <summary>Where compilers and bundlers put their work. What they write there is known by its kind.</summary>
    private static readonly HashSet<string> Built = ["build", "dist", "out", "target"];
    private static readonly string[] CompiledKinds = [".pyc", ".tsbuildinfo", ".swp", ".o", ".class", ".egg-info"], WebKinds = [".js", ".mjs", ".cjs", ".css", ".map", ".d.ts"],
        // What Visual Studio and dotnet leave in bin\Debug and x64\Release. A database the program made there isn't among them.
        WindowsKinds = [".dll", ".pdb", ".exe", ".obj", ".lib", ".exp", ".ilk", ".idb", ".tlog", ".res", ".deps.json", ".runtimeconfig.json", ".cache", ".lastbuildstate"];

    public static bool IsRemade(string path)
    {
        var parts = path.ToLowerInvariant().Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(Remade.Contains)) return parts[^1] != "settings.local.json" || (parts.Length > 1 && parts[^2] == ".claude");
        if (parts.Length == 0) return true;
        var last = parts[^1];
        bool Ends(string[] kinds) => kinds.Any(k => last.EndsWith(k, StringComparison.Ordinal));
        if (Ends(CompiledKinds)) return true;
        var above = parts[..^1];
        if (above.Any(p => p is "debug" or "release") && Ends(WindowsKinds)) return true;
        return above.Any(Built.Contains) && (last == "index.html" || Ends(WebKinds));
    }

    /// <summary>Whether the tool that filled a folder signed it: Cargo and others leave a standard tag, Composer, Go and NuGet their own files.</summary>
    private static bool IsSigned(string folder)
    {
        string[] marks = CodePath.Name(folder).ToLowerInvariant() switch { "vendor" => ["CACHEDIR.TAG", "autoload.php", "modules.txt"], "obj" => ["CACHEDIR.TAG", "project.assets.json"], _ => ["CACHEDIR.TAG"] };
        return marks.Any(m => File.Exists(CodePath.Join(folder, m)));
    }

    private const string Unsure = "couldn't check";

    /// <summary>`git worktree remove` also deletes ignored files without a word, so a .env that exists only here (or differs
    /// from the main folder's) means the folder isn't safe to delete.</summary>
    public static async Task<string?> OnlyHere(LocalGit git, string tree, string main)
    {
        var o = await git.Ask(tree, ["ls-files", "--others", "--ignored", "--exclude-standard", "--directory", "-z"], 60);
        if (!LocalGit.Sure(o)) return Unsure;
        // Files git was told to overlook (skip-worktree, assume-unchanged) can be changed without a word in its status.
        var overlooked = await git.Ask(tree, ["ls-files", "-v", "-z"], 60);
        if (!LocalGit.Sure(overlooked)) return Unsure;
        var count = 0;
        try
        {
            foreach (var entry in overlooked!.Out.Split('\0').Where(e => e.Length > 2 && (e[0] == 'S' || char.IsAsciiLetterLower(e[0]))))
                if (File.Exists(Here(entry[2..])) && Own(entry[2..])) return "has its own " + CodePath.Name(entry[2..]);
            foreach (var entry in o!.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!entry.EndsWith('/')) { if (!IsRemade(entry) && Own(entry)) return "has its own " + CodePath.Name(entry); continue; }
                var folder = entry[..^1];
                count = 0;
                if (Kept(folder, folder, 0) is { } why) return why;
            }
            return null;
        }
        catch (Exception e) when (CodePath.IsFileTrouble(e)) { return Unsure; }

        string Here(string relative) => CodePath.Join(tree, relative);

        bool Own(string relative) => CodePath.LinkTarget(Here(relative)) == null && !SameFile(Here(relative), CodePath.Join(main, relative));

        // Keys someone put inside a folder that's otherwise made again.
        string? Keys(string folder) => Directory.EnumerateFileSystemEntries(Here(folder), ".env*").Select(p => Path.GetFileName(p)!).FirstOrDefault(n => Own($"{folder}/{n}")) is { } n ? "has its own " + n : null;

        string? Kept(string top, string folder, int depth)
        {
            // What's behind a link lives somewhere else.
            if (CodePath.LinkTarget(Here(folder)) != null) return null;
            if (IsRemade(folder) || IsSigned(Here(folder))) return Keys(folder);
            if (depth > 60) return Unsure;
            foreach (var sub in new DirectoryInfo(Here(folder)).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
            {
                var path = $"{folder}/{sub.Name}";
                if (sub is DirectoryInfo) { if (Kept(top, path, depth + 1) is { } why) return why; continue; }
                if (IsRemade(path)) continue;
                if (++count > 200 || Own(path)) return "own files in " + CodePath.Name(top);
            }
            return null;
        }
    }

    private static bool SameFile(string a, string b)
    {
        var (one, two) = (new FileInfo(a), new FileInfo(b));
        if (!one.Exists || !two.Exists || one.Length != two.Length) return false;
        using FileStream x = Read(a), y = Read(b);
        byte[] left = new byte[64 << 10], right = new byte[64 << 10];
        while (true)
        {
            int n = x.ReadAtLeast(left, left.Length, false), m = y.ReadAtLeast(right, right.Length, false);
            if (n != m || !left.AsSpan(0, n).SequenceEqual(right.AsSpan(0, m))) return false;
            if (n < left.Length) return true;
        }
        static FileStream Read(string p) => new(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    // ---- Removing

    /// <summary>Where the work is after its folder has gone.</summary>
    public static string Kept(WorktreeRow row) => row.Branch != null ? "Its branch is still there."
        : row.Verdict.Text.StartsWith("in ", StringComparison.Ordinal) ? $"Its commits are {row.Verdict.Text}." : "Its commits are on the remote.";

    /// <summary>
    /// Checks everything again, then lets git do it, without --force, so git's own checks apply too. Returns what went wrong.
    /// `unlink` first takes away junctions that lead out of the folder: git on Windows may otherwise follow them and empty
    /// the folder they point at. It returns a problem, or null.
    /// </summary>
    public static async Task<string?> Remove(LocalGit git, WorktreeRow row, FolderAccess access, Func<Presence> presence, Func<string, string?> unlink)
    {
        var (repo, _) = await git.Inspect(row.GitDir, row.GitDir, access);
        if (repo == null) return $"Couldn't check {row.Name} again";
        if (repo.Trees.FirstOrDefault(t => CodePath.Same(t.Path, row.Path)) is not { } tree || tree.Head != row.Head) return $"{row.Name} has changed since";
        var verdict = Judge(tree, repo, presence());
        if (!verdict.Safe) return $"Kept {row.Name}: {verdict.Text}";
        if (await OnlyHere(git, tree.Path, repo.Main) is { } kept) return $"Kept {row.Name}: {kept}";
        if (unlink(tree.Path) is { } problem) return $"Kept {row.Name}: {problem}";
        if (await git.Ask(row.GitDir, ["worktree", "remove", "--", tree.Path], 600) is not { } o) return "Couldn't run git";
        if (o.TimedOut) return $"Removing {row.Name} took too long";
        if (o.Ok) return null;
        var reason = o.Err.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault()?.Replace("fatal: ", "").Replace("error: ", "");
        return "git: " + (reason ?? "no reason given");
    }
}

public sealed class WorktreesStore : WidgetStore
{
    private readonly Func<Presence> _presence;
    private readonly Func<string, string?> _unlink;
    private readonly HashSet<string> _removing = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<WorktreeRow> Rows { get; private set; } = [];
    public CodeScan? Scan { get; private set; }
    public PassingNote Note { get; }

    public WorktreesStore(bool sample, Func<Presence> presence, Func<string, string?> unlink) : base(sample, "worktrees")
    {
        (_presence, _unlink) = (presence, unlink);
        Note = new(this);
        if (sample) LoadSample();
        else LocalFolders.Changed += () => { Publish(() => { }); if (Active) RefreshNow(); };
    }

    public override TimeSpan Interval => TimeSpan.FromSeconds(120);

    public bool IsRemoving(WorktreeRow r) => _removing.Contains(r.Path);
    public int Safe => Rows.Count(r => r.Verdict.Safe && !IsRemoving(r));
    public int Linked => Rows.Count(r => !r.IsMain);

    public override async Task Refresh()
    {
        var saved = LocalFolders.Saved;
        var scan = await LocalGit.Shared.Scan(saved, _presence().Agents);
        // Again, since a first scan of many projects takes a while.
        var who = _presence();
        List<WorktreeRow> next = [];
        foreach (var repo in scan.Repos.Where(r => !saved.Hides(r.Main) && r.Trees.Any(t => !t.IsMain)))
            foreach (var tree in repo.Trees.Where(t => !t.IsBare))
            {
                var verdict = Worktrees.Judge(tree, repo, who);
                if (verdict.Safe && await Worktrees.OnlyHere(LocalGit.Shared, tree.Path, repo.Main) is { } kept) verdict = Verdict.Keep(kept);
                next.Add(new(tree.Path, repo.Name, repo.Main, repo.GitDir, tree.Branch ?? CodePath.Name(tree.Path), tree.Branch, tree.Head, tree.IsMain, who.Agent(tree.Path), verdict));
            }
        next = Worktrees.Sorted(next);
        Publish(() => { (Rows, Scan) = (next, scan); LocalFolders.Found(scan.Repos); });
    }

    public void Remove(WorktreeRow row)
    {
        if (IsSample || row.IsMain || !row.Verdict.Safe || IsRemoving(row)) return;
        Publish(() => _removing.Add(row.Path));
        var access = FolderAccess.Here(LocalFolders.Saved);
        _ = Task.Run(async () =>
        {
            string? problem;
            try { problem = await Worktrees.Remove(LocalGit.Shared, row, access, _presence, _unlink); }
            catch (Exception e) { Log.Error("Worktrees.Remove", e); problem = $"Couldn't remove {row.Name}"; }
            LocalGit.Shared.Forget();
            Publish(() =>
            {
                _removing.Remove(row.Path);
                if (problem == null) Rows = [.. Rows.Where(r => r.Path != row.Path)];
                Note.Say(problem ?? $"Removed {row.Name}. {Worktrees.Kept(row)}", problem != null, 10);
                RefreshNow();
            });
        });
    }

    private void LoadSample()
    {
        static WorktreeRow Row(string repo, string name, Verdict v, bool main = false, bool agent = false) =>
            new($@"C:\Users\me\code\{repo}-{name}", repo, $@"C:\Users\me\code\{repo}", "", name, name, "", main, agent, v);
        Rows =
        [
            Row("storefront", "fix-cart-total", Verdict.Go("#212 merged")), Row("storefront", "search-index", Verdict.Go("in main")), Row("orders", "webhook-retries", Verdict.Keep("agent working here"), agent: true),
            Row("storefront", "new-checkout", Verdict.Keep("3 files changed")), Row("orders", "main", Verdict.Keep("main folder"), main: true), Row("storefront", "main", Verdict.Keep("main folder"), main: true),
        ];
        Scan = new() { Repos = [new("", @"C:\Users\me\code\storefront")] };
    }

    public override Glance Glance(DateTime now)
    {
        if (Scan is not { } scan) return new("", "Looking…", Art: new Art.Icon("folder"));
        if (LocalGlances.Missing(scan) is { } missing) return missing;
        if (Linked == 0)
            return scan.Caveat != null ? new("", "Couldn't check", Art: new Art.Icon("question")) : scan.Unseen > 0 ? new("", $"{scan.Unseen} not checked", Art: new Art.Icon("folder"))
                : new("", "No extra worktrees", Art: new Art.Icon("folder"));
        if (Safe > 0) return new($"{Safe}", "safe to delete", Art: new Art.Dots(Safe, Linked));
        return new($"{Linked}", Linked == 1 ? "worktree in use" : "worktrees in use", Art: new Art.Dots(0, Linked));
    }
}

public static class LocalGlances
{
    public static Glance? Missing(CodeScan scan) => scan.Missing switch
    {
        CodeScan.Lack.Git => new("", "Git isn't installed", Art: new Art.Icon("question")),
        CodeScan.Lack.None => null,
        _ => new("", "Choose your projects", Art: new Art.Icon("folderOpen")),
    };
}
