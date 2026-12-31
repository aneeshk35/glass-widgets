using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace GlassWidgets.Windows;

/// <summary>Puts widgets on the desktop, lines them up and remembers where they are. UI thread only.</summary>
internal sealed class WidgetManager : IDisposable
{
    public static WidgetManager? Current { get; private set; }

    private readonly Dictionary<string, GlassWindow> _windows = [];
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromSeconds(2) };
    /// <summary>Windows says nothing when Win+D is pressed with the desktop already in front, so this looks. A few window lookups each time.</summary>
    private readonly DispatcherTimer _desktop = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Native.WinEventProc _onForeground;
    private readonly IntPtr _hook;
    private const string Marker = "Glass Widgets: bottom of the desktop";
    /// <summary>Never seen, always at the bottom of the stack: shows whether the desktop was raised over the windows.</summary>
    private readonly System.Windows.Interop.HwndSource _marker;
    private bool _previewing, _locked;
    public AppSettings Settings { get; }

    /// <summary>Which widgets are on, their look or their layout changed.</summary>
    public event Action? Changed;

    public WidgetManager(AppSettings settings)
    {
        Settings = settings;
        Current = this;
        SimpleFont.Current = settings.SimpleFont;
        AppHost.IsOn = kind => _windows.ContainsKey(kind) || (_previewing && settings.Enabled.Contains(kind));
        _marker = new(new System.Windows.Interop.HwndSourceParameters(Marker, 0, 0) { WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE });     // WS_POPUP, not visible
        Native.SetWindowPos(_marker.Handle, Native.HWND_BOTTOM, 0, 0, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_NOACTIVATE);
        _watch.Tick += (_, _) => UpdateVisibility();
        _watch.Start();
        _desktop.Tick += (_, _) => FollowDesktop();
        _desktop.Start();
        _onForeground = (_, _, _, _, _, _, _) =>
        {
            FollowDesktop();
            W.Later(0.1, FollowDesktop);        // the desktop is raised a moment after it comes to the front
            UpdateVisibility();
        };
        _hook = Native.SetWinEventHook(3, 3, IntPtr.Zero, _onForeground, 0, 0, 0);      // EVENT_SYSTEM_FOREGROUND, out of context
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnScreens;
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSession;
    }

    public void Dispose()
    {
        _watch.Stop();
        _desktop.Stop();
        Native.UnhookWinEvent(_hook);
        _marker.Dispose();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnScreens;
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSession;
        foreach (var w in _windows.Values.ToList()) w.Close();
        _windows.Clear();
    }

    private void FollowDesktop()
    {
        if (_marker.IsDisposed) return;
        var raised = Native.DesktopIsRaised(Marker);
        foreach (var w in _windows.Values) w.OverDesktop = raised;
    }

    private void OnSession(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        if (e.Reason is Microsoft.Win32.SessionSwitchReason.SessionLock) _locked = true;
        else if (e.Reason is Microsoft.Win32.SessionSwitchReason.SessionUnlock) _locked = false;
        AppHost.Post(UpdateVisibility);
    }

    // ---- On and off

    public bool IsOn(string kind) => _windows.ContainsKey(kind);

    public void ShowEnabled()
    {
        var fresh = !Settings.Enabled.Any(k => Settings.Positions.ContainsKey(PlaceKey(k)));
        // Those with a place first, so the ones that have to look for one see what's taken.
        foreach (var kind in WidgetCatalog.All.Select(s => s.Id).Where(Settings.Enabled.Contains).OrderBy(k => Saved(k) == null ? 1 : 0).ToList())
        {
            // A widget that can't start mustn't keep the app from starting.
            try { Show(kind, trusted: true); } catch (Exception e) { Log.Error("Show " + kind, e); }
        }
        if (fresh) Arrange(Arrangement.Right, animated: false, undoable: false);
        AppHost.Notify(AppHost.AnyVisible);
        Changed?.Invoke();
    }

    public void SetOn(string kind, bool on)
    {
        if (FeatureRegistry.Find(kind) == null) return;
        Settings.Enabled.Remove(kind);
        if (on) Settings.Enabled.Add(kind);
        ArrangeNote = null;
        if (on) { _undo = null; Show(kind); } else Hide(kind);
        Settings.Save();        // after Show, which picks a new widget's place
        AppHost.Notify(AppHost.AnyVisible);
        UpdateVisibility();
        Changed?.Invoke();
    }

    private string PlaceKey(string kind) => Settings.IsSimple(kind) ? "simple." + kind : kind;

    /// <summary>Where a widget was put, if that's on a monitor that's here now.</summary>
    private Box? Saved(string kind) =>
        Settings.Positions.TryGetValue(PlaceKey(kind), out var p) && new Box(p[0], p[1], Settings.IsSimple(kind) ? DesktopGrid.Unit : Width(kind), DesktopGrid.Unit) is var f && OnScreen(f) ? f : null;

    /// <summary>`trusted` is for widgets that were all there together, so an overlap is one the person made.</summary>
    private void Show(string kind, Point? near = null, bool trusted = false)
    {
        if (_windows.ContainsKey(kind) || FeatureRegistry.Find(kind) is not { } feature) return;
        var w = new GlassWindow(feature, Settings.IsSimple(kind), Settings.Tint);
        var saved = Saved(kind);
        // One that was off may have lost its place to another.
        var lost = !trusted && saved is { } old && _windows.Values.Any(o => o.Frame.Meets(old));
        if (saved is { } p && !lost) w.MoveTo(p.X, p.Y);
        else
        {
            var home = near is { } n ? new Box(n.X, n.Y, w.Frame.Width, w.Frame.Height) : (Box?)null;
            var spot = FreeSpot(w, home);
            w.MoveTo(spot.X, spot.Y);
        }
        _windows[kind] = w;
        feature.Shared.Start();
        w.Show();
        FollowDesktop();
        if (near == null && (lost || !Settings.Positions.ContainsKey(PlaceKey(kind)))) Remember(w);
    }

    private void Hide(string kind)
    {
        ClosePeek();
        if (_windows.Remove(kind, out var w)) w.Close();
    }

    /// <summary>True while the app window shows live previews, so their data keeps coming even with no widget in view.</summary>
    public bool Previewing { get => _previewing; set { if (_previewing != value) { _previewing = value; UpdateVisibility(); AppHost.Notify(AppHost.AnyVisible); } } }

    // ---- Look

    /// <summary>Not a change the pages need to hear about: they'd replace the slider being used.</summary>
    public void SetTint(double tint)
    {
        if (tint == Settings.Tint) return;
        Settings.Tint = tint;
        Settings.Save();
        foreach (var w in _windows.Values) w.SetTint(tint);
    }

    public void SetSimpleLook(bool simple)
    {
        Settings.SimpleLook = simple;
        Settings.LookOverrides.Clear();     // changing the look for everything means everything
        Settings.Save();
        Redraw();
    }

    public void SetSimple(string kind, bool simple) { Settings.SetSimple(kind, simple); Redraw(); }

    public void SetSimpleFont(string font)
    {
        Settings.SimpleFont = SimpleFont.Current = font;
        Settings.Save();
        foreach (var w in _windows.Values.Where(w => w.Simple)) (w.Glance as GlanceView)?.Rebuild();
        Changed?.Invoke();
    }

    /// <summary>Redraws the widgets whose look changed. Each look keeps its own layout, so going back restores the old one.</summary>
    private void Redraw()
    {
        ClosePeek();
        _undo = null;
        var changed = _windows.Where(p => p.Value.Simple != Settings.IsSimple(p.Key)).Select(p => (p.Key, At: new Point(p.Value.Frame.X, p.Value.Frame.Y))).ToList();
        foreach (var (kind, _) in changed) Hide(kind);
        var unplaced = new List<string>();
        foreach (var (kind, at) in changed.OrderBy(c => Settings.Positions.ContainsKey(PlaceKey(c.Key)) ? 0 : 1))
        {
            // A place saved in this look may be taken by now, by a widget that's in the other one.
            if (Settings.Positions.TryGetValue(PlaceKey(kind), out var p) && _windows.Values.Any(w => w.Frame.Meets(new Box(p[0], p[1], Settings.IsSimple(kind) ? DesktopGrid.Unit : Width(kind), DesktopGrid.Unit)))) Settings.Positions.Remove(PlaceKey(kind));
            if (!Settings.Positions.ContainsKey(PlaceKey(kind))) unplaced.Add(kind);
            Show(kind, at);
        }
        if (unplaced.Count > 0) Arrange(Arrangement.Nearest, unplaced, animated: false, undoable: false);
        UpdateVisibility();
        Changed?.Invoke();
    }

    private static double Width(string kind) => WidgetCatalog.Find(kind)!.Columns * DesktopGrid.Step - DesktopGrid.Gap;

    // ---- Layout

    private Dictionary<string, Point>? _undo;
    public bool CanUndo => _undo != null;
    /// <summary>What the last Clean Up couldn't do, in plain words, or null.</summary>
    public string? ArrangeNote { get; private set; }

    /// <summary>Every monitor without its taskbar, in WPF's units; the main one first.</summary>
    private static List<Box> Screens()
    {
        // WPF runs system-DPI aware, so one scale fits every monitor.
        var scale = SystemParameters.VirtualScreenWidth > 0 ? Forms.SystemInformation.VirtualScreen.Width / SystemParameters.VirtualScreenWidth : 1;
        return [.. Forms.Screen.AllScreens.OrderBy(s => s.Primary ? 0 : 1).Select(s => new Box(s.WorkingArea.X / scale, s.WorkingArea.Y / scale, s.WorkingArea.Width / scale, s.WorkingArea.Height / scale))];
    }

    /// <summary>Enough of the widget lies on a real monitor to see and drag it.</summary>
    private static bool OnScreen(Box f) => double.IsFinite(f.X) && double.IsFinite(f.Y) && Screens().Any(s => s.Overlap(f) >= 40 * 40 && f.Y < s.Bottom - 20);

    private static int ScreenOf(Box f, List<Box> screens)
    {
        var best = Enumerable.Range(0, screens.Count).MaxBy(i => screens[i].Overlap(f));
        return screens[best].Overlap(f) > 0 ? best : 0;
    }

    private Box FreeSpot(GlassWindow w, Box? near)
    {
        var others = _windows.Values.Where(o => o != w).Select(o => o.Frame).ToList();
        var span = w.Simple ? 1 : w.Feature.Spec.Columns;
        var screens = Screens();
        foreach (var s in near is { } n ? screens.OrderByDescending(s => s.Overlap(n)).ToList() : screens)
        {
            var grid = new DesktopGrid(s);
            var taken = grid.TakenBy(others);
            if ((near is { } at ? grid.Nearest(at, span, taken) : grid.FirstFree(span, taken)) is { } cell) return grid.Frame(cell, span);
        }
        return DesktopGrid.Staggered(screens[0], w.Frame.Width, w.Frame.Height, others);
    }

    /// <summary>Lines widgets up on the grid. Works while positions are locked too, since it's asked for. `gather` brings them all to the main screen.</summary>
    public void Arrange(Arrangement how, IReadOnlyCollection<string>? only = null, bool animated = true, bool undoable = true, bool gather = false)
    {
        ClosePeek();
        var screens = Screens();
        var grids = screens.Select(s => new DesktopGrid(s)).ToList();
        var moving = WidgetCatalog.All.Select(s => s.Id).Where(k => _windows.ContainsKey(k) && (only?.Contains(k) ?? true)).ToList();
        var staying = _windows.Where(p => !moving.Contains(p.Key)).Select(p => p.Value.Frame).ToList();
        int Span(string k) => _windows[k].Simple ? 1 : _windows[k].Feature.Spec.Columns;
        var targets = new Dictionary<string, (int Screen, Box Frame)>();
        foreach (var (grid, i) in grids.Select((g, i) => (g, i)))
        {
            var mine = moving.Where(k => (gather ? 0 : ScreenOf(_windows[k].Frame, screens)) == i).Select(k => new DesktopGrid.Item(k, Span(k), _windows[k].Frame)).ToList();
            foreach (var (k, cell) in grid.Place(mine, how, grid.TakenBy(staying))) targets[k] = (i, grid.Frame(cell, Span(k)));
        }
        // More widgets than fit there: use the other screens.
        foreach (var k in moving.Where(k => !targets.ContainsKey(k)).ToList())
            for (var i = 0; i < grids.Count && !targets.ContainsKey(k); i++)
                if (grids[i].FirstFree(Span(k), grids[i].TakenBy(staying.Concat(targets.Values.Where(t => t.Screen == i).Select(t => t.Frame)))) is { } cell) targets[k] = (i, grids[i].Frame(cell, Span(k)));
        var homeless = moving.Count - targets.Count;
        ArrangeNote = homeless == 0 ? null : $"Your screen is full, so {(homeless == 1 ? "1 widget" : $"{homeless} widgets")} stayed put. Turn a few off, or try the simple look: it's smaller.";
        var before = targets.Keys.ToDictionary(k => k, k => new Point(_windows[k].Frame.X, _windows[k].Frame.Y));
        if (undoable) _undo = targets.Any(t => t.Value.Frame.X != before[t.Key].X || t.Value.Frame.Y != before[t.Key].Y) ? before : null;
        Glide(targets.Select(t => (_windows[t.Key], new Point(t.Value.Frame.X, t.Value.Frame.Y))).ToList(), animated ? 0.45 : 0);
        Changed?.Invoke();
    }

    public void Undo()
    {
        if (_undo is not { } back) return;
        _undo = null;
        ArrangeNote = null;
        Glide(back.Where(b => _windows.ContainsKey(b.Key)).Select(b => (_windows[b.Key], b.Value)).ToList(), 0.45);
        Changed?.Invoke();
    }

    public void ResetLayout() { Settings.Positions.Clear(); Arrange(Arrangement.Right, gather: true); }

    /// <summary>The end of a drag: the nearest free grid spot, or just an even position with snapping off.</summary>
    public void Settle(GlassWindow w)
    {
        _undo = null;
        ClosePeek();
        var here = w.Frame;
        var span = w.Simple ? 1 : w.Feature.Spec.Columns;
        if (Settings.SnapToGrid)
        {
            var screens = Screens();
            var grid = new DesktopGrid(screens[ScreenOf(here, screens)]);
            if (grid.Nearest(here, span, grid.TakenBy(_windows.Values.Where(o => o != w).Select(o => o.Frame))) is { } cell)
            {
                var f = grid.Frame(cell, span);
                // On a packed screen the only free spot can be far off; then leave it where it was dropped.
                if (Math.Sqrt(Math.Pow(f.X - here.X, 2) + Math.Pow(f.Y - here.Y, 2)) < DesktopGrid.Step * 1.5) { Glide([(w, new Point(f.X, f.Y))], 0.2); Changed?.Invoke(); return; }
            }
        }
        w.MoveTo(Math.Round(here.X / 8) * 8, Math.Round(here.Y / 8) * 8);
        Remember(w);
        Settings.Save();
        Changed?.Invoke();
    }

    private void Glide(List<(GlassWindow Window, Point To)> moves, double seconds)
    {
        foreach (var (w, to) in moves)
        {
            var (left, top) = (to.X - GlassPanel.Edge, to.Y - GlassPanel.Edge);
            var (oldLeft, oldTop) = (w.Left, w.Top);
            // The real position first, so quitting mid-glide keeps the new layout; the animation only runs over it.
            w.BeginAnimation(Window.LeftProperty, null);
            w.BeginAnimation(Window.TopProperty, null);
            (w.Left, w.Top) = (left, top);
            Remember(w);
            if (seconds <= 0 || !Ui.Motion || !w.IsVisible) continue;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var time = TimeSpan.FromSeconds(seconds);
            var x = new DoubleAnimation(oldLeft, left, time) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
            var y = new DoubleAnimation(oldTop, top, time) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
            w.BeginAnimation(Window.LeftProperty, x);
            w.BeginAnimation(Window.TopProperty, y);
        }
        Settings.Save();
    }

    /// <summary>Saved only when the person (or Clean Up) puts a widget somewhere, never when a monitor that went away moved it.</summary>
    private void Remember(GlassWindow w) => Settings.Positions[PlaceKey(w.Feature.Kind)] = [w.Frame.X, w.Frame.Y];

    private void OnScreens(object? sender, EventArgs e) => AppHost.Post(() => W.Later(1, () =>
    {
        // Each goes to its saved place, or a free spot until its monitor is back.
        _undo = null;
        ClosePeek();
        foreach (var (kind, w) in _windows.OrderBy(p => Saved(p.Key) == null ? 1 : 0).ToList())
        {
            if (Saved(kind) is { } p) w.MoveTo(p.X, p.Y);
            else if (!OnScreen(w.Frame) || _windows.Values.Any(o => o != w && o.Frame.Meets(w.Frame))) { var s = FreeSpot(w, null); w.MoveTo(s.X, s.Y); }
        }
    }));

    // ---- Covered or not

    /// <summary>Data sources pause while every widget is covered, so hidden widgets cost almost nothing.</summary>
    private void UpdateVisibility()
    {
        var visible = !_locked && (_previewing || _peek != null || _windows.Values.Any(Uncovered));
        if (visible != AppHost.AnyVisible) AppHost.Notify(visible);
    }

    private static bool Uncovered(GlassWindow w)
    {
        if (w.Handle == IntPtr.Zero || PresentationSource.FromVisual(w) is not { CompositionTarget: { } target }) return false;
        var f = w.Frame;
        foreach (var (dx, dy) in new[] { (0.5, 0.5), (0.15, 0.15), (0.85, 0.15), (0.15, 0.85), (0.85, 0.85) })
        {
            var p = target.TransformToDevice.Transform(new Point(f.X + f.Width * dx, f.Y + f.Height * dy));
            if (Native.GetAncestor(Native.WindowFromPoint(new Native.POINT { X = (int)p.X, Y = (int)p.Y }), 2) == w.Handle) return true;
        }
        return false;
    }

    // ---- Peek: the detailed version of a simple widget, until the person clicks elsewhere

    private Window? _peek;
    private GlassWindow? _peekOf;
    private DateTime _peekClosed;

    public void TogglePeek(GlassWindow anchor)
    {
        // The click that closes a peek also lands on the widget under it.
        var same = _peekOf == anchor && (_peek != null || (DateTime.UtcNow - _peekClosed).TotalSeconds < 0.4);
        ClosePeek();
        if (same) { _peekOf = null; return; }
        var spec = anchor.Feature.Spec;
        var glass = new GlassPanel(spec.Columns * DesktopGrid.Step - DesktopGrid.Gap, DesktopGrid.Unit, false, Math.Max(Settings.Tint, 0.75));
        glass.Holder.Child = anchor.Feature.Detailed(false);
        var w = new Window
        {
            Title = spec.Title, Content = glass, Width = glass.Width, Height = glass.Height, WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = System.Windows.Media.Brushes.Transparent,
            ShowInTaskbar = false, Topmost = true, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.Manual,
        };
        var a = anchor.Frame;
        var screens = Screens();
        var area = screens[ScreenOf(a, screens)];
        // Beside the widget, on whichever side has room.
        var x = a.Right;
        if (x + w.Width > area.Right) x = a.X - w.Width;
        w.Left = Math.Clamp(x, area.X, Math.Max(area.X, area.Right - w.Width));
        w.Top = Math.Clamp(a.Y - GlassPanel.Edge, area.Y, Math.Max(area.Y, area.Bottom - w.Height));
        w.Deactivated += (_, _) => { if (_peek == w) ClosePeek(); };
        w.Closing += (_, _) => { if (_peek == w) _peek = null; };        // Alt+F4
        w.PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) ClosePeek(); };
        (_peek, _peekOf) = (w, anchor);
        w.Show();
        w.Activate();
        UpdateVisibility();
    }

    /// <summary>A click on a widget doesn't take the keyboard from the peek, so widgets say so themselves; the one it belongs to does its own closing.</summary>
    public void ClosePeek(GlassWindow? unlessOf = null)
    {
        if (_peek is not { } w || (unlessOf != null && unlessOf == _peekOf)) return;
        _peek = null;
        _peekClosed = DateTime.UtcNow;
        w.Close();
    }

    // ---- The right-click menu

    public void FillMenu(GlassWindow w)
    {
        var kind = w.Feature.Kind;
        var items = w.ContextMenu!.Items;
        items.Clear();
        void Add(string title, Action onClick) { var i = new MenuItem { Header = title }; i.Click += (_, _) => onClick(); items.Add(i); }
        if (w.Feature.Options != null) { Add($"{w.Feature.Spec.Title} options…", () => OptionsWindow.Show(w.Feature)); items.Add(new Separator()); }
        Add(w.Simple ? "Show details" : "Make this one simple", () => SetSimple(kind, !w.Simple));
        Add(Settings.SimpleLook ? "Detailed look for all" : "Simple look for all", () => SetSimpleLook(!Settings.SimpleLook));
        items.Add(new Separator());
        Add("Clean Up", () => Arrange(Arrangement.Nearest));
        Add("Center them all", () => Arrange(Arrangement.Centered));
        Add("Line up on the left", () => Arrange(Arrangement.Left));
        Add("Line up on the right", () => Arrange(Arrangement.Right));
        if (CanUndo) Add("Undo Clean Up", Undo);
        Add(Settings.Locked ? "Unlock positions" : "Lock positions", () => { Settings.Locked = !Settings.Locked; Settings.Save(); Changed?.Invoke(); });
        items.Add(new Separator());
        Add($"Remove {w.Feature.Spec.Title}", () => SetOn(kind, false));
        Add("Open Glass Widgets…", () => App.ShowMain());
    }
}
