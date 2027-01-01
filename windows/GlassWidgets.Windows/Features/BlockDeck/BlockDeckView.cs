using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using GlassWidgets.Features.BlockDeck;
using GlassWidgets.Windows.Features.Desk;

namespace GlassWidgets.Windows.Features.BlockDeck;

internal sealed class BlockDeckGroup : IFeatureGroup
{
    public IEnumerable<Feature> Features { get; } =
    [
        // Drawings of the options show made-up looks too: nothing real is ever read for those.
        Feature.Of("blockDeck", s => new BlockDeckDesk(s), s => new BlockDeckView(s), s => BlockDeckOptions.Make(AppPaths.IsTemporary ? new BlockDeckDesk(true) : s)),
    ];
}

/// <summary>The store with pictures.</summary>
internal sealed class BlockDeckDesk : BlockDeckStore
{
    private (string Path, DateTime Changed, ImageSource? Image) _last;      // only touched by Refresh, which never overlaps itself

    public BlockDeckDesk(bool sample, string? folder = null) : base(sample, folder) { if (sample) Picture = BlockDeckPictures.Drawn("lantern-bay"); }

    protected override object? LoadPicture(BlockDeckLook look)
    {
        var changed = BlockDeckPictures.Changed(look.Thumb);
        // Read again only when it's another file, or one that couldn't be read before.
        if (_last.Path != look.Thumb || _last.Changed != changed || _last.Image == null) _last = (look.Thumb, changed, BlockDeckPictures.Read(look.Thumb, 960));
        return _last.Image;
    }

    /// <summary>For the options of a widget that isn't on the desktop, and so doesn't look by itself.</summary>
    public void LookAgain() { if (!Active && !AppPaths.IsTemporary) RefreshNow(); }
}

/// <summary>The looks' own pictures, and drawn ones for looks without.</summary>
internal static class BlockDeckPictures
{
    private const int MaxFile = 12 << 20, Kept = 80;
    private static readonly Dictionary<string, (DateTime Changed, ImageSource Image)> Small = [];       // UI thread
    private static readonly SemaphoreSlim One = new(1);

    public static DateTime Changed(string path) { try { return path.Length == 0 ? default : File.GetLastWriteTimeUtc(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return default; } }

    public static ImageSource? Read(string path, int side)
    {
        try { return BlockDeckLink.IsOnThisPc(path) && new FileInfo(path).Length <= MaxFile ? DeskImages.ReadFile(path, side) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Calls `show` with a small picture: at once if it's known, and again when it turns out to have changed. UI thread.</summary>
    public static void Load(string path, Action<ImageSource> show)
    {
        if (path.Length == 0) return;
        var known = Small.TryGetValue(path, out var old);
        if (known) show(old.Image);
        _ = Task.Run(async () =>
        {
            await One.WaitAsync();      // one after another, so a long list doesn't keep the PC busy
            try
            {
                var changed = Changed(path);
                if (known && changed == old.Changed || Read(path, 220) is not { } image) return;
                AppHost.Post(() =>
                {
                    if (Small.Count >= Kept) Small.Clear();
                    Small[path] = (changed, image);
                    show(image);
                });
            }
            finally { One.Release(); }
        });
    }

    /// <summary>A moon over hills, in colors that go with the name.</summary>
    public static ImageSource Drawn(string id)
    {
        (string Sky, string Glow, string Hill)[] colors = [("#1B2A4A", "#C98B6B", "#141C30"), ("#2B1B45", "#7A6BC9", "#17102A"), ("#123A3F", "#8FC9A8", "#0C2226"), ("#3A1F2B", "#D9A066", "#21121A")];
        var (sky, glow, hill) = colors[id.Aggregate(0, (sum, c) => (sum * 31 + c) & 0xFFFF) % colors.Length];
        Color C(string hex, byte alpha = 255) { var c = ((SolidColorBrush)Ui.Hex(hex)).Color; c.A = alpha; return c; }
        var d = new DrawingGroup();
        using (var dc = d.Open())
        {
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, 160, 90)));
            dc.DrawRectangle(new LinearGradientBrush(C(sky), C(glow), 90), null, new Rect(0, 0, 160, 90));
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(235, 250, 240, 222)), null, new Point(112, 30), 9, 9);
            dc.DrawGeometry(new SolidColorBrush(C(hill, 130)), null, Geometry.Parse("M0,62 C25,44 48,56 70,50 C98,42 122,60 160,46 L160,90 L0,90 Z"));
            dc.DrawGeometry(new SolidColorBrush(C(hill)), null, Geometry.Parse("M0,76 C34,62 62,80 96,68 C122,60 142,72 160,66 L160,90 L0,90 Z"));
            dc.Pop();
        }
        d.Freeze();
        var image = new DrawingImage(d);
        image.Freeze();
        return image;
    }
}

