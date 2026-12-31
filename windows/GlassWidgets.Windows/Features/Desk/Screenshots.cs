using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GlassWidgets.Features.Desk;

namespace GlassWidgets.Windows.Features.Desk;

internal enum ShotsState { Off, Loading, Missing, Denied, Ready }

/// <summary>The latest screenshots, to drag, copy, open or throw away. Off until the person asks for it.</summary>
internal sealed class ScreenshotsStore : WidgetStore
{
    private const int Limit = 24;

    public ShotsState State { get; private set; } = ShotsState.Off;
    public IReadOnlyList<Shot> Shots { get; private set; } = [];
    /// <summary>Something that didn't work, for a few seconds.</summary>
    public string? Problem { get; private set; }
    /// <summary>A folder the person chose, or "" for where Windows saves them.</summary>
    public string Chosen { get; private set; }

    /// <summary>Small pictures by Shot.Id. UI thread.</summary>
    private Dictionary<string, ImageSource> _small = [];
    private readonly Lock _gate = new();
    private readonly List<FileSystemWatcher> _watchers = [];    // under the lock
    private string _watched = "";                               // under the lock
    private volatile bool _wanted;
    private readonly Timer _soon;
    /// <summary>Goes up when the folder changes or the tray is switched off, so a search that was running can't bring old pictures back.</summary>
    private volatile int _turn;

    public ScreenshotsStore(bool sample) : base(sample, "screenshots")
    {
        _soon = new Timer(_ => RefreshNow());
        Chosen = Load("folder", "");
        if (sample) LoadSample();
        else if (Load("on", false)) State = ShotsState.Loading;
    }

    public override TimeSpan Interval => State == ShotsState.Off ? Never : TimeSpan.FromSeconds(120);

    public ImageSource? Small(Shot s) => _small.GetValueOrDefault(s.Id);

    // ---- Switching on and off. UI thread.

    public void Begin()
    {
        if (IsSample) return;
        Save("on", true);
        Publish(() => State = ShotsState.Loading);
        Again();
    }

    public void Stop()
    {
        Save("on", false);
        Publish(() => { State = ShotsState.Off; Shots = []; _small = []; });
        Again();
    }

    /// <summary>"" goes back to the folder Windows uses.</summary>
    public void Choose(string folder)
    {
        Chosen = folder;
        Save("folder", folder);
        if (State != ShotsState.Off) { Publish(() => { State = ShotsState.Loading; Shots = []; _small = []; }); Again(); }
        else Publish(() => { });
    }

    private void Again() { _turn++; UpdateActive(); Follow(); RefreshNow(); }

    protected override void ActiveChanged(bool active)
    {
        Follow();
        // Screenshots are mostly taken while other windows cover this one, and nobody watched the folder then.
        if (_wanted) RefreshNow();
    }

    /// <summary>Watching itself starts with the next look.</summary>
    private void Follow()
    {
        _wanted = Active && State != ShotsState.Off;
        if (!_wanted) _ = Task.Run(() => { if (!_wanted) StopWatching(); });
    }

