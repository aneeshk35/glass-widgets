using System.Globalization;
using System.Text.Json;

namespace GlassWidgets.Features.Models;

public enum LocalApp { Ollama, LmStudio }

/// <summary>Refused: it answered, but won't say what's loaded.</summary>
public enum LocalAppState { NotInstalled, NotRunning, Running, Refused }

/// <summary>A model in memory.</summary>
/// <param name="Handle">What the app calls it when asked to unload it.</param>
/// <param name="Until">When it leaves memory by itself. Null if it stays, or the app doesn't say.</param>
public sealed record LocalModel(LocalApp App, string Handle, string Name, long Bytes, DateTime? Until = null, bool Stays = false)
{
    public string Id => App + " " + Handle;
}

public sealed record LocalPorts(int Ollama = 11434, int LmStudio = 1234);

/// <summary>Which models Ollama and LM Studio hold in memory. Only ever talks to this PC.</summary>
public sealed class LocalModelsStore : WidgetStore
{
    public static readonly LocalApp[] Apps = [LocalApp.Ollama, LocalApp.LmStudio];

    public LocalModelsStore(bool sample) : base(sample, "localModels")
    {
        Ports = Load("ports", new LocalPorts());
        if (!sample) return;
        States = new() { [LocalApp.Ollama] = LocalAppState.Running, [LocalApp.LmStudio] = LocalAppState.NotInstalled };
        Models = [new(LocalApp.Ollama, "qwen3.5:9b", "qwen3.5:9b", 8_100_000_000, DateTime.UtcNow.AddSeconds(245)), new(LocalApp.Ollama, "gemma4", "gemma4", 5_300_000_000, Stays: true)];
    }

    public List<LocalModel> Models { get; private set; } = [];
    public Dictionary<LocalApp, LocalAppState> States { get; private set; } = [];
    public HashSet<string> Unloading { get; private set; } = [];
    /// <summary>A model that wouldn't leave.</summary>
    public string? Stuck { get; private set; }
    public LocalPorts Ports { get; private set; }
    /// <summary>Where each app's program is, for the ones that can be opened.</summary>
    public Dictionary<LocalApp, string> Programs { get; private set; } = [];

    public override TimeSpan Interval => TimeSpan.FromSeconds(15);

    public static string Title(LocalApp a) => a == LocalApp.Ollama ? "Ollama" : "LM Studio";

    public void SetPorts(LocalPorts p)
    {
        if (p == Ports) return;
        Publish(() => Ports = p);
        Save("ports", p);
        RefreshNow();
    }

    /// <summary>A port someone typed, or the one it was.</summary>
    public static int Port(string text, int old) => int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is >= 1 and <= 65_535 ? p : old;

