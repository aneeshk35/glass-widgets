namespace GlassWidgets.Features.Day;

/// <summary>One task, a countdown for it and a break after it.</summary>
public sealed class FocusSessionStore : WidgetStore
{
    public enum Phase { Idle, Focus, Rest }

    /// <summary>Has an end time rather than a count, so sleep and restarts don't matter.</summary>
    public sealed record Session
    {
        public Phase Phase { get; init; }
        public string Task { get; init; } = "";
        public double Length { get; init; }
        public double BreakLength { get; init; }
        /// <summary>When the current part ends.</summary>
        public DateTime? End { get; init; }
        /// <summary>Seconds left while paused.</summary>
        public double? Left { get; init; }

        [System.Text.Json.Serialization.JsonIgnore]
        public bool Paused => Phase != Phase.Idle && End == null;
        /// <summary>How long the part that's on now is in full.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public double Span => Phase == Phase.Rest ? BreakLength : Length;
        public double SecondsLeft(DateTime now) => End is { } e ? Math.Max(0, (e - now).TotalSeconds) : Left ?? 0;

        /// <summary>Moves past every end that has gone by, in order, and says which.</summary>
        public (Session Now, List<(Phase Part, DateTime At)> Done) Settle(DateTime now)
        {
            var (s, done) = (this, new List<(Phase, DateTime)>());
            while (s.End is { } end && end <= now)
            {
                if (s.Phase != Phase.Idle) done.Add((s.Phase, end));
                s = s is { Phase: Phase.Focus, BreakLength: > 0 } ? s with { Phase = Phase.Rest, End = end.AddSeconds(s.BreakLength) } : new Session { Task = s.Task };
            }
            return (s, done);
        }
    }

    public sealed record Choices
    {
        public int Minutes { get; init; } = 25;
        public int Custom { get; init; } = 15;
        public bool TakesBreak { get; init; } = true;
        public bool Sound { get; init; } = true;
        /// <summary>PowerShell commands the person typed, or empty.</summary>
        public string OnStart { get; init; } = "";
        public string OnEnd { get; init; } = "";
    }

    public sealed record Tally(string Day, int Count);

    public Session Current { get; private set; } = new();
    public Choices Chosen { get; private set; } = new();
    /// <summary>"start" or "end": the command that failed last, until the next one works.</summary>
    public string? CommandProblem { get; private set; }

    private Tally _tally = new("", 0);
    private readonly DayAlarm _alarm;
    private DateTime _since = DateTime.UtcNow;
    private Task _lastRun = Task.CompletedTask;

    public FocusSessionStore(bool sample) : base(sample, "focusSession")
    {
        _alarm = new DayAlarm(CatchUp);
        if (sample)
        {
            // Paused, so the gallery's preview stands still.
            Current = new Session { Phase = Phase.Focus, Task = "Write the intro", Length = 1500, BreakLength = 300, Left = 1122 };
            _tally = new(DayKey(DateTime.UtcNow), 3);
            return;
        }
        Current = Load("session", Current);
        _tally = Load("tally", _tally);
        Chosen = Load("choices", Chosen);
    }

    public override TimeSpan Interval => Never;
    /// <summary>A paused one too, so that taking the widget off the desktop is always noticed.</summary>
    public override bool RunsWhenCovered => Current.Phase != Phase.Idle;
    public override TimeSpan GlanceInterval => NextTick ?? TimeSpan.FromSeconds(30);
    /// <summary>When the countdown changes next, or null while it stands still.</summary>
    public TimeSpan? NextTick => Current.End is { } end ? DayCountdown.ToNext(end, DateTime.UtcNow) : null;

    protected override void ActiveChanged(bool active)
    {
        DaySystem.ClockChanged -= CatchUp;
        if (active)
        {
            _since = DateTime.UtcNow;
            DaySystem.Watch();
            DaySystem.ClockChanged += CatchUp;
            CatchUp();
            return;
        }
        _alarm.Set(null);
        // Taking the widget off the desktop ends the session, so nothing a command turned on is left half done.
        if (!Kinds.Any(AppHost.IsOn) && Current.Phase != Phase.Idle) Stop();
    }

    // ---- The session

