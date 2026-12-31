using System.Text;

namespace GlassWidgets.Features.Upkeep;

/// <summary>Project folders and the agents' own folders. Paths come out of logs, so both kinds of slash are understood.</summary>
public static class Folders
{
    /// <summary>Tests and drawings get an empty one of their own, so they never see the person's chats or settings.</summary>
    public static string Home => AppPaths.IsTemporary ? AppPaths.File("home") : AppPaths.Home;

    /// <summary>Where Claude Code keeps its settings, commands and chats.</summary>
    public static string Claude => Own("CLAUDE_CONFIG_DIR", ".claude");
    public static string Codex => Own("CODEX_HOME", ".codex");

    private static string Own(string variable, string fallback) =>
        !AppPaths.IsTemporary && Environment.GetEnvironmentVariable(variable) is { Length: > 0 } set && Path.IsPathFullyQualified(set) ? set : Path.Combine(Home, fallback);

    /// <summary>For comparing: one kind of slash, none at the end.</summary>
    public static string Normal(string path)
    {
        var p = path.Replace('\\', '/');
        return p.Length > 1 ? p.TrimEnd('/') : p;
    }

    /// <summary>Windows treats capital and small letters in paths alike.</summary>
    public static bool Same(string a, string b) => string.Equals(Normal(a), Normal(b), StringComparison.OrdinalIgnoreCase);

    public static bool Inside(string path, string root) => root.Length > 0 && (Normal(path) + "/").StartsWith(Normal(root) + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>"shop" for C:\code\shop, and for the worktrees Claude Code makes inside it.</summary>
    public static string Name(string path, string? home = null)
    {
        if (path.Length == 0) return "";
        if (Same(path, home ?? Home)) return "Home";
        var root = Normal(ProjectRoot(path));
        return root[(root.LastIndexOf('/') + 1)..];
    }

    /// <summary>Claude Code's own worktrees live inside the project they belong to.</summary>
    public static string ProjectRoot(string path)
    {
        var i = path.Replace('\\', '/').IndexOf("/.claude/worktrees/", StringComparison.OrdinalIgnoreCase);
        return i > 0 ? path[..i] : path;
    }

    /// <summary>A real project folder, not a whole drive, the home folder or something temporary.</summary>
    public static bool IsProject(string path, string? home = null, string? temp = null)
    {
        var p = Normal(path);
        var drive = p.Length > 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] == '/';
        if (!drive && !(p.Length > 1 && p[0] == '/')) return false;
        return !Same(p, home ?? Home) && !Inside(p, temp ?? Path.GetTempPath()) && !Inside(p, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
    }

    /// <summary>How Claude Code names the folder of a project's chats: everything but letters and digits becomes "-".</summary>
    public static string Filed(string path) => string.Concat(path.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-'));

    /// <summary>A file that another program may be writing to right now. Null when it isn't there or can't be read.</summary>
    public static FileStream? Open(string path)
    {
        try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>A whole small file, or null when it can't be read or is bigger than `limit`.</summary>
    public static byte[]? Read(string path, int limit = 32 << 20)
    {
        using var f = Open(path);
        if (f == null) return null;
        try
        {
            if (f.Length > limit) return null;
            var data = new byte[f.Length];
            var n = f.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
            return n == data.Length ? data : data[..n];
        }
        catch (IOException) { return null; }
    }
}

public static class Words
{
    /// <summary>The first line that says something, without Markdown marks, cut to a length that fits a widget.</summary>
    public static string? FirstLine(string? text, int max = 140)
    {
        foreach (var raw in (text ?? "").Split('\n', '\r'))
        {
            var line = raw.Replace("**", "").Replace("`", "").Trim(' ', '\t', '#', '-', '*');
            if (line.Length > 0) return Start(line, max);
            if (raw.Trim().Length > 0) return null;
        }
        return null;
    }

    /// <summary>The first `max` characters, never half of an emoji.</summary>
    public static string Start(string s, int max) => s.Length <= max ? s : s[..(char.IsHighSurrogate(s[max - 1]) ? max - 1 : max)];

    /// <summary>Leaves room beside a long name.</summary>
    public static string Cut(string s, int max) => s.Length > max ? Start(s, max - 1).TrimEnd() + "…" : s;

    public static string Count(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";

    /// <summary>"40s", "9m", "1h 20m": how long something has been going on.</summary>
    public static string Elapsed(DateTime since, DateTime now)
    {
        var s = (long)Math.Max(0, (now - since).TotalSeconds);
        if (s < 60) return $"{s}s";
        if (s < 3600) return $"{s / 60}m";
        return s % 3600 < 60 ? $"{s / 3600}h" : $"{s / 3600}h {s % 3600 / 60}m";
    }

    /// <summary>Every word of the search has to be somewhere in the text.</summary>
    public static bool Matches(string text, string query) =>
        query.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(w => text.Contains(w, StringComparison.CurrentCultureIgnoreCase));
}
