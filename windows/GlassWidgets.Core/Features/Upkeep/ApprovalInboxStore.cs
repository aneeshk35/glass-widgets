namespace GlassWidgets.Features.Upkeep;

/// <summary>Permission questions from Claude Code, and the agents that wait for the person.</summary>
public sealed class ApprovalInboxStore : WidgetStore
{
    public static readonly (double Seconds, string Title)[] Patiences = [(30, "30 seconds"), (60, "1 minute"), (120, "2 minutes"), (240, "4 minutes")];
    private const int MostAsks = 12;

    public ApprovalInboxStore(bool sample, ApprovalBox? box = null) : base(sample, "approvalInbox")
    {
        _box = box ?? new ApprovalBox(AppPaths.File("approvals"));
        if (Load("patience", 120.0) is >= 30 and <= 240 and var p) Patience = p;
        if (!sample) return;
        Installed = Loaded = true;
        Asks = [AgentAsk.Make("a", "a", "Bash", @"C:\code\storefront", J.Parse("""{"command":"npm run build && npx vercel deploy --prebuilt","description":"Build and deploy a preview"}"""), DateTime.UtcNow)];
        Shown = "a";
    }

    private readonly ApprovalBox _box;

    // ---- What views read. UI thread.

    public List<AgentAsk> Asks { get; private set; } = [];
    public List<LiveSession> Sessions { get; private set; } = [];
    /// <summary>The logs were looked at once.</summary>
    public bool Loaded { get; private set; }
    public bool Installed { get; private set; }
    /// <summary>The question on show, kept while others come and go.</summary>
    public string? Shown { get; private set; }
    /// <summary>Seconds a question waits here before Claude Code's own prompt takes over.</summary>
    public double Patience { get; private set; } = 120;
    public string? Problem { get; private set; }
    public string? Backup { get; private set; }
    public bool Changing { get; private set; }

    public AgentAsk? Current => Asks.FirstOrDefault(a => a.Id == Shown) ?? Asks.FirstOrDefault();
    /// <summary>Agents waiting for the person that have no question open here.</summary>
    public List<LiveSession> Waiting => [.. Sessions.Where(s => s.State == AgentState.Waiting && !Asks.Any(a => a.Session == s.Id))];
    public int Working => Sessions.Count(s => s.State == AgentState.Working);
    public LiveSession? SessionOf(AgentAsk ask) => Sessions.FirstOrDefault(s => s.Id == ask.Session);
    public string NameOf(AgentAsk ask) => SessionOf(ask)?.Name ?? (ask.Folder.Length > 0 ? ask.Folder : "Claude Code");

    // ---- Refreshing

    public override TimeSpan Interval => TimeSpan.FromSeconds(AppHost.AnyVisible ? 4 : 10);
    /// <summary>A question can come while other windows cover the widget.</summary>
    public override bool RunsWhenCovered => true;

    private DateTime _hookLooked = DateTime.MinValue;
    private bool _on;
    private Timer? _poll;
    private FileSystemWatcher? _watch;
    private readonly Dictionary<string, long> _deadlines = [];
    private readonly Dictionary<string, DateTime> _logTimes = [];
    private readonly Lock _gate = new();
    private int _polling, _round;
    private volatile int _changes;

    protected override void ActiveChanged(bool active)
    {
        if (active) { _hookLooked = DateTime.MinValue; return; }
        // Turned off: whoever waits goes on in Claude Code.
        Task.Run(() => Listen(false));
        Publish(() => { Asks = []; Shown = null; });
    }

    public override Task Refresh()
    {
        if ((DateTime.UtcNow - _hookLooked).Duration() > TimeSpan.FromMinutes(1))
        {
            _hookLooked = DateTime.UtcNow;
            CheckHook();
        }
        var sessions = LiveAgents.Shared.Sessions();
        if (!Loaded || !sessions.SequenceEqual(Sessions)) Publish(() => (Sessions, Loaded) = (sessions, true));
        return Task.CompletedTask;
    }