/// <summary>
/// The look that's on, edge to edge, with its buttons on top. Lays itself out for whatever size it gets: a small square
/// has four buttons, a wide one all five, and a big one gets bigger words and buttons.
/// </summary>
internal sealed class BlockDeckView(BlockDeckDesk store) : FeatureView<BlockDeckDesk>(store)
{
    /// <summary>The glass keeps its content away from the edge; the picture goes right up to it.</summary>
    protected override void OnVisualParentChanged(DependencyObject oldParent)
    {
        base.OnVisualParentChanged(oldParent);
        if (VisualParent is Border b) SetBinding(MarginProperty, new Binding(nameof(Border.Padding)) { Source = b, Converter = new Outwards() });
        else BindingOperations.ClearBinding(this, MarginProperty);
    }

    private sealed class Outwards : IValueConverter
    {
        public object Convert(object value, Type t, object p, System.Globalization.CultureInfo c) => value is Thickness x ? new Thickness(-x.Left, -x.Top, -x.Right, -x.Bottom) : new Thickness();
        public object ConvertBack(object value, Type t, object p, System.Globalization.CultureInfo c) => DependencyProperty.UnsetValue;
    }

    protected override UIElement Build() => new Sized(size =>
    {
        try { return Store.Status is { } s ? Shown(s, size) : Without(size); }
        catch (Exception e) { Log.Error("BlockDeckView", e); return new Border { Padding = new Thickness(16), Child = W.Hint("This widget hit a problem. It tries again by itself.") }; }
    });

    /// <summary>Makes its content again whenever it gets another size.</summary>
    private sealed class Sized(Func<Size, UIElement> make) : Decorator
    {
        private Size _made;

        protected override Size MeasureOverride(Size room)
        {
            var size = new Size(double.IsFinite(room.Width) ? room.Width : 342, double.IsFinite(room.Height) ? room.Height : 164);
            if (Child == null || size != _made) { _made = size; Child = make(size); }
            base.MeasureOverride(size);
            return size;
        }
    }

    private static double Zoom(Size s) => Math.Clamp(Math.Min(s.Width / 342, s.Height / 164), 1, 1.8);

    private static FrameworkElement Head(double zoom, UIElement? right)
    {
        var icon = Icons.Make("layers", 11 * zoom, Ui.White(0.85));
        var title = Ui.Text("BlockDeck", 11 * zoom, Ui.White(0.85), FontWeights.SemiBold);
        var head = W.Split(W.Line(6, icon, title), right);
        head.Height = 18 * zoom;
        return head;
    }

    // ---- BlockDeck isn't here

    private UIElement Without(Size size)
    {
        var (zoom, small) = (Zoom(size), size.Width < 230);
        var loading = Store.State == BlockDeckState.Loading;
        var words = W.Wrapped(loading ? "One moment…" : small ? "Wallpapers that move, and rain on glass." : "Wallpapers that move, rain on glass, and one button that hides every window. It's a separate app.", 12 * zoom, Ui.White(0.72), 4);
        Button? get = null;
        if (!loading)
        {
            get = W.Chip("Get BlockDeck", () => OpenIn.Url(BlockDeckLink.Website), prominent: true, tip: "Opens its download page in your browser");
            (get.Height, get.Padding) = (22 * zoom, new Thickness(10 * zoom, 0, 10 * zoom, 1));
            ((TextBlock)get.Content).FontSize = 11 * zoom;
        }
        var middle = W.Stack(9 * zoom, words, get);
        middle.VerticalAlignment = VerticalAlignment.Center;
        var all = W.Frame(Head(zoom, null), middle, 4);
        all.Margin = new Thickness(16);
        return all;
    }

    // ---- The look that's on

    private UIElement Shown(BlockDeckStatus s, Size size)
    {
        var (zoom, small) = (Zoom(size), size.Width < 230);
        var look = s.CurrentLook;
        var id = s.Current.Length > 0 ? s.Current : "none";
        var image = Store.Picture as ImageSource ?? BlockDeckPictures.Drawn(id);
        var round = new CornerRadius(25);
        var picture = new Border { CornerRadius = round, Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill }, Opacity = s.Current.Length > 0 ? 1 : 0.45 };
        // Dark at the top and the bottom, so the words can be read on any picture.
        var shade = new Border
        {
            CornerRadius = round, BorderThickness = new Thickness(0.8), BorderBrush = Ui.White(0.14),
            Background = new LinearGradientBrush(new GradientStopCollection { new(Color.FromArgb(150, 0, 0, 0), 0), new(Color.FromArgb(30, 0, 0, 0), 0.3), new(Color.FromArgb(60, 0, 0, 0), 0.42), new(Color.FromArgb(150, 0, 0, 0), 0.64), new(Color.FromArgb(220, 0, 0, 0), 1) }, new Point(0, 0), new Point(0, 1)),
        };

