using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GlassWidgets.Features.Desk;
using Media = global::Windows.Media.Control;
using Session = global::Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using Sessions = global::Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using Streams = global::Windows.Storage.Streams;

namespace GlassWidgets.Windows.Features.Desk;

/// <summary>
/// What's playing in any app that shows up in Windows' own media controls (Spotify, browsers, Media Player). Windows
/// calls back on changes, so it isn't asked again and again.
/// </summary>
internal sealed class NowPlayingStore : WidgetStore
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);
    private const int MaxArtwork = 12 << 20;

    public MediaTrack? Track { get; private set; }
    public ImageSource? Artwork { get; private set; }
    public bool Loaded { get; private set; }
    /// <summary>Windows' media controls can't be reached (some editions of Windows leave them out).</summary>
    public bool Unavailable { get; private set; }

    private readonly Lock _gate = new();
    // Under the lock: what's being listened to. Empty while the widget isn't in view.
    private Sessions? _manager;
    private readonly List<Session> _heard = [];
    private bool _listening;
    // Only touched by Refresh, which never overlaps itself, except _artChanged.
    private string _artKey = "";
    private volatile bool _artChanged;
    /// <summary>The player that's shown, for the buttons. UI thread.</summary>
    private Session? _shown;
    /// <summary>The song Artwork belongs to. UI thread.</summary>
    private string _artKeyShown = "";

    public NowPlayingStore(bool sample) : base(sample, "nowPlaying")
    {
        if (!sample) return;
        Track = new MediaTrack("Spotify.exe", "Paper Lanterns", "The Night Ferries", "Harbour Lights", 214, 86, true, 1, DateTime.UtcNow);
        Artwork = SampleArt();
        Loaded = true;
    }

    /// <summary>Only in case a player forgets to tell; changes arrive by themselves.</summary>
    public override TimeSpan Interval => TimeSpan.FromSeconds(30);

    protected override void ActiveChanged(bool active)
    {
        lock (_gate)
        {
            _listening = active;
            if (!active) StopListening();
        }
        // Nobody listened while it was covered, and this look is also what starts listening again.
        if (active) RefreshNow();
    }

    public override async Task Refresh()
    {
        try { await Look(); }
        // At any step: a song that can't be asked about any more must not go on playing here.
        catch (Exception e) { Log.Error("NowPlaying", e); Publish(() => (Track, Artwork, _artKeyShown, _shown, Loaded, Unavailable) = (null, null, "", null, true, true)); _artKey = ""; }
    }

    private async Task Look()
    {
        var manager = await Sessions.RequestAsync().AsTask().WaitAsync(Patience);
        var sessions = manager.GetSessions().Take(12).ToList();
        lock (_gate) if (_listening) Listen(manager, sessions);
        var now = DateTime.UtcNow;
        var tracks = new List<MediaTrack?>();
        var thumbnails = new List<Streams.IRandomAccessStreamReference?>();
        foreach (var s in sessions)
        {
            var (track, art) = await Read(s, now);
            tracks.Add(track);
            thumbnails.Add(art);
        }
        var currentId = manager.GetCurrentSession()?.SourceAppUserModelId;
        var best = MediaTrack.Best(tracks, sessions.FindIndex(s => s.SourceAppUserModelId == currentId));
        var chosen = best < 0 ? null : tracks[best];
        var key = chosen?.Key ?? "";
        var rereadArt = _artChanged || key != _artKey;
        // Cleared before reading, so a change that arrives while reading isn't lost.
        _artChanged = false;
        var artwork = rereadArt && best >= 0 ? await ReadArtwork(thumbnails[best]) : null;
        Publish(() =>
        {
            (Track, _shown, Loaded, Unavailable) = (chosen, best < 0 ? null : sessions[best], true, false);
            // A new song without a picture must not keep the last one's.
            if (rereadArt && (artwork != null || key != _artKeyShown)) (Artwork, _artKeyShown) = (artwork, key);
        });
        _artKey = key;
    }

    private static async Task<(MediaTrack?, Streams.IRandomAccessStreamReference?)> Read(Session s, DateTime now)
    {
        // A player that's closing, or hangs, is skipped.
        try
        {
            var about = await s.TryGetMediaPropertiesAsync().AsTask().WaitAsync(Patience);
            var play = s.GetPlaybackInfo();
            var time = s.GetTimelineProperties();
            if (about == null) return (null, null);
            var can = play?.Controls;
            var playing = play?.PlaybackStatus == Media.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            if (play?.PlaybackStatus is Media.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed or Media.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped) return (null, null);
            return (MediaTrack.From(s.SourceAppUserModelId, about.Title, about.Artist, about.AlbumArtist, about.AlbumTitle, time?.StartTime ?? TimeSpan.Zero, time?.EndTime ?? TimeSpan.Zero, time?.Position ?? TimeSpan.Zero,
                time?.LastUpdatedTime.UtcDateTime ?? DateTime.MinValue, playing, play?.PlaybackRate, now, can?.IsPreviousEnabled ?? false, can?.IsPlayPauseToggleEnabled == true || can?.IsPauseEnabled == true || can?.IsPlayEnabled == true, can?.IsNextEnabled ?? false), about.Thumbnail);
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or TimeoutException or InvalidOperationException or UnauthorizedAccessException) { return (null, null); }
    }

    private static async Task<BitmapSource?> ReadArtwork(Streams.IRandomAccessStreamReference? thumbnail)
    {
        if (thumbnail == null) return null;
        try
        {
            using var source = await thumbnail.OpenReadAsync().AsTask().WaitAsync(Patience);
            if (source.Size is 0 or > MaxArtwork) return null;
            using var stream = source.AsStreamForRead();
            using var copy = new MemoryStream();
            using var stop = new CancellationTokenSource(Patience);
            await stream.CopyToAsync(copy, stop.Token);
            copy.Position = 0;
            // Twice the 164 points of the simple widget, for sharp screens.
            return DeskImages.Read(copy, 336);
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or TimeoutException or IOException or OperationCanceledException or InvalidOperationException or UnauthorizedAccessException) { return null; }
    }

    // ---- Listening. Under the lock.

    private void Listen(Sessions manager, List<Session> sessions)
    {
        if (_manager == null)
        {
            _manager = manager;
            manager.SessionsChanged += OnSessions;
            manager.CurrentSessionChanged += OnCurrent;
        }
        // Windows hands out new objects for the same players each time, so listen afresh instead of comparing.
        Forget();
        foreach (var s in sessions)
        {
            s.MediaPropertiesChanged += OnMedia;
            s.PlaybackInfoChanged += OnPlayback;
            s.TimelinePropertiesChanged += OnTimeline;
            _heard.Add(s);
        }
    }

    private void Forget()
    {
        var old = _heard.ToList();
        _heard.Clear();
        foreach (var s in old) Quietly(() =>
        {
            s.MediaPropertiesChanged -= OnMedia;
            s.PlaybackInfoChanged -= OnPlayback;
            s.TimelinePropertiesChanged -= OnTimeline;
        });
    }

    /// <summary>A player or service that's gone can't be told goodbye, and that mustn't stop the rest.</summary>
    private static void Quietly(Action goodbye) { try { goodbye(); } catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException) { } }

    private void StopListening()
    {
        Forget();
        if (_manager is not { } old) return;
        _manager = null;
        Quietly(() => { old.SessionsChanged -= OnSessions; old.CurrentSessionChanged -= OnCurrent; });
    }

    private void OnSessions(Sessions s, Media.SessionsChangedEventArgs e) => RefreshNow();
    private void OnCurrent(Sessions s, Media.CurrentSessionChangedEventArgs e) => RefreshNow();
    private void OnMedia(Session s, Media.MediaPropertiesChangedEventArgs e) { _artChanged = true; RefreshNow(); }
    private void OnPlayback(Session s, Media.PlaybackInfoChangedEventArgs e) => RefreshNow();
    private void OnTimeline(Session s, Media.TimelinePropertiesChangedEventArgs e) => RefreshNow();

    // ---- Buttons. UI thread.

    public void PlayPause()
    {
        if (Track is not { } t || IsSample) return;
        Send(s => s.TryTogglePlayPauseAsync().AsTask());
        // Shown right away; what the player really did follows.
        var now = DateTime.UtcNow;
        Publish(() => Track = t with { Position = t.LivePosition(now), SampledAt = now, Playing = !t.Playing });
    }

    public void Next() => Send(s => s.TrySkipNextAsync().AsTask());
    public void Previous() => Send(s => s.TrySkipPreviousAsync().AsTask());

    private void Send(Func<Session, Task<bool>> command)
    {
        if (_shown is not { } s || IsSample) return;
        _ = Task.Run(async () =>
        {
            try { await command(s).WaitAsync(Patience); }
            catch (Exception e) { Log.Error("NowPlaying", e); }
            await Task.Delay(300);
            RefreshNow();
        });
    }

    // ---- Simple look

    public override Glance Glance(DateTime now)
    {
        if (!Loaded) return new("", "one moment", Art: new Art.Icon("music"));
        if (Track is not { } t) return new("", Unavailable ? "not available" : "nothing playing", Art: new Art.Icon("music"));
        return new("", t.Title, Art: Artwork != null ? new Art.Picture(Artwork) : new Art.Icon(t.Playing ? "music" : "pause"));
    }

    /// <summary>A made-up cover: a moon over the sea.</summary>
    private static DrawingImage SampleArt()
    {
        var d = new DrawingGroup();
        using (var dc = d.Open())
        {
            dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(52, 60, 78), Color.FromRgb(140, 128, 132), 90), null, new Rect(0, 0, 100, 100));
            dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(238, 230, 216)), null, new Point(64, 38), 15, 15);
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(38, 44, 58)), null, new Rect(0, 66, 100, 34));
            for (var i = 0; i < 4; i++) dc.DrawRectangle(new SolidColorBrush(Color.FromArgb((byte)(150 - i * 32), 238, 230, 216)), null, new Rect(54 - i * 3, 70 + i * 7, 20 + i * 6, 1.6));
        }
        d.Freeze();
        var image = new DrawingImage(d);
        image.Freeze();
        return image;
    }
}

