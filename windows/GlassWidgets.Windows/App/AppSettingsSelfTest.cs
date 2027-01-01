using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace GlassWidgets.Windows;

/// <summary>Reading saved settings: this version's, damaged ones and those of 0.1.</summary>
internal sealed class AppSettingsSelfTest : SelfTest
{
    public override Task Run()
    {
        var path = AppPaths.File("settings.json");
        AppSettings Read(string json) { File.WriteAllText(path, json); return AppSettings.Load(); }

        var old = Read("""{"Enabled":["clipboard","drop","status"],"Positions":{"drop":[10,20],"clipboard":[5]},"Tint":0.5}""");
        Equal(old.Enabled, ["clipboard", "dropShelf", "peerStatus"], "0.1 names");
        Check(old.Positions.Count == 1 && old.Positions["dropShelf"] is [10 + GlassPanel.Edge, 20 + GlassPanel.Edge], "0.1 places, without the soft edge");
        Check(old is { Version: 2, Tint: 0.5 } && AppSettings.Load().Positions["dropShelf"][0] == 10 + GlassPanel.Edge, "upgraded only once");

        var odd = Read("""{"Version":2,"Enabled":null,"Positions":null,"LookOverrides":null,"SimpleFont":null}""");
        Check(odd is { Enabled.Count: 0, Positions.Count: 0, LookOverrides.Count: 0, SimpleFont: "thin" }, "empty where a list was expected");
        Equal(Read("""{"Version":2,"Positions":{"clock":null,"vitals":[1],"network":[1,2]}}""").Positions.Keys.ToList(), ["network"], "only whole places");
        Read("""{"Version":2,"Sizes":{"clock":[8,6]},"Later":{"a":[1,"x"]}}""").Save();
        var kept = File.ReadAllText(path).Replace(" ", "").Replace("\r", "").Replace("\n", "");
        Check(kept.Contains("\"Sizes\":{\"clock\":[8,6]}") && kept.Contains("\"Later\":{\"a\":[1,\"x\"]}"), "what other versions saved stays");
        Check(Read("{ not json").Enabled.Count > 0 && File.Exists(path + ".bad"), "a broken file is kept aside");

        File.Delete(path);
        File.Delete(path + ".bad");
        return Task.CompletedTask;
    }
}
