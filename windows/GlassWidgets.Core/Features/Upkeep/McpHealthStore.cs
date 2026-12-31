namespace GlassWidgets.Features.Upkeep;

/// <summary>
/// Which of Claude Code's tool servers connect. Checking starts those servers, so it only happens when asked, or every
/// half hour for people who turned that on.
/// </summary>
public sealed class McpHealthStore : WidgetStore
{
    /// <summary>In the order they're listed.</summary>
    public enum ServerState { Failed, SignIn, Pending, Unknown, Off, Connected }

    /// <param name="Detail">What Claude Code said, for the tooltip.</param>
    public sealed record Server(string Id, ServerState State, string Detail = "")
    {
        /// <summary>"plugin:docs:search" and "claude.ai Gmail" without the prefix.</summary>
        public string Name => Id.StartsWith("claude.ai ") ? Id[10..] : Id.StartsWith("plugin:") ? Id.Split(':', StringSplitOptions.RemoveEmptyEntries)[^1] : Id;
        public bool Problem => State is ServerState.Failed or ServerState.SignIn or ServerState.Pending;
        public string Word => State switch { ServerState.Failed => "failed", ServerState.SignIn => "sign in", ServerState.Pending => "approve", ServerState.Unknown => "unchecked", ServerState.Off => "off", _ => "" };
    }

    public McpHealthStore(bool sample) : base(sample, "mcpHealth")
    {
        EveryHalfHour = Load("auto", false);
        Folder = Load<string?>("folder", null);
        if (!sample) return;
        (Installed, Checked) = (true, DateTime.UtcNow.AddSeconds(-240));
        Servers = [new("linear", ServerState.Failed), new("notion", ServerState.SignIn), .. new[] { "github", "postgres", "playwright", "docs", "sentry" }.Select(n => new Server(n, ServerState.Connected))];
    }

    /// <summary>Null until the first check.</summary>
    public List<Server>? Servers { get; private set; }
    /// <summary>UTC.</summary>
    public DateTime? Checked { get; private set; }
    public bool Checking { get; private set; }
    public string? Problem { get; private set; }
    public bool? Installed { get; private set; }
    public bool EveryHalfHour { get; private set; }
    public string? Folder { get; private set; }
    public List<string> Recents { get; private set; } = [];

    private volatile bool _asked;

    /// <summary>For checking the words. Sample stores only.</summary>
    internal void Pose(List<Server> servers, DateTime at, string? problem) { if (IsSample) (Servers, Checked, Problem) = (servers, at, problem); }

    /// <summary>Without Claude Code, only looks whether it's there by now, which costs next to nothing.</summary>
    public override TimeSpan Interval => Installed == false ? TimeSpan.FromSeconds(60) : EveryHalfHour ? TimeSpan.FromMinutes(30) : Never;

    public void Check()
    {
        if (IsSample || Checking) return;
        _asked = true;
        Publish(() => Checking = true);
        RefreshNow();
    }

    public void SetEveryHalfHour(bool on) { Publish(() => { EveryHalfHour = on; Save("auto", on); }); UpdateActive(); }

    /// <param name="folder">Null for the latest project.</param>
    public void PickFolder(string? folder)
    {
        if (!IsSample) Publish(() => { (Folder, Servers, Checked, Problem) = (folder, null, null, null); Save("folder", folder); });
    }

    public override async Task Refresh()
    {
        var wanted = _asked;
        _asked = false;
        var tool = Shell.Which("claude");
        var folders = SessionIndex.Shared.RecentFolders();
        var chosen = Folder;
        Publish(() =>
        {
            var news = Installed != (tool != null);
            (Installed, Recents) = (tool != null, folders);
            if (news) UpdateActive();
        });
        if (tool == null || !(wanted || EveryHalfHour)) { Publish(() => Checking = _asked); return; }
        // Claude Code only starts servers in a folder it trusts, so look from a project it knows.
        var place = chosen ?? folders.FirstOrDefault() ?? Folders.Home;
        if (!Directory.Exists(place)) { Publish(() => (Checking, Problem) = (false, "That folder is gone")); return; }
        Publish(() => Checking = true);
        // A project's own node.exe mustn't stand in for the real one, and cmd would look there first.
        var reply = await Shell.Run(tool, ["mcp", "list"], place, new() { ["NoDefaultCurrentDirectoryInExePath"] = "1" }, timeout: 90);
        var found = reply is { Ok: true } ? Parse(reply.Out) : null;
        Publish(() =>
        {
            Checking = false;
            // Another folder was chosen meanwhile, and these results aren't about that one.
            if (Folder != chosen) { Check(); return; }
            if (found != null) (Servers, Checked, Problem) = (found, DateTime.UtcNow, null);
            else Problem = reply?.TimedOut == true ? "No answer in time" : "Couldn't check";
        });
    }

