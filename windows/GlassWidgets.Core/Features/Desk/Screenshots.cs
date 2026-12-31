namespace GlassWidgets.Features.Desk;

/// <summary>One screenshot. Times are UTC. Everything but the path tells this file from a newer one with the same name.</summary>
public sealed record Shot(string Path, DateTime Taken, DateTime Changed, long Size, bool OnlyInCloud = false)
{
    public string Id => $"{Path}|{Changed.Ticks}|{Size}";
}

/// <summary>A folder to look in. In a folder that's only for screenshots every picture counts; elsewhere the name has to say so.</summary>
public sealed record ShotFolder(string Path, bool OnlyScreenshots);

public static class Screenshots
{
    private static readonly HashSet<string> Pictures = new([".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".heic", ".tif", ".tiff"], StringComparer.OrdinalIgnoreCase);

    private static readonly string[] Names =
    [
        "Screenshot", "Screen Shot", "Snip", "Snipping", "ShareX", "Greenshot", "Lightshot", "Bildschirmfoto", "Bildschirmaufnahme", "Capture d\u2019\u00e9cran", "Capture d'\u00e9cran", "Captura de pantalla",
        "Captura de tela", "Captura de ecr\u00e3", "Schermata", "Schermafbeelding", "Sk\u00e4rmbild", "Sk\u00e4rmavbild", "Sk\u00e6rmbillede", "Skjermbilde", "スクリーンショット", "屏幕截图", "螢幕擷取畫面", "스크린샷", "Снимок экрана",
    ];

    public static bool IsPicture(string name) => Pictures.Contains(Path.GetExtension(name));
    public static bool NamedLikeOne(string name) => Names.Any(n => name.StartsWith(n, StringComparison.OrdinalIgnoreCase));

    /// <summary>Set by OneDrive and the like on files that are only online: opening one downloads it.</summary>
    private const FileAttributes RecallOnOpen = (FileAttributes)0x40000, RecallOnRead = (FileAttributes)0x400000;

    /// <summary>Newest first. Throws what the file system throws when a folder that exists can't be read.</summary>
    public static List<Shot> Find(IEnumerable<ShotFolder> folders, int limit)
    {
        var all = new List<Shot>();
        foreach (var folder in folders)
        {
            var dir = new DirectoryInfo(folder.Path);
            if (!dir.Exists) continue;
            // One look at the folder gives names, dates and sizes, without opening a file.
            foreach (var f in dir.EnumerateFiles("*", new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System }))
            {
                if (!IsPicture(f.Name) || !(folder.OnlyScreenshots || NamedLikeOne(f.Name)) || f.Length == 0) continue;
                all.Add(Of(f));
            }
        }
        return [.. all.DistinctBy(s => s.Path, StringComparer.OrdinalIgnoreCase).OrderByDescending(s => s.Taken).Take(limit)];
    }

    // A copied file has a new creation date and an edited one a new change date: the older of the two is when it was taken.
    private static Shot Of(FileInfo f) => new(f.FullName, f.CreationTimeUtc < f.LastWriteTimeUtc ? f.CreationTimeUtc : f.LastWriteTimeUtc, f.LastWriteTimeUtc, f.Length,
        (f.Attributes & (FileAttributes.Offline | RecallOnOpen | RecallOnRead)) != 0);

    /// <summary>Whether it's still the very file that was shown, right before it's thrown away.</summary>
    public static bool StillThere(Shot shot)
    {
        try { var f = new FileInfo(shot.Path); return f.Exists && Of(f).Id == shot.Id; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public static string Age(DateTime taken, DateTime now)
    {
        var s = DateText.Short(taken, now);
        return s == "now" ? "just now" : s + " ago";
    }
}
