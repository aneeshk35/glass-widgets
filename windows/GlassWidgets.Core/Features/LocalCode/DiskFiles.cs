using System.Globalization;
using System.IO.Enumeration;
using System.Text.RegularExpressions;

namespace GlassWidgets.Features.LocalCode;

/// <summary>How a running tool is recognised.</summary>
/// <param name="Names">Its program's name, without ".exe".</param>
/// <param name="Words">Anywhere in its command, with "/" between folders.</param>
public sealed record CleanupTool(string Title, string[] Names, string[] Words);

/// <summary>A tool's own command for emptying its cache.</summary>
/// <param name="Ask">Prints where the tool keeps the cache, so it can't be asked to empty another folder than the one that was measured.</param>
/// <param name="Below">The folder we measure, inside the one it prints.</param>
public sealed record CleanupCommand(string Program, string[] Ask, string Below, string[] Do);

public enum CleanupKind
{
    /// <summary>Goes to the Recycle Bin as a whole. The tools that write to it must not be running.</summary>
    Recycle,
    /// <summary>Emptied by the tool's own command, or recycled when the tool isn't here (or keeps its cache elsewhere).</summary>
    Command,
    /// <summary>Only the tool's own command will do.</summary>
    CommandOnly,
    /// <summary>Docker's build cache, measured and emptied by Docker.</summary>
    Docker,
    /// <summary>Windows cleans it, on a page of Settings.</summary>
    Settings,
    /// <summary>Shown for its size only: whatever is in it was chosen by the person.</summary>
    ShowOnly,
    /// <summary>The node_modules of a project the person added.</summary>
    Project,
}

/// <summary>One folder worth looking at: `Below` inside `Root`. The fixed list and the person's own projects are all there is.</summary>
public sealed record CleanupTarget(string Id, string Title, string Root, string Below, string About, CleanupKind Kind, CleanupTool? Tool = null, CleanupCommand? Command = null)
{
    public string Path => CodePath.Join(Root, Below);
    public bool IsClearable => Kind is not (CleanupKind.ShowOnly or CleanupKind.Settings);
    /// <summary>Docker's room is inside a disk file of its own, which doesn't shrink by itself.</summary>
    public bool FreesDisk => Kind != CleanupKind.Docker;

    public static CleanupTarget Of(string project) => new("project:" + project, CodePath.Name(project) + " packages", project, "node_modules",
        $"Run your package manager's install in {CodePath.Name(project)} to get them back", CleanupKind.Project);

    public static List<CleanupTarget> Known(string home)
    {
        const string local = @"AppData\Local\";
        CleanupTarget At(string id, string title, string below, string about, CleanupKind kind, CleanupTool? tool = null, CleanupCommand? command = null) => new(id, title, home, below, about, kind, tool, command);
        return
        [
            At("npm", "npm cache", local + @"npm-cache\_cacache", "npm downloads packages again when you install them", CleanupKind.Command,
                new("npm", ["npm"], ["/npm-cli.js"]), new("npm", ["config", "get", "cache"], "_cacache", ["cache", "clean", "--force"])),
            At("pnpm", "pnpm store", local + @"pnpm\store", "pnpm takes out only the packages none of your projects use", CleanupKind.CommandOnly,
                new("pnpm", ["pnpm"], ["/pnpm.cjs", "/pnpm.mjs"]), new("pnpm", ["store", "path"], "", ["store", "prune"])),
            At("yarn", "Yarn cache", local + @"Yarn\Cache", "Yarn downloads packages again when you install them", CleanupKind.Command,
                new("Yarn", ["yarn"], ["/yarn.js", "/yarnpkg.js"]), new("yarn", ["cache", "dir"], "", ["cache", "clean"])),
            At("pip", "pip cache", local + @"pip\cache", "pip downloads packages again when you install them", CleanupKind.Command,
                new("pip", ["pip", "pip3"], [" -m pip", "/scripts/pip"]), new("pip", ["cache", "dir"], "", ["cache", "purge"])),
            At("uv", "uv cache", local + @"uv\cache", "uv downloads packages again when you install them", CleanupKind.Command,
                new("uv", ["uv", "uvx"], []), new("uv", ["cache", "dir"], "", ["cache", "clean"])),
            At("nuget", "NuGet packages", @".nuget\packages", ".NET downloads packages again the next time you build", CleanupKind.Command,
                new(".NET", ["dotnet", "msbuild", "devenv", "nuget", "vbcscompiler"], []), new("dotnet", ["nuget", "locals", "global-packages", "--list", "--force-english-output"], "", ["nuget", "locals", "global-packages", "--clear"])),
            At("gradle", "Gradle cache", @".gradle\caches", "Gradle downloads and makes these again the next time you build", CleanupKind.Recycle, new("Gradle", ["gradle"], ["org.gradle.", "gradledaemon"])),
            At("go", "Go build cache", local + "go-build", "Go makes this again the next time you build", CleanupKind.Command,
                new("Go", ["go", "gopls", "golangci-lint"], []), new("go", ["env", "GOCACHE"], "", ["clean", "-cache"])),
            At("cargo", "Cargo downloads", @".cargo\registry\cache", "Cargo downloads crates again when a build needs them", CleanupKind.Recycle, new("Cargo", ["cargo", "rustc"], [])),
            At("playwright", "Playwright browsers", local + "ms-playwright", "Get them back with npx playwright install", CleanupKind.Recycle, new("Playwright", [], ["ms-playwright/", "playwright"])),
            At("docker", "Docker build cache", "", "Docker makes this again when it builds an image. It frees room inside Docker, whose own disk file may stay as big as it is", CleanupKind.Docker),
            At("temp", "Temporary files", local + "Temp", "Windows can clean these up for you under Settings > System > Storage", CleanupKind.Settings),
            At("huggingface", "Hugging Face models", @".cache\huggingface\hub", "Models you'd have to download again", CleanupKind.ShowOnly),
            At("ollama", "Ollama models", @".ollama\models", "Models you'd have to download again", CleanupKind.ShowOnly),
        ];
    }
}

