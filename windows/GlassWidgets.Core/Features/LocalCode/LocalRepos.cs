using System.Text;
using System.Text.Json;

namespace GlassWidgets.Features.LocalCode;

// Which projects the Worktree Board and Unpushed Work look at, and what git says about them.
// Projects come from the folders Claude Code and Codex worked in, plus ones the person adds.

/// <summary>The person's choices, shared by both widgets.</summary>
public sealed record FolderChoice
{
    public string[] Added { get; init; } = [];
    /// <summary>They clicked "Include projects in OneDrive".</summary>
    public bool IncludeCloud { get; init; }
    /// <summary>Projects they don't want to see, by main folder.</summary>
    public string[] Hidden { get; init; } = [];

    public bool Hides(string main) => Hidden.Any(h => CodePath.Same(h, main));
    /// <summary>Whether a scan made for one also answers the other. (Hiding a project doesn't change what's looked at.)</summary>
    public bool LooksLike(FolderChoice o) => IncludeCloud == o.IncludeCloud && Added.SequenceEqual(o.Added);
}

public static class LocalFolders
{
    private const string Key = "feature.localCode.folders";
    private static FolderChoice? _saved;

    public static FolderChoice Saved => _saved ??= Prefs.Get(Key, new FolderChoice());
    /// <summary>Projects the last scan found, for the list in the options. UI thread.</summary>
    public static IReadOnlyList<(string Name, string Path)> Known { get; private set; } = [];
    /// <summary>A choice changed. UI thread.</summary>
    public static event Action? Changed;

    public static void Change(Func<FolderChoice, FolderChoice> edit)
    {
        var next = edit(Saved);
        _saved = next;
        Prefs.Set(Key, next);
        Changed?.Invoke();
    }

    public static void Found(IEnumerable<CodeRepo> repos) => Known = [.. repos.Select(r => (r.Name, r.Main)).OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)];
}

public sealed record CodeTree(string Path)
{
    public string Head { get; set; } = "";
    /// <summary>Null when no branch is checked out.</summary>
    public string? Branch { get; set; }
    public bool IsMain { get; set; }
    public bool IsBare { get; set; }
    public bool IsLocked { get; set; }
    /// <summary>Its folder no longer exists.</summary>
    public bool IsGone { get; set; }
    /// <summary>git answered for this folder. When false, none of the rest is known.</summary>
    public bool Checked { get; set; }
    public int Changes { get; set; }
    public DateTime? ChangedSince { get; set; }
    /// <summary>Commits that aren't on any remote. Null when this project has no remote.</summary>
    public int? Ahead { get; set; }
    public DateTime? AheadSince { get; set; }
    public bool HasUpstream { get; set; }
    /// <summary>Part of the project's main branch (named in <see cref="CodeRepo.DefaultBranch"/>).</summary>
    public bool InDefault { get; set; }
    public CodePull? Pull { get; set; }
    /// <summary>"rebase", "merge"… left half done.</summary>
    public string? Operation { get; set; }

    public bool HasCommits => Head.Any(c => c != '0');
    /// <summary>The branch was merged by a pull request, whatever the merge method was.</summary>
    public bool PullMerged => Pull?.State == "MERGED" && Pull.Head == Head;
}

public sealed record CodePull(int Number, string State, string Branch, string Head);

public sealed record CodeRepo(string GitDir, string Main)
{
    public string? DefaultBranch { get; set; }
    public bool HasRemote { get; set; }
    public List<CodeTree> Trees { get; set; } = [];
    /// <summary>Commits on branches that no folder has checked out, and that aren't on any remote.</summary>
    public int StrayCommits { get; set; }
    public int StrayBranches { get; set; }
    public DateTime? StraySince { get; set; }
    /// <summary>Worktrees in folders that weren't looked at.</summary>
    public int SkippedTrees { get; set; }

    public string Name => CodePath.Name(Main) is var n && n.EndsWith(".git", StringComparison.OrdinalIgnoreCase) && n.Length > 4 ? n[..^4] : CodePath.Name(Main);
}

public sealed record CodeScan
{
    public enum Lack { None, Git, Ask, Blocked, Projects }

    public List<CodeRepo> Repos { get; init; } = [];
    /// <summary>Folders in OneDrive that weren't looked at.</summary>
    public int Skipped { get; set; }
    /// <summary>Folders on network drives, USB sticks and the like that weren't looked at.</summary>
    public int Elsewhere { get; set; }
    /// <summary>Folders Windows refused to show.</summary>
    public List<string> Blocked { get; init; } = [];
    /// <summary>Projects git couldn't read, by name.</summary>
    public List<string> Failed { get; init; } = [];
    /// <summary>Those of them git won't touch because their folder belongs to another account.</summary>
    public int Untrusted { get; set; }
    public bool GitMissing { get; set; }

