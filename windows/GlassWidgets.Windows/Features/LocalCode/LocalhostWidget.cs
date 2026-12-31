using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using GlassWidgets.Features.LocalCode;

namespace GlassWidgets.Windows.Features.LocalCode;

internal sealed class LocalhostStore : WidgetStore
{
    public sealed record Choices
    {
        public string[] Hidden { get; init; } = [];
        public bool Services { get; init; } = true;
        public bool Temporary { get; init; }
    }

    private readonly HashSet<string> _stopping = [];
    /// <summary>By process, so Windows is only asked about new ones. Null: not a service.</summary>
    private Dictionary<string, string?> _services = [];
    private static string Home => AppPaths.Home;

    public IReadOnlyList<LocalServer> Servers { get; private set; } = [];
    public bool Loaded { get; private set; }
    /// <summary>Windows didn't say which ports are in use.</summary>
    public bool Failed { get; private set; }
    public Choices Choice { get; private set; }
    public PassingNote Note { get; }

    public LocalhostStore(bool sample) : base(sample, "localhost")
    {
        Note = new(this);
        Choice = Load("choices", new Choices());
        if (sample) LoadSample();
    }

    public override TimeSpan Interval => TimeSpan.FromSeconds(10);

    public List<LocalServer> Visible => [.. Servers.Where(s => !Choice.Hidden.Contains(s.HideKey) && (Choice.Services || !s.IsService) && (Choice.Temporary || s.Port < 49152))];
    public string TitleOf(LocalServer s) => s.Title(IsSample ? @"C:\Users\me" : Home);

    public void Change(Choices next) { if (IsSample) return; Publish(() => Choice = next); Save("choices", next); }

    // ---- Reading

    public override Task Refresh()
    {
        if (Programs.Listeners() is not { } sockets) { Publish(() => Failed = true); return Task.CompletedTask; }
        var byId = new Dictionary<int, RunningProgram>();
        foreach (var p in Programs.Snapshot()) byId[p.Id] = p;
        List<ServerCandidate> found = [];
        foreach (var group in sockets.Where(s => s.Process != Environment.ProcessId).GroupBy(s => s.Process))
        {
            if (!byId.TryGetValue(group.Key, out var p)) continue;
            p = Programs.Detailed(p);
            // Another account's program, of which Windows only tells the name. Databases often run that way.
            if (!CodePath.IsFull(p.Path) && !LocalServers.IsKnownService(p.Path)) continue;
            if (!LocalServers.IsHelper(p.Path)) found.Add(new(p, [.. group]));
        }
        var next = LocalServers.From(found, Home);
        if (next.Any(s => !_services.ContainsKey(s.Process)))
        {
            var services = Programs.Services();
            _services = next.DistinctBy(s => s.Process).ToDictionary(s => s.Process, s => ServiceOf(s.Id));

            string? ServiceOf(int id)
            {
                if (services.TryGetValue(id, out var name)) return name;
                // Some run under a small program that the service starts. Scheduled tasks look the same but come from svchost.
                return byId.TryGetValue(id, out var p) && byId.TryGetValue(p.Parent, out var up) && up.Start <= p.Start && !up.Name.Equals("svchost", StringComparison.OrdinalIgnoreCase) ? services.GetValueOrDefault(up.Id) : null;
            }
        }
        next = [.. next.Select(s => _services.GetValueOrDefault(s.Process) is { } service ? s with { StopCommand = LocalServers.StopCommand(service) } : s)];
        Publish(() =>
        {
            (Servers, Loaded, Failed) = (next, true, false);
            _stopping.RemoveWhere(k => next.All(s => s.Process != k));
        });
        return Task.CompletedTask;
    }

    // ---- Doing

    public bool IsStopping(LocalServer s) => _stopping.Contains(s.Process);

    public void Open(LocalServer s) { if (!IsSample && !s.IsService) OpenIn.Url(s.Url); }

    public void Stop(LocalServer s)
    {
        if (IsSample || s.NoStop != null || s.StopCommand != null || IsStopping(s)) return;
        Publish(() => _stopping.Add(s.Process));
        _ = Task.Run(() =>
        {
            Programs.Ending result;
            try { result = Programs.End(s); }
            catch (Exception e) { Log.Error("Localhost.Stop", e); result = Programs.Ending.Refused; }
            Publish(() =>
            {
                // One that takes its time keeps saying so until it's gone; Refresh lets go of it then.
                if (result != Programs.Ending.StillRunning) _stopping.Remove(s.Process);
                Note.Say(result switch
                {
                    Programs.Ending.Stopped => null, Programs.Ending.Gone => $"{TitleOf(s)} had already stopped",
                    Programs.Ending.Refused => $"{TitleOf(s)} couldn't be stopped", _ => $"{TitleOf(s)} is still shutting down",
                });
                RefreshNow();
            });
        });
    }

    // ---- Looks

