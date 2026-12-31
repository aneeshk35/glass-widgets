namespace GlassWidgets.Features.Agents;

/// <summary>Which step each working agent is on.</summary>
public sealed class AgentPlanStore : AgentFeedStore
{
    private readonly AgentTurnClock _clock = new();

    public AgentPlanStore(bool sample) : base(sample, "agentPlan")
    {
        if (!sample) return;
        Sessions = [Sessions[0], Sessions[1] with { State = AgentState.Working, TurnStarted = DateTime.UtcNow.AddSeconds(-190) }, Sessions[2]];
        _clock.Update(Sessions, DateTime.UtcNow);
    }

    public sealed record Row(AgentSession Session, DateTime? Started)
    {
        private IReadOnlyList<AgentStep> Steps => Session.Steps;
        public int Done => Steps.Count(s => s.State == AgentStepState.Done);
        /// <summary>The step being worked on, else the next one, else what the agent last did.</summary>
        public string Now => (Steps.FirstOrDefault(s => s.State == AgentStepState.Doing) ?? Steps.FirstOrDefault(s => s.State == AgentStepState.Pending))?.Title
            ?? Session.Action ?? (Session.Helpers > 0 ? "Waiting on helpers" : "Thinking");
        /// <summary>Counted from the step it's on: "2/4" while the second of four is under way.</summary>
        public int Position => Math.Min(Done + (Done < Steps.Count ? 1 : 0), Steps.Count);
    }

    public List<Row> Rows => [.. Working.Select(s => new Row(s, _clock.Start(s.Id)))];

    protected override void SessionsChanged(IReadOnlyList<AgentSession>? old, IReadOnlyList<AgentSession> now) => _clock.Update(now, DateTime.UtcNow);

    public override Glance Glance(DateTime now)
    {
        var rows = Rows;
        if ((rows.Find(r => r.Session.Steps.Count > 0) ?? rows.FirstOrDefault()) is not { } first) return new("", Unless("no agents working"), Art: new Art.Icon(Loaded ? "moon" : "list"));
        var caption = AgentWords.Cut(first.Session.Name, 18) + (rows.Count > 1 ? $" +{rows.Count - 1}" : "");
        if (first.Session.Steps.Count is > 0 and var of) return new($"{first.Position}/{of}", caption, Art: new Art.Ring((double)first.Done / of));
        return new(first.Started is { } s ? AgentWords.Elapsed(now - s).Split(' ')[0] : "–", caption);
    }
}