    /// <summary>Whether the hook is in Claude Code's settings. Options ask too, since the widget may not be on.</summary>
    public void CheckHook()
    {
        if (IsSample) return;
        var changes = _changes;
        // Also keeps the script in step with this version of the app. Without it the hook does nothing.
        var installed = AgentHook.IsInstalled() && AgentHook.WriteScript();
        if (installed) _box.Sweep();
        // Not when it was added or removed while this was looking.
        AppHost.Post(() => { if (!Changing && changes == _changes) { if (installed != Installed) Publish(() => SetInstalled(installed)); else SetInstalled(installed); } });
    }

    private void SetInstalled(bool on)
    {
        Installed = on;
        var listen = on && Active;
        Task.Run(() => Listen(listen));
    }

    /// <summary>Opens or closes the folder the hook script talks through.</summary>
    private void Listen(bool on)
    {
        lock (_gate)
        {
            // Turned off again while this was on its way.
            on &= Active;
            if (on)
            {
                _on = _box.Open();
                if (!_on || _poll != null) return;
                _poll = new Timer(_ => Poll(), null, 0, 1000);
                try
                {
                    _watch = new FileSystemWatcher(AppPaths.File("approvals"), "*.ask") { NotifyFilter = NotifyFilters.FileName };
                    _watch.Renamed += (_, _) => Poll();
                    _watch.EnableRaisingEvents = true;
                }
                // Then the timer alone finds them, a little later.
                catch (Exception e) when (e is IOException or ArgumentException or PlatformNotSupportedException) { _watch?.Dispose(); _watch = null; }
                return;
            }
            _on = false;
            _poll?.Dispose();
            _watch?.Dispose();
            (_poll, _watch) = (null, null);
            foreach (var id in _deadlines.Keys) _box.Answer(id, ApprovalBox.Reply.None);
            _deadlines.Clear();
            _box.Close();
        }
    }

    /// <summary>New questions, ones nobody waits for any more, and ones answered in Claude Code. Background; one at a time.</summary>
    internal void Poll()
    {
        if (Interlocked.Exchange(ref _polling, 1) == 1) return;
        try
        {
            List<AgentAsk> fresh = [];
            List<string> gone = [];
            lock (_gate)
            {
                if (!_on) return;
                foreach (var (id, request) in _box.Take())
                {
                    if (_deadlines.Count >= MostAsks || AgentAsk.From(id, request, DateTime.UtcNow) is not { } ask) { _box.Answer(id, ApprovalBox.Reply.None); continue; }
                    // Counted by the PC's own clock, which nobody can set back.
                    _deadlines[id] = Environment.TickCount64 + (long)(Patience * 1000);
                    fresh.Add(ask);
                }
                foreach (var (id, end) in _deadlines.ToList())
                {
                    if (Environment.TickCount64 > end) _box.Answer(id, ApprovalBox.Reply.None);
                    else if (_box.IsWaiting(id)) continue;
                    else _box.Drop(id);
                    _deadlines.Remove(id);
                    gone.Add(id);
                }
            }
            if (fresh.Count > 0 || gone.Count > 0) Publish(() => { if (Active) { Asks = [.. Asks, .. fresh]; Shown ??= fresh.FirstOrDefault()?.Id; } foreach (var id in gone) Remove(id); });
            if (++_round % 3 == 0) CheckAnswered();
        }
        catch (Exception e) { Log.Error("approvals", e); }
        finally { Volatile.Write(ref _polling, 0); }
    }

    /// <summary>Notices when a question was answered in Claude Code instead.</summary>
    private void CheckAnswered()
    {
        var waiting = Asks.Where(a => a.Log != null).ToList();
        if (waiting.Count == 0) { _logTimes.Clear(); return; }
        foreach (var group in waiting.GroupBy(a => a.Log!))
        {
            var file = new FileInfo(group.Key);
            if (!file.Exists || (_logTimes.TryGetValue(group.Key, out var at) && at == file.LastWriteTimeUtc)) continue;
            _logTimes[group.Key] = file.LastWriteTimeUtc;
            var lines = SessionIndex.Lines(file.FullName, Math.Max(0, file.Length - (1 << 20)), 1 << 20);
            foreach (var ask in group.Where(a => a.AnsweredIn(lines))) Publish(() => Answer(ask.Id, ApprovalBox.Reply.None));
        }
    }

