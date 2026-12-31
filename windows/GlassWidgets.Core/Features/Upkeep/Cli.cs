using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GlassWidgets.Features.Upkeep;

/// <summary>What it takes to start Claude Code or Codex safely.</summary>
public static partial class Cli
{
    /// <summary>
    /// A prompt as one argument. "update" or "purge" alone would run that command of the tool, and a leading dash
    /// would be read as an option, so those get a space in front.
    /// </summary>
    public static string Argument(string prompt)
    {
        var p = prompt.Trim();
        return p.StartsWith('-') || !p.Any(char.IsWhiteSpace) ? " " + p : p;
    }

    /// <summary>
    /// The same for a command typed into a terminal. Windows PowerShell passes straight double quotes on without
    /// protecting them, so the words after one could turn into options. Curly ones say the same and stay words.
    /// </summary>
    public static string TerminalArgument(string prompt)
    {
        var p = Argument(prompt);
        var s = new StringBuilder();
        for (var i = 0; i < p.Length; i++)
            // PowerShell takes these two for quotes as well, and Shell.Quote doesn't double them.
            s.Append(p[i] is '\u201A' or '\u201B' ? '\'' : p[i] != '"' ? p[i] : i == 0 || char.IsWhiteSpace(p[i - 1]) || "([{<=".Contains(p[i - 1]) ? '\u201C' : '\u201D');
        // A backslash at the very end would swallow the closing quote.
        return s.Append(p.EndsWith('\\') ? " " : "").ToString();
    }

    /// <summary>
    /// What to run in place of an npm shim (claude.cmd), which goes through cmd.exe and can't take free text safely:
    /// the program or script it points to. Null when it isn't clear; then only plain arguments may be used.
    /// </summary>
    public static string[]? Direct(string tool)
    {
        if (!IsShim(tool)) return [tool];
        return Folders.Read(tool, 64 << 10) is { } data && Target(Encoding.UTF8.GetString(data), Path.GetDirectoryName(tool)!) is { } to && File.Exists(to)
            ? to.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? [to] : Node(Path.GetDirectoryName(tool)!) is { } node ? [node, to] : null : null;
    }

    public static bool IsShim(string tool) => tool.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || tool.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

    private static string? Node(string beside) => Path.Combine(beside, "node.exe") is var own && File.Exists(own) ? own : Shell.Which("node") is { } n && !IsShim(n) ? n : null;

    /// <summary>The file named in the shim's last line: `"%dp0%\node_modules\…\cli.js" %*`.</summary>
    public static string? Target(string shim, string folder)
    {
        var m = ShimLine().Matches(shim).LastOrDefault();
        return m == null || m.Groups[1].Value.Contains("..") ? null : Path.Combine(folder, m.Groups[1].Value.Replace('\\', Path.DirectorySeparatorChar));
    }

    [GeneratedRegex("""
        "%(?:dp0%|~dp0)\\([^"%]+\.(?:exe|js|cjs|mjs))"\s+%\*
        """, RegexOptions.IgnoreCase)]
    private static partial Regex ShimLine();

    // ---- Permissions

    /// <summary>Another project can have other permissions, so nothing is promised until they're read.</summary>
    public const string UnknownMode = "unknown";

    /// <summary>
    /// The permission mode Claude Code starts with in `folder`, or null when no settings file names one. In its own
    /// order: the organization's settings, the project's (yours, then the shared ones), then the person's.
    /// </summary>
    public static string? ClaudeMode(string? folder, string? home = null, Func<IEnumerable<JsonElement>>? managed = null)
    {
        static string? Mode(JsonElement e) => e.Get("permissions", "defaultMode").Str is { Length: > 0 } m ? m : null;
        foreach (var e in (managed ?? Managed)()) if (Mode(e) is { } m) return m;
        if (folder != null)
            foreach (var file in new[] { "settings.local.json", "settings.json" })
                // Claude Code doesn't take these two from a project.
                if (Mode(Json(Path.Combine(folder, ".claude", file))) is { } m && m is not ("auto" or "bypassPermissions")) return m;
        return Mode(Json(Path.Combine(home ?? Folders.Claude, "settings.json")));
    }

