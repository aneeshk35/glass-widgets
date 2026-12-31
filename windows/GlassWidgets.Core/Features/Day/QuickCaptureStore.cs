using System.Text.Json;
using System.Text.Json.Nodes;

namespace GlassWidgets.Features.Day;

public sealed record Note(Guid Id, string Text, DateTime Created);

/// <summary>Quick notes, saved in notes.json in the same form as on the Mac.</summary>
public sealed class QuickCaptureStore : WidgetStore
{
    public const int MostText = 4000;

    /// <summary>Newest first. Only what was typed until the file has been read.</summary>
    public List<Note> Notes { get; private set; } = [];
    /// <summary>The file has been read, so an empty list means there are none.</summary>
    public bool Loaded { get; private set; }
    /// <summary>What's shown couldn't be saved, or the saved notes couldn't be read.</summary>
    public string? Problem { get; private set; }
    /// <summary>The note deleted a moment ago and where it was.</summary>
    public (Note Note, int At)? Deleted { get; private set; }

    private readonly string _path;
    private readonly SemaphoreSlim _file = new(1, 1);
    private readonly HashSet<Guid> _gone = [];
    private int _deletes;

    public QuickCaptureStore(bool sample, string? path = null) : base(sample, "quickCapture")
    {
        _path = path ?? AppPaths.File("notes.json");
        if (!sample) return;
        Loaded = true;
        Notes = [.. new[] { "Ask about the poster size", "Book the room for Thursday", "Try the slower intro", "Return the library books" }.Select((t, i) => new Note(Guid.NewGuid(), t, DateTime.UtcNow.AddHours(-i)))];
    }

    /// <summary>Only until the file has been read once; after that this copy is the newest there is.</summary>
    public override TimeSpan Interval => Loaded ? Never : TimeSpan.FromSeconds(10);

    public override async Task Refresh()
    {
        if (Loaded) return;
        await _file.WaitAsync();
        List<Note>? saved;
        try { saved = Read(_path); }
        finally { _file.Release(); }
        Publish(() =>
        {
            if (Loaded) return;
            if (saved == null) { Problem = "Couldn't read your saved notes"; return; }
            Loaded = true;
            Problem = null;
            // Anything typed while the file was being read stays on top.
            var typed = Notes.Count > 0;
            Notes = [.. Notes, .. saved.Where(n => Notes.All(o => o.Id != n.Id) && !_gone.Contains(n.Id))];
            if (typed || _gone.Count > 0) SaveSoon();
        });
        AppHost.Post(UpdateActive);
    }

    public void Add(string text)
    {
        text = text.Trim();
        if (IsSample || text.Length == 0) return;
        if (text.Length > MostText) text = text[..MostText];
        Publish(() => { Notes = [new Note(Guid.NewGuid(), text, DateTime.UtcNow), .. Notes]; SaveSoon(); });
    }

    public void Remove(Note note)
    {
        var at = Notes.FindIndex(n => n.Id == note.Id);
        if (IsSample || at < 0) return;
        var mine = ++_deletes;
        Publish(() => { _gone.Add(note.Id); Notes = [.. Notes.Where(n => n.Id != note.Id)]; Deleted = (note, at); SaveSoon(); });
        // Long enough to notice a slip.
        _ = Task.Delay(6000).ContinueWith(_ => AppHost.Post(() => { if (_deletes == mine && Deleted != null) Publish(() => Deleted = null); }), TaskScheduler.Default);
    }

    public void Undo()
    {
        if (Deleted is not { } d) return;
        Publish(() =>
        {
            Deleted = null;
            _gone.Remove(d.Note.Id);
            var notes = Notes.ToList();
            notes.Insert(Math.Min(d.At, notes.Count), d.Note);
            Notes = notes;
            SaveSoon();
        });
    }

    /// <summary>Never before the file was read: that would replace the saved notes with only the new ones.</summary>
    private void SaveSoon()
    {
        if (IsSample || !Loaded) return;
        Saving = Task.Run(async () =>
        {
            await _file.WaitAsync();
            bool ok;
            // The list as it is now, so that of two saves the last one to run is never the older one.
            try { ok = AppPaths.WriteSafely(_path, Write(Notes)); }
            finally { _file.Release(); }
            Publish(() => Problem = ok ? null : "Couldn't save your notes");
        });
    }

    /// <summary>The last save, for tests.</summary>
    public Task Saving { get; private set; } = Task.CompletedTask;

    // ---- The file

    /// <summary>Dates are seconds since 2001, which is how the Mac app writes them.</summary>
    private static readonly DateTime Epoch = new(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static byte[] Write(IEnumerable<Note> notes) => JsonSerializer.SerializeToUtf8Bytes(new JsonArray([.. notes.Select(n => (JsonNode)new JsonObject
        { ["id"] = n.Id.ToString().ToUpperInvariant(), ["text"] = n.Text, ["created"] = (n.Created - Epoch).TotalSeconds })]));

    /// <summary>Null when the file is there but can't be opened now. One that isn't notes at all is kept aside.</summary>
    private static List<Note>? Read(string path)
    {
        try
        {
            var data = File.ReadAllBytes(path);
            if (Parse(data) is { } notes) return notes;
            File.Move(path, path + ".bad", overwrite: true);
            return [];
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public static List<Note>? Parse(byte[] data)
    {
        var json = J.Parse(data);
        if (!json.IsArray) return null;
        return [.. json.Items.Where(n => !string.IsNullOrEmpty(n.Get("text").Str)).Select(n => new Note(
            Guid.TryParse(n.Get("id").Str, out var id) ? id : Guid.NewGuid(), n.Get("text").Str!, n.Get("created").Num is { } s && Math.Abs(s) < 1e10 ? Epoch.AddSeconds(s) : Epoch))];
    }

    public override Glance Glance(DateTime now)
    {
        if (!Loaded) return new("", Problem == null ? "one moment" : "can't read notes", Art: new Art.Icon("edit"));
        return new("", Notes.Count == 0 ? "write a thought" : DayText.Short(Notes[0].Text), Art: new Art.Icon("edit"));
    }
}