    // ---- Answering. UI thread.

    /// <summary>The only place a decision starts from. Allow comes from the person's click and covers this one call.</summary>
    public void Answer(string id, ApprovalBox.Reply reply)
    {
        if (IsSample || !Asks.Any(a => a.Id == id)) return;
        Publish(() => Remove(id));
        Task.Run(() => { lock (_gate) { if (_deadlines.Remove(id)) _box.Answer(id, reply); } });
    }

    private void Remove(string id)
    {
        var i = Asks.FindIndex(a => a.Id == id);
        if (i < 0) return;
        // A new list: a background check may be going through the old one.
        Asks = [.. Asks.Where(a => a.Id != id)];
        if (Shown == id) Shown = Asks.Count == 0 ? null : Asks[Math.Min(i, Asks.Count - 1)].Id;
    }

    public void ShowNext()
    {
        if (Current is { } c) Publish(() => Shown = Asks[(Asks.IndexOf(c) + 1) % Asks.Count].Id);
    }

    public void SetPatience(double seconds) => Publish(() => { Patience = seconds; Save("patience", seconds); });

    /// <summary>Goes to the window an agent runs in, if it can be found.</summary>
    public void Focus(LiveSession? session)
    {
        if (!IsSample && session?.Process is { } p) Task.Run(() => Pc.Now.Focus(p));
    }

    // ---- Installing. Only from the person's click.

    public void Install() => Change(() =>
    {
        var r = AgentHook.Install();
        // Added a second time over the top: what the first time had to create is still what counts.
        if (r.Failed == null && (r.Backup != null || Load<string?>("added", null) == null)) Save("added", r.Added.ToString());
        return r;
    }, on: true);

    public void Uninstall() => Change(() =>
    {
        var r = AgentHook.Uninstall(Enum.TryParse<HookEdit.Added>(Load("added", ""), out var added) ? added : HookEdit.Added.Entry);
        if (r.Failed == null) Save<string?>("added", null);
        return r;
    }, on: false);

    private void Change(Func<AgentHook.Result> work, bool on)
    {
        if (IsSample || Changing) return;
        Publish(() => { Changing = true; Problem = Backup = null; });
        Task.Run(() =>
        {
            var r = work();
            Publish(() =>
            {
                Changing = false;
                _changes++;
                if (r.Failed is { } f) { Problem = AgentHook.Words(f); return; }
                Backup = r.Backup;
                SetInstalled(on);
            });
        });
    }

    // ---- Words

    /// <summary>"Wants to run a command", from the last thing the agent tried to do.</summary>
    public static string Wants(LiveSession s)
    {
        if (s.Action is not { } a) return "Needs you";
        foreach (var (from, to) in new[] { ("Editing ", "Wants to edit "), ("Reading ", "Wants to read "), ("Running ", "Wants to run "), ("Searching ", "Wants to search "), ("Using ", "Wants to use ") })
            if (a.StartsWith(from)) return to + a[from.Length..];
        return a.StartsWith("Asking you") ? "Has a question for you" : a.StartsWith("Waiting for you") ? "Has a plan for you to approve" : "Needs you";
    }

    public override Glance Glance(DateTime now)
    {
        var waiting = Waiting;
        var n = Asks.Count + waiting.Count;
        if (n > 0)
        {
            var only = n == 1 ? Current is { } c ? NameOf(c) : waiting[0].Name : null;
            return new($"{n}", only != null ? $"{Words.Cut(only, 12)} needs you" : "waiting for you", Alert: true);
        }
        return Loaded ? new("", "nothing needs you", Art: new Art.Icon("check")) : new("", "looking for agents", Art: new Art.Icon("shield"));
    }
}
