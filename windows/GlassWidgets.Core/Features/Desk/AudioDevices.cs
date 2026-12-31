namespace GlassWidgets.Features.Desk;

/// <summary>A speaker or microphone. Name is short enough for a row, FullName is what Windows calls it.</summary>
public sealed record AudioDevice(string Id, string Name, string FullName, string Icon);

/// <summary>Volume and Muted are null when the device can't be set (or Windows won't say).</summary>
public sealed record AudioSide(IReadOnlyList<AudioDevice> Devices, string? Current, double? Volume, bool? Muted)
{
    public static readonly AudioSide None = new([], null, null, null);
    public AudioDevice? Device => Devices.FirstOrDefault(d => d.Id == Current);

    public bool Same(AudioSide o) => Current == o.Current && Muted == o.Muted && Devices.SequenceEqual(o.Devices) && Volume.HasValue == o.Volume.HasValue && Math.Abs((Volume ?? 0) - (o.Volume ?? 0)) < 0.001;

    /// <summary>The current device is always on the first page.</summary>
    public IReadOnlyList<AudioDevice> Ordered(int first)
    {
        var at = Devices.ToList().FindIndex(d => d.Id == Current);
        if (at < first) return Devices;
        var all = Devices.ToList();
        var current = all[at];
        all.RemoveAt(at);
        all.Insert(first - 1, current);
        return all;
    }
}

public static class AudioNames
{
    /// <summary>What Windows reports about an endpoint: "Headphones", "AirPods Pro", and its form factor.</summary>
    public sealed record Endpoint(string Id, string Description, string Adapter, string FullName, int Form);

    private static readonly HashSet<string> Plain = new(
    [
        "Speakers", "Speaker", "Headphones", "Headphone", "Headset", "Headset Earphone", "Headset Microphone", "Microphone", "Microphone Array", "Internal Microphone", "Line", "Line In", "Digital Audio",
        "Lautsprecher", "Kopfhörer", "Mikrofon", "Haut-parleurs", "Casque", "Casque pour téléphone", "Microphone interne", "Altavoces", "Auriculares", "Micrófono", "Altoparlanti", "Cuffie", "Microfono",
        "Alto-falantes", "Fones de ouvido", "Microfone", "Luidsprekers", "Microfoon", "スピーカー", "ヘッドホン", "マイク", "扬声器", "耳机", "麦克风", "スピーカ",
    ], StringComparer.OrdinalIgnoreCase);

    private static readonly string[] SoundChips = ["Realtek", "High Definition Audio", "Smart Sound", "NVIDIA", "AMD ", "Intel", "USB Audio", "Conexant", "Cirrus", "IDT ", "Qualcomm", "USB2.0", "USB PnP"];

    /// <summary>
    /// "AirPods Pro" from "Headphones (AirPods Pro)", but "Speakers" from "Speakers (Realtek(R) Audio)": the adapter is
    /// the better name unless it's only the sound chip, and a name the person gave it beats both. Names that end up
    /// the same become the full ones.
    /// </summary>
    public static List<AudioDevice> Devices(IReadOnlyList<Endpoint> endpoints, bool output)
    {
        var named = endpoints.Select(e => new AudioDevice(e.Id, Short(e), e.FullName.Length > 0 ? e.FullName : Short(e), Icon(e, output))).ToList();
        var twice = named.GroupBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        return [.. named.Select(d => twice.Contains(d.Name) ? d with { Name = d.FullName } : d).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(d => d.Id, StringComparer.Ordinal)];
    }

    private static string Short(Endpoint e)
    {
        // Windows puts "2- " in front of a second adapter of the same kind.
        var adapter = e.Adapter.Trim();
        var dash = adapter.IndexOf("- ", StringComparison.Ordinal);
        if (dash is > 0 and < 3 && adapter[..dash].All(char.IsAsciiDigit)) adapter = adapter[(dash + 2)..];
        foreach (var end in new[] { " Hands-Free AG Audio", " Hands-Free", " Stereo" }) if (adapter.EndsWith(end, StringComparison.OrdinalIgnoreCase)) { adapter = adapter[..^end.Length]; break; }
        var description = e.Description.Trim();
        var useful = adapter.Length > 0 && !SoundChips.Any(c => adapter.Contains(c, StringComparison.OrdinalIgnoreCase));
        if (useful && (description.Length == 0 || Plain.Contains(description))) return adapter;
        return description.Length > 0 ? description : e.FullName.Length > 0 ? e.FullName : "Unnamed device";
    }

    private static string Icon(Endpoint e, bool output)
    {
        var n = e.FullName + " " + e.Adapter + " " + e.Description;
        if (new[] { "headphone", "headset", "airpods", "buds", "earphone" }.Any(w => n.Contains(w, StringComparison.OrdinalIgnoreCase))) return "headphones";
        // EndpointFormFactor in mmdeviceapi.h: 3 headphones, 5 headset, 6 handset, 9 HDMI or DisplayPort.
        return e.Form switch { 3 or 5 or 6 => "headphones", 9 when output => "screen", _ => output ? "speaker" : "mic" };
    }
}
