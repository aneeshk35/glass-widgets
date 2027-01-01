namespace GlassWidgets.Features.BlockDeck;

public enum BlockDeckState { Loading, Missing, Ready }

/// <summary>
/// BlockDeck's looks, rain and "Hide all" for the widget. The file BlockDeck writes is watched while the widget is in
/// view, and looked at now and then in case the watching missed something. Pictures are up to the app (LoadPicture).
/// </summary>
public class BlockDeckStore : WidgetStore
{
    public BlockDeckState State { get; private set; } = BlockDeckState.Loading;
    public BlockDeckStatus? Status { get; private set; }
    /// <summary>The picture of the current look (a WPF ImageSource), or null.</summary>
    public object? Picture { get; protected set; }
    /// <summary>A command is running.</summary>
    public bool Busy { get; private set; }
    /// <summary>Something that didn't work, for a few seconds.</summary>
    public string? Problem { get; private set; }

    /// <summary>How long a command may take before the buttons work again.</summary>
    public TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan OpenPatience = TimeSpan.FromSeconds(5);

    private readonly string _folder;
    private readonly Lock _gate = new();
    private FileSystemWatcher? _watcher;        // under the lock
    private volatile bool _wanted;
    /// <summary>The number of the command that's running, or 0. One that came back late may only end itself, not the one after it.</summary>
    private int _running;
    private int _count, _soon, _told;

    public BlockDeckStore(bool sample, string? folder = null) : base(sample, "blockDeck")
    {
        _folder = folder ?? BlockDeckLink.Folder;
        if (!sample) return;
        State = BlockDeckState.Ready;
        Status = new(1, @"C:\BlockDeck\BlockDeck.exe", "lantern-bay", true,
        [
            new("lantern-bay", "Lantern Bay", "Scenery", false, ""), new("quiet-orbit", "Quiet Orbit", "Sci-fi", false, ""), new("paper-hills", "Paper Hills", "Scenery", true, ""),
            new("rooftop-rain", "Rooftop Rain", "City", false, ""), new("copper-dunes", "Copper Dunes", "Scenery", false, ""), new("night-garden", "Night Garden", "Scenery", false, ""), new("glass-harbor", "Glass Harbor", "City", true, ""),
        ]);
    }

    /// <summary>Any state at all, to draw it. For made-up data only.</summary>
    public void Show(BlockDeckState state, BlockDeckStatus? status, bool busy, string? problem) { if (IsSample) Publish(() => (State, Status, Busy, Problem) = (state, status, busy, problem)); }

    /// <summary>Only in case the watching missed something, and to notice that BlockDeck was installed or removed.</summary>
    public override TimeSpan Interval => TimeSpan.FromSeconds(30);

    /// <summary>Off the UI thread, at every look: the picture of the current look.</summary>
    protected virtual object? LoadPicture(BlockDeckLook look) => null;

    // ---- Following status.json

    protected override void ActiveChanged(bool active)
    {
        _wanted = active;
        // Nobody watched while it was covered. This look is also what starts watching again.
        if (active) RefreshNow();
        else _ = Task.Run(() => { lock (_gate) if (!_wanted) StopWatching(); });
    }

    private void StopWatching() { _watcher?.Dispose(); _watcher = null; }

