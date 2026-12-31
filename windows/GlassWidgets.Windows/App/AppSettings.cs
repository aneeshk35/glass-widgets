using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace GlassWidgets.Windows;

internal sealed class AppSettings
{
    public const double DefaultTint = 0.62;

    /// <summary>What a new install starts with: widgets that need no account and use no network.</summary>
    public List<string> Enabled { get; set; } = ["clock", "vitals", "network", "quickCapture"];
    /// <summary>Where each widget is, without its soft edge. The simple look keeps its own places, under "simple.kind".</summary>
    public Dictionary<string, double[]> Positions { get; set; } = [];
    public double Tint { get; set; } = DefaultTint;
    public bool Locked { get; set; }
    public bool SnapToGrid { get; set; } = true;
    /// <summary>Every widget as one big number or shape. Clicking one opens the detailed version.</summary>
    public bool SimpleLook { get; set; }
    /// <summary>Widgets that differ from SimpleLook.</summary>
    public Dictionary<string, bool> LookOverrides { get; set; } = [];
    public string SimpleFont { get; set; } = "thin";
    /// <summary>The app window has been shown once.</summary>
    public bool Welcomed { get; set; }
    public int Version { get; set; }

    public bool IsSimple(string kind) => LookOverrides.TryGetValue(kind, out var simple) ? simple : SimpleLook;

    public void SetSimple(string kind, bool simple)
    {
        LookOverrides.Remove(kind);
        if (simple != SimpleLook) LookOverrides[kind] = simple;
        Save();
    }

    /// <summary>Version 0.1 had three widgets under other names, and saved places with the soft edge included.</summary>
    private AppSettings Upgraded()
    {
        if (Version >= 2) return this;
        static string Now(string old) => old switch { "drop" => "dropShelf", "status" => "peerStatus", _ => old };
        Enabled = [.. Enabled.Select(Now).Distinct()];
        Positions = Positions.Where(p => p.Value is { Length: 2 }).ToDictionary(p => Now(p.Key), p => new[] { p.Value[0] + GlassPanel.Edge, p.Value[1] + GlassPanel.Edge });
        Version = 2;
        Save();
        return this;
    }

    /// <summary>
    /// Settings and the link identity live in Local, not Roaming, AppData. A roaming or redirected profile
    /// would otherwise carry the same device id and private key to every PC the user signs in to, and
    /// those PCs would keep knocking each other off the Mac's single connection for that id.
    /// </summary>
    public static string Directory => AppPaths.Data;

    private static string FilePath => Path.Combine(Directory, "settings.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    // Everything earlier versions kept in Roaming AppData. The identity files must move together.
    private static readonly string[] MigratedFiles = ["device-id.txt", "identity.key", "paired-devices.json", "settings.json"];

    /// <summary>
    /// One-time move from the Roaming folder used by earlier versions. Moving rather than copying matters:
    /// a copy left in Roaming would roam to the user's next PC and hand it this PC's identity.
    /// </summary>
    public static void MigrateFromRoaming()
    {
        try
        {
            var old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GlassWidgets");
            if (!System.IO.Directory.Exists(old) || string.Equals(Path.GetFullPath(old), Path.GetFullPath(Directory), StringComparison.OrdinalIgnoreCase)) return;
            // Anything already in the new folder wins: this PC has migrated, or has its own identity.
            foreach (var name in MigratedFiles)
                if (File.Exists(Path.Combine(Directory, name))) return;
            System.IO.Directory.CreateDirectory(Directory);
            foreach (var name in MigratedFiles)
            {
                var from = Path.Combine(old, name);
                try { if (File.Exists(from)) File.Move(from, Path.Combine(Directory, name)); }
                catch { /* locked or unreadable: the link creates what's missing */ }
            }
        }
        catch { }
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath)) return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) is { } saved ? saved.Upgraded() : new AppSettings { Version = 2 };
        }
        catch
        {
            // Unreadable: keep it aside rather than writing over it with the defaults.
            try { File.Copy(FilePath, FilePath + ".bad", overwrite: true); } catch { }
        }
        return new AppSettings { Version = 2 };
    }

    /// <summary>
    /// Writes a temp file, flushes it to disk, then swaps it in, so a crash or power cut mid-save leaves the
    /// previous settings intact instead of a truncated file that Load would silently replace with defaults.
    /// </summary>
    public void Save()
    {
        var tmp = FilePath + ".tmp";
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, this, Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
        }
    }
}
