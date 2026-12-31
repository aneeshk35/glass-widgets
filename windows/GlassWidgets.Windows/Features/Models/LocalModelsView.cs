using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using GlassWidgets.Features.Models;

namespace GlassWidgets.Windows.Features.Models;

internal sealed class LocalModelsView(LocalModelsStore store) : FeatureView<LocalModelsStore>(store)
{
    /// <summary>For the time left, which counts seconds at the end.</summary>
    protected override TimeSpan? Tick => Store.Models.Any(m => m.Until != null) ? TimeSpan.FromSeconds(5) : null;

    protected override UIElement Build()
    {
        var body = Store.Models.Count > 0 ? InMemory()
            : Store.States.Count == 0 ? W.Hint("Checking")
            : Store.RunningApps.Count > 0 ? Nothing()
            : Store.IdleApp is { } app ? Off(app)
            : W.Hint("Shows models you run with Ollama or LM Studio.", "Get Ollama", () => OpenIn.Url(CommandTool.Ollama.Website));
        return W.Frame(W.Header("localModels"), body, 5);
    }

    private UIElement InMemory()
    {
        var now = DateTime.UtcNow;
        var count = Store.Models.Count;
        var total = LocalModelsStore.Gigabytes(Store.TotalBytes);
        return M.Ends(W.Stack(5, [.. Store.Models.Take(2).Select(m => Block(m, now))]),
            count < 2 ? null : W.Quiet(count > 2 ? $"+{count - 2} more, {total} GB" : $"{total} GB in all"));
    }

    private UIElement Block(LocalModel m, DateTime now)
    {
        var stuck = Store.Stuck == m.Id;
        var second = stuck ? "still loaded" : LocalModelsStore.Remaining(m, now);
        var facts = W.Stack(0, W.Number(LocalModelsStore.Gigabytes(m.Bytes) + " GB"), second == null ? null : Ui.Text(second, 9.5, stuck ? Ui.Alert : Ui.Secondary));
        UIElement end = Store.Unloading.Contains(m.Id) ? W.PulsingDot() : Confirm("unload " + m.Id, "Unload", () => Store.Unload(m), tip: "Free this memory. It loads again the next time it's used.");
        return W.Stack(0, M.Tip(W.Strong(m.Name), m.Name), W.Split(M.Middle(facts), end));
    }

    private UIElement Nothing()
    {
        var icon = Icons.Make("moon", 20, Ui.Secondary);
        icon.HorizontalAlignment = HorizontalAlignment.Left;
        var apps = Store.RunningApps;
        return M.Middle(W.Stack(4, icon, W.Strong("Nothing loaded"), W.Wrapped($"{string.Join(" and ", apps.Select(LocalModelsStore.Title))} {(apps.Count == 1 ? "is" : "are")} ready", 10.5, Ui.Secondary, 2)));
    }

    private UIElement Off(LocalApp app)
    {
        var program = Store.Programs.GetValueOrDefault(app);
        if (Store.States[app] == LocalAppState.Refused) return W.Hint("LM Studio's server asks for a token, which this widget can't send.");
        if (app == LocalApp.LmStudio) return W.Hint("LM Studio's local server is off, or older than 0.4.", program == null ? null : "Open", () => Open(program!));
        return program == null ? W.Hint("Ollama isn't running. Start it with \"ollama serve\" in a terminal.") : W.Hint("Ollama isn't running.", "Open Ollama", () => Open(program));
    }

    /// <summary>File Explorer starts it, as a double-click would: Shell.Run stops what it started itself when the time is up.</summary>
    private void Open(string program)
    {
        _ = Task.Run(() => Shell.Run(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), [program]));
        W.Later(4, Store.RefreshNow);
    }

    public static UIElement Options(LocalModelsStore store) => O.Stack(
        PortField("Ollama port", store, p => p.Ollama, (p, v) => p with { Ollama = v }),
        PortField("LM Studio port", store, p => p.LmStudio, (p, v) => p with { LmStudio = v }),
        O.Note("Only change these if you moved the servers. The widget only talks to this PC."));

    /// <summary>Used on Enter, or once the field is left: half a number is another port.</summary>
    private static UIElement PortField(string title, LocalModelsStore store, Func<LocalPorts, int> get, Func<LocalPorts, int, LocalPorts> set)
    {
        string Now() => get(store.Ports).ToString(CultureInfo.InvariantCulture);
        var shown = Now();
        TextBox? box = null;
        void Apply()
        {
            // Only what was typed here. An older copy of this page mustn't put its number back when it goes away.
            if (box!.Text == shown) return;
            store.SetPorts(set(store.Ports, LocalModelsStore.Port(box.Text, get(store.Ports))));
            box.Text = shown = Now();
        }
        box = O.Field("", shown, onEnter: _ => Apply());
        box.Width = 80;
        box.LostKeyboardFocus += (_, _) => Apply();
        // Closing the window takes the field away without that.
        box.Unloaded += (_, _) => Apply();
        System.Windows.Automation.AutomationProperties.SetName(box, title);
        return O.Setting(title, null, box);
    }
}
