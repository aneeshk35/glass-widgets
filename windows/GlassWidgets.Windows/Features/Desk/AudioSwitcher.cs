using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using GlassWidgets.Features.Desk;

namespace GlassWidgets.Windows.Features.Desk;

/// <summary>Which speaker and microphone Windows uses, and how loud. Windows calls back on every change.</summary>
internal sealed class AudioSwitcherStore : WidgetStore
{
    public AudioSide Speaker { get; private set; } = AudioSide.None;
    public AudioSide Mic { get; private set; } = AudioSide.None;
    public bool Loaded { get; private set; }
    /// <summary>Windows' sound service didn't answer.</summary>
    public bool Failed { get; private set; }
    public string? Problem { get; private set; }

    private readonly Lock _gate = new();
    private CoreAudio? _audio;      // under the lock
    private bool _wanted;           // under the lock

    /// <summary>What the person is setting now: device and level. The newest one waits; older ones are skipped.</summary>
    private readonly (string Id, double Volume, bool Unmute)?[] _waiting = new (string, double, bool)?[2];
    private bool _sending;
    /// <summary>When a level was last changed here. Until it settles, the slider shows what the person chose.</summary>
    private readonly DateTime[] _touched = new DateTime[2];

    public AudioSwitcherStore(bool sample) : base(sample, "audioSwitcher")
    {
        if (!sample) return;
        Speaker = new([new("1", "AirPods Pro", "AirPods Pro", "headphones"), new("2", "PC speakers", "PC speakers", "speaker"), new("3", "Studio Display", "Studio Display", "screen")], "1", 0.62, false);
        Mic = new([new("4", "Shure MV7", "Shure MV7", "mic"), new("5", "PC microphone", "PC microphone", "mic"), new("6", "AirPods Pro", "AirPods Pro", "headphones")], "4", 0.78, false);
        Loaded = true;
    }

    public AudioSide this[bool output] => output ? Speaker : Mic;

    /// <summary>Changes arrive by themselves; this is only in case one is missed.</summary>
    public override TimeSpan Interval => TimeSpan.FromSeconds(60);

    protected override void ActiveChanged(bool active)
    {
        CoreAudio? old = null;
        lock (_gate) { _wanted = active; if (!active) (old, _audio) = (_audio, null); }
        if (old != null) _ = Task.Run(() => Close(old));
        // Nobody listened while it was covered, and this look is also what starts listening again.
        if (active) RefreshNow();
    }

    /// <summary>One job at a time, so a connection is never closed under someone's feet.</summary>
    private readonly Lock _work = new();

    private void Close(CoreAudio a) { lock (_work) { try { a.Dispose(); } catch (Exception e) { Log.Error("AudioSwitcher", e); } } }

    /// <summary>Runs work with the sound system, on a background thread. While the widget is in view one connection is kept, to hear of changes.</summary>
    private T With<T>(Func<CoreAudio, T> work)
    {
        lock (_work)
        {
            CoreAudio? audio;
            lock (_gate) audio = _audio;
            if (audio != null) return work(audio);
            var fresh = new CoreAudio(Heard);
            var kept = false;
            try
            {
                var result = work(fresh);
                lock (_gate) if (_wanted) (_audio, kept) = (fresh, true);
                return result;
            }
            finally { if (!kept) Close(fresh); }
        }
    }

    private int _heardAgain;

    /// <summary>On one of Windows' threads. Turning a knob says so dozens of times a second, so look at most every 60 ms.</summary>
    private void Heard()
    {
        if (Interlocked.Exchange(ref _heardAgain, 1) == 1) return;
        _ = Task.Delay(60).ContinueWith(_ => { Interlocked.Exchange(ref _heardAgain, 0); RefreshNow(); }, TaskScheduler.Default);
    }

    public override Task Refresh()
    {
        if (AppPaths.IsTemporary) return Task.CompletedTask;
        try
        {
            var (speaker, mic) = With(a => (a.Read(true), a.Read(false)));
            Publish(() => { (Speaker, Mic, Loaded, Failed) = (Held(speaker, 0), Held(mic, 1), true, false); });
        }
        catch (Exception e)
        {
            // The sound service restarts now and then (a driver update); start over with a new connection.
            Log.Error("AudioSwitcher", e);
            CoreAudio? old;
            lock (_gate) (old, _audio) = (_audio, null);
            if (old != null) Close(old);
            Publish(() => (Loaded, Failed) = (true, true));
        }
        return Task.CompletedTask;
    }

    /// <summary>Keeps the person's own level while they're still moving it: Windows reports each step a little late.</summary>
    private AudioSide Held(AudioSide fresh, int side)
    {
        var shown = this[side == 0];
        return DateTime.UtcNow - _touched[side] < TimeSpan.FromSeconds(0.5) && fresh.Current == shown.Current && fresh.Volume != null ? fresh with { Volume = shown.Volume, Muted = shown.Muted } : fresh;
    }

    // ---- From clicks. UI thread.

