namespace GlassWidgets.Features.Agents;

/// <summary>A file in the Downloads folder.</summary>
public sealed record DownloadFile(string Name, long Size, DateTime Made, DateTime Written);

/// <summary>A browser download. How much is still to come isn't known, only how much is there.</summary>
public sealed record Download(string Name, long Size, DateTime Started, DateTime Grew, DateTime? Done = null)
{
    public bool Running => Done == null;
}

/// <summary>
/// Finds downloads by the half-finished files browsers keep: .crdownload (Chrome, Edge, Brave), .part (Firefox) and
/// .partial. An old one left behind by a download that failed doesn't grow, so only ones that do are listed.
/// </summary>
internal sealed class DownloadWatch
{
    /// <summary>One that hasn't grown for this long has stopped or is paused.</summary>
    public static readonly TimeSpan Silence = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan KeepFinished = TimeSpan.FromMinutes(2);

    private sealed record Seen(DownloadFile File, string Title, DateTime First, DateTime Grew);

    /// <summary>By the time the file was made, which stays the same when the browser renames it.</summary>
    private Dictionary<(DateTime Made, int Nth), Seen> _partial = [];
    private List<Download> _finished = [];
    private DateTime _looked;

    public static bool IsPartial(string name) => Ending(name) != null;
    private static string? Ending(string name) => new[] { ".crdownload", ".partial", ".part" }.FirstOrDefault(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase) && name.Length > e.Length);

    /// <summary>Running ones first, newest first.</summary>
    public List<Download> Update(IReadOnlyList<DownloadFile> files, DateTime now)
    {
        // After a break (the widget was off or covered) nothing can be said about when something finished.
        var fresh = now - _looked > Silence;
        if (fresh) _partial = [];
        var next = new Dictionary<(DateTime, int), Seen>();
        foreach (var same in files.Where(f => IsPartial(f.Name)).GroupBy(f => f.Made))
            foreach (var (n, f) in same.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Index())
            {
                var before = _partial.GetValueOrDefault((f.Made, n));
                // The first time, the file's own time is all there is to go by. Later on, its size says it for sure.
                var grew = before == null ? !fresh || f.Written > now ? now : f.Written : f.Size > before.File.Size ? now : before.Grew;
                next[(f.Made, n)] = new(f, TitleOf(f, files), before?.First ?? (f.Made < now ? f.Made : now), grew);
            }
        foreach (var (key, was) in _partial)
        {
            if (next.ContainsKey(key)) continue;
            // Gone: done if the whole file is there now, else cancelled. The name alone only says so for one that was just being
            // written, since an old leftover may have been thrown away beside a file of that name.
            var name = now - was.Grew < Silence ? was.Title : null;
            if (files.FirstOrDefault(f => !IsPartial(f.Name) && f.Size > 0 && f.Size >= was.File.Size && (f.Made == key.Made || f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) is { } whole)
                _finished.Add(new(whole.Name, whole.Size, was.First, now, now));
        }
        (_partial, _looked) = (next, now);
        _finished = [.. _finished.Where(d => now - d.Done < KeepFinished).TakeLast(30)];
        return [.. next.Values.Where(s => now - s.Grew < Silence).Select(s => new Download(s.Title, s.File.Size, s.First, s.Grew)).OrderByDescending(d => d.Started),
            .. _finished.OrderByDescending(d => d.Done)];
    }

    public void ClearFinished() => _finished = [];

    /// <summary>The name the file will have, as far as it can be told.</summary>
    internal static string TitleOf(DownloadFile partial, IReadOnlyList<DownloadFile> files)
    {
        var name = partial.Name[..^Ending(partial.Name)!.Length];
        // Chrome doesn't use the real name while it still checks the file.
        if (name.StartsWith("Unconfirmed ", StringComparison.OrdinalIgnoreCase) && name[12..].All(char.IsAsciiDigit)) return "New download";
        // Firefox writes to a made-up name, and holds the real one with an empty file.
        if (partial.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
            && files.Where(f => f.Size == 0 && !IsPartial(f.Name) && (f.Made - partial.Made).Duration() < TimeSpan.FromSeconds(5) && Path.GetExtension(f.Name).Equals(Path.GetExtension(name), StringComparison.OrdinalIgnoreCase))
                .MinBy(f => (f.Made - partial.Made).Duration()) is { } holder) return holder.Name;
        return name;
    }

    /// <summary>What's in the folder now. Null when it can't be read.</summary>
    public static List<DownloadFile>? List(string folder)
    {
        try
        {
            var all = new List<DownloadFile>();
            foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0 }).Take(20_000))
            {
                try
                {
                    // The listing is out of date for a file that's being written, so ask about those one by one.
                    if (IsPartial(f.Name)) f.Refresh();
                    if (f.Exists) all.Add(new(f.Name, f.Length, f.CreationTimeUtc, f.LastWriteTimeUtc));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            return all;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
}

/// <summary>Claude Code and Codex sessions, and downloads in progress.</summary>
public sealed class TasksStore : AgentFeedStore
{
    private readonly Func<string> _folder;
    private readonly DownloadWatch _watch = new();
    private readonly Lock _gate = new();

    public IReadOnlyList<Download> Downloads { get; private set; } = [];
    /// <summary>Null until the Downloads folder was looked at.</summary>
    public bool? FolderOpens { get; private set; }

    /// <param name="folder">Where the Downloads folder is now; people move it.</param>
    public TasksStore(bool sample, Func<string> folder) : base(sample, "tasks")
    {
        _folder = folder;
        if (!sample) return;
        var now = DateTime.UtcNow;
        Downloads = [new("ubuntu-26.04-desktop-amd64.iso", 1_932_735_283, now.AddSeconds(-95), now), new("Field trip photos.zip", 88_080_384, now.AddSeconds(-160), now, now.AddSeconds(-30))];
        FolderOpens = true;
    }

    public override TimeSpan Interval => TimeSpan.FromSeconds(3);

    public override Task Refresh()
    {
        var files = DownloadWatch.List(_folder());
        IReadOnlyList<Download> found;
        lock (_gate) found = files == null ? [] : _watch.Update(files, DateTime.UtcNow);
        if (FolderOpens != (files != null) || !found.SequenceEqual(Downloads)) Publish(() => (Downloads, FolderOpens) = (found, files != null));
        return Task.CompletedTask;
    }

    public void ClearFinished()
    {
        lock (_gate) _watch.ClearFinished();
        Publish(() => Downloads = [.. Downloads.Where(d => d.Running)]);
    }

    public override Glance Glance(DateTime now)
    {
        var downloads = Downloads.Where(d => d.Running).ToList();
        var agents = Working.Count();
        if (downloads.Count + agents is > 0 and var n)
            return new($"{n}", downloads.Count == 0 ? n == 1 ? "agent working" : "agents working" : agents == 0 ? n == 1 ? "download running" : "downloads running" : "agents and downloads");
        if (!Loaded || FolderOpens == null) return new("", Failed ? "couldn't look" : "looking", Art: new Art.Icon("checklist"));
        if (FolderOpens == false) return new("", "can't see downloads", Art: new Art.Icon("checklist"));
        return new("", "nothing running", Art: new Art.Icon("check"));
    }
}