    public static IReadOnlyList<ShotFolder> Folders(string chosen)
    {
        if (chosen.Length > 0) return [new(chosen, true)];
        var all = new List<ShotFolder> { new(DeskNative.ScreenshotsFolder(), true) };
        // OneDrive can be set to keep screenshots in its own folder, beside the one Windows knows.
        foreach (var name in new[] { "OneDrive", "OneDriveCommercial" })
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } drive && Path.IsPathFullyQualified(drive)) all.Add(new(Path.Combine(drive, "Pictures", "Screenshots"), true));
        return [.. all.DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase)];
    }

    // ---- Watching. Folders can be on a slow or missing drive, so all of this happens away from the UI thread.

    private void StopWatching()
    {
        lock (_gate)
        {
            foreach (var w in _watchers) w.Dispose();
            _watchers.Clear();
            _watched = "";
        }
    }

    /// <summary>Follows the folders that exist now, unless it already does.</summary>
    private void Watch(IReadOnlyList<ShotFolder> folders, int turn)
    {
        var there = folders.Select(f => f.Path).Where(Directory.Exists).ToList();
        // Windows makes its folder with the first screenshot. Until then, wait for that beside it.
        if (!Directory.Exists(folders[0].Path) && Path.GetDirectoryName(folders[0].Path) is { } parent && Directory.Exists(parent)) there.Add(parent);
        var key = string.Join('|', there);
        lock (_gate)
        {
            if (key == _watched) return;
            StopWatching();
            // Switched off or moved while looking.
            if (!_wanted || turn != _turn) return;
            foreach (var path in there)
            {
                try
                {
                    var w = new FileSystemWatcher(path) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
                    w.Created += Soon; w.Deleted += Soon; w.Changed += Soon; w.Renamed += Soon;
                    // A drive that went away: the next look follows it again.
                    w.Error += (_, _) => { lock (_gate) _watched = ""; };
                    w.EnableRaisingEvents = true;
                    _watchers.Add(w);
                }
                catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { }     // the look every two minutes still finds them
            }
            _watched = key;
        }
    }

    /// <summary>A screenshot arrives as several changes; look once they've settled.</summary>
    private void Soon(object _, FileSystemEventArgs e) => _soon.Change(400, Timeout.Infinite);

    // ---- Looking

    public override async Task Refresh()
    {
        if (State == ShotsState.Off || AppPaths.IsTemporary) return;
        var turn = _turn;
        var folders = Folders(Chosen);
        // First, so a screenshot taken while looking isn't missed.
        Watch(folders, turn);
        List<Shot> shots = [];
        ShotsState state;
        try
        {
            // The folder Windows uses is made by the first screenshot, so without it there simply are none yet.
            state = Chosen.Length > 0 && !Directory.Exists(Chosen) ? ShotsState.Missing : ShotsState.Ready;
            if (state == ShotsState.Ready) shots = Screenshots.Find(folders, Limit);
        }
        catch (UnauthorizedAccessException) { state = ShotsState.Denied; }
        catch (IOException) { state = ShotsState.Missing; }
        void Land(Action change) => Publish(() => { if (_turn == turn && State != ShotsState.Off) change(); });
        Dictionary<string, ImageSource> have = [];
        await OnUi(() => have = new(_small));
        Land(() => (State, Shots) = (state, shots));
        var small = shots.Where(s => have.ContainsKey(s.Id)).ToDictionary(s => s.Id, s => have[s.Id]);
        var retry = false;
        var made = 0;
        // Opening a file that's only online would download it, so those keep a plain icon.
        foreach (var s in shots.Where(s => !s.OnlyInCloud && !small.ContainsKey(s.Id)))
        {
            if (_turn != turn) return;
            if (DeskImages.ReadFile(s.Path, 360) is { } image) small[s.Id] = image;
            // Still being written, most likely.
            else if (DateTime.UtcNow - s.Changed < TimeSpan.FromSeconds(10)) retry = true;
            // The first page as soon as it's there.
            if (++made == 4) { var some = new Dictionary<string, ImageSource>(small); Land(() => _small = some); }
        }
        Land(() => _small = small);
        if (retry) _ = Task.Delay(1500).ContinueWith(_ => RefreshNow(), TaskScheduler.Default);
    }

    private static async Task OnUi(Action read)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AppHost.Post(() => { read(); done.SetResult(); });
        await done.Task;
    }

    // ---- From clicks. UI thread.

    private void Tell(string problem)
    {
        Publish(() => Problem = problem);
        W.Later(4, () => Publish(() => { if (Problem == problem) Problem = null; }));
    }

    /// <summary>Copies the picture and the file, so it pastes into a chat and into a folder. `done` runs when it's on the clipboard.</summary>
    public async void Copy(Shot shot, Action done)
    {
        if (IsSample) { done(); return; }
        try
        {
            var image = await Task.Run(() => DeskImages.ReadFile(shot.Path, 0));
            if (!File.Exists(shot.Path)) { Tell("That screenshot is gone"); RefreshNow(); return; }
            var data = new DataObject();
            data.SetFileDropList([shot.Path]);
            if (image != null) data.SetImage(image);
            Clipboard.SetDataObject(data, true);
            done();
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.ExternalException or OutOfMemoryException or IOException) { Tell("Couldn't copy it. Try again."); }
    }

    public void Open(Shot shot)
    {
        if (IsSample) return;
        // Only ever a picture: opening by name would run a program.
        if (!Screenshots.IsPicture(shot.Path) || !File.Exists(shot.Path)) { Tell("That screenshot is gone"); RefreshNow(); return; }
        if (AppPaths.IsTemporary) return;
        try { using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(shot.Path) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { Tell("No app here opens it"); }
    }

    public void Reveal(Shot shot) { if (!IsSample && !OpenIn.Explorer(shot.Path) && !AppPaths.IsTemporary) { Tell("That screenshot is gone"); RefreshNow(); } }

    public async void Recycle(Shot shot)
    {
        if (IsSample || AppPaths.IsTemporary) return;
        bool? moved = null;
        // Looked at again at the last moment: another file may have taken the name since it was drawn.
        try { moved = await DeskNative.OnShellThread<bool?>(() => Screenshots.StillThere(shot) ? DeskNative.Recycle(shot.Path) : null); }
        catch (Exception e) { Log.Error("Screenshots", e); moved = false; }
        if (moved == true) Publish(() => Shots = [.. Shots.Where(s => s.Id != shot.Id)]);
        else Tell(moved == null ? "That file changed, so it was left alone" : "Couldn't move it to the Recycle Bin");
        RefreshNow();
    }

    // ---- Simple look

    public override Glance Glance(DateTime now) => State switch
    {
        ShotsState.Off => new("", "show screenshots", Art: new Art.Icon("picture")),
        ShotsState.Loading => new("", "one moment", Art: new Art.Icon("picture")),
        ShotsState.Missing => new("", "folder is missing", Art: new Art.Icon("folder")),
        ShotsState.Denied => new("", "can't open the folder", Art: new Art.Icon("lock")),
        _ when Shots.Count == 0 => new("", "no screenshots", Art: new Art.Icon("picture")),
        _ => new("", Screenshots.Age(Shots[0].Taken, now), Art: Small(Shots[0]) is { } i ? new Art.Picture(i) : new Art.Icon("picture")),
    };

    private void LoadSample()
    {
        State = ShotsState.Ready;
        var now = DateTime.UtcNow;
        double[] minutes = [4, 38, 130, 1500, 2900];
        Shots = [.. minutes.Select((m, i) => new Shot($@"C:\Sample\Screenshot {i + 1}.png", now.AddMinutes(-m), now.AddMinutes(-m), 1))];
        for (var i = 0; i < Shots.Count; i++) _small[Shots[i].Id] = Drawn(i);
    }

    /// <summary>A made-up window in grays.</summary>
    private static DrawingImage Drawn(int n)
    {
        static Brush Gray(int v) => new SolidColorBrush(Color.FromRgb((byte)v, (byte)v, (byte)(v + 4)));
        var d = new DrawingGroup();
        using (var dc = d.Open())
        {
            dc.DrawRectangle(Gray(58 + n * 16), null, new Rect(0, 0, 160, 120));
            dc.DrawRoundedRectangle(Gray(226 - n * 14), null, new Rect(16 + n * 3, 18, 128 - n * 6, 84), 5, 5);
            dc.DrawRectangle(Gray(190 - n * 12), null, new Rect(16 + n * 3, 26, 128 - n * 6, 1));
            for (var i = 0; i < 4 + n % 2; i++) dc.DrawRoundedRectangle(Gray(168 - n * 10), null, new Rect(28 + n * 3, 38 + i * 11, 34 + (i * 37 + n * 23) % 62, 4), 2, 2);
        }
        d.Freeze();
        var image = new DrawingImage(d);
        image.Freeze();
        return image;
    }
}