    private void Watch()
    {
        lock (_gate)
        {
            if (!_wanted) { StopWatching(); return; }
            if (_watcher != null) return;
            FileSystemWatcher? w = null;
            try
            {
                if (!Directory.Exists(_folder)) return;
                w = new FileSystemWatcher(_folder, "status.json") { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
                w.Created += Soon; w.Changed += Soon; w.Deleted += Soon; w.Renamed += Soon;
                // The folder went away: let go of it, and the next look follows it again.
                w.Error += (_, _) => { _ = Task.Run(() => { lock (_gate) StopWatching(); }); Soon(w, null); };
                w.EnableRaisingEvents = true;
                _watcher = w;
            }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { w?.Dispose(); }     // the look every 30 seconds is enough
        }
    }

    /// <summary>One save arrives as several changes. The wait doesn't start over with each, or a busy file would never be read.</summary>
    private void Soon(object _, FileSystemEventArgs? e)
    {
        if (Interlocked.Exchange(ref _soon, 1) != 0) return;
        _ = Task.Delay(120).ContinueWith(_ => { Volatile.Write(ref _soon, 0); RefreshNow(); }, TaskScheduler.Default);
    }

    public override async Task Refresh()
    {
        // First, so a change while looking isn't missed.
        Watch();
        var (file, status) = BlockDeckLink.Read(_folder);
        // Another program may be in the middle of writing it, or holding it for a moment.
        for (var tries = 0; file != BlockDeckFile.Ready && tries < (Status == null ? 1 : 3); tries++)
        {
            await Task.Delay(100 << tries);
            (file, status) = BlockDeckLink.Read(_folder);
        }
        if (file == BlockDeckFile.Locked && Status is { } last) status = last;       // it's there, so what it said still holds
        if (status != null && !BlockDeckLink.CanRun(status.Exe)) status = null;
        var picture = status?.CurrentLook is { } look ? LoadPicture(look) : null;
        var state = status == null ? BlockDeckState.Missing : BlockDeckState.Ready;
        if (state == State && ReferenceEquals(picture, Picture) && (status?.Same(Status) ?? Status == null)) return;
        Publish(() => (State, Status, Picture) = (state, status, picture));
    }

    // ---- Buttons. UI thread.

    public void Previous() => Do("--prev");
    public void Next() => Do("--next");
    public void Shuffle() => Do("--random");
    public void Apply(string id) { if (BlockDeckLink.IsId(id)) Do("--apply", id); }
    /// <summary>Says on or off, not "the other way", so a picture of the past can't turn it the wrong way.</summary>
    public void SetRain(bool on) => Do("--rain", on ? "on" : "off");
    /// <summary>Hides every window, or brings them back.</summary>
    public void HideAll() => Do("--toggle");
    public void Open() => Do("--open");

    /// <summary>Moving to another look needs looks. A newer BlockDeck may list them in a way this app can't read.</summary>
    public bool CanMove => Status is { } s && (s.Looks.Count > 0 || s.IsNewer);

    private void Do(params string[] command)
    {
        if (IsSample || Status is not { } s || Busy) return;
        var mine = ++_count;
        if (Interlocked.CompareExchange(ref _running, mine, 0) != 0) { Tell("BlockDeck is still working on the last thing."); return; }
        Publish(() => (Busy, Problem) = (true, null));
        void Over() => Interlocked.CompareExchange(ref _running, 0, mine);
        _ = Task.Run(async () =>
        {
            var open = command[0] == "--open";
            var answer = BlockDeckAnswer.NotStarted;
            try { answer = await BlockDeckLink.Run(s.Exe, command, open ? OpenPatience : Patience, Over); }
            catch (Exception e) { Log.Error("BlockDeck", e); Over(); }
            // The one that opens the window may well be the one that keeps it open.
            if (open && answer == BlockDeckAnswer.Slow) { answer = BlockDeckAnswer.Done; Over(); }
            Publish(() => Busy = false);
            if (BlockDeckLink.Say(answer, command[0]) is { } problem) Tell(problem);
            RefreshNow();
        });
    }

    private void Tell(string problem)
    {
        var turn = Interlocked.Increment(ref _told);
        Publish(() => Problem = problem);
        _ = Task.Delay(TimeSpan.FromSeconds(7)).ContinueWith(_ => Publish(() => { if (turn == _told) Problem = null; }), TaskScheduler.Default);
    }

    // ---- Simple look

    public override Glance Glance(DateTime now)
    {
        Art.Icon icon = new("layers");
        if (State == BlockDeckState.Loading) return new("", "one moment", Art: icon);
        if (Status is not { } s) return new("", "get BlockDeck", Art: icon);
        if (Problem != null) return new("", "didn't work", Art: icon, Alert: true);
        if (s.Current.Length == 0) return new("", "no look on", Art: icon);
        var name = s.CurrentLook?.Name ?? s.Current;
        return new("", name.Length > 26 ? name[..25].TrimEnd() + "…" : name, Art: Picture != null ? new Art.Picture(Picture) : icon);
    }
}
