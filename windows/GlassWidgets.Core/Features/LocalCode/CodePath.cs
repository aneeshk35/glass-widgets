using System.Text.RegularExpressions;

namespace GlassWidgets.Features.LocalCode;

/// <summary>
/// Folder names, as text. Paths come from Windows ("C:\code"), from git ("C:/code") and from logs, so they're all brought
/// to one form before they're compared. Paths that start with "/" are kept as they are, which lets the tests run anywhere.
/// </summary>
public static partial class CodePath
{
    public static bool IsWindows(string p) => (p.Length >= 2 && char.IsAsciiLetter(p[0]) && p[1] == ':') || p.StartsWith(@"\\", StringComparison.Ordinal) || p.StartsWith("//", StringComparison.Ordinal);

    /// <summary>Whether it names one place by itself: a drive letter with a folder, a network share or a path from "/".</summary>
    public static bool IsFull(string p) => IsWindows(p) ? p[0] is '\\' or '/' || (p.Length >= 3 && p[2] is '\\' or '/') : p.StartsWith('/');

    private static char Between(string p) => IsWindows(p) ? '\\' : '/';

    /// <summary>One spelling per folder: the system's slashes, no "." or "..", nothing at the end.</summary>
    public static string Clean(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal) && IsWindows(path[4..])) path = path[4..];
        var (root, parts) = Split(path);
        return parts.Count == 0 ? root : root + string.Join(Between(path), parts);
    }

    /// <summary>"C:\" or "\\server\share\" or "/", and the folders below it.</summary>
    public static (string Root, List<string> Parts) Split(string path)
    {
        var windows = IsWindows(path);
        var all = path.Split(windows ? ['\\', '/'] : ['/'], StringSplitOptions.RemoveEmptyEntries).ToList();
        string root;
        if (!windows) root = path.StartsWith('/') ? "/" : "";
        else if (path[1] == ':') { root = char.ToUpperInvariant(path[0]) + @":\"; all.RemoveAt(0); }
        else { root = @"\\" + string.Join('\\', all.Take(2)) + @"\"; all = [.. all.Skip(2)]; }
        List<string> parts = [];
        foreach (var part in all)
        {
            if (part == ".") continue;
            if (part == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
            else parts.Add(part);
        }
        return (root, parts);
    }

    public static string Join(string folder, string name)
    {
        if (name.Length == 0) return folder;
        var c = Between(folder);
        if (c == '\\') name = name.Replace('/', '\\');
        return folder.EndsWith(c) ? folder + name : folder + c + name;
    }

    public static string Name(string path) { var (root, parts) = Split(path); return parts.Count > 0 ? parts[^1] : root; }

    /// <summary>The folder above, or the path itself when there's nothing above it.</summary>
    public static string Parent(string path)
    {
        var (root, parts) = Split(path);
        return parts.Count == 0 ? root : root + string.Join(Between(path), parts.SkipLast(1));
    }

    public static bool Same(string a, string b) => string.Equals(Clean(a), Clean(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether `path` is `folder` or inside it. Windows ignores case, so this does too.</summary>
    public static bool IsInside(string path, string folder)
    {
        if (path.Length == 0 || folder.Length == 0) return false;
        string p = Clean(path), f = Clean(folder);
        if (p.Equals(f, StringComparison.OrdinalIgnoreCase)) return true;
        var c = Between(f);
        return p.StartsWith(f.EndsWith(c) ? f : f + c, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly HashSet<string> Vague = new(StringComparer.OrdinalIgnoreCase)
        { "src", "app", "apps", "server", "backend", "frontend", "client", "api", "web", "www", "public", "dist", "site", "docs", "packages", "service", "services", "ui" };

    /// <summary>What to call a project folder: its name, with its parent when the name alone says little.</summary>
    public static string? Project(string folder, string home)
    {
        if (!IsFull(folder)) return null;
        folder = Clean(folder);
        var (root, parts) = Split(folder);
        if (parts.Count == 0 || IsInside(home, folder) || IsInside(folder, Join(home, "AppData"))) return null;
        if (IsWindows(folder) && parts[0].ToLowerInvariant() is "windows" or "program files" or "program files (x86)" or "programdata" or "$recycle.bin") return null;
        // <repo>\.claude\worktrees\<name>
        var i = parts.FindIndex(p => p.Equals("worktrees", StringComparison.OrdinalIgnoreCase));
        if (i >= 2 && i + 1 < parts.Count && parts[i - 1].StartsWith('.')) return $"{parts[i - 2]}/{parts[i + 1]}";
        if (Vague.Contains(parts[^1]) && parts.Count > 1 && !Same(Parent(folder), home)) return $"{parts[^2]}/{parts[^1]}";
        return parts[^1];
    }

    /// <summary>Cut in the middle, since agents' branch names differ at the end.</summary>
    public static string Short(string name, int most) => name.Length <= most ? name : $"{name[..(most / 2)]}…{name[^(most - most / 2 - 1)..]}";

    /// <summary>"~\code\shop" for a path in the home folder.</summary>
    public static string Tidy(string path, string home) => IsInside(path, home) ? "~" + Clean(path)[Clean(home).Length..] : Clean(path);

    /// <summary>
    /// Where a path really leads, following links and junctions. `stop` names places that mustn't be read: from the first
    /// folder there on, the rest is taken as it is.
    /// </summary>
    public static string Resolve(string path, Func<string, bool>? stop = null)
    {
        var (done, rest) = Split(path);
        var hops = 0;
        while (rest.Count > 0)
        {
            var part = rest[0];
            rest.RemoveAt(0);
            if (part == ".") continue;
            if (part == "..") { done = Parent(done); continue; }
            var next = Join(done, part);
            if (stop?.Invoke(next) == true) return Clean(string.Join('/', rest.Prepend(next)));
            if (hops < 32 && LinkTarget(next) is { } target)
            {
                hops++;
                List<string> steps;
                if (IsFull(target)) (done, steps) = Split(target);
                else steps = [.. target.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)];
                rest.InsertRange(0, steps);
                continue;
            }
            done = next;
        }
        return done;
    }

    /// <summary>What a link or junction points at; null for anything else.</summary>
    public static string? LinkTarget(string path)
    {
        try
        {
            var a = File.GetAttributes(path);
            // OneDrive marks its folders the same way, but those lead nowhere else and have no target.
            if (!a.HasFlag(FileAttributes.ReparsePoint)) return null;
            var target = a.HasFlag(FileAttributes.Directory) ? new DirectoryInfo(path).LinkTarget : new FileInfo(path).LinkTarget;
            // A disk that's mounted in a folder isn't another name for some other folder.
            return string.IsNullOrEmpty(target) || VolumeName().IsMatch(target) ? null : target;
        }
        catch (Exception e) when (IsFileTrouble(e)) { return null; }
    }

    [GeneratedRegex(@"^\\\\\?\\Volume\{", RegexOptions.IgnoreCase)] private static partial Regex VolumeName();

    public static bool IsFileTrouble(Exception e) => e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException;
}