    /// <summary>What an organization set for this PC: in the registry, or a file only administrators can change.</summary>
    private static IEnumerable<JsonElement> Managed()
    {
        if (!OperatingSystem.IsWindows() || AppPaths.IsTemporary) yield break;
        string? text = null;
        try { using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\ClaudeCode"); text = key?.GetValue("Settings") as string; }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        if (text != null) yield return J.Parse(text);
        yield return Json(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ClaudeCode", "managed-settings.json"));
    }

    private static JsonElement Json(string file) => Folders.Read(file) is { } data ? J.Parse(WithoutMark(data)) : default;

    /// <summary>Windows editors like to put an invisible mark in front of UTF-8 text.</summary>
    public static ReadOnlySpan<byte> WithoutMark(ReadOnlySpan<byte> data) => data.StartsWith("\uFEFF"u8) ? data[3..] : data;

    /// <summary>Nothing is added to the usual mode, except that agents started here never skip permission checks.</summary>
    public static string[] PermissionArguments(string? mode) => mode == "bypassPermissions" ? ["--permission-mode", "default"] : [];

    public static string PermissionText(string? mode, bool unattended = false) => mode switch
    {
        "acceptEdits" => "Edits without asking",
        "plan" => "Plans only",
        "auto" => "Auto mode",
        "dontAsk" => "Skips what needs your OK",
        UnknownMode => "This project's permissions",
        "default" or "manual" or "bypassPermissions" => unattended ? "Skips what needs your OK" : "Asks before changes",
        _ => unattended ? "Skips what needs your OK" : "Default permissions",
    };

    // ---- Trust

    /// <summary>
    /// The folders the person has told Claude Code to trust. `claude -p` skips that question, so whoever runs it has
    /// to know the answer first.
    /// </summary>
    public static HashSet<string> TrustedFolders(string? file = null)
    {
        var set = !Folders.Same(Folders.Claude, Path.Combine(Folders.Home, ".claude"));
        string[] files = file != null ? [file] : [Path.Combine(Folders.Claude, ".config.json"), Path.Combine(set ? Folders.Claude : Folders.Home, ".claude.json")];
        if (files.FirstOrDefault(File.Exists) is not { } found) return [];
        return [.. Json(found).Get("projects").Members.Where(p => p.Value.Get("hasTrustDialogAccepted").Bool == true).Select(p => Folders.Normal(p.Name).ToLowerInvariant())];
    }

    /// <summary>Trust in a folder covers everything inside it.</summary>
    public static bool IsTrusted(string folder, HashSet<string> trusted)
    {
        // Claude Code files it under the real path, not the one through a link.
        try { folder = new DirectoryInfo(folder).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? folder; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        var at = Folders.Normal(folder).ToLowerInvariant();
        while (at.Length > 0)
        {
            if (trusted.Contains(at)) return true;
            var up = at.LastIndexOf('/');
            if (up < 0) return false;
            at = at[..up];
        }
        return false;
    }

    // ---- In the background

    private static readonly Lock Gate = new();
    private static (string Version, bool Yes)? _background;

    /// <summary>Whether this Claude Code can start a chat in the background (`--bg`). Asked once per version.</summary>
    public static async Task<bool> HasBackground(string claude)
    {
        string version;
        try { version = $"{claude} {(new FileInfo(claude).ResolveLinkTarget(true) ?? new FileInfo(claude)).LastWriteTimeUtc.Ticks}"; } catch (IOException) { return false; }
        lock (Gate) { if (_background is { } b && b.Version == version) return b.Yes; }
        if (await Shell.Run(claude, ["--help"], timeout: 15) is not { Ok: true } help) return false;
        var yes = help.Out.Contains("--bg");
        lock (Gate) _background = (version, yes);
        return yes;
    }

    /// <summary>"backgrounded · 7c5dcf5d · name"</summary>
    public static string? BackgroundId(string output)
    {
        foreach (var line in output.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("backgrounded", StringComparison.OrdinalIgnoreCase)))
            if (line.Split('·') is { Length: > 1 } parts && IsPlainId(parts[1].Trim())) return parts[1].Trim();
        return null;
    }

    private static bool IsPlainId(string s) => s.Length is >= 4 and <= 40 && s.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') && s[0] != '-';

    // ---- Past chats

    /// <summary>Goes on with a past chat in a terminal. Returns why it couldn't, or null. Not on the UI thread.</summary>
    public static string? Open(PastChat chat)
    {
        if (!IsPlainId(chat.Id)) return "That chat can't be opened";
        // Never a second agent on a chat that's still open, even when its window can't be found.
        if (LiveAgents.Shared.Sessions().FirstOrDefault(s => s.Codex == chat.Codex && s.Id == chat.Id) is { } live)
            return live.Process is { } p && Pc.Now.Focus(p) ? null : live.Process == null ? "Already open in the Codex app" : "Already open in another terminal";
        if (Shell.Which(chat.Codex ? "codex" : "claude") is not { } tool) return chat.Codex ? "Codex isn't installed" : "Claude Code isn't installed";
        var folder = chat.Folder.Length > 0 ? chat.Folder : Folders.Home;
        if (!Directory.Exists(folder)) return "That folder is gone";
        return Pc.Now.Terminal(folder, [.. Direct(tool) ?? [tool], chat.Codex ? "resume" : "--resume", chat.Id]) ? null : "The terminal didn't open";
    }
}