internal sealed class ScreenshotsView(ScreenshotsStore store) : FeatureView<ScreenshotsStore>(store)
{
    private const int PerPage = 4;
    private int _page;
    private string? _selected, _copied, _newest;

    protected override TimeSpan? Tick => TimeSpan.FromSeconds(30);

    protected override UIElement Build()
    {
        var shots = Store.Shots;
        // A new one is what the person is after, so go back to the front.
        if (shots.FirstOrDefault()?.Id is var newest && newest != _newest) (_newest, _page, _selected) = (newest, 0, null);
        _page = Paging.Fix(_page, shots.Count, PerPage);
        var header = W.Header("screenshots", Store.State == ShotsState.Ready ? DeskPieces.Pager(_page, Paging.Pages(shots.Count, PerPage), p => { _page = p; Rebuild(); }) : null);
        UIElement body = Store.State switch
        {
            ShotsState.Off => W.Hint("Keeps your latest screenshots here to drag, copy or open.", "Show my screenshots", Store.Begin),
            ShotsState.Loading => W.Hint("Looking for your screenshots…"),
            ShotsState.Denied => W.Hint("Windows isn't letting this app open the folder your screenshots go to.", "Check again", Store.Begin),
            ShotsState.Missing => W.Hint("That folder can't be opened. It may have been moved or be on a drive that isn't connected.", "Check again", Store.Begin),
            _ when shots.Count == 0 => W.Hint(Store.Chosen.Length > 0 ? "No pictures in the folder you chose yet. New ones show up here." : "No screenshots yet. Press Win + Print Screen, or Win + Shift + S, and it shows up here."),
            _ => Tray(Paging.Slice(shots, _page, PerPage)),
        };
        return W.Frame(header, body);
    }

