namespace GlassWidgets.Features.Desk;

/// <summary>What a player is playing. Times are in seconds; Duration is 0 when the player doesn't say (live streams).</summary>
public sealed record MediaTrack(string AppId, string Title, string Artist, string Album, double Duration, double Position, bool Playing, double Rate, DateTime SampledAt,
    bool CanPrevious = true, bool CanToggle = true, bool CanNext = true)
{
    /// <summary>Two reports about the same song share this, so its picture is only read once.</summary>
    public string Key => $"{AppId}\u001f{Title}\u001f{Artist}\u001f{Album}";

    public double LivePosition(DateTime now)
    {
        var p = Playing ? Position + Math.Max(0, (now - SampledAt).TotalSeconds) * Rate : Position;
        return Duration > 0 ? Math.Clamp(p, 0, Duration) : Math.Max(0, p);
    }

    /// <summary>
    /// From what Windows reports. Players send their position now and then, with the time it was true; some leave that
    /// time out, which reads as the year 1601.
    /// </summary>
    public static MediaTrack? From(string? appId, string? title, string? artist, string? albumArtist, string? album, TimeSpan start, TimeSpan end, TimeSpan position,
        DateTime updated, bool playing, double? rate, DateTime now, bool canPrevious, bool canToggle, bool canNext)
    {
        title = (title ?? "").Trim();
        artist = string.IsNullOrWhiteSpace(artist) ? (albumArtist ?? "").Trim() : artist.Trim();
        if (title.Length == 0 && artist.Length == 0) return null;
        var length = Math.Max(0, (end - start).TotalSeconds);
        // Radio reports absurd lengths rather than none.
        if (length > 48 * 3600) length = 0;
        var speed = rate is > 0 and <= 16 ? rate.Value : 1;
        var known = updated > now.AddDays(-2) && updated <= now.AddMinutes(1);
        return new MediaTrack(appId ?? "", title.Length > 0 ? title : "Untitled", artist, (album ?? "").Trim(), length, Math.Max(0, (position - start).TotalSeconds), playing, speed, known ? updated : now, canPrevious, canToggle, canNext);
    }

    /// <summary>The one that's playing; else the one Windows would control; else any.</summary>
    public static int Best(IReadOnlyList<MediaTrack?> tracks, int current)
    {
        if (current >= 0 && current < tracks.Count && tracks[current] is { Playing: true }) return current;
        for (var i = 0; i < tracks.Count; i++) if (tracks[i] is { Playing: true }) return i;
        if (current >= 0 && current < tracks.Count && tracks[current] != null) return current;
        for (var i = 0; i < tracks.Count; i++) if (tracks[i] != null) return i;
        return -1;
    }

    private static readonly (string Part, string Name)[] Known =
    [
        ("spotify", "Spotify"), ("msedge", "Edge"), ("microsoftedge", "Edge"), ("chrome", "Chrome"), ("firefox", "Firefox"), ("308046b0af4a39cb", "Firefox"), ("brave", "Brave"),
        ("vivaldi", "Vivaldi"), ("opera", "Opera"), ("zunemusic", "Media Player"), ("zunevideo", "Movies & TV"), ("applemusic", "Apple Music"), ("itunes", "iTunes"), ("vlc", "VLC"),
        ("tidal", "TIDAL"), ("deezer", "Deezer"), ("foobar2000", "foobar2000"), ("musicbee", "MusicBee"), ("plex", "Plex"), ("netflix", "Netflix"),
    ];

    /// <summary>"Spotify" from "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify" or "Spotify.exe"; null when the id says nothing.</summary>
    public static string? AppName(string id)
    {
        foreach (var (part, name) in Known) if (id.Contains(part, StringComparison.OrdinalIgnoreCase)) return name;
        var text = id[(id.LastIndexOfAny(['\\', '/']) + 1)..];
        if (text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) text = text[..^4];
        else if (text.IndexOf('_') is > 0 and var end) text = text[..end].Split('.')[^1];
        else if (text.Contains('.')) text = text.Split('.')[^1];
        if (text.Length is < 2 or > 24 || (text.Length >= 12 && text.All(char.IsAsciiHexDigit))) return null;
        return char.ToUpperInvariant(text[0]) + text[1..];
    }
}
