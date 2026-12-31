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

    /// <summary>Writes a temp file and swaps it in, so a crash mid-save never leaves half a file.</summary>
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
                try { System.IO.File.Move(tmp, path, overwrite: true); return true; }
                catch (Exception e) when (tries < 4 && (e is IOException or UnauthorizedAccessException)) { Thread.Sleep(20 << tries); }
            }
        }
        catch
        {
            try { System.IO.File.Delete(tmp); } catch { }
            return false;
        }
    }
}