        UIElement right = Store.Busy ? W.Line(6, W.PulsingDot(), small ? null : Ui.Text("Working…", 10.5 * zoom, Ui.White(0.85))) : Looks(zoom);
        var name = Ui.Text(look?.Name ?? (s.Current.Length > 0 ? s.Current : s.Looks.Count == 0 && !s.IsNewer ? "No looks yet" : "No look on"), (small ? 14 : 16) * zoom, null, FontWeights.SemiBold, Ui.Display);
        name.ToolTip = name.Text;
        if (size.Height > 240) { name.TextWrapping = TextWrapping.Wrap; name.LineHeight = Math.Ceiling(name.FontSize * 1.3); name.MaxHeight = name.LineHeight * 2; }

        var words = W.Stack(1, name, Detail(s, look, zoom, small));
        words.VerticalAlignment = VerticalAlignment.Bottom;
        var keys = Keys(s, zoom, size.Width);
        keys.Margin = new Thickness(0, 9 * zoom, 0, 0);

        var all = new DockPanel { Margin = new Thickness(small ? 14 : 16, 13, small ? 14 : 16, small ? 14 : 15) };
        var head = Head(zoom, right);
        DockPanel.SetDock(head, Dock.Top);
        DockPanel.SetDock(keys, Dock.Bottom);
        all.Children.Add(head);
        all.Children.Add(keys);
        all.Children.Add(words);
        return new Grid { Children = { picture, shade, all } };
    }

    private TextBlock? Detail(BlockDeckStatus s, BlockDeckLook? look, double zoom, bool small)
    {
        var news = Store.Problem ?? (s.IsNewer ? "Update Glass Widgets to get along with this BlockDeck." : null);
        if (news != null) return W.Wrapped(news, 11 * zoom, Ui.Alert, small ? 3 : 2);
        var text = look == null ? "" : string.Join(" · ", new[] { look.Category, s.Rain ? "Rain on" : "" }.Where(t => t.Length > 0));
        return text.Length > 0 ? Ui.Text(text, 11 * zoom, Ui.White(0.75)) : null;
    }

    private Button Looks(double zoom)
    {
        var b = W.IconButton("list", "All looks", () => { if (!Store.IsSample && FeatureRegistry.Find("blockDeck") is { } f) OptionsWindow.Show(f); }, 12 * zoom, lit: true);
        b.Width = b.Height = 18 * zoom;
        return b;
    }

    private FrameworkElement Keys(BlockDeckStatus s, double zoom, double width)
    {
        Button Key(string icon, string tip, Action onClick, bool enabled = true, bool lit = false, string? title = null)
        {
            var color = lit ? Ui.Ink : Ui.Primary;
            var face = Icons.Make(icon, 12.5 * zoom, color);
            var b = W.Flat(title == null ? face : W.Line(6 * zoom, face, Ui.Text(title, 11 * zoom, color, FontWeights.SemiBold)), onClick, tip);
            (b.Height, b.ToolTip, b.IsEnabled) = (30 * zoom, tip, enabled && !Store.Busy);
            b.Background = lit ? Ui.White(0.92) : Ui.White(0.2);
            if (title == null) b.Width = 30 * zoom; else b.Padding = new Thickness(11 * zoom, 0, 12 * zoom, 0);
            return b;
        }
        var previous = Key("previous", "Previous look", Store.Previous, Store.CanMove);
        var next = Key("next", "Next look", Store.Next, Store.CanMove);
        var rain = Key("rain", s.Rain ? "Stop the rain" : "Let it rain", () => Store.SetRain(!s.Rain), s.Current.Length > 0 && s.CurrentLook?.CanRain != false, s.Rain);
        Button Hide(string? title) => Key("hide", "Hide every window, or bring them back", Store.HideAll, title: title);
        if (width < 230)
        {
            var row = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1 };
            foreach (var b in new[] { previous, next, rain, Hide(null) }) { b.HorizontalAlignment = HorizontalAlignment.Center; row.Children.Add(b); }
            return row;
        }
        return W.Split(W.Line(6 * zoom, previous, next, Key("shuffle", "Surprise me with another look", Store.Shuffle, Store.CanMove)), rain, Hide(width >= 300 ? "Hide all" : null));
    }
}

