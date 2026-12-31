using System.Text;
using System.Text.Json;

namespace GlassWidgets.Features.Upkeep;

/// <summary>A past Claude Code or Codex chat found in the logs on this PC. Kept in memory only.</summary>
/// <param name="Folder">Where it ran, or "" when the log doesn't say.</param>
/// <param name="Updated">UTC.</param>
public sealed record PastChat(string Id, bool Codex, string Title, string Folder, DateTime Updated)
{
    public string Project => Folders.Name(Folder);
}

/// <summary>
/// Lists past chats without reading whole logs, which can be hundreds of megabytes: the start of a file gives its
/// folder and first prompt (and never changes), the end gives its latest title. Any thread but the UI's.
/// </summary>
public sealed class SessionIndex(Func<string>? claude = null, Func<string>? codex = null)
{
    public static readonly SessionIndex Shared = new();

    public const int Limit = 250;
    private const int HeadBytes = 64 << 10, WideHeadBytes = 768 << 10, TailBytes = 64 << 10;

    public sealed record Head(string Folder = "", string? Prompt = null, string? Id = null, bool Helper = false);
    public sealed record Tail(string? Title = null, string? Generated = null, string? Folder = null);
    private sealed record Known(DateTime Written, long Size, Head Head, bool HeadDone, Tail Tail);
    public sealed record LogFile(string Path, DateTime Written, long Size, bool Codex);

    private readonly Func<string> _claude = claude ?? (() => Folders.Claude), _codex = codex ?? (() => Folders.Codex);
    private readonly Lock _gate = new();
    private Dictionary<string, Known> _known = [];
    private (DateTime At, List<PastChat> Chats)? _last;
    private (DateTime Written, Dictionary<string, string> Names)? _codexNames;

    /// <summary>Newest first. A list younger than `maxAge` seconds is reused, so several widgets share one look.</summary>
    public List<PastChat> Chats(double maxAge = 20)
    {
        lock (_gate)
        {
            if (_last is { } l && (DateTime.UtcNow - l.At).Duration().TotalSeconds < maxAge) return l.Chats;
            Dictionary<string, Known> keep = [];
            List<PastChat> found = [];
            HashSet<string> seen = [];
            foreach (var f in ClaudeFiles().Concat(CodexLogs(_codex(), Limit)).OrderByDescending(f => f.Written).Take(Limit))
                if (Read(f, keep) is { } chat && seen.Add(chat.Id)) found.Add(chat);
            _known = keep;
            _last = (DateTime.UtcNow, found);
            return found;
        }
    }

    /// <summary>Project folders of recent chats, newest first.</summary>
    public List<string> RecentFolders(double maxAge = 60) => FoldersOf(Chats(maxAge));

    public static List<string> FoldersOf(IEnumerable<PastChat> chats, int max = 10, Func<string, bool>? isProject = null)
    {
        List<string> found = [];
        foreach (var c in chats)
        {
            var path = Folders.ProjectRoot(c.Folder);
            if (path.Length == 0 || found.Any(f => Folders.Same(f, path)) || !(isProject?.Invoke(path) ?? Folders.IsProject(path)) || !Directory.Exists(path)) continue;
            found.Add(path);
            if (found.Count == max) break;
        }
        return found;
    }

    // ---- Files

    private static List<T> List<T>(string dir, Func<DirectoryInfo, IEnumerable<T>> what)
    {
        try { return [.. what(new DirectoryInfo(dir))]; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException) { return []; }
    }

    private static LogFile? Log(FileInfo f, bool codex)
    {
        try { return f.Length > 0 ? new(f.FullName, f.LastWriteTimeUtc, f.Length, codex) : null; } catch (IOException) { return null; }
    }

    private IEnumerable<LogFile> ClaudeFiles() =>
        List(Path.Combine(_claude(), "projects"), d => d.EnumerateDirectories()).SelectMany(d => List(d.FullName, x => x.EnumerateFiles("*.jsonl"))).Select(f => Log(f, false)).OfType<LogFile>();

    /// <summary>`sessions\2026\12\27\rollout-….jsonl`, newest days first. Codex compresses old ones to `.zst`.</summary>
    public static List<LogFile> CodexLogs(string codex, int limit)
    {
        static IEnumerable<DirectoryInfo> Newest(string dir) =>
            List(dir, d => d.EnumerateDirectories()).Where(d => d.Name.All(char.IsAsciiDigit)).OrderByDescending(d => d.Name, StringComparer.Ordinal);
        List<LogFile> found = [];
        foreach (var day in Newest(Path.Combine(codex, "sessions")).SelectMany(y => Newest(y.FullName)).SelectMany(m => Newest(m.FullName)))
        {
            found.AddRange(List(day.FullName, d => d.EnumerateFiles("rollout-*")).Where(f => f.Extension is ".jsonl" or ".zst").Select(f => Log(f, true)).OfType<LogFile>());
            if (found.Count >= limit) break;
        }
        return found;
    }