    /// <summary>What to say when there are no projects at all.</summary>
    public Lack Missing => GitMissing ? Lack.Git : Repos.Count > 0 || Failed.Count > 0 ? Lack.None : Blocked.Count > 0 ? Lack.Blocked : Skipped > 0 ? Lack.Ask : Lack.Projects;

    private int SkippedTrees => Repos.Sum(r => r.SkippedTrees);
    /// <summary>Folders that weren't looked at, so nothing can be said about them.</summary>
    public int Unseen => Skipped + Elsewhere > 0 ? Skipped + Elsewhere : SkippedTrees;
    public string Projects => Repos.Count == 1 ? "1 project" : $"{Repos.Count} projects";

    /// <summary>Said quietly under the list while those folders are left out.</summary>
    public string? LeftOut
    {
        get
        {
            if (Unseen == 0) return null;
            if (Skipped + Elsewhere == 0) return $"{Unseen} {(Unseen == 1 ? "worktree" : "worktrees")} in other folders not checked";
            var place = Elsewhere == 0 ? " in OneDrive" : Skipped == 0 ? " on other drives" : "";
            return $"{Unseen} {(Unseen == 1 ? "folder" : "folders")}{place} not checked";
        }
    }

    /// <summary>One line about what couldn't be looked at.</summary>
    public string? Caveat
    {
        get
        {
            if (Blocked.Count > 0) return $"Windows won't show {CodePath.Name(Blocked[0])}";
            var why = Untrusted > 0 && Untrusted == Failed.Count ? ": another account's folder" : "";
            if (Failed.Count == 1) return $"Couldn't check {Failed[0]}{why}";
            if (Failed.Count > 1) return $"Couldn't check {Failed.Count} projects";
            var trees = Repos.Sum(r => r.Trees.Count(t => t is { Checked: false, IsBare: false, IsGone: false }));
            return trees > 0 ? $"Couldn't check {trees} {(trees == 1 ? "folder" : "folders")}" : null;
        }
    }
}

/// <summary>Which folders may be looked at without asking.</summary>
public sealed record FolderAccess(FolderChoice Saved, string Home, IReadOnlyList<string> Cloud, Func<string, FolderAccess.Drive> DriveOf)
{
    public enum Answer { Yes, Ask, No, Absent }
    public enum Drive { Local, Other, Absent }

    public static FolderAccess Here(FolderChoice saved)
    {
        // Reading there can make OneDrive download files that are only online, so it waits for a yes.
        var cloud = new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }.Select(Environment.GetEnvironmentVariable).OfType<string>().Where(CodePath.IsFull)
            .Append(CodePath.Join(AppPaths.Home, "iCloudDrive")).Select(CodePath.Clean).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new(saved, CodePath.Clean(AppPaths.Home), cloud, KindOf);
    }

    private static Drive KindOf(string root)
    {
        if (root.StartsWith(@"\\", StringComparison.Ordinal)) return Drive.Other;
        try
        {
            // The type is known without waking the drive up or waiting for the network.
            return new DriveInfo(root).DriveType switch { DriveType.Fixed or DriveType.Ram => Drive.Local, DriveType.Unknown or DriveType.NoRootDirectory => Drive.Absent, _ => Drive.Other };
        }
        catch (Exception e) when (CodePath.IsFileTrouble(e)) { return Drive.Absent; }
    }

    private bool IsElsewhere(string path) => DriveOf(CodePath.Split(path).Root) != Drive.Local;

    /// <summary>Where a path really leads, reading only links outside those places.</summary>
    public string Resolved(string path) => CodePath.Resolve(path, p => IsElsewhere(p) || Cloud.Any(c => CodePath.IsInside(p, c)));

    public Answer Check(string path)
    {
        var real = Resolved(path);
        var drive = DriveOf(CodePath.Split(real).Root);
        if (drive == Drive.Absent) return Answer.Absent;
        if (Saved.Added.Any(a => CodePath.IsInside(real, a) || CodePath.IsInside(path, a))) return Answer.Yes;
        if (drive == Drive.Other) return Answer.No;
        return Cloud.Any(c => CodePath.IsInside(real, c)) && !Saved.IncludeCloud ? Answer.Ask : Answer.Yes;
    }
}

