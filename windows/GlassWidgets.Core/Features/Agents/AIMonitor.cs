namespace GlassWidgets.Features.Agents;

/// <summary>How many prompts Claude Code and Codex are working on. The Mac app also counts replies being written in other
/// apps and browser tabs, which it reads from the screen; here only the two that keep logs are counted, and it says so.</summary>
public sealed class AIMonitorStore : AgentFeedStore
{
    public AIMonitorStore(bool sample) : base(sample, "aiMonitor")
    {
        _hidden = [.. Load("hidden", Array.Empty<string>())];
        if (sample) Sessions = [Sessions[0], Sessions[1] with { State = AgentState.Working }, Sessions[0] with { Id = "d", Folder = @"C:\Code\mobile-app", Title = null }, Sessions[2]];
    }

    private readonly HashSet<string> _hidden;

    public bool Shows(AgentTool t) => !_hidden.Contains(t.ToString());
    public IEnumerable<AgentTool> Shown => Enum.GetValues<AgentTool>().Where(Shows);

    public void SetShows(AgentTool t, bool on) => Publish(() =>
    {
        if (on) _hidden.Remove(t.ToString()); else _hidden.Add(t.ToString());
        Save("hidden", _hidden.Order().ToArray());
    });

    /// <summary>One tool's sessions at a glance. Only the tools this widget lists count toward the big number.</summary>
    public sealed record Summary(AgentTool Tool, int Working, int Waiting, int Idle, IReadOnlyList<string> Projects)
    {
        public string Words => Working > 0 && Waiting > 0 ? $"{Working} working, {Waiting} waiting" : Working > 0 ? $"{Working} working"
            : Waiting > 0 ? Waiting == 1 ? "needs you" : $"{Waiting} need you" : Idle > 0 ? $"{Idle} idle" : "not open";
        /// <summary>Where the busy ones are: "storefront, api-server +2".</summary>
        public string? Where => Projects.Count == 0 ? null : string.Join(", ", Projects.Take(2)) + (Projects.Count > 2 ? $" +{Projects.Count - 2}" : "");
    }

    public Summary Of(AgentTool tool)
    {
        var mine = Sessions.Where(s => s.Tool == tool).ToList();
        int N(AgentState state) => mine.Count(s => s.State == state);
        // The ones that are up to something, or else the ones that are just open.
        var busy = mine.Where(s => s.State != AgentState.Idle).ToList();
        return new(tool, N(AgentState.Working), N(AgentState.Waiting), N(AgentState.Idle),
            [.. (busy.Count > 0 ? busy : mine).Select(s => s.Project).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)]);
    }

    public int Running => Shown.Sum(t => Of(t).Working);
    public int WaitingForYou => Shown.Sum(t => Of(t).Waiting);

    public override Glance Glance(DateTime now)
    {
        if (!Shown.Any()) return new("–", "nothing chosen");
        if (!Loaded) return new("–", Unless(""));
        int n = Running, w = WaitingForYou;
        return new($"{n}", w > 0 ? w == 1 ? "1 agent needs you" : $"{w} agents need you" : n == 1 ? "agent prompt running" : "agent prompts running", Art: new Art.Dots(n, Math.Max(5, Math.Min(n, 12))), Alert: w > 0);
    }
}
