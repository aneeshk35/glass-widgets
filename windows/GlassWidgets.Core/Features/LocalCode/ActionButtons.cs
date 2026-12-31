using System.Text.Json.Serialization;

namespace GlassWidgets.Features.LocalCode;

[JsonConverter(typeof(JsonStringEnumConverter<ActionKind>))]
public enum ActionKind { Command, Link, Program }

public sealed record ActionItem
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string Icon { get; init; } = "bolt";
    public ActionKind Kind { get; init; } = ActionKind.Program;
    /// <summary>The command, the address, or the path of the program or file.</summary>
    public string Value { get; init; } = "";
    /// <summary>What was chosen, to show in the editor.</summary>
    public string? Shown { get; init; }
    public bool Confirm { get; init; }

    public bool Ready => !string.IsNullOrWhiteSpace(Value) && (Kind != ActionKind.Link || ActionButtons.Address(Value) != null);
    public static string TitleOf(ActionKind k) => k switch { ActionKind.Command => "Command", ActionKind.Link => "Link", _ => "Program or file" };
}

public static class ActionButtons
{
    public const int Most = 8;
    public const double Timeout = 300;

    /// <summary>Names from Icons, for the editor.</summary>
    public static readonly string[] Icons =
    [
        "bolt", "play", "send", "tools", "terminal", "sync", "globe", "link", "folder", "document", "mail", "message", "video", "calendar", "chart", "music", "bulb", "moon", "home", "heart", "camera", "lock", "star", "power",
    ];

    /// <summary>The second half of a double-click isn't an answer to a question nobody has read yet.</summary>
    public static bool IsAnswer(DateTime? asked, DateTime now) => asked is { } a && (now - a).TotalSeconds >= 0.7;

    public static string? Problem(Shell.Output? o)
    {
        if (o == null) return "It couldn't be started";
        if (o.TimedOut) return "Stopped after 5 minutes";
        if (o.Ok) return null;
        var last = UserCommand.Reasons(o.Err).LastOrDefault() ?? UserCommand.Lines(o.Out).LastOrDefault();
        return $"Exit {o.Status}" + (last == null ? "" : ": " + last);
    }

    /// <summary>Accepts "example.com" and any app's own links, but not files or scripts dressed up as links.</summary>
    public static Uri? Address(string text)
    {
        var t = text.Trim();
        if (t.Length == 0 || t.Any(c => char.IsWhiteSpace(c) || c is '\\' or '"')) return null;
        if (Uri.TryCreate(t, UriKind.Absolute, out var url) && (t.Contains("://") || url.Scheme is "mailto" or "tel" or "sms" or "ms-settings"))
            // The last few are Windows' own ways to start programs or search other computers from a link.
            return url.Scheme is "file" or "javascript" or "data" or "vbscript" or "shell" or "search" or "search-ms" or "ms-msdt" or "ms-officecmd" or "res" ? null : url;
        // "localhost:3000" and "example.com/a", but not "javascript:…"
        var host = t.Split('/')[0].Split(':');
        if ((host[0] != "localhost" && !host[0].Contains('.')) || host.Skip(1).Any(p => !ushort.TryParse(p, out _))) return null;
        return Uri.TryCreate((host[0] == "localhost" || host[0].StartsWith("127.", StringComparison.Ordinal) ? "http://" : "https://") + t, UriKind.Absolute, out var web) ? web : null;
    }

    /// <summary>Columns: up to three across, two by two for four, four for more than six.</summary>
    public static int Columns(int count) => count switch { <= 3 => Math.Max(1, count), 4 => 2, 5 or 6 => 3, _ => 4 };
}

/// <param name="open">Opens a program, file or link the person chose; returns what went wrong. UI thread.</param>
/// <param name="mark">Draws up to four icons for the simple look.</param>
public sealed class ActionButtonsStore : WidgetStore
{
    public enum Step { None, Asking, Running, Worked, Failed }

    private readonly Func<ActionItem, string?> _open;
    private readonly Func<IReadOnlyList<string>, object> _mark;
    private readonly Dictionary<Guid, (Step Step, string Why, int Turn)> _steps = [];
    private readonly Dictionary<Guid, DateTime> _asked = [];
    private int _turn;

    public IReadOnlyList<ActionItem> Items { get; private set; }

    public ActionButtonsStore(bool sample, Func<ActionItem, string?> open, Func<IReadOnlyList<string>, object> mark) : base(sample, "actionButtons")
    {
        (_open, _mark) = (open, mark);
        Items = [.. Load("items", Array.Empty<ActionItem>()).Take(ActionButtons.Most)];
        if (sample) LoadSample();
    }