/// <summary>Runs git for both widgets, so turning on both doesn't double the work.</summary>
public sealed class LocalGit
{
    public delegate Task<Shell.Output?> Runner(string folder, string[] args, double timeout);

    public static readonly LocalGit Shared = new(Run);

    private readonly Runner _git;
    private readonly Lock _gate = new();
    private (FolderChoice Saved, DateTime At, CodeScan Scan)? _last;
    private (FolderChoice Saved, Task<CodeScan> Task)? _running;
    private int _turn;
    private readonly Dictionary<string, (DateTime At, List<CodePull>? List)> _pulls = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Answers about projects nobody has touched for weeks, by git folder.</summary>
    private readonly Dictionary<string, (FolderChoice Saved, DateTime Touched, DateTime At, CodeRepo Repo)> _idle = new(StringComparer.OrdinalIgnoreCase);
    private readonly AgentLogs _logs = new();

    public LocalGit(Runner git) => _git = git;

    /// <summary>Longer answers are cut off here.</summary>
    internal const int Most = 16 << 20;

    private static Task<Shell.Output?> Run(string folder, string[] args, double timeout) =>
        // A file-watching helper the project may have set up must not start because a widget looked. Agents nest folders deep, past Windows' old limit.
        Shell.Run("git", ["-C", folder, "-c", "core.fsmonitor=false", "-c", "core.longpaths=true", .. args], env: new() { ["LC_ALL"] = "C" }, timeout: timeout, limit: Most);

    // ---- Whole scan

    /// <param name="live">Folders agents are working in now.</param>
    public Task<CodeScan> Scan(FolderChoice saved, IReadOnlyList<string> live, double maxAge = 45)
    {
        lock (_gate)
        {
            if (_last is { } last && last.Saved.LooksLike(saved) && (DateTime.UtcNow - last.At).TotalSeconds < maxAge) return Task.FromResult(last.Scan);
            if (_running is { } running && running.Saved.LooksLike(saved) && !running.Task.IsCompleted) return running.Task;
            var turn = _turn;
            var task = Task.Run(async () =>
            {
                var scan = await Fresh(saved, live);
                lock (_gate) if (turn == _turn) _last = (saved, DateTime.UtcNow, scan);
                return scan;
            });
            _running = (saved, task);
            return task;
        }
    }

    /// <summary>Something was removed. A scan that's still running saw things as they were before, so its answer isn't kept.</summary>
    public void Forget() { lock (_gate) { _turn++; _last = null; _running = null; _idle.Clear(); } }

    private async Task<CodeScan> Fresh(FolderChoice saved, IReadOnlyList<string> live)
    {
        var result = new CodeScan();
        if (Shell.Which("git") == null) { result.GitMissing = true; return result; }
        var access = FolderAccess.Here(saved);
        var roots = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);     // git folder -> a folder in the project
        HashSet<string> skipped = new(StringComparer.OrdinalIgnoreCase), elsewhere = new(StringComparer.OrdinalIgnoreCase);
        void Add(string folder) { if (Root(folder, access) is var (root, gitDir)) roots.TryAdd(gitDir, root); }

