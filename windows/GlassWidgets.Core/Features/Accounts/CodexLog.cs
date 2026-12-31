using System.Text;

namespace GlassWidgets.Features.Accounts;

/// <summary>Usage as Codex on this PC last heard it. Codex writes its limits into its session files after every reply, so they
/// can be read without signing in anywhere.</summary>
public static class CodexLog
{
    public sealed record Found(IReadOnlyList<UsageWindow> Windows, DateTime At);

    private const int Tail = 256 << 10;

    /// <summary>The newest limits under `home` (the .codex folder), or null. Reads the ends of a few files only.</summary>
    public static Found? Read(string home, DateTime now)
    {
        try
        {
            var root = new DirectoryInfo(Path.Combine(home, "sessions"));
            if (!root.Exists) return null;
            // A resumed session keeps writing to its first file, in the folder of the day it started, so look back a while.
            var days = Numbered(root).SelectMany(Numbered).SelectMany(Numbered).Take(45);
            var all = days.SelectMany(d => d.EnumerateFiles("rollout-*.jsonl")).ToList();
            // Windows only puts the time of a change on a file once it's closed, and Codex keeps the file of a running
            // session open. So the sessions that started last (their names begin with the time) are read too, and the
            // times inside decide.
            var files = all.OrderByDescending(f => f.LastWriteTimeUtc).Take(4).Concat(all.OrderByDescending(f => f.Name, StringComparer.Ordinal).Take(4)).DistinctBy(f => f.FullName);
            Found? best = null;
            foreach (var f in files)
            {
                if (Newest(TailLines(f.FullName)) is { } found && (best == null || found.At > best.At)) best = found;
            }
            if (best == null || best.At > now.AddMinutes(5)) return null;
            // A window that has reset since says nothing about now, and one without a reset time is only good for a while.
            var windows = best.Windows.Where(w => w.ResetsAt is { } r ? r > now : now - best.At < TimeSpan.FromHours(5)).ToList();
            return windows.Count > 0 ? new Found(windows, best.At) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }

        static IEnumerable<DirectoryInfo> Numbered(DirectoryInfo d) => d.EnumerateDirectories().Where(s => s.Name.All(char.IsAsciiDigit)).OrderByDescending(s => s.Name, StringComparer.Ordinal);
    }

    /// <summary>The last limits in a session file's lines.</summary>
    public static Found? Newest(IReadOnlyList<string> lines)
    {
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            // Most lines are long and about something else.
            if (!lines[i].Contains("\"rate_limits\"", StringComparison.Ordinal)) continue;
            var entry = J.Parse(lines[i]);
            var payload = entry.Get("payload");
            if (entry.Get("type").Str != "event_msg" || payload.Get("type").Str != "token_count" || !payload.Get("rate_limits").IsObject || UsageParsers.Date(entry.Get("timestamp")) is not { } at) continue;
            if (UsageParsers.Codex(payload, at) is { Windows.Count: > 0 } read) return new Found(read.Windows, at);
        }
        return null;
    }

    private static List<string> TailLines(string path)
    {
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var from = Math.Max(0, s.Length - Tail);
        s.Seek(from, SeekOrigin.Begin);
        var bytes = new byte[Math.Min(Tail, s.Length)];
        var n = s.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        var lines = Encoding.UTF8.GetString(bytes, 0, n).Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        // The first one is probably cut in half.
        if (from > 0 && lines.Count > 0) lines.RemoveAt(0);
        return lines;
    }
}
