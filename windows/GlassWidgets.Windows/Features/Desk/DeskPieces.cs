using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GlassWidgets.Features.Desk;

namespace GlassWidgets.Windows.Features.Desk;

internal sealed class DeskGroup : IFeatureGroup
{
    public IEnumerable<Feature> Features { get; } =
    [
        Feature.Of("batteries", s => new BatteriesStore(s), s => new BatteriesView(s)),
        Feature.Of("nowPlaying", s => new NowPlayingStore(s), s => new NowPlayingView(s)),
        Feature.Of("screenshots", s => new ScreenshotsStore(s), s => new ScreenshotsView(s), ScreenshotsView.Options),
        Feature.Of("clipHistory", s => new ClipHistoryStore(s), s => new ClipHistoryView(s), ClipHistoryView.Options),
        Feature.Of("audioSwitcher", s => new AudioSwitcherStore(s), s => new AudioSwitcherView(s)),
        Feature.Of("onAir", s => new OnAirStore(s), s => new OnAirView(s), OnAirView.Options),
    ];
}

/// <summary>Pieces the Desk widgets share.</summary>
internal static class DeskPieces
{
    /// <summary>"‹ 2 of 8 ›", or null when it all fits on one page.</summary>
    public static FrameworkElement? Pager(int page, int pages, Action<int> go)
    {
        if (pages <= 1) return null;
        var back = W.IconButton("chevronLeft", "Newer", () => go(page - 1), 9);
        var on = W.IconButton("chevronRight", "Older", () => go(page + 1), 9);
        back.IsEnabled = page > 0;
        on.IsEnabled = page < pages - 1;
        return W.Line(0, back, W.Number($"{page + 1} of {pages}", 10), on);
    }

    /// <summary>An icon with a line through it. The icon font has no crossed-out microphone or camera.</summary>
    public static Grid Off(string icon, double size, Brush color, bool off = true)
    {
        var g = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        g.Children.Add(Icons.Make(icon, size, color));
        if (off) g.Children.Add(new System.Windows.Shapes.Line { X1 = 0, Y1 = 0, X2 = size, Y2 = size, Stroke = color, StrokeThickness = Math.Max(1, size / 11), StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Width = size, Height = size, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        return g;
    }
}

/// <summary>Reads pictures small, away from the UI thread. What it returns is frozen, so any thread can show it.</summary>
internal static class DeskImages
{
    private const int MaxSide = 32768;
    private const long MaxPixels = 160_000_000;

    /// <summary>
    /// WPF gives every thread that touches a picture a hidden window, and leaves its window class behind when the thread
    /// ends. Background work runs on threads that come and go for as long as the app runs, so one thread that stays does it all.
    /// </summary>
    private static readonly Lazy<Dispatcher> Reader = new(() =>
    {
        var ready = new System.Threading.Tasks.TaskCompletionSource<Dispatcher>();
        var t = new System.Threading.Thread(() => { ready.SetResult(Dispatcher.CurrentDispatcher); Dispatcher.Run(); }) { IsBackground = true, Name = "Pictures" };
        t.SetApartmentState(System.Threading.ApartmentState.STA);
        t.Start();
        return ready.Task.Result;
    });

    /// <summary>On that thread, unless this one has its window already (the UI thread).</summary>
    private static T OnReader<T>(Func<T> work) => Dispatcher.FromThread(System.Threading.Thread.CurrentThread) != null ? work() : Reader.Value.Invoke(work);

    /// <summary>Null when it isn't a picture Windows can read, or one that would take a silly amount of memory. `side` is the longest side wanted; 0 for full size.</summary>
    public static BitmapSource? Read(Stream stream, int side) => OnReader(() => Decoded(stream, side));

    private static BitmapSource? Decoded(Stream stream, int side)
    {
        try
        {
            var start = stream.Position;
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0];
            int w = frame.PixelWidth, h = frame.PixelHeight;
            if (w < 1 || h < 1 || w > MaxSide || h > MaxSide || (long)w * h > MaxPixels) return null;
            stream.Position = start;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (side > 0 && Math.Max(w, h) > side) { if (w >= h) image.DecodePixelWidth = side; else image.DecodePixelHeight = side; }
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        // The picture readers of Windows report trouble in many ways, and every one of them means the same here.
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    public static BitmapSource? Read(byte[] data, int side) { using var s = new MemoryStream(data, false); return Read(s, side); }

    public static BitmapSource? ReadFile(string path, int side)
    {
        try { using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); return Read(s, side); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public static byte[] Png(BitmapSource image) => OnReader(() =>
    {
        var png = new PngBitmapEncoder { Frames = { BitmapFrame.Create(image) } };
        using var s = new MemoryStream();
        png.Save(s);
        return s.ToArray();
    });

    /// <summary>A picture that fills its box, with round corners.</summary>
    public static Border Tile(ImageSource? image, double radius, string icon, double iconSize) => new()
    {
        CornerRadius = new CornerRadius(radius),
        Background = image == null ? Ui.Chip : new ImageBrush(image) { Stretch = Stretch.UniformToFill },
        Child = image == null ? Icons.Make(icon, iconSize, Ui.Tertiary) : null,
    };
}
