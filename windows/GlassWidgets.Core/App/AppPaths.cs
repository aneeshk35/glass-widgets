namespace GlassWidgets;

/// <summary>Where the app keeps its own files.</summary>
public static class AppPaths
{
    /// <summary>Local, not Roaming: a roaming profile would carry this PC's identity and keys to the next PC.</summary>
    public static string Data { get; private set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassWidgets");

    public static string Home { get; private set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>True in tests and offscreen drawings, which must not touch the person's real files or accounts.</summary>
    public static bool IsTemporary { get; private set; }

    /// <summary>Uses a fresh, empty folder instead of the real one. Call before anything else.</summary>
    public static void UseTemporary(string name)
    {
        Data = Path.Combine(Path.GetTempPath(), $"GlassWidgets-{name}-{Environment.ProcessId}");
        Directory.CreateDirectory(Data);
        IsTemporary = true;
    }

    public static string File(string name) => Path.Combine(Data, name);

    /// <summary>Files whose last swap failed to the end, so a file that can never be written costs the wait once, not at every save.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Stuck = new();

    /// <summary>Writes a temp file and swaps it in, so a crash mid-save never leaves half a file. Settings are saved on the UI
    /// thread, at every step of a slider, so this must not keep waiting for a file that stays locked.</summary>
    public static bool WriteSafely(string path, ReadOnlySpan<byte> data)
    {
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var s = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                s.Write(data);
                s.Flush(flushToDisk: true);
            }
            // A virus scanner or backup often holds a file for a moment, and Windows then refuses the swap.
            for (var tries = 0; ; tries++)
            {
                try { System.IO.File.Move(tmp, path, overwrite: true); Stuck.TryRemove(path, out _); return true; }
                catch (Exception e) when (tries < 4 && !Stuck.ContainsKey(path) && (e is IOException or UnauthorizedAccessException)) { Thread.Sleep(20 << tries); }
            }
        }
        catch
        {
            Stuck[path] = true;
            try { System.IO.File.Delete(tmp); } catch { }
            return false;
        }
    }
}
