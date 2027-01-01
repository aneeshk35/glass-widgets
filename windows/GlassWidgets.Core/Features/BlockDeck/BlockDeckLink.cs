using System.Diagnostics;
using System.Text;

namespace GlassWidgets.Features.BlockDeck;

/// <param name="Still">A picture that doesn't move. Shuffle leaves those out.</param>
/// <param name="Thumb">A small picture of it, or "" when there's none that may be opened.</param>
public sealed record BlockDeckLook(string Id, string Name, string Category, bool Still, string Thumb, bool Moving = true, bool CanRain = true);

/// <summary>What BlockDeck says about itself in status.json.</summary>
/// <param name="Current">The id of the look that's on, or "".</param>
/// <param name="Rain">Whether it rains on that look.</param>
public sealed record BlockDeckStatus(int Api, string Exe, string Current, bool Rain, IReadOnlyList<BlockDeckLook> Looks)
{
    /// <summary>The newest api this app knows.</summary>
    public const int Known = 1;
    public bool IsNewer => Api > Known;
    public BlockDeckLook? CurrentLook => Looks.FirstOrDefault(l => l.Id == Current);
    public bool Same(BlockDeckStatus? o) => o != null && this with { Looks = o.Looks } == o && Looks.SequenceEqual(o.Looks);
}

public enum BlockDeckFile { Ready, Missing, Locked, Garbled }

public enum BlockDeckAnswer { Done, Failed, Unknown, SomeLeft, Slow, NotStarted }

/// <summary>
/// The two ways to talk to BlockDeck: the status.json it writes and the commands of BlockDeck.exe. See docs/blockdeck.md.
/// The file could have been written by anything, so nothing in it is trusted: it only ever leads to a local file called
/// BlockDeck.exe, started without a shell.
/// </summary>
public static class BlockDeckLink
{
    public const string Website = "https://github.com/aneeshk35/block-deck/releases/latest";
    public const int MaxBytes = 1 << 20, MaxLooks = 500;

    public static string Folder =>
        Environment.GetEnvironmentVariable("BLOCKDECK_TEST") is { Length: > 0 } test ? Path.Combine(test, "BlockDeck")
        : AppPaths.IsTemporary ? AppPaths.File("BlockDeck")       // tests and drawings never see the person's own
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BlockDeck");

    // ---- Reading

    public static (BlockDeckFile File, BlockDeckStatus? Status) Read(string folder)
    {
        var path = Path.Combine(folder, "status.json");
        try
        {
            // Shared every way there is, so BlockDeck can swap in a new one meanwhile.
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (s.Length > MaxBytes) return (BlockDeckFile.Garbled, null);
            var data = new byte[MaxBytes + 1];
            var n = s.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
            return n <= MaxBytes && Parse(data.AsSpan(0, n)) is { } status ? (BlockDeckFile.Ready, status) : (BlockDeckFile.Garbled, null);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException) { return (BlockDeckFile.Missing, null); }
        catch (IOException) { return (BlockDeckFile.Locked, null); }
    }