/// <summary>Measuring folders, and deciding whether one may go. Links and junctions are never followed.</summary>
public static partial class DiskFiles
{
    /// <summary>The folder's full path, or null when a step below `root` is missing, is a link, or isn't a folder.</summary>
    public static string? Real(string root, string below)
    {
        if (below.Length == 0 || below.Split('\\', '/').Any(s => s.Length == 0 || s is "." or "..")) return null;
        var path = root;
        foreach (var step in below.Split('\\', '/'))
        {
            path = CodePath.Join(path, step);
            try { if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory) return null; }
            catch (Exception e) when (CodePath.IsFileTrouble(e)) { return null; }
        }
        return path;
    }

    /// <summary>Space the folder takes on disk. Null when it isn't there or the look was stopped.</summary>
    public static long? Size(string root, string below, CancellationToken stop = default)
    {
        if (Real(root, below) is not { } path) return null;
        // Files that are only online take no room here.
        const FileAttributes away = FileAttributes.ReparsePoint | FileAttributes.Offline | (FileAttributes)0x400000;
        long bytes = 0;
        try
        {
            var files = new FileSystemEnumerable<long>(path, (ref FileSystemEntry e) => e.Length, new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 })
            {
                ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory && (e.Attributes & away) == 0,
                ShouldRecursePredicate = (ref FileSystemEntry e) => !e.Attributes.HasFlag(FileAttributes.ReparsePoint),
            };
            foreach (var length in files)
            {
                if (stop.IsCancellationRequested) return null;
                // Windows hands out room in blocks of 4 KB.
                bytes += (length + 4095) & ~4095L;
            }
        }
        catch (Exception e) when (CodePath.IsFileTrouble(e)) { return null; }
        return stop.IsCancellationRequested ? null : bytes;
    }

    /// <summary>Only folders written into this file, or the node_modules right inside a project.</summary>
    public static bool IsAllowed(CleanupTarget t, string home) =>
        t.IsClearable && (t.Kind == CleanupKind.Project ? t == CleanupTarget.Of(t.Root) : CleanupTarget.Known(home).Any(k => k.Id == t.Id && k.Path == t.Path && k.Kind == t.Kind));

    /// <summary>Why a folder must not go now, or null.</summary>
    public static string? Problem(CleanupTarget t, string home, IReadOnlyList<RunningProgram>? programs)
    {
        if (!IsAllowed(t, home)) return "That folder isn't on the list";
        if (t.Kind == CleanupKind.Docker) return null;
        if (programs is not { Count: > 0 }) return "Couldn't check what's running, so nothing was cleared";
        if (t.Tool is { } tool && programs.Any(p => Runs(tool, p))) return $"{tool.Title} is running. Quit it, then clear";
        if (t.Kind == CleanupKind.Project)
        {
            if (!File.Exists(CodePath.Join(t.Root, "package.json"))) return "That project has no package.json now, so it was left alone";
            if (!CodePath.Same(CodePath.Resolve(t.Root), t.Root)) return "That project moved, so it was left alone";
            var folder = CodePath.Clean(t.Root).Replace('\\', '/') + "/";
            if (programs.Any(p => CodePath.IsInside(p.Path, t.Root) || p.Command.Replace('\\', '/').Contains(folder, StringComparison.OrdinalIgnoreCase) || (IsJavaScript(p.Name) && CodePath.IsInside(p.Folder, t.Root))))
                return "Something is running in that project. Stop it, then clear";
        }
        return Real(t.Root, t.Below) == null ? "That folder moved or is a link, so it was left alone" : null;
    }

    /// <summary>A terminal window that's open in a project is fine; a program that uses its packages isn't.</summary>
    private static bool IsJavaScript(string name) => new[] { "node", "npm", "pnpm", "yarn", "bun", "deno" }.Any(n => name.StartsWith(n, StringComparison.OrdinalIgnoreCase));

    public static bool Runs(CleanupTool tool, RunningProgram p)
    {
        var command = p.Command.Replace('\\', '/').ToLowerInvariant();
        // `npm run dev` and `npm exec` stay for as long as what they started, long after npm used its cache.
        if (tool.Title == "npm" && NpmRuns().IsMatch(command)) return false;
        return tool.Names.Contains(p.Name.ToLowerInvariant()) || tool.Words.Any(command.Contains);
    }

    [GeneratedRegex("npm-cli\\.js\"?( +-\\S+)* +(exec|x|run|run-script|start|test|t|restart)( |$)")] private static partial Regex NpmRuns();

    /// <summary>The folder in what a tool printed: its last line, without a "name: " in front. Null when there's none.</summary>
    public static string? Answer(string text)
    {
        var line = UserCommand.Lines(text).LastOrDefault();
        if (line == null) return null;
        var start = line.LastIndexOf(": ", StringComparison.Ordinal);
        if (start >= 0) line = line[(start + 2)..];
        line = line.Trim().Trim('"');
        return CodePath.IsFull(line) ? CodePath.Clean(line) : null;
    }

    /// <summary>Whether the folder a tool says it uses is the one we measured, or lies in it (Yarn and pnpm add a version).</summary>
    public static bool IsSameCache(string? answer, CleanupTarget t) => answer != null && t.Command is { } c && CodePath.IsInside(CodePath.Join(answer, c.Below), t.Path);

    // ---- Docker

    /// <summary>What `docker system df` says could go from the build cache, in bytes.</summary>
    public static long? BuildCache(string text)
    {
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (J.Parse(line) is var o && o.Get("Type").Str == "Build Cache") return DockerSize(o.Get("Reclaimable").Str ?? "");
        return null;
    }

    /// <summary>"5.214GB (80%)", "312kB", "0B": Docker counts in thousands.</summary>
    public static long? DockerSize(string text)
    {
        var m = DockerSizeText().Match(text);
        if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return null;
        return (long)(n * m.Groups[2].Value.ToUpperInvariant() switch { "K" => 1e3, "M" => 1e6, "G" => 1e9, "T" => 1e12, _ => 1 });
    }

    [GeneratedRegex(@"^([0-9.]+)\s*([kKMGT]?)i?B")] private static partial Regex DockerSizeText();

    // ---- Projects

    /// <summary>The folder's real path if it's a project whose packages can be installed again; otherwise why not.</summary>
    public static (string? Path, string? Problem) Project(string folder, FolderAccess access)
    {
        var path = CodePath.Resolve(folder);
        if (CodePath.Split(path).Parts.Count == 0 || CodePath.IsInside(access.Home, path)) return (null, "Pick the project's own folder.");
        if (access.DriveOf(CodePath.Split(path).Root) != FolderAccess.Drive.Local) return (null, "Pick a folder on one of this PC's own drives.");
        if (!File.Exists(CodePath.Join(path, "package.json"))) return (null, "There's no package.json in that folder, so its packages couldn't be installed again.");
        return Real(path, "node_modules") == null ? (null, "There's no node_modules folder in there.") : (path, null);
    }
}
