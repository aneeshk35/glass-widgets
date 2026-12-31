using System.Text.Json;
using System.Text.Json.Serialization;

namespace GlassWidgets.Features.Desk;

public enum ClipKind { Text, Link, Picture, Files }

/// <summary>Something that was copied. Text is the text or link, or one file path per line.</summary>
public sealed record ClipItem(ClipKind Kind, string Text, DateTime Date)
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public bool Pinned { get; init; }
    /// <summary>The picture. Never saved to disk.</summary>
    [JsonIgnore] public byte[]? Png { get; init; }
    [JsonIgnore] public int Width { get; init; }
    [JsonIgnore] public int Height { get; init; }

    /// <summary>The same content, copied again.</summary>
    public bool SameAs(ClipItem o) => Kind == o.Kind && Text == o.Text && (Png ?? []).AsSpan().SequenceEqual(o.Png ?? []);

    [JsonIgnore]
    public string Title
    {
        get
        {
            switch (Kind)
            {
                case ClipKind.Link:
                    var at = Text.IndexOf("://", StringComparison.Ordinal);
                    var link = at < 0 ? Text : Text[(at + 3)..];
                    return link.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? link[4..] : link;
                case ClipKind.Picture: return Width > 0 ? $"Picture, {Width} \u00d7 {Height}" : "Picture";
                case ClipKind.Files:
                    var names = Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(NameOf).ToList();
                    return names.Count switch { 0 => "File", 1 => names[0], _ => $"{names[0]} and {names.Count - 1} more" };
                default: return string.Join(' ', Text[..Math.Min(Text.Length, 300)].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            }
        }
    }

    [JsonIgnore] public string Icon => Kind switch { ClipKind.Link => "link", ClipKind.Picture => "picture", ClipKind.Files => "file", _ => "document" };

    private static string NameOf(string path)
    {
        var name = path.TrimEnd('\\', '/');
        name = name[(name.LastIndexOfAny(['\\', '/']) + 1)..];
        return name.Length > 0 ? name : path;
    }
}

public enum ClipForget { Hour, Workday, Day, Week, Never }

/// <summary>What may be kept, for how long and how much of it.</summary>
public static class ClipRules
{
    public const int Items = 30, TextLength = 500_000, FilesAtOnce = 200;
    public const int Picture = 8 << 20;          // bytes
    public const int RawPicture = 256 << 20;     // bytes, for pictures that arrive uncompressed
    public const long Pictures = 48 << 20;       // bytes, all together

    public static string Title(ClipForget f) => f switch { ClipForget.Hour => "An hour", ClipForget.Workday => "8 hours", ClipForget.Day => "A day", ClipForget.Week => "A week", _ => "Never" };
    public static TimeSpan Time(ClipForget f) => f switch
    {
        ClipForget.Hour => TimeSpan.FromHours(1), ClipForget.Workday => TimeSpan.FromHours(8), ClipForget.Day => TimeSpan.FromDays(1), ClipForget.Week => TimeSpan.FromDays(7), _ => TimeSpan.MaxValue,
    };

    /// <summary>Clipboard formats that programs add to say "don't keep this". Password managers do.</summary>
    public static readonly string[] PrivateFormats = ["ExcludeClipboardContentFromMonitorProcessing", "Clipboard Viewer Ignore"];
    /// <summary>A format holding a number: 0 means "not in any clipboard history".</summary>
    public const string HistoryFormat = "CanIncludeInClipboardHistory";

