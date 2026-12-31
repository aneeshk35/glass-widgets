namespace GlassWidgets.Features.Agents;

/// <summary>Agents that finished (or stopped with an error) and haven't been looked at yet.</summary>
public sealed class DoneNeedsReviewStore : AgentFeedStore
{
    /// <summary>One finished turn. Only this is saved; the name and message are read again from the log.</summary>
    public sealed record Item(string Id, DateTime At, string Folder, bool Codex, string? Failure = null)
    {
        public string? FailureWords => Failure switch { null => null, "limit" => "Stopped by a usage limit", _ => "Stopped by an error" };
    }

    /// <summary>Shows a notification: title, words. The Windows app sets it.</summary>
    public static Action<string, string>? Notifier { get; set; }

    /// <summary>Some turns carry on after an error, so a turn's end is only looked up after a moment.</summary>
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(5);
    /// <summary>The listed sessions as they ended, for the name and message of ones that quit. In memory only.</summary>
    private readonly Dictionary<string, AgentSession> _ended = [];

    public IReadOnlyList<Item> Items { get; private set; } = [];
    public bool Notify { get; private set; }

    public DoneNeedsReviewStore(bool sample) : base(sample, "doneNeedsReview")
    {
        var now = DateTime.UtcNow;
        if (!sample)
        {
            Items = [.. Load("unread", Array.Empty<Item>()).Where(i => i is { Id.Length: > 0, Folder: not null } && i.At > now.AddDays(-7)).Take(30)];
            Notify = Load("notify", false);
            return;
        }
        Sessions = [Sessions[2] with { Title = "Docs search" }, Sessions[1] with { State = AgentState.Idle, LastMessage = "The rate limiter is in place. Two tests still need a decision." }];
        Items = [new("c", now.AddSeconds(-190), Sessions[0].Folder, false), new("b", now.AddSeconds(-1500), Sessions[1].Folder, true)];
    }

    public override bool RunsWhenCovered => true;

    protected override void SessionsChanged(IReadOnlyList<AgentSession>? old, IReadOnlyList<AgentSession> now)
    {
        // A session that's at work again isn't waiting to be looked at.
        var left = Items.Where(i => !now.Any(s => s.Id == i.Id && s.State != AgentState.Idle)).ToList();
        if (left.Count != Items.Count) Keep(left);
        var at = DateTime.UtcNow;
        foreach (var s in Quiet(old, now))
            _ = Task.Run(async () =>
            {
                await Task.Delay(Pause);
                if (AgentSessions.Reread(s) is { } last) AppHost.Post(() => Settle(last, at));
            });
    }

    private void Settle(AgentSession s, DateTime at)
    {
        if (!Active || ItemFor(s, at) is not { } item) return;
        if (Sessions.FirstOrDefault(l => l.Id == s.Id) is { State: not AgentState.Idle }) return;
        _ended[s.Id] = s;
        Publish(() => Keep([.. Items.Where(i => i.Id != s.Id).Append(item).OrderByDescending(i => i.At).Take(30)]));
        // The message itself stays out of it: notifications can show on the lock screen.
        if (Notify) Notifier?.Invoke(NameOf(item), item.FailureWords is { } why ? why + "." : "Finished and ready for you to look at.");
    }

    private void Keep(IReadOnlyList<Item> items)
    {
        Items = items;
        foreach (var gone in _ended.Keys.Where(k => !items.Any(i => i.Id == k)).ToList()) _ended.Remove(gone);
        Save("unread", items.ToArray());
    }

    /// <summary>Sessions whose turn may just have ended: ones that fell quiet, and ones that quit while at work, as `claude -p`
    /// and `codex exec` do. Their logs say whether it did.</summary>
    internal static List<AgentSession> Quiet(IReadOnlyList<AgentSession>? old, IReadOnlyList<AgentSession> now)
    {
        if (old == null) return [];
        return [.. now.Where(s => s.State == AgentState.Idle && old.Any(o => o.Id == s.Id && Finished(o, s))),
            .. old.Where(o => o.State == AgentState.Working && !now.Any(s => s.Id == o.Id))];
    }

    private static bool Finished(AgentSession before, AgentSession s)
    {
        // Stopping an agent by hand also ends its turn, but leaves nothing written since.
        if (s.Tool == AgentTool.Claude && s.TurnOutput == 0) return false;
        var wrote = (s.LastRequest ?? DateTime.MinValue) > (before.LastRequest ?? DateTime.MinValue);
        return before.State switch
        {
            AgentState.Working => true,
            AgentState.Waiting => wrote,
            // A turn so short that nobody saw it working.
            _ => wrote && (s.TurnStarted ?? DateTime.MinValue) > (before.TurnStarted ?? DateTime.MaxValue),
        };
    }

    /// <summary>Null when there's nothing to look at: still open, stopped by hand, or nothing written.</summary>
    internal static Item? ItemFor(AgentSession s, DateTime at)
    {
        if (s.Tool == AgentTool.Claude && s.TurnOutput == 0) return null;
        return s.TurnEnd switch
        {
            AgentTurnEnd.Finished => new(s.Id, at, s.Folder, s.Tool == AgentTool.Codex),
            AgentTurnEnd.Limit => new(s.Id, at, s.Folder, s.Tool == AgentTool.Codex, "limit"),
            AgentTurnEnd.Error => new(s.Id, at, s.Folder, s.Tool == AgentTool.Codex, "error"),
            _ => null,
        };
    }

    /// <summary>The session as it is now, or as it ended.</summary>
    public AgentSession? SessionOf(Item i) => Sessions.FirstOrDefault(s => s.Id == i.Id) ?? _ended.GetValueOrDefault(i.Id);

    public string NameOf(Item i) => SessionOf(i)?.Name ?? (AgentPaths.Project(i.Folder, AppPaths.Home) is { Length: > 0 } project ? project : i.Codex ? "Codex" : "Claude Code");

    public void Seen(Item i) => Publish(() => Keep([.. Items.Where(o => o.Id != i.Id)]));
    public void SeenAll() => Publish(() => Keep([]));
    public void SetNotify(bool on) => Publish(() => { Notify = on; Save("notify", on); });

    public override Glance Glance(DateTime now) => Items.Count switch
    {
        // Finished work is only noticed while looking, so "all caught up" has to wait for the first look.
        0 => new("", Unless("all caught up"), Art: new Art.Icon(Loaded ? "check" : "eye")),
        1 => new("1", $"{AgentWords.Cut(NameOf(Items[0]), 14)} {(Items[0].Failure == null ? "is done" : "stopped")}", Alert: true),
        var n => new($"{n}", "ready to review", Alert: true),
    };
}