    public void Start(string task)
    {
        if (IsSample) return;
        var length = Math.Clamp(Chosen.Minutes, 1, 180) * 60;
        task = task.Trim();
        Change(new Session
        {
            Phase = Phase.Focus, Task = task.Length > 200 ? task[..200] : task, Length = length, BreakLength = Chosen.TakesBreak ? BreakAfter(length) : 0, End = DateTime.UtcNow.AddSeconds(length),
        });
        Run(Chosen.OnStart, "start");
    }

    /// <summary>Five minutes after the usual 25, ten after a long session and two after a short one.</summary>
    public static double BreakAfter(double length) => length >= 45 * 60 ? 600 : length < 15 * 60 ? 120 : 300;

    public void PauseOrResume()
    {
        if (IsSample) return;
        if (Current.End is { } end) Change(Current with { Left = Math.Max(1, (end - DateTime.UtcNow).TotalSeconds), End = null });
        else if (Current.Left is { } left) Change(Current with { End = DateTime.UtcNow.AddSeconds(left), Left = null });
    }

    /// <summary>Ends the session early, or skips the rest of a break.</summary>
    public void Stop()
    {
        if (IsSample) return;
        var wasFocus = Current.Phase == Phase.Focus;
        Change(new Session { Task = Current.Task });
        if (wasFocus) Run(Chosen.OnEnd, "end");
    }

    public void Choose(Choices c)
    {
        if (IsSample || c == Chosen) return;
        Save("choices", c);
        Publish(() => Chosen = c);
    }

    /// <summary>The next custom length: a multiple of five, and never one of the two fixed lengths' own buttons.</summary>
    public static int Step(int now, int by)
    {
        var next = by > 0 ? (now / 5 + 1) * 5 : ((now + 4) / 5 - 1) * 5;
        if (next is 25 or 50) next += by;
        return Math.Clamp(next, 5, 180);
    }

    public int Today(DateTime now) => _tally.Day == DayKey(now) ? _tally.Count : 0;
    public static string DayKey(DateTime utc) => DayClock.Local(utc).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private void Change(Session s)
    {
        if (s != Current) { Save("session", s); Publish(() => Current = s); }
        Arm();
        UpdateActive();
    }

    private void Arm() => _alarm.Set(Active ? Current.End : null);

    private void CatchUp()
    {
        var now = DateTime.UtcNow;
        var (s, done) = Current.Settle(now);
        if (done.Count == 0) { Arm(); return; }
        var rest = Current.BreakLength;
        foreach (var (part, at) in done.Where(d => d.Part == Phase.Focus))
        {
            var day = DayKey(at);
            _tally = new(day, _tally.Day == day ? _tally.Count + 1 : 1);
            Save("tally", _tally);
            Run(Chosen.OnEnd, "end");
        }
        Change(s);
        if (done.Any(d => DaySystem.IsFresh(d.At, now, _since))) DaySystem.Announce("Focus", Message(done[^1].Part, s.Phase == Phase.Rest ? rest : 0), Chosen.Sound);
    }

    /// <summary>Without the task's name, since a message can show on the lock screen.</summary>
    public static string Message(Phase ended, double rest) =>
        ended == Phase.Rest ? "Your break is over" : rest > 0 ? $"Session done. Take a {(int)(rest / 60)} minute break" : "Session done";

    // ---- Commands

    /// <summary>One at a time: a slow command from the start must not finish after the one from the end that follows it.</summary>
    private void Run(string command, string which)
    {
        if (IsSample || string.IsNullOrWhiteSpace(command)) return;
        var before = _lastRun;
        _lastRun = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                await before;
                var reply = await Shell.RunUserCommand(command, timeout: 120);
                Publish(() => CommandProblem = reply is { Ok: true } ? null : which);
            }
            catch (Exception e) { Log.Error(nameof(FocusSessionStore), e); }
        });
    }

    public override Glance Glance(DateTime now)
    {
        var s = Current;
        if (s.Phase == Phase.Idle) return Today(now) is var n and > 0 ? new("", $"{n} {(n == 1 ? "session" : "sessions")} today", Art: new Art.Icon("bell")) : new("", "ready to focus", Art: new Art.Icon("bell"));
        var left = s.SecondsLeft(now);
        return new(DayCountdown.Text(left), s.Paused ? "paused" : s.Phase == Phase.Rest ? "break" : s.Task.Length == 0 ? "focus" : DayText.Short(s.Task), Art: new Art.Ring(s.Span > 0 ? left / s.Span : 0));
    }
}