    /// <summary>
    /// False for what was marked private and for copies made in password managers. `apps` are the names of the programs
    /// that may have made the copy: the clipboard's owner and the one in front.
    /// </summary>
    public static bool MayKeep(bool markedPrivate, uint? canInclude, IEnumerable<string> apps) =>
        !markedPrivate && canInclude != 0 && !apps.Any(a => PasswordApps.Any(p => a.Contains(p, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Parts of the program names of password managers.</summary>
    private static readonly string[] PasswordApps =
    [
        "1password", "onepassword", "bitwarden", "lastpass", "dashlane", "keepass", "enpass", "nordpass", "protonpass", "proton pass", "roboform", "strongbox",
        "keeperpassword", "keeper password", "keepersecurity", "stickypassword", "sticky password", "passwordsafe", "password safe", "pwsafe", "authenticator", "padloc", "buttercup",
    ];

    public static bool IsLink(string text) =>
        text.Length < 4000 && !text.Any(char.IsWhiteSpace) && Uri.TryCreate(text, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && u.Host.Length > 0 && text.Contains("://");

    /// <summary>An item for copied text, or null when it's blank or too long.</summary>
    public static ClipItem? OfText(string text, DateTime now)
    {
        if (text.Length > TextLength || string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        return IsLink(trimmed) ? new ClipItem(ClipKind.Link, trimmed, now) : new ClipItem(ClipKind.Text, text, now);
    }

    /// <summary>
    /// A device-independent bitmap (what CF_DIB holds) as a .bmp file, or null when its header doesn't add up. Only the
    /// file header is missing; its one hard part is where the pixels start.
    /// </summary>
    public static byte[]? BmpFromDib(ReadOnlySpan<byte> dib)
    {
        if (dib.Length < 40) return null;
        var header = BitConverter.ToInt32(dib);
        int bits = BitConverter.ToUInt16(dib[14..]), compression = BitConverter.ToInt32(dib[16..]);
        long colors = BitConverter.ToUInt32(dib[32..]);
        if (header < 40 || header > dib.Length || bits is not (1 or 4 or 8 or 16 or 24 or 32) || colors > 256) return null;
        if (colors == 0 && bits <= 8) colors = 1L << bits;
        // The old header is followed by three color masks when the pixels use them; newer headers hold them inside.
        var masks = header == 40 && compression == 3 ? 12 : 0;
        var pixels = header + masks + colors * 4;
        if (pixels >= dib.Length) return null;
        var file = new byte[14 + dib.Length];
        file[0] = (byte)'B'; file[1] = (byte)'M';
        BitConverter.TryWriteBytes(file.AsSpan(2), file.Length);
        BitConverter.TryWriteBytes(file.AsSpan(10), (int)(14 + pixels));
        dib.CopyTo(file.AsSpan(14));
        return file;
    }
}

/// <summary>The list itself, newest first. Not thread safe: use it on the UI thread.</summary>
public sealed class ClipList
{
    public IReadOnlyList<ClipItem> Items => _items;
    private List<ClipItem> _items = [];

    public void Add(ClipItem item)
    {
        if (_items.Find(i => i.SameAs(item)) is { } old)
        {
            // Copied again: it moves to the top and stays pinned if it was.
            item = item with { Id = old.Id, Pinned = old.Pinned };
            _items.Remove(old);
        }
        _items = Trimmed([item, .. _items]);
    }

    /// <summary>Puts back what was saved, behind what's been copied since.</summary>
    public void Restore(IEnumerable<ClipItem> kept) => _items = Trimmed([.. _items, .. kept.Where(k => !_items.Any(i => i.SameAs(k)))]);

    public ClipItem? Find(Guid id) => _items.Find(i => i.Id == id);
    public void MoveToTop(Guid id, DateTime now) { if (Find(id) is { } i) { _items.Remove(i); _items.Insert(0, i with { Date = now }); } }
    public void TogglePin(Guid id) { var at = _items.FindIndex(i => i.Id == id); if (at >= 0) { _items[at] = _items[at] with { Pinned = !_items[at].Pinned }; _items = Trimmed(_items); } }
    public void Remove(Guid id) => _items.RemoveAll(i => i.Id == id);
    public void Clear(bool pinnedToo) => _items = pinnedToo ? [] : [.. _items.Where(i => i.Pinned)];

    /// <summary>True when something was old enough to forget. Pinned copies stay.</summary>
    public bool Prune(ClipForget forget, DateTime now) => _items.RemoveAll(i => !i.Pinned && now - i.Date >= ClipRules.Time(forget)) > 0;

    /// <summary>Keeps every pinned item, then the newest up to the limits.</summary>
    private static List<ClipItem> Trimmed(List<ClipItem> items)
    {
        var count = items.Count(i => i.Pinned);
        var bytes = items.Where(i => i.Pinned).Sum(i => (long)(i.Png?.Length ?? 0));
        return [.. items.Where(i =>
        {
            if (i.Pinned) return true;
            var size = i.Png?.Length ?? 0;
            if (count >= ClipRules.Items || bytes + size > ClipRules.Pictures) return false;
            count++;
            bytes += size;
            return true;
        })];
    }

    // ---- Kept file

    /// <summary>Saves the words, never the pictures, encrypted for this Windows user. False when it couldn't.</summary>
    public static bool Write(IEnumerable<ClipItem> items, string path, IProtector? protector)
    {
        if (protector == null) return false;
        try { return AppPaths.WriteSafely(path, protector.Protect(JsonSerializer.SerializeToUtf8Bytes(items.Where(i => i.Kind != ClipKind.Picture).ToList()))); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or System.Security.Cryptography.CryptographicException) { return false; }
    }

    public static List<ClipItem> Read(string path, IProtector? protector)
    {
        if (protector == null || !File.Exists(path)) return [];
        try { return [.. (JsonSerializer.Deserialize<List<ClipItem>>(protector.Unprotect(File.ReadAllBytes(path))) ?? []).Where(i => i is { Text: not null, Kind: not ClipKind.Picture })]; }
        catch (Exception) { return []; }     // from another Windows account, or damaged: nothing worth keeping
    }
}
