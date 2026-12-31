using System.Text.Json;
using System.Text.Json.Nodes;

namespace GlassWidgets;

/// <summary>Small settings, one JSON file. Never put secrets here (see <see cref="Secrets"/>). Any thread.</summary>
public static class Prefs
{
    private static readonly Lock Gate = new();
    private static JsonObject? _all;
    private static string FilePath => AppPaths.File("prefs.json");

    private static JsonObject All()
    {
        if (_all != null) return _all;
        try { _all = JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject; }
        catch (Exception e) when (e is not (FileNotFoundException or DirectoryNotFoundException))
        {
            // Unreadable: keep it aside rather than writing over it with the defaults.
            try { File.Copy(FilePath, FilePath + ".bad", overwrite: true); } catch { }
        }
        catch { }
        return _all ??= [];
    }

    public static T? Get<T>(string key)
    {
        lock (Gate)
        {
            try { return All()[key] is { } node ? node.Deserialize<T>() : default; }
            catch { return default; }
        }
    }

    public static T Get<T>(string key, T fallback)
    {
        lock (Gate)
        {
            try { return All()[key] is { } node && node.Deserialize<T>() is { } value ? value : fallback; }
            catch { return fallback; }
        }
    }

    public static void Set<T>(string key, T value)
    {
        lock (Gate)
        {
            var all = All();
            var node = JsonSerializer.SerializeToNode(value);
            if (JsonNode.DeepEquals(all[key], node) && all.ContainsKey(key)) return;
            all[key] = node;
            AppPaths.WriteSafely(FilePath, JsonSerializer.SerializeToUtf8Bytes(all, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    public static void Remove(string key)
    {
        lock (Gate)
        {
            if (All().Remove(key)) AppPaths.WriteSafely(FilePath, JsonSerializer.SerializeToUtf8Bytes(All()));
        }
    }
}
