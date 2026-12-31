using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Media;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using GlassWidgets.Features.Day;
using Microsoft.Win32;

namespace GlassWidgets.Windows.Features.Day;

internal sealed class DayGroup : IFeatureGroup
{
    public IEnumerable<Feature> Features { get; } =
    [
        Feature.Of("nextMeeting", s => new NextMeetingStore(s), s => new NextMeetingView(s), NextMeetingOptions.Make),
        Feature.Of("focusSession", s => new FocusSessionStore(s), s => new FocusSessionView(s), FocusSessionOptions.Make),
        Feature.Of("multiTimer", s => new MultiTimerStore(s), s => new MultiTimerView(s), MultiTimerOptions.Make),
        Feature.Of("timeZones", s => new TimeZonesStore(s), s => new TimeZonesView(s), TimeZonesOptions.Make),
        Feature.Of("clock", s => new ClockStore(s), s => new ClockView(s), ClockOptions.Make),
        Feature.Of("weather", s => new WeatherStore(s), s => new WeatherView(s), WeatherOptions.Make),
        Feature.Of("quickCapture", s => new QuickCaptureStore(s), s => new QuickCaptureView(s), QuickCaptureOptions.Make),
        Feature.Of("colorPicker", s => new ColorPickerStore(s), s => new ColorPickerView(s), ColorPickerOptions.Make),
    ];

    public DayGroup()
    {
        DaySystem.Watch = DayWindows.Watch;
        DaySystem.Notify = App.Notify;
        DaySystem.Ring = DayWindows.Ring;
        DaySystem.Copy = Clip.Copy;
        DaySystem.PickColor = ColorOverlay.Pick;
    }
}

/// <summary>What the everyday widgets hear from Windows and say through it.</summary>
internal static class DayWindows
{
    private static bool _watching;

    /// <summary>Once started it listens until the app quits; it costs nothing while nothing happens.</summary>
    public static void Watch()
    {
        if (_watching || AppPaths.IsTemporary) return;
        _watching = true;
        SystemEvents.PowerModeChanged += (_, e) =>
        {
            if (e.Mode == PowerModes.Suspend) AppHost.Post(DaySystem.Slept);
            else if (e.Mode == PowerModes.Resume) AppHost.Post(() => { Forget(); DaySystem.Woke(); });
        };
        // Windows only says Resume to someone at the PC itself. Whoever wakes it over the network and signs in from afar is
        // heard here, or no timer would ring for them.
        SystemEvents.SessionSwitch += (_, e) =>
        {
            if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect) AppHost.Post(() => { if (DaySystem.Asleep) { Forget(); DaySystem.Woke(); } });
        };
        SystemEvents.TimeChanged += (_, _) => AppHost.Post(() => { Forget(); DaySystem.RaiseClockChanged(); });
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category == UserPreferenceCategory.Locale) AppHost.Post(() => { Forget(); DaySystem.RaiseClockChanged(); });
        };
    }

    /// <summary>.NET reads the time zone and the 12 or 24 hour choice once and keeps them.</summary>
    private static void Forget()
    {
        TimeZoneInfo.ClearCachedData();
        // Twice: .NET reads the person's culture again before it throws the old details away, so the first time brings the
        // old ones back, unless the region itself changed.
        CultureInfo.CurrentCulture.ClearCachedData();
        CultureInfo.CurrentCulture.ClearCachedData();
        // WPF keeps handing the UI thread the culture it had, so it needs the new one put in its place. A thread that
        // takes nothing along from this one has it.
        CultureInfo? fresh = null;
        var thread = new Thread(() => fresh = CultureInfo.CurrentCulture) { IsBackground = true };
        thread.UnsafeStart();
        thread.Join();
        CultureInfo.CurrentCulture = fresh!;
    }

    /// <summary>A sound of its own beside the notification's, because Do not disturb silences that one, and a timer is
    /// often set while it's on.</summary>
    public static void Ring() => Task.Run(() =>
    {
        try
        {
            var media = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media");
            if (new[] { "Alarm01.wav", "chimes.wav", "notify.wav" }.Select(n => Path.Combine(media, n)).FirstOrDefault(File.Exists) is not { } path) { SystemSounds.Exclamation.Play(); return; }
            using var player = new SoundPlayer(path);
            player.PlaySync();
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or TimeoutException) { }
    });
}

/// <summary>Pieces the everyday widgets share.</summary>
internal static class DayUi
{
    public static void OpenOptions(WidgetStore store)
    {
        if (!store.IsSample && FeatureRegistry.Find(store.Kinds[0]) is { } f) OptionsWindow.Show(f);
    }

    /// <summary>Quiet words that do something, for a header.</summary>
    public static Button Link(string text, Action onClick, string? tip = null)
    {
        var b = W.Flat(W.Quiet(text), onClick, tip ?? text);
        if (tip != null) b.ToolTip = tip;
        return b;
    }

    /// <summary>A button for a header, which is 16 high: buttons are 18, and would be cut without this.</summary>
    public static Button InHeader(Button b) { b.Margin = new Thickness(0, -1, 0, -1); return b; }

    /// <summary>Fills what's left between things that keep to the edges.</summary>
    public static DockPanel Dock(UIElement? top, UIElement? bottom, UIElement middle)
    {
        var d = new DockPanel { LastChildFill = true };
        if (top != null) { DockPanel.SetDock(top, System.Windows.Controls.Dock.Top); d.Children.Add(top); }
        if (bottom != null) { DockPanel.SetDock(bottom, System.Windows.Controls.Dock.Bottom); d.Children.Add(bottom); }
        d.Children.Add(middle);
        return d;
    }

    /// <summary>Makes content smaller when it's too wide, instead of cutting it.</summary>
    public static Viewbox Shrink(UIElement e, HorizontalAlignment side = HorizontalAlignment.Left) =>
        new() { Child = e, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = side, VerticalAlignment = VerticalAlignment.Center };

    /// <summary>A long list in an options window, which scrolls past `most` high.</summary>
    public static UIElement Scroll(UIElement list, double most) => new ScrollViewer { Content = list, MaxHeight = most, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };

    public static UIElement Divider() => new Border { Height = 1, Background = O.Line };
}

/// <summary>A part of an options window that redraws with its store by itself. The window as a whole doesn't while someone
/// is typing in it.</summary>
internal sealed class LivePart(WidgetStore store, Func<UIElement> build) : FeatureView(store)
{
    protected override UIElement Build() => build();
}

/// <summary>One line of text that says as much as there's room for: the first of its versions that fits.</summary>
internal sealed class FitText : Decorator
{
    private readonly string[] _versions;
    private readonly TextBlock _text;

    public FitText(TextBlock text, params string[] versions) { (_versions, _text) = (versions, text); Child = text; }

    protected override Size MeasureOverride(Size room)
    {
        foreach (var v in _versions)
        {
            _text.Text = v;
            _text.Measure(new Size(double.PositiveInfinity, room.Height));
            if (_text.DesiredSize.Width <= room.Width) break;
        }
        return base.MeasureOverride(room);
    }
}