    public void Use(AudioDevice device, bool output)
    {
        if (IsSample || AppPaths.IsTemporary || this[output].Current == device.Id) return;
        _ = Task.Run(() =>
        {
            var ok = false;
            try { ok = With(a => a.Use(device.Id, output)); }
            catch (Exception e) { Log.Error("AudioSwitcher", e); }
            if (!ok) Publish(() => Tell($"Couldn't switch to {device.Name}"));
            RefreshNow();
        });
    }

    public void ToggleMute(bool output)
    {
        var side = this[output];
        if (side is not { Current: { } id, Muted: { } muted } || IsSample) return;
        _touched[output ? 0 : 1] = DateTime.UtcNow;
        Put(output, side with { Muted = !muted });
        _ = Task.Run(() =>
        {
            var ok = false;
            try { ok = With(a => a.Set(id, null, !muted)); }
            catch (Exception e) { Log.Error("AudioSwitcher", e); }
            if (!ok) Publish(() => { _touched[output ? 0 : 1] = default; Tell(muted ? "Couldn't turn the sound back on" : "Couldn't mute it"); });
            RefreshNow();
        });
    }

    public void SetVolume(double volume, bool output)
    {
        var side = this[output];
        if (side.Current is not { } id || IsSample) return;
        volume = Math.Clamp(volume, 0, 1);
        // Turning it up means wanting to hear it.
        var unmute = side.Muted == true && volume > 0;
        var i = output ? 0 : 1;
        _touched[i] = DateTime.UtcNow;
        Put(output, side with { Volume = volume, Muted = unmute ? false : side.Muted });
        _waiting[i] = (id, volume, unmute || (_waiting[i]?.Unmute == true && volume > 0));
        if (!_sending) Send();
    }

    private void Put(bool output, AudioSide side) => Publish(() => { if (output) Speaker = side; else Mic = side; });

    /// <summary>Sends the newest level of each side, one after the other, until none is waiting.</summary>
    private async void Send()
    {
        _sending = true;
        try
        {
            while (_waiting[0] != null || _waiting[1] != null)
            {
                var i = _waiting[0] != null ? 0 : 1;
                var (id, volume, unmute) = _waiting[i]!.Value;
                _waiting[i] = null;
                var ok = await Task.Run(() => { try { return With(a => a.Set(id, volume, unmute ? false : null)); } catch (Exception e) { Log.Error("AudioSwitcher", e); return false; } });
                if (!ok) { _touched[i] = default; Tell("Couldn't change the volume"); RefreshNow(); }
            }
        }
        finally { _sending = false; }
        // What Windows made of it: some devices only have a few steps.
        W.Later(0.55, RefreshNow);
    }

    private void Tell(string problem)
    {
        Publish(() => Problem = problem);
        W.Later(4, () => Publish(() => { if (Problem == problem) Problem = null; }));
    }

    // ---- Simple look

    public override Glance Glance(DateTime now)
    {
        if (!Loaded) return new("", "one moment", Art: new Art.Icon("speaker"));
        if (Failed) return new("", "sound isn't answering", Art: new Art.Icon("warning"));
        if (Speaker.Device is not { } d) return new("", "no speaker", Art: new Art.Icon("speaker"));
        var side = Speaker;
        return new("", d.Name, Art: new Art.Drawing(() => Dial(side, d.Icon)));
    }

    private static Grid Dial(AudioSide side, string icon)
    {
        var muted = side.Muted == true;
        var g = new Grid();
        if (side.Volume is { } v) g.Children.Add(W.Ring(muted ? 0 : v, 84, 3));
        g.Children.Add(muted ? DeskPieces.Off(icon, 28, Ui.Secondary) : Icons.Make(icon, side.Volume == null ? 42 : 28));
        return g;
    }
}

internal sealed class AudioSwitcherView(AudioSwitcherStore store) : FeatureView<AudioSwitcherStore>(store)
{
    private readonly int[] _page = new int[2];