    public override TimeSpan Interval => Never;

    public void Set(IEnumerable<ActionItem> next)
    {
        if (IsSample) return;
        Publish(() =>
        {
            Items = [.. next.Take(ActionButtons.Most)];
            foreach (var id in _steps.Keys.Where(id => Items.All(i => i.Id != id)).ToList()) { _steps.Remove(id); _asked.Remove(id); }
        });
        Save("items", Items.ToArray());
    }

    public Step StepOf(ActionItem i) => _steps.TryGetValue(i.Id, out var s) ? s.Step : Step.None;
    /// <summary>"Deploy: Exit 1: no such branch", for the first button that failed just now.</summary>
    public string? Problem => Items.FirstOrDefault(i => StepOf(i) == Step.Failed) is { } i ? $"{i.Name}: {_steps[i.Id].Why}" : null;

    public void Press(ActionItem item)
    {
        if (IsSample || !item.Ready) return;
        switch (StepOf(item))
        {
            case Step.Running: return;
            case Step.Asking: if (!ActionButtons.IsAnswer(_asked.TryGetValue(item.Id, out var at) ? at : null, DateTime.UtcNow)) return; break;
            default: if (item.Confirm) { _asked[item.Id] = DateTime.UtcNow; Show(item.Id, Step.Asking, 3); return; } break;
        }
        if (item.Kind != ActionKind.Command) { Done(_open(item)); return; }
        // Commands share a few slots with the other widgets, so don't let buttons take them all.
        if (Items.Count(i => StepOf(i) == Step.Running) >= 3) { Show(item.Id, Step.Failed, 4, "Three are already running. Try again when one is done."); return; }
        Show(item.Id, Step.Running, null);
        _ = Task.Run(async () =>
        {
            Shell.Output? o = null;
            try { o = await UserCommand.Run(item.Value, ActionButtons.Timeout); } catch (Exception e) { Log.Error("ActionButtons", e); }
            AppHost.Post(() => Done(ActionButtons.Problem(o)));
        });

        void Done(string? problem) => Show(item.Id, problem == null ? Step.Worked : Step.Failed, problem == null ? 2 : 6, problem ?? "");
    }

    private void Show(Guid id, Step step, double? seconds, string why = "")
    {
        // Removed while it ran.
        if (Items.All(i => i.Id != id)) return;
        var turn = ++_turn;
        Publish(() => _steps[id] = (step, why, turn));
        if (seconds is { } s) _ = Clear();

        async Task Clear()
        {
            await Task.Delay(TimeSpan.FromSeconds(s));
            AppHost.Post(() => { if (_steps.TryGetValue(id, out var now) && now.Turn == turn) Publish(() => _steps.Remove(id)); });
        }
    }

    private void LoadSample()
    {
        Items =
        [
            new() { Name = "Notes", Icon = "document", Value = "a" }, new() { Name = "Deploy", Icon = "send", Kind = ActionKind.Command, Value = "a", Confirm = true }, new() { Name = "Standup", Icon = "video", Kind = ActionKind.Link, Value = "https://example.com" },
            new() { Name = "Sync files", Icon = "sync", Kind = ActionKind.Command, Value = "a" }, new() { Name = "Music", Icon = "music", Value = "a" }, new() { Name = "Dashboard", Icon = "chart", Kind = ActionKind.Link, Value = "https://example.com" },
        ];
        _steps[Items[3].Id] = (Step.Worked, "", 0);
    }

    public override Glance Glance(DateTime now)
    {
        if (Items.Count == 0) return new("", "Add your buttons", Art: new Art.Icon("apps"));
        var busy = Items.Where(i => StepOf(i) == Step.Running).ToList();
        var failed = Items.FirstOrDefault(i => StepOf(i) == Step.Failed);
        var caption = failed != null ? $"{failed.Name} failed" : busy.Count == 1 ? $"Running {busy[0].Name}" : busy.Count > 1 ? $"{busy.Count} running" : Items.Count == 1 ? Items[0].Name : $"{Items.Count} buttons";
        if (Items.Count == 1) return new("", caption, Art: new Art.Icon(Items[0].Icon), Alert: failed != null);
        var icons = Items.Take(4).Select(i => i.Icon).ToList();
        return new("", caption, Art: new Art.Drawing(() => _mark(icons)), Alert: failed != null);
    }
}