    private void LoadSample()
    {
        static LocalServer Server(int id, double minutes, int port, string folder, string what, bool service = false) =>
            new(id, DateTime.UtcNow.AddMinutes(-minutes).ToFileTimeUtc(), port, null, folder, what, service) { StopCommand = service ? LocalServers.StopCommand("postgresql-x64-17") : null };
        Servers =
        [
            Server(1, 22, 3000, @"C:\Users\me\code\storefront", "Next.js"), Server(2, 131, 5173, @"C:\Users\me\code\dashboard", "Vite"),
            Server(3, 1500, 8000, @"C:\Users\me\code\orders\api", "Uvicorn"), Server(4, 9000, 5432, "", "Postgres", true),
        ];
        Loaded = true;
    }

    public override Glance Glance(DateTime now)
    {
        if (Failed) return new("", "Couldn't read ports", Art: new Art.Icon("warning"));
        if (!Loaded) return new("", "Looking…", Art: new Art.Icon("server"));
        var web = Visible.Where(s => !s.IsService).ToList();
        if (web.Count == 1) return new($":{web[0].Port}", TitleOf(web[0]));
        if (web.Count == 0) return new("", "No dev servers", Art: new Art.Icon("moon"));
        return new($"{web.Count}", "servers running", Art: new Art.Dots(web.Count, web.Count));
    }
}

internal sealed class LocalhostView(LocalhostStore store) : FeatureView<LocalhostStore>(store)
{
    private int _page;
    protected override TimeSpan? Tick => TimeSpan.FromSeconds(60);

    protected override UIElement Build()
    {
        var servers = Store.Visible;
        var body = Store.Failed ? W.Hint("Windows didn't say which ports are in use.", "Try again", Store.RefreshNow)
            : !Store.Loaded ? W.Hint("Looking for servers…")
            : servers.Count == 0 ? W.Empty("moon", "No servers running", Store.Note.Text ?? "Start one and it shows up here within ten seconds.")
            : LocalParts.Rows(servers, _page, p => { _page = p; Rebuild(); }, Row, Store.Note.Text, true);
        return W.Frame(W.HeaderNamed("Localhost", "server", !Store.Failed && Store.Loaded && servers.Count > 0 ? W.Quiet($"{servers.Count} running") : null), body, 7);
    }

    private DockPanel Row(LocalServer s)
    {
        var title = Store.TitleOf(s);
        var age = DateText.Short(s.Started);
        Action? open = s.IsService ? null : () => Store.Open(s);
        var tip = s.IsService ? $"{s.What} on port {s.Port}" : $"Open {s.Url}";
        if (s.NoStop != null && s.StopCommand == null) tip += $". {s.NoStop}";
        UIElement? stop = Store.IsStopping(s) ? W.Quiet("Stopping")
            : s.StopCommand is { } command ? LocalParts.CopyChip("Copy stop", command, $"Windows runs this in the background and may start it again. Run “{command}” in PowerShell as administrator to stop it for good.")
            : s.NoStop == null ? Confirm($"stop.{s.Process}.{s.Port}.{s.Address}", "Stop", () => Store.Stop(s), tip: $"Stop {title}") : null;
        var row = W.Row(title, title == s.What ? age : $"{s.What} · {age}", onClick: open, tip: tip, trailing: [LocalParts.CopyIcon($"Copy {s.Url}", s.Url), stop]);
        var port = W.Number($":{s.Port}", 12, s.IsService ? Ui.Secondary : Ui.Primary);
        port.Width = 46;
        port.VerticalAlignment = VerticalAlignment.Center;
        UIElement lead = open == null ? port : W.Flat(port, open, tip);
        var all = new DockPanel { Height = 20, LastChildFill = true };
        DockPanel.SetDock(lead, Dock.Left);
        all.Children.Add(lead);
        all.Children.Add(row);
        return all;
    }

    public static UIElement Options(LocalhostStore store)
    {
        var c = store.Choice;
        List<UIElement?> parts =
        [
            O.Toggle("Show databases and other services", c.Services, on => store.Change(store.Choice with { Services = on })),
            O.Toggle("Show temporary ports (49152 and up)", c.Temporary, on => store.Change(store.Choice with { Temporary = on })),
            O.Note("Apps and parts of Windows that listen on a port are always left out."),
        ];
        var rows = store.Servers.DistinctBy(s => s.HideKey).Take(10).ToList();
        if (rows.Count > 0)
        {
            parts.Add(LocalParts.Line());
            parts.Add(O.Note("Running now"));
            parts.AddRange(rows.Select(s => O.Toggle($":{s.Port}  {store.TitleOf(s)}", !c.Hidden.Contains(s.HideKey), on =>
                store.Change(store.Choice with { Hidden = on ? [.. store.Choice.Hidden.Where(h => h != s.HideKey)] : [.. store.Choice.Hidden.Append(s.HideKey).Distinct()] }))));
        }
        if (c.Hidden.Length > 0) parts.Add(O.Button("Show everything again", () => store.Change(store.Choice with { Hidden = [] })));
        return O.Stack([.. parts]);
    }
}