    // ---- Reading

    private PastChat? Read(LogFile f, Dictionary<string, Known> keep)
    {
        // Compressed, so only its name in Codex's own list is readable.
        if (f.Codex && f.Path.EndsWith(".zst", StringComparison.OrdinalIgnoreCase))
            return CodexId(f.Path) is { } zipped && CodexTitle(zipped) is { } name ? new(zipped, true, name, "", f.Written) : null;
        var k = _known.GetValueOrDefault(f.Path) ?? new(DateTime.MinValue, -1, new(), false, new());
        if (k.Written != f.Written || k.Size != f.Size)
        {
            var (head, done, tail) = (k.Head, k.HeadDone, k.Tail);
            if (!done)
            {
                foreach (var bytes in new[] { HeadBytes, WideHeadBytes })
                {
                    var lines = Lines(f.Path, 0, bytes);
                    head = f.Codex ? CodexHead(lines) : ClaudeHead(lines);
                    done = head.Folder.Length > 0 && head.Prompt != null;
                    if (done || head.Helper || bytes >= f.Size) break;
                }
                // A long log whose start holds no prompt won't grow one.
                if (f.Size > WideHeadBytes) done = true;
            }
            if (!f.Codex)
            {
                var t = ClaudeTail(Lines(f.Path, Math.Max(0, f.Size - TailBytes), TailBytes));
                tail = new(t.Title ?? tail.Title, t.Generated ?? tail.Generated, t.Folder ?? tail.Folder);
            }
            k = new(f.Written, f.Size, head, done, tail);
        }
        keep[f.Path] = k;
        if (k.Head.Helper) return null;
        if (f.Codex) return (k.Head.Id ?? CodexId(f.Path)) is { } id ? new(id, true, CodexTitle(id) ?? k.Head.Prompt ?? "Codex chat", k.Head.Folder, f.Written) : null;
        // Opened and closed without a word: nothing to resume.
        if ((k.Tail.Title ?? k.Tail.Generated ?? k.Head.Prompt) is not { } title) return null;
        var folder = ResumeFolder(k.Head.Folder, k.Tail.Folder, Path.GetFileName(Path.GetDirectoryName(f.Path)) ?? "");
        return new(Path.GetFileNameWithoutExtension(f.Path), false, title, folder, f.Written);
    }

    /// <summary>Whole lines of a part of a file. A line cut off at either end is dropped.</summary>
    public static List<ReadOnlyMemory<byte>> Lines(string path, long from, int count)
    {
        using var f = Folders.Open(path);
        if (f == null) return [];
        try
        {
            f.Position = from;
            var data = new byte[(int)Math.Clamp(f.Length - from, 0, count)];
            var n = f.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
            ReadOnlyMemory<byte> all = data.AsMemory(0, n);
            if (from > 0) { var first = all.Span.IndexOf((byte)'\n'); all = first < 0 ? default : all[(first + 1)..]; }
            if ((n == count || from > 0) && all.Length > 0 && all.Span[^1] != (byte)'\n') { var last = all.Span.LastIndexOf((byte)'\n'); all = last < 0 ? default : all[..last]; }
            List<ReadOnlyMemory<byte>> lines = [];
            while (all.Length > 0)
            {
                var end = all.Span.IndexOf((byte)'\n');
                var line = end < 0 ? all : all[..end];
                if (line.Length > 0) lines.Add(line);
                all = end < 0 ? default : all[(end + 1)..];
            }
            return lines;
        }
        catch (IOException) { return []; }
    }

    private static bool Has(ReadOnlyMemory<byte> line, ReadOnlySpan<byte> text) => line.Span.IndexOf(text) >= 0;

    public static Head ClaudeHead(IEnumerable<ReadOnlyMemory<byte>> lines)
    {
        var h = new Head();
        foreach (var line in lines)
        {
            if (!Has(line, "\"cwd\""u8) && !Has(line, "\"type\":\"user\""u8)) continue;
            var e = J.Parse(line.Span);
            if (h.Folder.Length == 0 && e.Get("cwd").Words is { } cwd) h = h with { Folder = cwd };
            if (h.Prompt == null && e.Get("type").Words == "user" && e.Get("isMeta").Bool != true && e.Get("isSidechain").Bool != true && e.Get("isCompactSummary").Bool != true)
            {
                var content = e.Get("message", "content");
                var texts = content.Words is { } s ? [s] : content.Items.Where(b => b.Get("type").Words == "text").Select(b => b.Get("text").Words).OfType<string>();
                h = h with { Prompt = texts.Select(Typed).FirstOrDefault(t => t != null) };
            }
            if (h.Prompt != null && h.Folder.Length > 0) break;
        }
        return h;
    }

