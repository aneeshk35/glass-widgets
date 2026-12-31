namespace GlassWidgets.Features.Desk;

/// <summary>
/// One program in Windows' own record of who used the microphone or camera. App is a package family name, or a program's
/// path. Times are Windows file times; Stop is 0 while it's in use.
/// </summary>
public sealed record SensorRecord(string App, bool Packaged, long Start, long Stop);

/// <summary>The microphone or camera is on: who uses it ("Zoom", "Zoom +1") and since when (UTC).</summary>
public sealed record SensorUse(string? Name, DateTime? Since);

public static class OnAir
{
    /// <summary>Program paths are kept with # where the \ goes: "C:#Program Files#Zoom#bin#Zoom.exe".</summary>
    public static string PathOf(string key) => key.Replace('#', '\\');

    /// <summary>
    /// Who uses it now. A program that crashed, or a PC that lost power, leaves a record that never ends, so one from
    /// before Windows started, or of a program that isn't running, doesn't count.
    /// </summary>
    public static SensorUse? InUse(IEnumerable<SensorRecord> records, DateTime started, DateTime now, Func<SensorRecord, bool> running, Func<SensorRecord, string?> name)
    {
        var live = records.Where(r => r is { Stop: 0, Start: > 0 }).Select(r => (Record: r, Since: Time(r.Start))).Where(r => r.Since is { } t && t >= started && t <= now.AddMinutes(1) && running(r.Record))
            .OrderBy(r => r.Since).ToList();
        return live.Count == 0 ? null : new SensorUse(Joined(live.Select(r => name(r.Record)).OfType<string>()), live[0].Since);
    }

    private static DateTime? Time(long file) { try { return DateTime.FromFileTimeUtc(file); } catch (ArgumentOutOfRangeException) { return null; } }

    /// <summary>"Zoom", or "Zoom +1" when several programs listen.</summary>
    public static string? Joined(IEnumerable<string> names)
    {
        var unique = names.Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return unique.Count switch { 0 => null, 1 => unique[0], _ => $"{unique[0]} +{unique.Count - 1}" };
    }

    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MSTeams"] = "Teams", ["ms-teams"] = "Teams", ["MicrosoftTeams"] = "Teams", ["Teams"] = "Teams", ["Microsoft.WindowsCamera"] = "Camera app", ["Microsoft.WindowsSoundRecorder"] = "Sound Recorder",
        ["Microsoft.ScreenSketch"] = "Snipping Tool", ["Microsoft.SkypeApp"] = "Skype", ["chrome"] = "Chrome", ["msedge"] = "Edge", ["firefox"] = "Firefox", ["brave"] = "Brave", ["Zoom"] = "Zoom", ["Discord"] = "Discord",
        ["slack"] = "Slack", ["obs64"] = "OBS", ["obs32"] = "OBS", ["Webex"] = "Webex", ["CiscoCollabHost"] = "Webex", ["msedgewebview2"] = "Web page",
    };

    /// <summary>A name people know. `title` is what the program calls itself, when that could be read.</summary>
    public static string NameOf(SensorRecord r, string? title)
    {
        string id;
        if (r.Packaged) id = r.App.Split('_')[0];
        else
        {
            id = PathOf(r.App);
            id = id[(id.LastIndexOf('\\') + 1)..];
            if (id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) id = id[..^4];
        }
        if (Known.TryGetValue(id, out var known)) return known;
        // Some programs leave a template's text in their description, or a whole sentence.
        if (title?.Trim() is { Length: > 1 and <= 28 } t && !t.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)) return t;
        if (r.Packaged) id = id.Split('.')[^1];
        return id.Length > 0 ? char.ToUpperInvariant(id[0]) + id[1..] : "A program";
    }

    public static string? Elapsed(DateTime? since, DateTime now)
    {
        if (since is not { } s) return null;
        var minutes = (long)Math.Max(0, (now - s).TotalMinutes);
        return minutes < 1 ? "just now" : minutes < 60 ? $"{minutes} min" : $"{minutes / 60}h {minutes % 60}m";
    }

    /// <summary>"Zoom, 12 min" for the simple look.</summary>
    public static string Caption(SensorUse? mic, SensorUse? camera, DateTime now)
    {
        if (mic == null && camera == null) return "mic and camera off";
        var who = mic?.Name ?? camera?.Name ?? (mic != null && camera != null ? "mic and camera" : mic != null ? "microphone" : "camera");
        var since = new[] { mic?.Since, camera?.Since }.Where(d => d != null).Min();
        return Elapsed(since, now) is { } time ? $"{who}, {time}" : who;
    }
}

/// <summary>
/// Decides when "you went live" or "you're done" is worth acting on: once the mic and camera have been one way for a
/// moment, and only when that's news. Survives a restart through `announced`.
/// </summary>
public sealed class AirSwitch(bool announced)
{
    public static readonly TimeSpan OnAfter = TimeSpan.FromSeconds(1.5), OffAfter = TimeSpan.FromSeconds(4);

    private bool _announced = announced, _seen = announced;
    private DateTime _since = DateTime.MaxValue;

    /// <summary>True for "went live", false for "done", null for nothing new.</summary>
    public bool? Step(bool live, DateTime now)
    {
        if (live != _seen || _since == DateTime.MaxValue) (_seen, _since) = (live, now);
        if (_seen == _announced || Due(now) is { Ticks: > 0 }) return null;
        return _announced = _seen;
    }

    /// <summary>Nobody will be watching any more. True when "went live" was announced and "done" is still owed.</summary>
    public bool Stop()
    {
        var owed = _announced;
        (_announced, _seen, _since) = (false, false, DateTime.MaxValue);
        return owed;
    }

    /// <summary>How long until Step has something to say if nothing changes, or null.</summary>
    public TimeSpan? Due(DateTime now)
    {
        if (_seen == _announced || _since == DateTime.MaxValue) return null;
        var left = _since + (_seen ? OnAfter : OffAfter) - now;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }
}
