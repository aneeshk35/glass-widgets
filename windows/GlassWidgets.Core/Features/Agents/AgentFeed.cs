namespace GlassWidgets.Features.Agents;

/// <summary>Base of the widgets that list agent sessions. Follows AgentSessions, only while its widget is on, so it needs
/// no timer of its own.</summary>
public abstract class AgentFeedStore : WidgetStore
{
    protected AgentFeedStore(bool sample, string kind) : base(sample, kind)
    {
        if (!sample) return;
        Sessions = AgentSamples.Sessions(DateTime.UtcNow);
        Loaded = true;
    }

    public IReadOnlyList<AgentSession> Sessions { get; protected set; } = [];
    /// <summary>False until the first look at this PC's sessions is in, so "none" is never shown too early.</summary>
    public bool Loaded { get; private set; }
    /// <summary>Windows didn't say what's running, so nothing here is known to be true now.</summary>
    public bool Failed { get; private set; }

    /// <summary>What the last look said, or null right after the widget came on.</summary>
    private IReadOnlyList<AgentSession>? _previous;

    public override TimeSpan Interval => Never;

    public IEnumerable<AgentSession> Working => Sessions.Where(s => s.State == AgentState.Working);

    /// <summary>What to say when there's nothing to list: still looking, couldn't look, or the widget's own words.</summary>
    public string Unless(string nothing) => Failed ? "couldn't look" : Loaded ? nothing : "looking for agents";

    protected override void ActiveChanged(bool active)
    {
        _previous = null;
        if (active) AgentSessions.Shared.Changed += Take; else AgentSessions.Shared.Changed -= Take;
    }

    private void Take() => Take(AgentSessions.Shared.Snapshot, DateTime.UtcNow);

    internal void Take(AgentSnapshot s, DateTime now)
    {
        if (!s.IsCurrent(now)) { if (s.Failed) Publish(() => (Sessions, Loaded, Failed, _previous) = ([], false, true, null)); return; }
        Publish(() =>
        {
            var old = _previous;
            (Sessions, Loaded, Failed, _previous) = (s.Sessions, true, false, s.Sessions);
            SessionsChanged(old, s.Sessions);
        });
    }

    /// <summary>New sessions, on the UI thread. `old` is null the first time after the widget came on, when nothing can be
    /// said about what changed.</summary>
    protected virtual void SessionsChanged(IReadOnlyList<AgentSession>? old, IReadOnlyList<AgentSession> now) { }
}

/// <summary>When each session's current turn began. The start of a long turn can be further back in the log than what was
/// read, so the last known one is kept until the session goes idle.</summary>
internal sealed class AgentTurnClock
{
    /// <summary>Replaced, never changed, so any thread may read it.</summary>
    public IReadOnlyDictionary<string, DateTime> Starts { get; private set; } = new Dictionary<string, DateTime>();

    public void Update(IEnumerable<AgentSession> sessions, DateTime now) =>
        Starts = sessions.Where(s => s.State != AgentState.Idle).ToDictionary(s => s.Id, s => s.TurnStarted ?? (Starts.TryGetValue(s.Id, out var t) ? t : now));

    public DateTime? Start(string id) => Starts.TryGetValue(id, out var t) ? t : null;
}

/// <summary>Made-up sessions for the gallery.</summary>
internal static class AgentSamples
{
    public static AgentSession[] Sessions(DateTime now)
    {
        DateTime Ago(double seconds) => now.AddSeconds(-seconds);
        return
        [
            new()
            {
                Id = "a", Tool = AgentTool.Claude, Folder = @"C:\Code\storefront", State = AgentState.Working, LastActivity = Ago(4), Model = "claude-opus-5-6", Title = "Checkout redesign",
                ContextTokens = 612_000, LastRequest = Ago(40), CacheLife = TimeSpan.FromHours(1), Action = "Editing Cart.tsx", TurnStarted = Ago(540), TurnOutput = 18_400,
                Steps = [new("Read the cart code", AgentStepState.Done), new("Move totals to the server", AgentStepState.Done), new("Rework the payment form", AgentStepState.Doing), new("Run the tests", AgentStepState.Pending)],
            },
            new()
            {
                Id = "b", Tool = AgentTool.Codex, Folder = @"C:\Code\api-server", State = AgentState.Waiting, LastActivity = Ago(90), Model = "gpt-5.3-codex", ContextTokens = 96_000, LoggedWindow = 272_000,
                LastRequest = Ago(95), Action = "Running a command", TurnStarted = Ago(300), TurnOutput = 6_100,
            },
            new()
            {
                Id = "c", Tool = AgentTool.Claude, Folder = @"C:\Code\docs-site", State = AgentState.Idle, LastActivity = Ago(1500), Model = "claude-sonnet-5-6", ContextTokens = 210_000,
                LastRequest = Ago(1500), CacheLife = TimeSpan.FromHours(1), LastMessage = "All 14 pages build now, and the search index is back.", TurnStarted = Ago(2100), TurnOutput = 9_800,
            },
        ];
    }
}