    /// <summary>Null when it isn't a status BlockDeck could have written. Fields it doesn't know are skipped, and so are looks that make no sense.</summary>
    public static BlockDeckStatus? Parse(ReadOnlySpan<byte> json)
    {
        try
        {
            var all = J.Parse(json);
            if (all.Get("api").Int is not (>= 1 and <= int.MaxValue) || all.Get("exe").Words is not { } exe || !IsBlockDeck(exe)) return null;
            var looks = new List<BlockDeckLook>();
            var seen = new HashSet<string>();
            foreach (var l in all.Get("looks").Items)
            {
                if (looks.Count == MaxLooks) break;
                if (l.Get("id").Words is not { } id || !IsId(id) || !seen.Add(id)) continue;
                var thumb = l.Get("thumb").Words ?? "";
                looks.Add(new(id, Clean(l.Get("name").Words) is { Length: > 0 } name ? name : id, Clean(l.Get("category").Words), l.Get("still").Bool == true, IsPicture(thumb) ? thumb : "", l.Get("moving").Bool ?? l.Get("still").Bool != true, l.Get("canRain").Bool != false));
            }
            var current = all.Get("current").Words is { } c && IsId(c) ? c : "";
            return new((int)all.Get("api").Int!.Value, exe, current, all.Get("rain").Bool == true, looks);
        }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>It becomes an argument, so never one that would be read as another option.</summary>
    public static bool IsId(string id) => id.Length is > 0 and <= 120 && id[0] != '-' && !string.IsNullOrWhiteSpace(id) && !id.Any(c => char.IsControl(c) || "\"/\\:*?<>|".Contains(c));

    /// <summary>For one line: no line breaks or marks that turn the writing direction around, and not endless.</summary>
    private static string Clean(string? text)
    {
        if (text == null) return "";
        var b = new StringBuilder();
        foreach (var r in text.EnumerateRunes())
        {
            if (b.Length >= 80) break;
            if (Rune.IsWhiteSpace(r)) { if (b.Length > 0 && b[^1] != ' ') b.Append(' '); }
            else if (!Rune.IsControl(r) && Rune.GetUnicodeCategory(r) != System.Globalization.UnicodeCategory.Format && r != Rune.ReplacementChar) b.Append(r);
        }
        return b.ToString().TrimEnd();
    }

    /// <summary>
    /// A plain full path on a drive of this PC: "C:\...". Not \\server\share, which would sign in to that server, nor
    /// \\?\ and \\.\ paths, "..", or the hidden streams of a file.
    /// </summary>
    public static bool IsLocal(string path) =>
        path.Length is > 3 and < 1024 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/'
        && !path.AsSpan(2).ContainsAny("\"<>|?*:") && !path.Any(char.IsControl) && !path.Split('\\', '/').Any(p => p is "." or "..");

    public static bool IsBlockDeck(string path) => IsLocal(path) && path[(path.LastIndexOfAny(['\\', '/']) + 1)..].Equals("BlockDeck.exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsPicture(string path) => IsLocal(path) && new[] { ".jpg", ".jpeg", ".png", ".bmp" }.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>A letter can also stand for a folder on another computer.</summary>
    public static bool IsOnThisPc(string path)
    {
        try { return IsLocal(path) && (!OperatingSystem.IsWindows() || new DriveInfo(path[..1]).DriveType is not (DriveType.Network or DriveType.NoRootDirectory)) && File.Exists(path); }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return false; }
    }

    public static bool CanRun(string exe) => IsBlockDeck(exe) && IsOnThisPc(exe);

    // ---- Commands

    /// <summary>How long a command that took too long is still waited for before another may start.</summary>
    public static TimeSpan Forget { get; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Runs one command and waits `patience` for it. One that takes longer isn't stopped: half a change of wallpaper, or
    /// half the windows hidden, is worse than a late one. `over` is called once, when the next command may start.
    /// </summary>
    public static async Task<BlockDeckAnswer> Run(string exe, string[] args, TimeSpan patience, Action over)
    {
        Process? p = null;
        try
        {
            if (!CanRun(exe)) { over(); return BlockDeckAnswer.NotStarted; }
            var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)! };
            foreach (var a in args) info.ArgumentList.Add(a);
            p = Process.Start(info);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { }
        if (p == null) { over(); return BlockDeckAnswer.NotStarted; }
        var end = p.WaitForExitAsync();
        try { await end.WaitAsync(patience); }
        catch (TimeoutException) { _ = Linger(p, end, over); return BlockDeckAnswer.Slow; }
        using (p) { var answer = Meaning(p.ExitCode); over(); return answer; }
    }

    private static async Task Linger(Process p, Task end, Action over)
    {
        try { await end.WaitAsync(Forget); } catch (TimeoutException) { }
        p.Dispose();
        over();
    }

    public static BlockDeckAnswer Meaning(int exitCode) => exitCode switch { 0 => BlockDeckAnswer.Done, 2 => BlockDeckAnswer.Unknown, 3 => BlockDeckAnswer.SomeLeft, _ => BlockDeckAnswer.Failed };

    /// <summary>What to tell the person, or null when all went well.</summary>
    public static string? Say(BlockDeckAnswer answer, string command) => answer switch
    {
        BlockDeckAnswer.Done => null,
        BlockDeckAnswer.Unknown => command == "--apply" ? "That look isn't there any more." : "Your BlockDeck can't do that yet. Update it.",
        BlockDeckAnswer.SomeLeft => "Some windows couldn't be hidden.",
        BlockDeckAnswer.Slow => "BlockDeck is taking a long time.",
        BlockDeckAnswer.NotStarted => "BlockDeck couldn't be started.",
        _ => "That didn't work. Try again.",
    };
}