        // Scratch folders come and go, and installed programs aren't projects.
        var temporary = new[] { Path.GetTempPath(), Environment.GetFolderPath(Environment.SpecialFolder.Windows), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) }.Where(p => p.Length > 0).ToList();
        foreach (var folder in _logs.Folders().Concat(live).Where(CodePath.IsFull).Select(CodePath.Clean).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (temporary.Any(t => CodePath.IsInside(folder, t))) continue;
            switch (access.Check(folder))
            {
                case FolderAccess.Answer.Yes: Add(folder); break;
                // Asking whether it's there downloads nothing.
                case FolderAccess.Answer.Ask: if (Directory.Exists(folder)) skipped.Add(folder); break;
                case FolderAccess.Answer.No: elsewhere.Add(folder); break;
            }
        }
        foreach (var folder in saved.Added)
        {
            List<string> names;
            try { names = [.. Directory.EnumerateDirectories(folder).Take(2000).Select(d => Path.GetFileName(d)!).Order(StringComparer.OrdinalIgnoreCase)]; }
            catch (Exception e) when (CodePath.IsFileTrouble(e)) { if (Directory.Exists(folder)) result.Blocked.Add(folder); continue; }
            if (Root(folder, access) is not null) { Add(folder); continue; }
            foreach (var name in names.Where(n => !n.StartsWith('.')).Take(400))
                if (Path.Exists(Path.Combine(folder, name, ".git"))) Add(CodePath.Join(CodePath.Clean(folder), name));
        }
        result.Skipped = skipped.Count;
        result.Elsewhere = elsewhere.Count;

        using var slots = new SemaphoreSlim(3);
        var found = await Task.WhenAll(roots.Select(async r =>
        {
            await slots.WaitAsync();
            try { return (Root: r.Value, Answer: await Repo(r.Key, r.Value, access, live)); }
            finally { slots.Release(); }
        }));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (root, (repo, untrusted)) in found)
        {
            if (repo == null) { result.Failed.Add(CodePath.Name(root)); if (untrusted) result.Untrusted++; }
            else if (seen.Add(repo.Main)) result.Repos.Add(repo);
        }
        result.Failed.Sort(StringComparer.CurrentCultureIgnoreCase);
        return result;
    }

    // ---- Finding projects

    /// <summary>The project a folder belongs to and that project's git folder. Reads one small file at most.</summary>
    public static (string Root, string GitDir)? Root(string folder, FolderAccess access)
    {
        var path = access.Resolved(folder);
        // Never the home folder itself: asking git about it would read everything in it.
        while (CodePath.Split(path).Parts.Count > 0 && !CodePath.IsInside(access.Home, path))
        {
            var dot = CodePath.Join(path, ".git");
            if (Directory.Exists(dot)) return (path, dot);
            if (FirstLine(dot) is { } text && CommonDir(text, path) is { } gitDir && access.Check(gitDir) == FolderAccess.Answer.Yes && Directory.Exists(gitDir)) return (path, gitDir);
            path = CodePath.Parent(path);
        }
        return null;
    }

    private static string? FirstLine(string file)
    {
        try { return File.Exists(file) ? File.ReadLines(file).FirstOrDefault() : null; }
        catch (Exception e) when (CodePath.IsFileTrouble(e)) { return null; }
    }

    /// <summary>Where a `.git` file ("gitdir: …") leads.</summary>
    private static string? Link(string? line, string folder)
    {
        if (line == null || !line.StartsWith("gitdir: ", StringComparison.Ordinal)) return null;
        var target = line[8..].Trim();
        return target.Length == 0 ? null : CodePath.Clean(CodePath.IsFull(target) ? target : CodePath.Join(folder, target));
    }

    /// <summary>The shared git folder a worktree's `.git` file leads to. Null for a submodule, whose project is further up.</summary>
    public static string? CommonDir(string text, string folder)
    {
        if (Link(text.Split('\n')[0], folder) is not { } target) return null;
        var above = CodePath.Parent(target);
        return CodePath.Name(above).Equals("worktrees", StringComparison.OrdinalIgnoreCase) ? CodePath.Parent(above) : null;
    }

    // ---- One project

    private sealed class Refs
    {
        public readonly List<(string Name, string Oid, string Upstream)> Heads = [];
        public readonly Dictionary<string, string> Remotes = [];
        public string? RemoteHead;
    }

    /// <summary>Asks git, except about a project untouched for two weeks: that one is only checked once an hour.</summary>
    private async Task<(CodeRepo? Repo, bool Untrusted)> Repo(string gitDir, string root, FolderAccess access, IReadOnlyList<string> live)
    {
        DateTime? touched = Touched(gitDir);
        var now = DateTime.UtcNow;
        lock (_gate)
            if (_idle.TryGetValue(gitDir, out var known) && known.Saved.LooksLike(access.Saved) && known.Touched == touched && (now - known.At).TotalHours < 1
                && !live.Any(f => known.Repo.Trees.Any(t => CodePath.IsInside(f, t.Path)))) return (known.Repo, false);
        var (repo, untrusted) = await Inspect(gitDir, root, access);
        lock (_gate)
        {
            _idle.Remove(gitDir);
            if (repo != null && repo.Trees.All(t => t.Checked || t.IsBare || t.IsGone) && touched is { } at && (now - at).TotalDays > 14) _idle[gitDir] = (access.Saved, at, now, repo);
        }
        return (repo, untrusted);
    }

    /// <summary>When git last wrote something about a project or one of its worktrees. Null when that can't be told.</summary>
    public static DateTime? Touched(string gitDir)
    {
        try
        {
            var trees = Path.Combine(gitDir, "worktrees");
            List<string> dirs = [gitDir];
            if (Directory.Exists(trees)) dirs.AddRange(Directory.EnumerateDirectories(trees).Take(500));
            var files = dirs.Concat(dirs.SelectMany(d => new[] { "HEAD", "index", "logs/HEAD" }.Select(f => Path.Combine(d, f))))
                .Concat(new[] { "FETCH_HEAD", "packed-refs", "config", "refs/heads", "refs/remotes/origin", "worktrees" }.Select(f => Path.Combine(gitDir, f)));
            return files.Where(Path.Exists).Select(File.GetLastWriteTimeUtc).DefaultIfEmpty().Max() is var t && t == default ? null : t;
        }
        catch (Exception e) when (CodePath.IsFileTrouble(e)) { return null; }
    }

    /// <summary>git answered in full, and saw everything: what it can't open it only mentions on the side, and then calls the rest clean.</summary>
    public static bool Sure(Shell.Output? o) => o is { Ok: true, Out.Length: < Most } && !new[] { "could not open directory", "Permission denied", "Filename too long", "failed to" }.Any(o.Err.Contains);

    /// <summary>git's refusal to read a folder that belongs to another account ("detected dubious ownership").</summary>
    public static bool IsUntrusted(Shell.Output? o) => o is { Ok: false } && (o.Err.Contains("dubious ownership") || o.Err.Contains("safe.directory"));

    /// <summary>No project when git can't read it.</summary>
    public async Task<(CodeRepo? Repo, bool Untrusted)> Inspect(string gitDir, string root, FolderAccess access)
    {
        var text = await _git(root, ["worktree", "list", "--porcelain", "-z"], 30);
        if (IsUntrusted(text)) return (null, true);
        List<CodeTree> trees;
        if (text is { Ok: true }) trees = ParseWorktrees(text.Out, '\0');
        // git before 2.36 has no -z here.
        else if (await _git(root, ["worktree", "list", "--porcelain"], 30) is { Ok: true } lines) trees = ParseWorktrees(lines.Out, '\n');
        else return (null, false);
        if (trees.Count == 0) return (null, false);
        var first = trees[0];
        var repo = new CodeRepo(gitDir, first.IsBare && CodePath.Name(first.Path) == ".bare" ? CodePath.Parent(first.Path) : first.Path);
        var all = trees.Count;
        trees = [.. trees.Where(t => access.Check(t.Path) == FolderAccess.Answer.Yes)];
        repo.SkippedTrees = all - trees.Count;

        if (await _git(root, ["for-each-ref", "--format=%(refname) %(objectname) %(symref) %(upstream)", "refs/heads", "refs/remotes"], 30) is not { Ok: true } list) return (null, false);
        var refs = ParseRefs(list.Out);
        var remoteOids = refs.Remotes.Values.ToHashSet();
        // 1 means there are none.
        if (await _git(root, ["config", "--get-regexp", @"^remote\..*\.url$"], 30) is not { TimedOut: false, Status: 0 or 1 } urls) return (null, false);
        repo.HasRemote = urls.Out.Length > 0;

        // The main branch, here and on the server.
        List<(string Name, string Oid)> mains = [];
        if (refs.RemoteHead is { } head && refs.Remotes.TryGetValue(head, out var oid)) mains.Add((head, oid));
        foreach (var name in new[] { "main", "master" })
            if (mains.Count == 0 && refs.Remotes.TryGetValue("refs/remotes/origin/" + name, out var o)) mains.Add(("refs/remotes/origin/" + name, o));
        var shortName = mains.Count > 0 ? mains[0].Name.Split('/', 4)[^1] : null;
        foreach (var name in shortName != null ? [shortName] : new[] { "main", "master" })
            if (refs.Heads.FirstOrDefault(h => h.Name == name) is { Name: not null } h) { mains.Add((h.Name, h.Oid)); break; }
        repo.DefaultBranch = shortName ?? (mains.Count > 0 ? mains[0].Name : null);

        foreach (var t in trees.Where(t => t is { IsBare: false, IsGone: false })) await Fill(t, refs, remoteOids, mains, repo.HasRemote);

        // Ask GitHub only about branches git itself can't place.
        var used = trees.Select(t => t.Branch).OfType<string>().ToHashSet();
        var stray = refs.Heads.Where(h => !used.Contains(h.Name) && !remoteOids.Contains(h.Oid) && mains.All(m => m.Oid != h.Oid)
            // Its branch on the server is gone, so it was pushed once and most likely merged there.
            && (h.Upstream.Length == 0 || refs.Remotes.ContainsKey(h.Upstream))).ToList();
        var open = trees.Any(t => t is { Checked: true, IsMain: false, Branch: not null, InDefault: false }) || trees.Any(t => t is { Ahead: > 0, Branch: not null }) || stray.Count > 0;
        if (open && urls.Out.Contains("github", StringComparison.OrdinalIgnoreCase) && await PullRequests(gitDir, root) is { } pulls)
        {
            foreach (var t in trees.Where(t => t.Branch != null))
                t.Pull = pulls.FirstOrDefault(p => p.Branch == t.Branch && p.Head == t.Head && p.State == "MERGED") ?? pulls.FirstOrDefault(p => p.Branch == t.Branch && p.State == "OPEN");
            stray.RemoveAll(h => pulls.Any(p => p.Branch == h.Name && p.Head == h.Oid && p.State == "MERGED"));
        }
        if (repo.HasRemote && stray.Count > 0)
        {
            var heads = trees.Where(t => t.HasCommits).Select(t => "^" + t.Head);
            if (await _git(root, ["rev-list", "--timestamp", .. stray.Take(200).Select(h => h.Oid), .. heads, "--not", "--remotes"], 30) is { Ok: true } commits
                && ParseStamps(commits.Out) is { Count: > 0 } stamps) (repo.StrayCommits, repo.StraySince, repo.StrayBranches) = (stamps.Count, stamps.Oldest, stray.Count);
        }
        repo.Trees = trees;
        return (repo, false);
    }

    private async Task Fill(CodeTree tree, Refs refs, HashSet<string> remoteOids, List<(string Name, string Oid)> mains, bool hasRemote)
    {
        var status = await _git(tree.Path, ["status", "--porcelain=v2", "--branch", "-z", "--untracked-files=normal"], 60);
        if (!Sure(status)) return;
        var paths = ParseStatus(status!.Out).Paths;
        tree.Changes = paths.Count;
        tree.ChangedSince = Oldest(paths.Take(80).Select(p => CodePath.Join(tree.Path, p)));
        tree.Operation = HalfDone(tree.Path);
        if (tree.Branch != null && refs.Heads.FirstOrDefault(h => h.Name == tree.Branch) is { Name: not null } own) tree.HasUpstream = refs.Remotes.ContainsKey(own.Upstream);
        if (tree.HasCommits)
        {
            tree.InDefault = mains.Any(m => m.Oid == tree.Head);
            foreach (var (_, oid) in mains)
                if (!tree.InDefault) tree.InDefault = await _git(tree.Path, ["merge-base", "--is-ancestor", tree.Head, oid], 30) is { Ok: true };
            if (hasRemote)
            {
                if (remoteOids.Contains(tree.Head)) tree.Ahead = 0;
                else
                {
                    if (await _git(tree.Path, ["rev-list", "--timestamp", tree.Head, "--not", "--remotes"], 30) is not { Ok: true } commits) return;
                    (tree.Ahead, tree.AheadSince) = ParseStamps(commits.Out);
                }
            }
        }
        tree.Checked = true;
    }

    public static List<CodeTree> ParseWorktrees(string text, char separator)
    {
        List<CodeTree> trees = [];
        foreach (var line in text.Split(separator, StringSplitOptions.RemoveEmptyEntries))
        {
            var cut = line.IndexOf(' ');
            var (word, value) = cut < 0 ? (line.TrimEnd('\r'), "") : (line[..cut], line[(cut + 1)..].TrimEnd('\r'));
            if (word == "worktree") { trees.Add(new CodeTree(CodePath.Clean(value)) { IsMain = trees.Count == 0 }); continue; }
            if (trees.Count == 0) continue;
            var t = trees[^1];
            switch (word)
            {
                case "HEAD": t.Head = value; break;
                case "branch": t.Branch = value.StartsWith("refs/heads/", StringComparison.Ordinal) ? value[11..] : value; break;
                case "bare": t.IsBare = true; break;
                case "locked": t.IsLocked = true; break;
                case "prunable": t.IsGone = true; break;
            }
        }
        return trees;
    }

    private static Refs ParseRefs(string text)
    {
        var refs = new Refs();
        foreach (var line in text.Split('\n'))
        {
            var p = line.TrimEnd('\r').Split(' ');
            if (p.Length != 4) continue;
            if (p[0].StartsWith("refs/heads/", StringComparison.Ordinal)) refs.Heads.Add((p[0][11..], p[1], p[3]));
            else if (p[2].Length > 0) { if (p[0] == "refs/remotes/origin/HEAD" || refs.RemoteHead == null) refs.RemoteHead = p[2]; }
            else refs.Remotes[p[0]] = p[1];
        }
        return refs;
    }

    public static (List<string> Paths, string? Branch) ParseStatus(string text)
    {
        List<string> paths = [];
        string? branch = null;
        var entries = text.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            int spaces;
            switch (entry[0])
            {
                case '#': if (entry.StartsWith("# branch.head ", StringComparison.Ordinal)) branch = entry[14..]; continue;
                case '1': spaces = 8; break;
                case '2': spaces = 9; i++; break;       // the name before the rename comes next
                case 'u': spaces = 10; break;
                case '?': spaces = 1; break;
                default: continue;
            }
            var fields = entry.Split(' ', spaces + 1);
            if (fields.Length == spaces + 1) paths.Add(fields[spaces]);
        }
        return (paths, branch);
    }

    /// <summary>"(seconds) (commit)" lines from `git rev-list --timestamp`.</summary>
    public static (int Count, DateTime? Oldest) ParseStamps(string text)
    {
        int count = 0;
        long? oldest = null;
        foreach (var line in text.Split('\n'))
        {
            if (!long.TryParse(line.Split(' ')[0], out var t)) continue;
            count++;
            oldest = Math.Min(oldest ?? t, t);
        }
        return (count, oldest is { } o ? DateText.FromUnix(o) : null);
    }

    /// <summary>When the longest-waiting of these files last changed on this disk. Copies keep the date a file was written, but not the one it was made.</summary>
    private static DateTime? Oldest(IEnumerable<string> paths)
    {
        DateTime? oldest = null;
        foreach (var path in paths)
        {
            try
            {
                if (!Path.Exists(path)) continue;
                DateTime made = File.GetCreationTimeUtc(path), written = File.GetLastWriteTimeUtc(path), at = made > written ? made : written;
                if (oldest == null || at < oldest) oldest = at;
            }
            catch (Exception e) when (CodePath.IsFileTrouble(e)) { }
        }
        return oldest;
    }

    private static string? HalfDone(string tree)
    {
        var dot = CodePath.Join(tree, ".git");
        var dir = Directory.Exists(dot) ? dot : Link(FirstLine(dot), tree) ?? dot;
        foreach (var (file, name) in new[] { ("rebase-merge", "rebase"), ("rebase-apply", "rebase"), ("MERGE_HEAD", "merge"), ("CHERRY_PICK_HEAD", "cherry-pick"), ("REVERT_HEAD", "revert"), ("BISECT_LOG", "bisect") })
            if (Path.Exists(Path.Combine(dir, file))) return name;
        return null;
    }

    /// <summary>Recent pull requests, from the GitHub CLI and its own sign-in. Null when it can't say.</summary>
    private async Task<List<CodePull>?> PullRequests(string gitDir, string root)
    {
        lock (_gate) if (_pulls.TryGetValue(gitDir, out var known) && (DateTime.UtcNow - known.At).TotalSeconds < (known.List == null ? 1800 : 900)) return known.List;
        var o = Directory.Exists(root) ? await Shell.Run("gh", ["pr", "list", "--state", "all", "--limit", "100", "--json", "number,state,headRefName,headRefOid"], root, new() { ["GH_PROMPT_DISABLED"] = "1" }) : null;
        var list = o is { Ok: true } ? ParsePulls(o.Out) : null;
        lock (_gate) _pulls[gitDir] = (DateTime.UtcNow, list);
        return list;
    }

    public static List<CodePull>? ParsePulls(string text)
    {
        var all = J.Parse(text);
        if (!all.IsArray) return null;
        List<CodePull> list = [];
        foreach (var r in all.Items)
            if (r.Get("number").Int is { } n && r.Get("state").Str is { } s && r.Get("headRefName").Str is { } b && r.Get("headRefOid").Str is { } h) list.Add(new((int)n, s, b, h));
        return list;
    }

    // ---- For Worktrees

    public Task<Shell.Output?> Ask(string folder, string[] args, double timeout = 30) => _git(folder, args, timeout);
}

