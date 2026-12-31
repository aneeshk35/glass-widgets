namespace GlassWidgets;

/// <summary>What stores need to know about the app. The Windows app sets these; tests leave the defaults.</summary>
public static class AppHost
{
    /// <summary>Runs work on the UI thread.</summary>
    public static Action<Action> Post { get; set; } = a => a();
    public static Func<bool> OnUi { get; set; } = () => true;
    /// <summary>Whether a widget is on the desktop (or shown in the app window).</summary>
    public static Func<string, bool> IsOn { get; set; } = _ => false;
    /// <summary>False while every widget is covered by other windows, or the screen is locked or off.</summary>
    public static bool AnyVisible { get; private set; } = true;
    /// <summary>A widget was turned on or off, or widgets were covered or uncovered. UI thread.</summary>
    public static event Action? Changed;

    public static void Notify(bool anyVisible) { AnyVisible = anyVisible; Changed?.Invoke(); }
}

/// <summary>
/// The data behind one widget (or a few). Subclasses override <see cref="Refresh"/> and <see cref="Glance"/>.
///
/// Refresh runs off the UI thread every <see cref="Interval"/>, but only while the widget is on and on screen,
/// so hidden and turned-off widgets do no work. Change what views read only inside <see cref="Publish"/>.
/// A sample store never refreshes: it holds made-up data for the gallery.
/// </summary>
public abstract class WidgetStore
{
    public static readonly TimeSpan Never = Timeout.InfiniteTimeSpan;

    protected WidgetStore(bool sample, params string[] kinds) { IsSample = sample; Kinds = kinds; }

    public string[] Kinds { get; }
    public bool IsSample { get; }
    public bool Active { get; private set; }

    /// <summary>What views show changed. UI thread.</summary>
    public event Action? Changed;

    // ---- Override these

    /// <summary>Time between refreshes. <see cref="Never"/> for a store that only reacts to events.</summary>
    public virtual TimeSpan Interval => TimeSpan.FromSeconds(30);
    /// <summary>Keep refreshing while every widget is covered (alarms, running timers).</summary>
    public virtual bool RunsWhenCovered => false;
    /// <summary>Fetch fresh data. Runs on a background thread and never overlaps itself.</summary>
    public virtual Task Refresh() => Task.CompletedTask;
    /// <summary>What the simple look shows. `now` is UTC. UI thread.</summary>
    public virtual Glance Glance(DateTime now) => new("–", "");
    /// <summary>How often the simple look asks for its glance again by itself (1 second for countdowns).</summary>
    public virtual TimeSpan GlanceInterval => TimeSpan.FromSeconds(30);
    /// <summary>The widget came on screen or left it. UI thread. For file watchers and system listeners.</summary>
    protected virtual void ActiveChanged(bool active) { }

    // ---- Provided

    private Timer? _timer;
    private bool _started, _refreshing, _again, _queued;
    private DateTime _last = DateTime.MinValue;

    /// <summary>Starts following whether the widget is on and visible. UI thread; safe to call again.</summary>
    public void Start()
    {
        if (IsSample || _started) return;
        _started = true;
        AppHost.Changed += UpdateActive;
        UpdateActive();
    }

    /// <summary>Re-reads Interval and RunsWhenCovered. Call it when either changes. UI thread.</summary>
    public void UpdateActive()
    {
        if (!_started) return;
        var now = Kinds.Any(AppHost.IsOn) && (AppHost.AnyVisible || RunsWhenCovered);
        if (now != Active)
        {
            Active = now;
            // One widget's listener that can't start mustn't keep the others from hearing about it.
            try { ActiveChanged(now); } catch (Exception e) { Log.Error(GetType().Name, e); }
        }
        _timer?.Dispose();
        _timer = null;
        if (!now) return;
        var every = Interval;
        if (every == Never) { if (_last == DateTime.MinValue) RefreshNow(); return; }
        var due = Due(_last, DateTime.UtcNow, every);
        if (due == TimeSpan.Zero) { RefreshNow(); due = every; }
        _timer = new Timer(_ => RefreshNow(), null, due, every);
    }

    /// <summary>How long until the next refresh; zero for now. Also now when the clock was set back, or it would wait that much longer.</summary>
    internal static TimeSpan Due(DateTime last, DateTime now, TimeSpan every) =>
        now - last is var passed && passed >= TimeSpan.Zero && passed < every ? every - passed : TimeSpan.Zero;

    /// <summary>Refreshes soon, whatever the timer says. Any thread; one asked for during a refresh runs right after it.</summary>
    public void RefreshNow()
    {
        if (IsSample) return;
        if (!AppHost.OnUi()) { AppHost.Post(RefreshNow); return; }
        if (_queued) return;
        _queued = true;
        _last = DateTime.UtcNow;
        AppHost.Post(() =>
        {
            _queued = false;
            if (_refreshing) { _again = true; return; }
            _refreshing = true;
            _ = Task.Run(async () =>
            {
                try { await Refresh(); }
                catch (Exception e) { Log.Error(GetType().Name, e); }
                AppHost.Post(() =>
                {
                    _refreshing = false;
                    if (_again) { _again = false; RefreshNow(); }
                });
            });
        });
    }

    /// <summary>Changes what views read, on the UI thread, then redraws them.</summary>
    public void Publish(Action work)
    {
        if (!AppHost.OnUi()) { AppHost.Post(() => Publish(work)); return; }
        work();
        Changed?.Invoke();
    }

    private string PrefKey(string key) => $"feature.{string.Join("+", Kinds.Order(StringComparer.Ordinal))}.{key}";

    /// <summary>This widget's own small settings. Never put secrets here (see Secrets). Samples get the fallback.</summary>
    protected T Load<T>(string key, T fallback) => IsSample ? fallback : Prefs.Get(PrefKey(key), fallback);
    protected void Save<T>(string key, T value) { if (!IsSample) Prefs.Set(PrefKey(key), value); }
}

/// <summary>Errors only, for diagnosing. Never pass anything personal: no addresses, names, keys or replies.</summary>
public static class Log
{
    private static readonly Lock Gate = new();

    public static void Error(string where, Exception e)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.Data);
                var path = AppPaths.File("error.log");
                if (File.Exists(path) && new FileInfo(path).Length > 1 << 20) File.Delete(path);
                // The type and the place, not the message: messages can hold file names and web addresses.
                File.AppendAllText(path, $"{DateTime.UtcNow:O} {where} {e.GetType().Name}{Environment.NewLine}{e.StackTrace}{Environment.NewLine}");
            }
            catch { }
        }
    }
}