    /// <summary>`name: address or command - ✔ Connected`, one line each. Null when it doesn't look like that at all.</summary>
    public static List<Server>? Parse(string text)
    {
        List<Server> found = [];
        foreach (var line in text.Split('\n').Select(l => l.Trim()))
        {
            var colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (colon < 0) continue;
            var from = colon + 2;
            // An empty address leaves "name: - Not configured".
            var (state, detail) = line[from..].StartsWith("- ") ? (StateOf(line[(from + 2)..]), line[(from + 2)..]) : (null, "");
            // The status is the first " - " that's followed by a known one: commands can hold dashes too.
            while (state == null && line.IndexOf(" - ", from, StringComparison.Ordinal) is >= 0 and var dash)
            {
                from = dash + 3;
                (state, detail) = (StateOf(line[from..]), line[from..]);
            }
            if (state is { } s) found.Add(new(line[..colon], s, Words.Start(detail, 200)));
        }
        if (found.Count == 0) return text.Contains("No MCP servers") ? [] : null;
        return [.. found.OrderBy(s => s.State).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)];
    }

    public static ServerState? StateOf(string text)
    {
        var mark = text.TakeWhile(c => !char.IsLetter(c)).Count();
        // At most a mark and a space may come before the words.
        if (mark > 4) return null;
        foreach (var (start, state) in new[]
        {
            ("connected", ServerState.Connected), ("failed", ServerState.Failed), ("connection error", ServerState.Failed), ("blocked", ServerState.Failed), ("needs auth", ServerState.SignIn),
            ("pending", ServerState.Pending), ("not checked", ServerState.Unknown), ("not configured", ServerState.Failed), ("disabled", ServerState.Off), ("rejected", ServerState.Off),
        })
            if (text[mark..].StartsWith(start, StringComparison.OrdinalIgnoreCase)) return state;
        return null;
    }

    public string Footer(DateTime now)
    {
        if (Checking) return "Checking";
        var age = Checked is { } c ? DateText.Short(c, now) is var s && s == "now" ? "just now" : s + " ago" : "";
        return Problem != null ? $"{Problem}, from {age}" : $"{Servers?.Count(s => s.State == ServerState.Connected)} connected, {age}";
    }

    public override Glance Glance(DateTime now)
    {
        var icon = new Art.Icon("plug");
        if (Installed == false) return new("", "needs Claude Code", Art: icon);
        if (Checking) return new("", "checking", Art: icon);
        if (Servers == null) return new("", Problem?.ToLowerInvariant() ?? "not checked yet", Art: icon, Alert: Problem != null);
        var used = Servers.Where(s => s.State != ServerState.Off).ToList();
        if (used.Count == 0) return new("", "no tools added", Art: icon);
        var up = used.Count(s => s.State == ServerState.Connected);
        var bad = used.Where(s => s.Problem).ToList();
        // Checks can be far apart, so an old answer says so, like the detailed look.
        var age = Checked is { } c ? DateText.Short(c, now) : "now";
        if (Problem != null) return new($"{up}/{used.Count}", Problem.ToLowerInvariant() + (age == "now" ? "" : $", {age} old"), Art: new Art.Ring((double)up / used.Count), Alert: true);
        return new($"{up}/{used.Count}", bad.Count == 1 ? $"{Words.Cut(bad[0].Name, 12)}: {bad[0].Word}" : bad.Count > 1 ? $"{bad.Count} need a look" : up < used.Count ? "some not checked" : now - Checked >= TimeSpan.FromHours(1) ? $"connected {age} ago" : "tools connected",
            Art: new Art.Ring((double)up / used.Count), Alert: bad.Count > 0);
    }
}