/// <summary>Every look with its picture, to jump to, and a word about what this is.</summary>
internal static class BlockDeckOptions
{
    private const double Width = 95, Height = 54, Gap = 9, Row = Height + 20 + Gap;
    private const int Across = 3;
    /// <summary>The list is made again after every change, and stays where it was.</summary>
    private static double _at;

    public static UIElement Make(BlockDeckDesk store)
    {
        var options = Content(store);
        // BlockDeck may be installed or change looks while this is open.
        var look = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        look.Tick += (_, _) => store.LookAgain();
        options.Loaded += (_, _) => { store.LookAgain(); look.Start(); };
        options.Unloaded += (_, _) => look.Stop();
        return options;
    }

    private static FrameworkElement Content(BlockDeckDesk store)
    {
        if (store.Status is not { } s)
            return O.Stack(O.Text("BlockDeck is a separate app for Windows 10 and 11: wallpapers that move, rain on glass, and one button that hides every window. This widget shows the look that's on and lets you change it."),
                store.State == BlockDeckState.Loading ? O.Note("Looking for BlockDeck…") : O.Button("Get BlockDeck", () => OpenIn.Url(BlockDeckLink.Website), primary: true),
                store.State == BlockDeckState.Loading ? null : O.Note("Opens its download page in your browser. Start BlockDeck once, and the widget finds it by itself."));
        return O.Stack(
            O.Setting("Looks", s.Looks.Count == 0 ? "Add one in BlockDeck." : "Click one to put it on.", O.Button("Open BlockDeck", store.Open, enabled: !store.Busy)),
            store.Problem is { } problem ? O.Text(problem, color: Ui.Alert) : null,
            s.IsNewer ? O.Text("This BlockDeck is newer than your Glass Widgets. Update Glass Widgets to use all of it.", color: Ui.Alert) : null,
            s.Looks.Count > 0 ? List(store, s) : null,
            O.Note("Hide all puts every window away. Press it again to bring them back. Next, Previous and Shuffle skip BlockDeck's still pictures."));
    }

    private static ScrollViewer List(BlockDeckDesk store, BlockDeckStatus s)
    {
        var grid = new WrapPanel { Width = Across * (Width + Gap), HorizontalAlignment = HorizontalAlignment.Left };
        var pictures = new List<(Border Box, string Thumb)>();
        foreach (var look in s.Looks)
        {
            var on = look.Id == s.Current;
            var box = new Border { Width = Width, Height = Height, CornerRadius = new CornerRadius(9), Background = new ImageBrush(BlockDeckPictures.Drawn(look.Id)) { Stretch = Stretch.UniformToFill }, BorderThickness = new Thickness(2), BorderBrush = on ? Ui.Primary : Brushes.Transparent };
            var name = Ui.Text(look.Name, 11, on ? Ui.Primary : Ui.White(0.72), on ? FontWeights.SemiBold : null);
            (name.Width, name.Height) = (Width, 17);
            var tile = W.Flat(W.Stack(3, box, name), () => store.Apply(look.Id), on ? look.Name + ", on now" : look.Name);
            (tile.Margin, tile.IsEnabled) = (new Thickness(0, 0, Gap, Gap), !store.Busy);
            tile.ToolTip = string.Join(" · ", new[] { look.Name, look.Category, look.Moving ? "Moves" : "Still" }.Where(t => t.Length > 0));
            tile.FocusVisualStyle = (Style)O.Theme["Focus"];
            grid.Children.Add(tile);
            pictures.Add((box, look.Thumb));
        }
        var list = new ScrollViewer { Content = grid, MaxHeight = Row * 3.5, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
        // Pictures are read when they come into view.
        list.ScrollChanged += (_, e) =>
        {
            if (e.ViewportHeight <= 0) return;
            if (list.IsLoaded) _at = e.VerticalOffset;
            for (var i = Math.Max(0, (int)(e.VerticalOffset / Row)) * Across; i < pictures.Count && i / Across * Row < e.VerticalOffset + e.ViewportHeight; i++)
            {
                var (box, thumb) = pictures[i];
                if (thumb.Length == 0) continue;
                pictures[i] = (box, "");
                BlockDeckPictures.Load(thumb, image => box.Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill });
            }
        };
        list.ScrollToVerticalOffset(_at);
        return list;
    }
}