/// <summary>Working folders named at the start of Claude Code and Codex logs. Nothing else in them is used.</summary>
public sealed class AgentLogs(string? claude = null, string? codex = null)
{
    private readonly Lock _gate = new();
    private (DateTime At, List<string> Folders)? _known;
    private Dictionary<string, string> _byFile = [];

    private static string From(string variable, string fallback) => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } v ? v : Path.Combine(AppPaths.Home, fallback);

    public List<string> Folders()
    {
        // Tests and drawings leave the person's own chats alone.
        if (claude == null && AppPaths.IsTemporary) return [];
        lock (_gate)
        {
            if (_known is { } k && (DateTime.UtcNow - k.At).TotalMinutes < 10) return k.Folders;
            Dictionary<string, string> kept = [];
            foreach (var file in Files().ToList())
                if (Folder(file) is { } folder) kept[file] = folder;
            _byFile = kept;
            var list = kept.Values.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
            _known = (DateTime.UtcNow, list);
            return list;
        }
    }

    private string? Folder(string file) => _byFile.TryGetValue(file, out var known) ? known : ReadFolder(file);

    private IEnumerable<string> Files()
    {
        foreach (var dir in Names(Path.Combine(claude ?? From("CLAUDE_CONFIG_DIR", ".claude"), "projects"), folders: true))
        {
            var logs = Names(dir, folders: false);
            // Every session in one of these folders ran in the same place, so the first log that says where will do.
            if ((logs.FirstOrDefault(_byFile.ContainsKey) ?? logs.Take(4).FirstOrDefault(f => ReadFolder(f) != null)) is { } file) yield return file;
        }
        var count = 0;
        foreach (var day in Days(codex ?? From("CODEX_HOME", ".codex")).Take(90))
        {
            foreach (var file in Names(day, folders: false)) { count++; yield return file; }
            if (count > 600) yield break;
        }
    }

    /// <summary>The folders of Codex' logs by day, newest first.</summary>
    private static IEnumerable<string> Days(string codex) =>
        Names(Path.Combine(codex, "sessions"), true).Reverse<string>().SelectMany(y => Names(y, true).Reverse<string>()).SelectMany(m => Names(m, true).Reverse<string>());

    private static List<string> Names(string dir, bool folders)
    {
        try { return Directory.Exists(dir) ? [.. (folders ? Directory.EnumerateDirectories(dir) : Directory.EnumerateFiles(dir, "*.jsonl")).Order(StringComparer.Ordinal)] : []; }
        catch (Exception e) when (CodePath.IsFileTrouble(e)) { return []; }
    }

    /// <summary>
    /// Folders whose log was written in the last few minutes. Codex' own app and editors run agents from a process that
    /// works somewhere else, so only the log tells.
    /// </summary>
    public List<string> Busy(DateTime now, double minutes = 3)
    {
        if (claude == null && AppPaths.IsTemporary) return [];
        var files = Names(Path.Combine(claude ?? From("CLAUDE_CONFIG_DIR", ".claude"), "projects"), true).SelectMany(d => Names(d, false))
            .Concat(Days(codex ?? From("CODEX_HOME", ".codex")).Take(5).SelectMany(d => Names(d, false)));
        List<string> found = [];
        foreach (var file in files)
        {
            try { if ((now - File.GetLastWriteTimeUtc(file)).TotalMinutes > minutes) continue; } catch (Exception e) when (CodePath.IsFileTrouble(e)) { continue; }
            string? folder;
            lock (_gate) folder = Folder(file);
            if (folder != null) found.Add(folder);
        }
        return found;
    }

    private static string? ReadFolder(string file)
    {
        try
        {
            // The agent may be writing to it right now.
            using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var all = new MemoryStream();
            var chunk = new byte[64 << 10];
            for (int n; all.Length < 512 << 10 && (n = s.Read(chunk)) > 0;)
            {
                all.Write(chunk, 0, n);
                if (WorkingFolder(all.GetBuffer().AsSpan(0, (int)all.Length)) is { } folder) return folder;
            }
        }
        catch (Exception e) when (CodePath.IsFileTrouble(e)) { }
        return null;
    }

    /// <summary>The first `"cwd":"…"` in a log. Quotes inside a message are escaped there, so text in a chat can't match.</summary>
    public static string? WorkingFolder(ReadOnlySpan<byte> data)
    {
        var key = data.IndexOf("\"cwd\":\""u8);
        if (key < 0) return null;
        int start = key + 6, end = start + 1;
        while (end < data.Length && data[end] != '"') end += data[end] == '\\' ? 2 : 1;
        if (end >= data.Length) return null;
        try { return JsonSerializer.Deserialize<string>(data[start..(end + 1)]) is { } folder && CodePath.IsFull(folder) ? CodePath.Clean(folder) : null; }
        catch (JsonException) { return null; }
    }
}