internal sealed class NowPlayingView(NowPlayingStore store) : FeatureView<NowPlayingStore>(store)
{
    protected override TimeSpan? Tick => Store.Track?.Playing == true && !Store.IsSample ? TimeSpan.FromSeconds(1) : null;

    protected override UIElement Build()
    {
        if (Store.Track is not { } t)
        {
            var (title, detail) = !Store.Loaded ? ("One moment…", (string?)null) : Store.Unavailable ? ("Not available", "Windows' media controls didn't answer on this PC.") : ("Nothing playing", "Play something in Spotify, your browser or another player.");
            return W.Frame(W.Header("nowPlaying"), W.Empty("music", title, detail));
        }
        var art = DeskImages.Tile(Store.Artwork, 14, "music", 22);
        art.Width = art.Height = 112;
        art.VerticalAlignment = VerticalAlignment.Center;
        art.BorderBrush = Ui.White(0.12);
        art.BorderThickness = new Thickness(0.5);
        art.Margin = new Thickness(0, 0, 14, 0);

        var title2 = Ui.Text(t.Title, 14, null, FontWeights.SemiBold);
        title2.ToolTip = t.Title;
        var artist = Ui.Text(t.Artist.Length > 0 ? t.Artist : t.Album, 12, Ui.Secondary);
        artist.Height = 17;
        var position = t.LivePosition(DateTime.UtcNow);
        var known = t.Duration > 0;
        // Without a length there's nothing to be a part of: only the time so far.
        var bar = W.MeterBar(known ? position / t.Duration : 0, 3);
        var times = W.Split(Small(Format.Clock(position)), known ? Small("-" + Format.Clock(Math.Max(0, t.Duration - position))) : null);
        var controls = W.Line(22, Key("previous", "Previous", 13, Store.Previous, t.CanPrevious), Key(t.Playing ? "pause" : "play", t.Playing ? "Pause" : "Play", 17, Store.PlayPause, t.CanToggle), Key("next", "Next", 13, Store.Next, t.CanNext));
        controls.HorizontalAlignment = HorizontalAlignment.Center;

        var header = W.HeaderNamed(MediaTrack.AppName(t.AppId) ?? "Now playing", "music");
        var words = new DockPanel { Height = 126, VerticalAlignment = VerticalAlignment.Center };
        var bottom = W.Stack(3, bar, times, controls);
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        words.Children.Add(header);
        words.Children.Add(bottom);
        var middle = W.Stack(2, title2, artist);
        middle.VerticalAlignment = VerticalAlignment.Center;
        words.Children.Add(middle);

        var all = new DockPanel();
        all.Children.Add(art);
        all.Children.Add(words);
        return all;
    }

    private static TextBlock Small(string t) => W.Number(t, 9.5, Ui.Tertiary);

    private static Button Key(string icon, string tip, double size, Action onClick, bool enabled)
    {
        var b = W.Flat(Icons.Make(icon, size), onClick, tip);
        (b.Width, b.Height, b.ToolTip, b.IsEnabled) = (28, 24, tip, enabled);
        AutomationProperties.SetName(b, tip);
        return b;
    }
}
