using System.Text.Json.Serialization;

namespace GlassWidgets.Features.Upkeep;

/// <summary>
/// Stops the PC from going to sleep on its own while agents work, or for an hour or two. The screen can still turn
/// off, and closing the lid still does what it always does.
/// </summary>
public sealed class KeepAwakeStore : WidgetStore
{
    [JsonConverter(typeof(JsonStringEnumConverter<Mode>))]
    public enum Mode { Off, Agents, OneHour, TwoHours }
    public enum Why { Off, NoAgents, Working, Timed, LowBattery, Failed }

    public static readonly (Mode Mode, string Title, string Help)[] Modes =
        [(Mode.Off, "Off", "Sleep as usual"), (Mode.Agents, "Agents", "Stay awake while an agent works"), (Mode.OneHour, "1 h", "Stay awake for 1 hour"), (Mode.TwoHours, "2 h", "Stay awake for 2 hours")];

    public const double BatteryFloor = 0.15;

    public KeepAwakeStore(bool sample) : base(sample, "agentKeepAwake")
    {
        if (sample) { (Chosen, Reason, Working) = (Mode.Agents, Why.Working, 2); return; }
        (Chosen, Until) = (Load("mode", Mode.Off), Load<DateTime?>("until", null));
        if (Length(Chosen) != null && !(Until > DateTime.UtcNow)) (Chosen, Until) = (Mode.Off, null);
    }

    public Mode Chosen { get; private set; }
    /// <summary>UTC.</summary>
    public DateTime? Until { get; private set; }
    public Why Reason { get; private set; }
    public int Working { get; private set; }
    public bool Awake => Reason is Why.Working or Why.Timed;

    public static TimeSpan? Length(Mode m) => m switch { Mode.OneHour => TimeSpan.FromHours(1), Mode.TwoHours => TimeSpan.FromHours(2), _ => null };

    public override TimeSpan Interval => Chosen == Mode.Off ? Never : TimeSpan.FromSeconds(10);
    public override bool RunsWhenCovered => Chosen != Mode.Off;
    public override TimeSpan GlanceInterval => TimeSpan.FromSeconds(20);

    private readonly Lock _gate = new();
    private bool _held;

    protected override void ActiveChanged(bool active)
    {
        if (!active) Task.Run(() => { lock (_gate) if (!Active) Hold(false); });
    }

    public override Task Refresh()
    {
        var (mode, until) = (Chosen, Until);
        var working = mode == Mode.Agents ? LiveAgents.Shared.Sessions().Count(s => s.State == AgentState.Working) : 0;
        var why = Decide(mode, working, until, DateTime.UtcNow, Pc.Now.Battery());
        lock (_gate)
        {
            // Turned off, or set to something else, while this was looking.
            if (!Active || (Chosen, Until) != (mode, until)) return Task.CompletedTask;
            if (!Hold(why is Why.Working or Why.Timed) && why is Why.Working or Why.Timed) why = Why.Failed;
        }
        var over = Length(mode) != null && why == Why.Off;
        Publish(() =>
        {
            if ((Chosen, Until) != (mode, until)) return;
            (Reason, Working) = (why, working);
            if (over) { (Chosen, Until) = (Mode.Off, null); Store(); }
        });
        if (over) AppHost.Post(UpdateActive);
        return Task.CompletedTask;
    }

    private bool Hold(bool on)
    {
        if (_held == on) return true;
        if (!Pc.Now.StayAwake(on)) return false;
        _held = on;
        return true;
    }

    public void Set(Mode mode)
    {
        if (IsSample) return;
        Publish(() =>
        {
            (Chosen, Until) = (mode, Length(mode) is { } l ? DateTime.UtcNow + l : null);
            if (mode == Mode.Off) Reason = Why.Off;
            Store();
        });
        UpdateActive();
        RefreshNow();
    }

    private void Store() { Save("mode", Chosen); Save("until", Until); }

    /// <param name="battery">0 to 1 on battery power, else null.</param>
    public static Why Decide(Mode mode, int working, DateTime? until, DateTime now, double? battery)
    {
        if (mode == Mode.Off || (Length(mode) != null && !(until > now))) return Why.Off;
        if (mode == Mode.Agents && working == 0) return Why.NoAgents;
        if (battery < BatteryFloor) return Why.LowBattery;
        return mode == Mode.Agents ? Why.Working : Why.Timed;
    }

    public string Headline => Reason switch { Why.Working or Why.Timed => "Awake", Why.LowBattery => "Battery low", Why.Failed => "Didn't work", _ => "Sleeps as usual" };

    public string Detail => Reason switch
    {
        Why.Off => "Pick when to stay awake",
        Why.NoAgents => "No agent is working",
        Why.Working => Working == 1 ? "1 agent is working" : $"{Working} agents are working",
        Why.Timed => Until is { } u ? $"Until {u.ToLocalTime():t}" : "",
        Why.LowBattery => "Can sleep below 15%",
        _ => "Windows said no",
    };

    public override Glance Glance(DateTime now)
    {
        switch (Reason)
        {
            case Why.Working: return new("", Working == 1 ? "awake for 1 agent" : $"awake for {Working} agents", Art: new Art.Icon("sun"));
            case Why.Timed:
                var left = Until is { } u && u > now ? u - now : TimeSpan.Zero;
                var minutes = (int)Math.Ceiling(left.TotalMinutes);
                return new(minutes >= 60 ? $"{minutes / 60}:{minutes % 60:00}" : $"{minutes}", "staying awake", minutes >= 60 ? null : "m", new Art.Ring(left / (Length(Chosen) ?? TimeSpan.FromHours(1))));
            case Why.NoAgents: return new("", "waiting for agents", Art: new Art.Icon("moon"));
            case Why.LowBattery: return new("", "battery low, can sleep", Art: new Art.Icon("battery"), Alert: true);
            case Why.Failed: return new("", "couldn't keep awake", Art: new Art.Icon("warning"), Alert: true);
            default: return new("", "sleeps as usual", Art: new Art.Icon("moon"));
        }
    }
}