    private UIElement Tray(List<Shot> shown)
    {
        var current = shown.Find(s => s.Id == _selected) ?? shown[0];
        var tiles = new Grid { Height = 70 };
        for (var i = 0; i < PerPage; i++)
        {
            if (i > 0) tiles.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            tiles.ColumnDefinitions.Add(new ColumnDefinition());
            if (i >= shown.Count) continue;
            var tile = Tile(shown[i], shown[i].Id == current.Id);
            Grid.SetColumn(tile, i * 2);
            tiles.Children.Add(tile);
        }
        var age = Screenshots.Age(current.Taken, DateTime.UtcNow);
        var words = Store.Problem is { } problem ? Ui.Text(problem, 10.5, Ui.Alert) : W.Strong(_copied == current.Id ? "Copied" : char.ToUpperInvariant(age[0]) + age[1..]);
        words.VerticalAlignment = VerticalAlignment.Center;
        // One button for each picture, so a question about one is never answered for another.
        var bin = Confirm("bin." + current.Id, "Delete", () => Store.Recycle(current), "Move to Recycle Bin?");
        var footer = W.Split(words, W.Line(3, W.IconButton("open", "Open", () => Store.Open(current)), W.IconButton("folder", "Show in File Explorer", () => Store.Reveal(current))), bin);
        footer.Height = 20;
        return W.Stack(12, tiles, footer);
    }

    private Border Tile(Shot shot, bool on)
    {
        var image = Store.Small(shot);
        var tile = DeskImages.Tile(image, 8, shot.OnlyInCloud ? "cloud" : "picture", 16);
        tile.BorderBrush = Ui.White(on ? 0.9 : 0.14);
        tile.BorderThickness = new Thickness(on ? 1.5 : 0.5);
        tile.Opacity = on ? 1 : 0.75;
        tile.Cursor = Cursors.Hand;
        tile.ToolTip = shot.OnlyInCloud ? "Only online. Click to download and copy it." : "Click to copy, drag to use the file";
        AutomationProperties.SetName(tile, "Screenshot, " + Screenshots.Age(shot.Taken, DateTime.UtcNow));
        FileDrag.Attach(tile, () => shot.Path, () => Click(shot), !Store.IsSample);
        return tile;
    }

    private void Click(Shot shot)
    {
        _selected = shot.Id;
        Rebuild();
        Store.Copy(shot, () =>
        {
            _copied = shot.Id;
            Queue();
            W.Later(1.5, () => { if (_copied == shot.Id) { _copied = null; Queue(); } });
        });
    }

    public static UIElement Options(ScreenshotsStore store)
    {
        var folder = store.Chosen.Length > 0 ? store.Chosen : ScreenshotsStore.Folders("")[0].Path;
        return O.Stack(
            O.Toggle("Show my screenshots", store.State != ShotsState.Off, on => { if (on) store.Begin(); else store.Stop(); }),
            O.Setting("Folder", folder, O.Button("Change", () => Pick(store))),
            store.Chosen.Length > 0 ? O.Link("Use the folder Windows saves screenshots to", () => store.Choose("")) : null,
            O.Note(store.Chosen.Length > 0 ? "Every picture in this folder is shown." : "This is where Win + Print Screen and Snipping Tool save. If you changed that in Snipping Tool, choose the same folder here."),
            O.Note("Your screenshots stay on this PC."));
    }

    private static void Pick(ScreenshotsStore store)
    {
        if (AppPaths.IsTemporary) return;
        var d = new Microsoft.Win32.OpenFolderDialog { Title = "Choose where your screenshots are saved" };
        if (d.ShowDialog() == true && Directory.Exists(d.FolderName)) store.Choose(d.FolderName);
    }
}

/// <summary>Makes an element a handle for a file: a click does one thing, a drag carries the file out. The file is only ever copied.</summary>
internal static class FileDrag
{
    public static void Attach(FrameworkElement handle, Func<string> path, Action clicked, bool real)
    {
        Point? down = null;
        handle.MouseLeftButtonDown += (_, e) => { e.Handled = true; down = e.GetPosition(handle); handle.CaptureMouse(); };
        handle.MouseMove += (_, e) =>
        {
            if (down is not { } from || e.LeftButton != MouseButtonState.Pressed) return;
            var to = e.GetPosition(handle);
            if (Math.Abs(to.X - from.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(to.Y - from.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            down = null;
            handle.ReleaseMouseCapture();
            if (!real || !File.Exists(path())) return;
            var data = new DataObject();
            data.SetFileDropList(new StringCollection { path() });
            // Copy only, so dropping it in a folder never takes it from where it is.
            try { DragDrop.DoDragDrop(handle, data, DragDropEffects.Copy); }
            catch (System.Runtime.InteropServices.COMException) { }
        };
        handle.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            var pressed = down != null;
            down = null;
            handle.ReleaseMouseCapture();
            if (pressed) clicked();
        };
        handle.LostMouseCapture += (_, _) => down = null;
    }
}