    public static Tail ClaudeTail(IEnumerable<ReadOnlyMemory<byte>> lines)
    {
        var t = new Tail();
        foreach (var line in lines.Reverse())
        {
            if (t.Title == null && Has(line, "\"custom-title\""u8) && J.Parse(line.Span) is var c && c.Get("type").Words == "custom-title") t = t with { Title = Clean(c.Get("customTitle").Words) };
            else if (t.Generated == null && Has(line, "\"ai-title\""u8) && J.Parse(line.Span) is var a && a.Get("type").Words == "ai-title") t = t with { Generated = Clean(a.Get("aiTitle").Words ?? a.Get("title").Words) };
            else if (t.Folder == null && Has(line, "\"cwd\""u8)) t = t with { Folder = J.Parse(line.Span).Get("cwd").Words };
            if (t.Title != null && t.Folder != null) break;
        }
        return t;
    }

    public static Head CodexHead(IEnumerable<ReadOnlyMemory<byte>> lines)
    {
        var h = new Head();
        foreach (var line in lines)
        {
            if (Has(line, "\"session_meta\""u8) && J.Parse(line.Span).Get("payload") is var p && p.Get("cwd").Exists)
            {
                // Started by another chat when `source` is an object.
                if (h.Id == null) h = h with { Id = p.Get("id").Words, Folder = p.Get("cwd").Words ?? "", Helper = p.Get("source").IsObject };
            }
            else if (h.Prompt == null && (Has(line, "\"user_message\""u8) || Has(line, "\"UserMessage\""u8)))
            {
                var m = J.Parse(line.Span).Get("payload");
                if (m.Get("type").Words == "user_message") h = h with { Prompt = Typed(m.Get("message").Words ?? "") };
                else if (m.Get("item", "type").Words == "UserMessage") h = h with { Prompt = m.Get("item", "content").Items.Select(c => Typed(c.Get("text").Words ?? "")).FirstOrDefault(s => s != null) };
            }
            if (h.Helper || (h.Prompt != null && h.Id != null)) break;
        }
        return h;
    }

    /// <summary>The first line of something the person typed; null for text the tools put in themselves.</summary>
    public static string? Typed(string text)
    {
        var t = text.Trim();
        return t.StartsWith('<') || t.StartsWith("Caveat:") || t.StartsWith("[Request interrupted") || t.StartsWith("# AGENTS.md") ? null : Clean(t);
    }

    public static string? Clean(string? text) => Words.FirstLine(text, 90);

    /// <summary>Claude Code looks a chat up from the folder its log is filed under. A chat can move, so pick the one that matches.</summary>
    public static string ResumeFolder(string head, string? tail, string logFolder)
    {
        foreach (var folder in new[] { head, tail ?? "" })
        {
            if (folder.Length == 0) continue;
            var filed = Folders.Filed(folder);
            if (filed.Equals(logFolder, StringComparison.OrdinalIgnoreCase) || (filed.Length > 200 && logFolder.StartsWith(filed[..200], StringComparison.OrdinalIgnoreCase))) return folder;
        }
        return tail ?? head;
    }

    /// <summary>`rollout-2026-12-27T17-33-26-[id].jsonl`</summary>
    public static string? CodexId(string path)
    {
        var name = path[(path.LastIndexOfAny(['/', '\\']) + 1)..].Replace(".zst", "").Replace(".jsonl", "");
        return name.Length >= 36 && Guid.TryParseExact(name[^36..], "D", out _) ? name[^36..] : null;
    }

    private string? CodexTitle(string id)
    {
        var file = new FileInfo(Path.Combine(_codex(), "session_index.jsonl"));
        if (!file.Exists) return null;
        if (_codexNames?.Written != file.LastWriteTimeUtc)
        {
            Dictionary<string, string> names = [];
            foreach (var line in Lines(file.FullName, Math.Max(0, file.Length - (1 << 20)), 1 << 20))
                if (J.Parse(line.Span) is var e && e.Get("id").Words is { } i && Clean(e.Get("thread_name").Words) is { } n) names[i] = n;
            _codexNames = (file.LastWriteTimeUtc, names);
        }
        return _codexNames.Value.Names.GetValueOrDefault(id);
    }
}