    public override async Task Refresh()
    {
        var ports = Ports;
        var programs = Apps.Select(a => (App: a, Path: ProgramOf(a, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), File.Exists)))
            .Where(p => p.Path != null).ToDictionary(p => p.App, p => p.Path!);
        var ollama = AskOllama(ports.Ollama, programs.ContainsKey(LocalApp.Ollama));
        var lmStudio = AskLmStudio(ports.LmStudio, programs.ContainsKey(LocalApp.LmStudio));
        var (a, b) = (await ollama, await lmStudio);
        Publish(() => Show(a, b, programs));
    }

    internal void Show((LocalAppState State, List<LocalModel> Models) ollama, (LocalAppState State, List<LocalModel> Models) lmStudio, Dictionary<LocalApp, string> programs)
    {
        Models = [.. ollama.Models.Concat(lmStudio.Models).OrderByDescending(m => m.Bytes)];
        States = new() { [LocalApp.Ollama] = ollama.State, [LocalApp.LmStudio] = lmStudio.State };
        Programs = programs;
        if (Models.All(m => m.Id != Stuck)) Stuck = null;
    }

    // ---- Asking the apps

    /// <summary>The places their installers use. LM Studio has moved more than once.</summary>
    internal static string? ProgramOf(LocalApp app, string local, string programFiles, Func<string, bool> exists)
    {
        string[] places = app == LocalApp.Ollama
            ? [Path.Combine(local, "Programs", "Ollama", "ollama app.exe")]
            : [Path.Combine(local, "Programs", "LM Studio", "LM Studio.exe"), Path.Combine(local, "Programs", "lm-studio", "LM Studio.exe"), Path.Combine(local, "LM-Studio", "LM Studio.exe"), Path.Combine(programFiles, "LM Studio", "LM Studio.exe")];
        return places.FirstOrDefault(exists);
    }

    private static string Local(int port, string path) => $"http://127.0.0.1:{port}{path}";

    private static async Task<(LocalAppState State, List<LocalModel> Models)> AskOllama(int port, bool hasProgram)
    {
        if (await Net.Send(Local(port, "/api/ps"), timeout: 4, limit: 4 << 20) is { Ok: true } reply && ReadOllama(reply.Json, DateTime.UtcNow) is { } models) return (LocalAppState.Running, models);
        return (hasProgram || Shell.Which("ollama") != null ? LocalAppState.NotRunning : LocalAppState.NotInstalled, []);
    }

    private static async Task<(LocalAppState State, List<LocalModel> Models)> AskLmStudio(int port, bool hasProgram)
    {
        var reply = await Net.Send(Local(port, "/api/v1/models"), timeout: 4, limit: 4 << 20);
        // Port 1234 is popular, so an answer in another shape is some other program's.
        if (reply is { Ok: true } && ReadLmStudio(reply.Json) is { } models) return (LocalAppState.Running, models);
        if (!hasProgram && !Directory.Exists(Path.Combine(AppPaths.Home, ".lmstudio"))) return (LocalAppState.NotInstalled, []);
        return (reply is { Status: 401 or 403 } ? LocalAppState.Refused : LocalAppState.NotRunning, []);
    }

    /// <summary>`size` is everything it takes up, in graphics and ordinary memory together.</summary>
    internal static List<LocalModel>? ReadOllama(JsonElement json, DateTime now)
    {
        if (!json.Get("models").IsArray) return null;
        var models = new List<LocalModel>();
        foreach (var row in json.Get("models").Items)
        {
            if ((row.Get("name").Str ?? row.Get("model").Str) is not { } name) continue;
            var until = row.Get("expires_at").Date;
            // "Keep forever" comes back as a time centuries away.
            var stays = until - now > TimeSpan.FromDays(366);
            models.Add(new LocalModel(LocalApp.Ollama, name, name.EndsWith(":latest", StringComparison.Ordinal) ? name[..^7] : name, (long)(ModelsJson.Amount(row.Get("size")) ?? 0), stays ? null : until, stays));
        }
        return models;
    }

    internal static List<LocalModel>? ReadLmStudio(JsonElement json)
    {
        if (!json.Get("models").IsArray || json.Get("models").Items.Any(m => !m.Get("loaded_instances").IsArray)) return null;
        return [.. json.Get("models").Items.SelectMany(m => m.Get("loaded_instances").Items.Select(i => i.Get("id").Str).OfType<string>()
            .Select(id => new LocalModel(LocalApp.LmStudio, id, m.Get("display_name").Str ?? id, (long)(ModelsJson.Amount(m.Get("size_bytes")) ?? 0))))];
    }

    // ---- Unloading

    /// <summary>Asks the app to let go of a model. A reply in progress is finished first. UI thread.</summary>
    public void Unload(LocalModel model)
    {
        if (IsSample || Unloading.Contains(model.Id)) return;
        Publish(() => (Unloading, Stuck) = ([.. Unloading, model.Id], null));
        var ports = Ports;
        _ = Task.Run(async () =>
        {
            var gone = false;
            try { gone = await LetGo(model, ports); }
            catch (Exception e) { Log.Error(nameof(LocalModelsStore), e); }
            Publish(() =>
            {
                Unloading = [.. Unloading.Where(u => u != model.Id)];
                if (gone) Models = [.. Models.Where(m => m.Id != model.Id)]; else Stuck = model.Id;
            });
            RefreshNow();
        });
    }

    private static async Task<bool> LetGo(LocalModel model, LocalPorts ports)
    {
        // Only an app that answers can say a model is gone.
        async Task<bool> Gone()
        {
            var (state, models) = model.App == LocalApp.Ollama ? await AskOllama(ports.Ollama, true) : await AskLmStudio(ports.LmStudio, true);
            return state == LocalAppState.Running && models.All(m => m.Handle != model.Handle);
        }
        // It may have left on its own since the list was drawn. Asking again could load it.
        if (await Gone()) return true;
        var reply = model.App == LocalApp.Ollama
            ? await Net.Send(Local(ports.Ollama, "/api/generate"), "POST", body: new { model = model.Handle, keep_alive = 0, stream = false }, timeout: 30)
            : await Net.Send(Local(ports.LmStudio, "/api/v1/models/unload"), "POST", body: new { instance_id = model.Handle }, timeout: 30);
        for (var i = 0; i < 5 && reply is { Ok: true }; i++)
        {
            await Task.Delay(600);
            if (await Gone()) return true;
        }
        return false;
    }

    // ---- What to say

    public long TotalBytes => Models.Sum(m => m.Bytes);

    public List<LocalApp> RunningApps => [.. Apps.Where(a => States.GetValueOrDefault(a) == LocalAppState.Running)];

    /// <summary>An app that's here but off or closed to us, worth a word when nothing is running.</summary>
    public LocalApp? IdleApp => Apps.Where(a => States.GetValueOrDefault(a) is LocalAppState.NotRunning or LocalAppState.Refused).Select(a => (LocalApp?)a).FirstOrDefault();

    public static string? Remaining(LocalModel m, DateTime now)
    {
        if (m.Stays) return "stays";
        if (m.Until is not { } until) return null;
        var s = (until - now).TotalSeconds;
        static int Whole(double v) => (int)Math.Round(v, MidpointRounding.AwayFromZero);
        return s <= 0 ? "leaving" : s < 60 ? $"{(int)s}s left" : s < 3570 ? $"{Whole(s / 60)}m left" : $"{Whole(s / 3600)}h left";
    }

    /// <summary>In thousands, not 1024s: the size Ollama itself shows.</summary>
    public static string Gigabytes(long bytes) => (bytes / 1e9) is var gb && gb >= 9.95 ? gb.ToString("F0", CultureInfo.InvariantCulture) : gb.ToString("F1", CultureInfo.InvariantCulture);

    public override Glance Glance(DateTime now)
    {
        if (Models.Count > 0) return new(Gigabytes(TotalBytes), Models.Count == 1 ? Models[0].Name : $"{Models.Count} models loaded", "GB");
        var caption = States.Count == 0 ? "checking" : RunningApps.Count > 0 ? "nothing loaded"
            : IdleApp is { } app ? $"{Title(app)} is {(States[app] == LocalAppState.Refused ? "locked" : "off")}" : "no local models";
        return new("", caption, Art: new Art.Icon("database"));
    }
}