    protected override UIElement Build()
    {
        if (Store.Failed) return W.Frame(W.Header("audioSwitcher"), W.Hint("Windows' sound service isn't answering.", "Try again", Store.RefreshNow));
        var all = new Grid();
        all.Children.Add(W.Columns(16, Column(true), Column(false)));
        if (Store.Problem is { } problem)
            all.Children.Add(new Border
            {
                Child = Ui.Text(problem, 10.5, Ui.Alert), Background = new SolidColorBrush(Color.FromArgb(200, 0, 0, 0)), CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 2, 10, 3),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            });
        return all;
    }

    private DockPanel Column(bool output)
    {
        var side = Store[output];
        var hasLevel = side.Volume != null || side.Muted != null;
        var per = hasLevel ? 4 : 5;
        var i = output ? 0 : 1;
        var page = _page[i] = Paging.Fix(_page[i], side.Devices.Count, per);
        var header = W.HeaderNamed(output ? "Speaker" : "Mic", output ? "speaker" : "mic", DeskPieces.Pager(page, Paging.Pages(side.Devices.Count, per), p => { _page[i] = p; Rebuild(); }));
        var rows = Paging.Slice(side.Ordered(per), page, per).Select(d => Row(d, d.Id == side.Current, output)).ToList<UIElement?>();
        if (rows.Count == 0)
        {
            var hint = W.Wrapped(!Store.Loaded ? "One moment…" : output ? "No speakers connected" : "No microphone connected", 12, Ui.Secondary, 2);
            hint.Margin = new Thickness(0, 4, 0, 0);
            rows.Add(hint);
        }
        var column = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(header, Dock.Top);
        column.Children.Add(header);
        if (hasLevel) { var level = Level(side, output); DockPanel.SetDock(level, Dock.Bottom); column.Children.Add(level); }
        var list = W.Stack(1, [.. rows]);
        list.Margin = new Thickness(0, 7, 0, 0);
        column.Children.Add(list);
        return column;
    }

    private FrameworkElement Row(AudioDevice d, bool on, bool output)
    {
        var row = W.Row(d.Name, mark: Mark.Colored(on ? Ui.Primary : Ui.Track), strong: on, onClick: () => Store.Use(d, output), tip: on ? $"{d.FullName}, in use" : $"Switch to {d.FullName}");
        row.Opacity = on ? 1 : 0.7;
        return row;
    }

    private DockPanel Level(AudioSide side, bool output)
    {
        var muted = side.Muted == true;
        var row = new DockPanel { Height = 20 };
        FrameworkElement mark = output ? Icons.Make(muted ? "mute" : "volume", 10, Ui.Secondary) : DeskPieces.Off("mic", 10, Ui.Secondary, muted);
        if (side.Muted != null)
        {
            var b = W.Flat(mark, () => Store.ToggleMute(output), muted ? "Turn sound back on" : "Mute");
            b.ToolTip = muted ? "Turn sound back on" : "Mute";
            mark = b;
        }
        (mark.Width, mark.Height) = (18, 18);
        mark.Margin = new Thickness(-3, 0, 6, 0);
        row.Children.Add(mark);
        if (side.Volume is not { } volume) { var words = W.Quiet(muted ? "Muted" : "On"); words.VerticalAlignment = VerticalAlignment.Center; row.Children.Add(words); return row; }
        var number = W.Number(muted ? "off" : $"{(int)Math.Round(volume * 100)}");
        (number.Width, number.TextAlignment, number.VerticalAlignment) = (24, TextAlignment.Right, VerticalAlignment.Center);
        DockPanel.SetDock(number, Dock.Right);
        row.Children.Add(number);
        // Kept, because it's being held while everything around it is drawn again.
        var slider = Keep(output ? "speaker" : "mic", () => new LevelSlider(output ? "Volume" : "Microphone level", v => Store.SetVolume(v, output)));
        slider.Show(volume, muted, number);
        row.Children.Add(slider);
        return row;
    }
}

/// <summary>A slim slider. Handles the mouse itself, so holding it doesn't move the widget.</summary>
internal sealed class LevelSlider : FrameworkElement
{
    private readonly Action<double> _changed;
    private double _value;
    private bool _dimmed;
    private TextBlock? _number;

    public LevelSlider(string name, Action<double> changed)
    {
        _changed = changed;
        Height = 20;
        Cursor = Cursors.Hand;
        AutomationProperties.SetName(this, name);
        MouseLeftButtonDown += (_, e) => { e.Handled = true; if (CaptureMouse()) Follow(e); };
        MouseMove += (_, e) => { if (IsMouseCaptured) Follow(e); };
        MouseLeftButtonUp += (_, e) => { e.Handled = true; ReleaseMouseCapture(); };
    }

    /// <summary>`number` says the level in words, and keeps up while the slider is held.</summary>
    public void Show(double value, bool dimmed, TextBlock number)
    {
        _number = number;
        if (IsMouseCaptured) return;
        (_value, _dimmed) = (value, dimmed);
        InvalidateVisual();
    }

    private void Follow(MouseEventArgs e) => Move(ActualWidth > Knob ? (e.GetPosition(this).X - Knob / 2) / (ActualWidth - Knob) : 0);

    private void Move(double v)
    {
        (_value, _dimmed) = (Math.Clamp(v, 0, 1), _dimmed && v <= 0);
        InvalidateVisual();
        if (_number != null) _number.Text = _dimmed ? "off" : $"{(int)Math.Round(_value * 100)}";
        _changed(_value);
    }

    private const double Knob = 9;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, y = ActualHeight / 2, x = Knob / 2 + Math.Max(0, w - Knob) * _value;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, ActualHeight));     // the whole height can be held
        dc.DrawRoundedRectangle(Ui.Track, null, new Rect(0, y - 2, w, 4), 2, 2);
        dc.DrawRoundedRectangle(Ui.White(_dimmed ? 0.3 : 0.88), null, new Rect(0, y - 2, Math.Max(4, x), 4), 2, 2);
        dc.DrawEllipse(_dimmed ? Ui.White(0.5) : Ui.Primary, null, new Point(x, y), Knob / 2, Knob / 2);
    }
}
