using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace GlassWidgets.Windows;

/// <summary>The app window: the widget gallery, accounts, other computers, looks and settings.</summary>
internal sealed class MainWindow : Window
{
    private static readonly (string Id, string Title, string Icon)[] AllPages =
        [("widgets", "Widgets", "apps"), ("accounts", "Accounts", "person"), ("devices", "Devices", "devices"), ("appearance", "Appearance", "palette"), ("general", "General", "gear")];
    public static IEnumerable<string> PageIds => AllPages.Select(p => p.Id);

    private readonly WidgetManager _manager;
    private readonly StackPanel _side = new() { Margin = new Thickness(10, 18, 10, 10) };
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
    private string _page = "widgets";

    public MainWindow(WidgetManager manager)
    {
        _manager = manager;
        Title = "Glass Widgets";
        // No bigger than a small screen has room for.
        Width = Math.Min(1020, SystemParameters.WorkArea.Width - 24);
        Height = Math.Min(740, SystemParameters.WorkArea.Height - 24);
        MinWidth = 720;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = O.Page;
        Foreground = Brushes.White;
        FontFamily = Ui.Font;
        UseLayoutRounding = true;
        SourceInitialized += (_, _) => Native.DarkTitleBar(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        IsVisibleChanged += (_, _) => Follow();
        StateChanged += (_, _) => Follow();
        Closed += (_, _) => _manager.Previewing = false;
        var root = new DockPanel();
        var side = new Border { Child = _side, Width = 190, Background = Ui.White(0.03), BorderBrush = Ui.White(0.07), BorderThickness = new Thickness(0, 0, 1, 0) };
        root.Children.Add(side);
        root.Children.Add(_scroll);
        Content = root;
        Go(_page);
    }

    /// <summary>Live previews need their data only while they can be seen.</summary>
    private void Follow() => _manager.Previewing = IsVisible && WindowState != WindowState.Minimized && _page == "widgets";

    public void Go(string page)
    {
        if (AllPages.All(p => p.Id != page)) return;
        _page = page;
        _side.Children.Clear();
        foreach (var (id, title, icon) in AllPages)
        {
            var on = id == page;
            var words = W.Line(10, Icons.Make(icon, 14, on ? Ui.Primary : Ui.Secondary), Ui.Text(title, 13, on ? Ui.Primary : Ui.White(0.75), on ? FontWeights.SemiBold : null));
            var b = W.Flat(words, () => Go(id), title);
            b.HorizontalContentAlignment = HorizontalAlignment.Left;
            b.Padding = new Thickness(10, 0, 10, 0);
            b.Height = 34;
            b.Margin = new Thickness(0, 0, 0, 2);
            b.Background = on ? Ui.White(0.1) : Brushes.Transparent;
            if (on) AutomationProperties.SetItemStatus(b, "Open");
            _side.Children.Add(b);
        }
        _scroll.Content = new Border { Child = Make(page, _manager), Padding = new Thickness(28, 24, 28, 28) };
        _scroll.ScrollToTop();
        Follow();
    }

    private static UIElement Make(string page, WidgetManager m) => page switch
    {
        "widgets" => new WidgetsPage(m),
        "accounts" => new AccountsPage(),
        "devices" => Framed("Devices", "Pair a Mac or another PC on your network to share a clipboard, files and status. Nothing goes through a server.", Devices()),
        "appearance" => new LivePage(m, () => Appearance(m)),
        _ => new LivePage(m, () => General(m)),
    };

    public static StackPanel Framed(string title, string subtitle, params UIElement[] content) =>
        W.Stack(16, [W.Stack(4, Ui.Text(title, 24, null, FontWeights.SemiBold, Ui.Display), O.Text(subtitle, 13)), .. content]);

    private static UIElement Devices()
    {
        if (App.Link is not { } link) return O.Note("The link to other computers isn't running.");
        App.StartLink();
        return O.CardOf(new DevicesPage(link), 20);
    }

    // ---- Appearance

    private static UIElement Appearance(WidgetManager m)
    {
        var s = m.Settings;
        var dark = new Slider { Minimum = 0.2, Maximum = 0.82, Value = s.Tint, Width = 220, SmallChange = 0.02, LargeChange = 0.1, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(dark, "Darkness");
        dark.ValueChanged += (_, _) => m.SetTint(Math.Round(dark.Value, 2));
        return Framed("Appearance", "How the widgets look on your desktop.",
            O.CardOf(O.Stack(O.Title("Look"),
                O.Pick("Every widget", [(false, "Detailed"), (true, "Simple")], s.SimpleLook, m.SetSimpleLook, "Simple shows one big number or shape per widget. Click a widget for the rest."),
                O.Pick("Lettering of the simple look", SimpleFont.All.Select(f => (f.Id, f.Title)), s.SimpleFont, m.SetSimpleFont))),
            O.CardOf(O.Stack(O.Title("Glass"),
                O.Setting("Darkness", "Lighter glass shows more of your wallpaper. Darker glass is easier to read on busy wallpapers.", dark))),
            O.CardOf(O.Stack(O.Title("Layout"),
                O.Setting("Clean Up", m.ArrangeNote ?? "Lines every widget up on a grid with even gaps, each near where it is now.", CleanUp(m)),
                O.Toggle("Snap to grid", s.SnapToGrid, on => { s.SnapToGrid = on; s.Save(); }, "A widget you drag settles into the nearest free spot."),
                O.Toggle("Lock positions", s.Locked, on => { s.Locked = on; s.Save(); }),
                O.Setting("Start over", "Puts every widget back along the right side of your main screen.", O.Button("Reset layout", m.ResetLayout)))));
    }

    public static UIElement CleanUp(WidgetManager m) => W.Line(6, O.Button("Clean Up", () => m.Arrange(Arrangement.Nearest)), O.Button("Center", () => m.Arrange(Arrangement.Centered)),
        O.Button("Left", () => m.Arrange(Arrangement.Left)), O.Button("Right", () => m.Arrange(Arrangement.Right)), m.CanUndo ? O.Button("Undo", m.Undo) : null);

    // ---- General

    private static UIElement General(WidgetManager m) => Framed("General", "How Glass Widgets starts and where you find it.",
        O.CardOf(O.Stack(
            O.Toggle("Start with Windows", !AppPaths.IsTemporary && App.StartsWithWindows, on => App.StartsWithWindows = on, "Your widgets come back after you restart. No window opens."),
            O.Setting("The tray icon", "Click it to open this window. Right-click it to turn widgets on and off. Windows may keep it behind the small arrow by the clock.", new Border()))),
        O.CardOf(W.Split(W.Stack(3, O.Title("Glass Widgets"), O.Note($"Version {typeof(App).Assembly.GetName().Version?.ToString(3)}"), O.Note("Your data stays on your devices.")),
            O.Button("Open data folder", () => OpenIn.Folder(AppPaths.Data)), O.Button("Quit", () => Application.Current.Shutdown()))));

    // ---- Offscreen pictures of every page

    public static void Pages(string dir, Action<FrameworkElement, string, double> save, Action<string> problem)
    {
        using var m = new WidgetManager(new AppSettings { Version = 2 });
        foreach (var (id, _, _) in AllPages)
        {
            try
            {
                var page = new Border { Child = Make(id, m), Padding = new Thickness(28), Background = O.Page, Width = 830 };
                var w = Offscreen.Host(page);
                save(page, Path.Combine(dir, id + ".png"), 1.25);
                w.Close();
            }
            catch (Exception e) { problem($"{id}: {e}"); }
        }
    }
}

/// <summary>A page that's made again whenever widgets or their layout change.</summary>
internal sealed class LivePage : ContentControl
{
    public LivePage(WidgetManager m, Func<UIElement> make)
    {
        Focusable = false;
        var late = false;
        void Fill()
        {
            // Not under a slider that's being dragged or a menu that's open; right after instead.
            if (Mouse.Captured is DependencyObject held && IsAncestorOf(held)) { late = true; return; }
            late = false;
            Content = make();
        }
        AddHandler(LostMouseCaptureEvent, new MouseEventHandler((_, _) => { if (late) Dispatcher.BeginInvoke(Fill); }), true);
        Loaded += (_, _) => m.Changed += Fill;
        Unloaded += (_, _) => m.Changed -= Fill;
        Content = make();
    }
}

/// <summary>Every widget with a preview, a switch and what it needs. Search and filters on top.</summary>
internal sealed class WidgetsPage : StackPanel
{
    private readonly WidgetManager _m;
    private readonly StackPanel _list = new();
    private readonly WrapPanel _filters = new();
    private readonly ContentControl _tools = new() { Focusable = false };
    private readonly TextBlock _count = Ui.Text("", 12, Ui.Secondary);
    private readonly Dictionary<string, Card> _cards = [];
    private string _search = "", _filter = "all";

    public WidgetsPage(WidgetManager m)
    {
        _m = m;
        var search = O.Field($"Search {FeatureRegistry.InOrder.Count()} widgets", onChange: t => { _search = t; Fill(); });
        search.Width = 230;
        search.HorizontalAlignment = HorizontalAlignment.Left;
        Children.Add(MainWindow.Framed("Widgets", "Choose what sits on your desktop. Drag a widget there to move it.", W.Split(search, _tools), _filters, _count, _list));
        Loaded += (_, _) => { m.Changed += Changed; };
        Unloaded += (_, _) => { m.Changed -= Changed; };
        Changed();
        Fill();
    }

    private void Changed()
    {
        var n = FeatureRegistry.InOrder.Count(f => _m.IsOn(f.Kind));
        _count.Text = _m.ArrangeNote ?? (n == 0 ? "None on your desktop" : $"{n} on your desktop");
        _tools.Content = W.Line(6, O.Choice([(false, "Detailed"), (true, "Simple")], _m.Settings.SimpleLook, _m.SetSimpleLook, "Look"), O.Button("Clean Up", () => _m.Arrange(Arrangement.Nearest)), _m.CanUndo ? O.Button("Undo", _m.Undo) : null);
        foreach (var c in _cards.Values) c.Update();
    }

    private bool Matches(Feature f)
    {
        var text = $"{f.Spec.Title} {f.Spec.Summary} {WidgetCatalog.TitleOf(f.Spec.Category)}";
        return _search.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(w => text.Contains(w, StringComparison.CurrentCultureIgnoreCase))
            && (_filter == "all" || (_filter == "on" ? _m.IsOn(f.Kind) : f.Spec.Category.ToString() == _filter));
    }

    private void Fill()
    {
        _filters.Children.Clear();
        foreach (var (id, title) in new[] { ("all", "All"), ("on", "On") }.Concat(Enum.GetValues<Category>().Select(c => (c.ToString(), WidgetCatalog.TitleOf(c)))))
        {
            var on = _filter == id;
            var b = W.Flat(Ui.Text(title, 11.5, on ? Ui.Ink : Ui.White(0.8), FontWeights.SemiBold), () => { _filter = id; Fill(); }, title);
            b.Background = on ? Ui.White(0.92) : Ui.White(0.09);
            b.Padding = new Thickness(11, 0, 11, 1);
            b.Height = 24;
            b.Margin = new Thickness(0, 0, 6, 6);
            _filters.Children.Add(b);
        }
        _list.Children.Clear();
        var any = false;
        foreach (var group in FeatureRegistry.InOrder.Where(Matches).GroupBy(f => f.Spec.Category).OrderBy(g => g.Key))
        {
            any = true;
            var title = Ui.Text(WidgetCatalog.TitleOf(group.Key), 15, null, FontWeights.SemiBold);
            title.Margin = new Thickness(0, _list.Children.Count > 0 ? 14 : 0, 0, 10);
            _list.Children.Add(title);
            var wrap = new CardGrid();
            foreach (var f in group)
            {
                if (!_cards.TryGetValue(f.Kind, out var card)) _cards[f.Kind] = card = new Card(_m, f);
                (card.Parent as Panel)?.Children.Remove(card);
                wrap.Children.Add(card);
            }
            _list.Children.Add(wrap);
        }
        if (!any) _list.Children.Add(O.Text(_filter == "on" && _search.Length == 0 ? "No widgets are on yet." : $"No widget matches “{_search}”."));
    }

    /// <summary>As many cards side by side as fit, sharing the whole width. Cards in a row are equally tall.</summary>
    private sealed class CardGrid : Panel
    {
        private const double Least = 240, Gap = 14;

        private static (int Across, double Width) Fit(double width)
        {
            if (!double.IsFinite(width)) return (3, Least);
            var n = Math.Max(1, (int)((width + Gap) / (Least + Gap)));
            return (n, Math.Max(0, (width - Gap * (n - 1)) / n));
        }

        private IEnumerable<(UIElement[] Cards, double Height)> Rows(int across) =>
            InternalChildren.Cast<UIElement>().Chunk(across).Select(r => (r, r.Max(c => c.DesiredSize.Height)));

        protected override Size MeasureOverride(Size available)
        {
            var (n, w) = Fit(available.Width);
            foreach (UIElement c in InternalChildren) c.Measure(new Size(w, double.PositiveInfinity));
            return new Size(n * w + Gap * (n - 1), Rows(n).Sum(r => r.Height + Gap));
        }

        protected override Size ArrangeOverride(Size final)
        {
            var (n, w) = Fit(final.Width);
            var y = 0.0;
            foreach (var (cards, height) in Rows(n))
            {
                for (var i = 0; i < cards.Length; i++) cards[i].Arrange(new Rect(i * (w + Gap), y, w, height));
                y += height + Gap;
            }
            return final;
        }
    }

    private sealed class Card : Border
    {
        private const double Scale = 0.62;
        private readonly WidgetManager _m;
        private readonly Feature _f;
        private readonly Border _preview = new() { Height = 138, CornerRadius = new CornerRadius(13, 13, 0, 0), ClipToBounds = true, Background = Offscreen.Backdrop };
        private readonly CheckBox _switch;
        private (bool On, bool Simple)? _shown;

        public Card(WidgetManager m, Feature f)
        {
            (_m, _f) = (m, f);
            Background = O.Card;
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(14);
            _switch = O.Switch(m.IsOn(f.Kind), on => m.SetOn(f.Kind, on), f.Spec.Title);
            var name = W.Line(8, Icons.Make(Icons.Of(f.Kind), 13, Ui.Secondary), Ui.Text(f.Spec.Title, 13, null, FontWeights.SemiBold));
            var head = W.Split(name, f.Options != null ? W.IconButton("gear", $"{f.Spec.Title} options", () => OptionsWindow.Show(f), 13) : null, _switch);
            var summary = O.Text(f.Spec.Summary, 12);
            summary.MinHeight = summary.LineHeight * 2;
            var needs = new WrapPanel { MinHeight = 22 };
            foreach (var n in f.Spec.Needs) needs.Children.Add(Badge(n, n.Id == "school" ? ((Features.School.SchoolWorkStore)f.Shared).Connection != null : n.NeededKey is { } k && Secrets.Has(k)));
            if (f.Spec.Needs.Any(n => n.NeededTool != null) && !AppPaths.IsTemporary) FindTools(needs);
            Child = W.Stack(0, _preview, new Border { Padding = new Thickness(13, 11, 13, 11), Child = W.Stack(7, head, summary, needs) });
            Loaded += (_, _) => Update();
        }

        /// <summary>In the background: a folder on the PATH can be on a network drive that takes seconds to answer.</summary>
        private async void FindTools(WrapPanel badges)
        {
            var needs = _f.Spec.Needs;
            var found = await Task.Run(() => needs.Select(n => n.NeededTool is { } t && Shell.Which(t.Id) != null).ToList());
            for (var i = 0; i < needs.Length; i++) if (found[i]) { badges.Children.RemoveAt(i); badges.Children.Insert(i, Badge(needs[i], true)); }
        }

        private Border Badge(Need n, bool ready)
        {
            var words = Ui.Text(ready ? $"{n.NeededKey?.Title ?? n.NeededTool?.Title ?? "Your school"} is ready" : n.Title, 10.5, ready ? O.Good : Ui.Secondary, FontWeights.SemiBold);
            Action? go = ready ? null : n.NeededTool is { } tool ? () => OpenIn.Url(tool.Website) : n.NeededKey != null || n.Id is "signIn" or "school" ? () => App.ShowMain("accounts")
                : n.Id == "paired" ? App.ShowDevices : _f.Options != null ? () => OptionsWindow.Show(_f) : null;
            return new Capsule { Child = go == null ? words : W.Flat(words, go, n.Title), Background = Ui.White(0.07), Padding = new Thickness(8, 2, 8, 3), Margin = new Thickness(0, 0, 5, 4) };
        }

        public void Update()
        {
            var now = (_m.IsOn(_f.Kind), _m.Settings.IsSimple(_f.Kind));
            _switch.IsChecked = now.Item1;
            BorderBrush = Ui.White(now.Item1 ? 0.3 : 0.07);
            if (_shown == now || !IsLoaded) return;
            _shown = now;
            // Off, it shows made-up data: the real thing would need its accounts and tools.
            var glass = new GlassPanel((now.Item2 ? 1 : _f.Spec.Columns) * DesktopGrid.Step - DesktopGrid.Gap, DesktopGrid.Unit, now.Item2, _m.Settings.Tint);
            glass.Holder.Child = now.Item2 ? _f.Simple(!now.Item1) : _f.Detailed(!now.Item1);
            glass.LayoutTransform = new ScaleTransform(Scale, Scale);
            glass.IsHitTestVisible = false;
            glass.HorizontalAlignment = HorizontalAlignment.Center;
            glass.VerticalAlignment = VerticalAlignment.Center;
            glass.Opacity = now.Item1 ? 1 : 0.8;
            _preview.Child = glass;
        }
    }
}

/// <summary>Sign-ins and keys. Cards come from the widgets that need them.</summary>
internal sealed class AccountsPage : StackPanel
{
    private static readonly Lazy<List<IAccountCard>> Cards = new(() =>
        [.. typeof(AccountsPage).Assembly.GetTypes().Where(t => typeof(IAccountCard).IsAssignableFrom(t) && t is { IsClass: true, IsAbstract: false }).Select(t => (IAccountCard)Activator.CreateInstance(t, true)!).OrderBy(c => c.Order)]);

    public AccountsPage()
    {
        var all = new List<UIElement>();
        foreach (var card in Cards.Value)
        {
            var holder = new ContentControl { Focusable = false };
            void Fill() => holder.Content = card.Build();
            Loaded += (_, _) => { card.Changed += Fill; Secrets.Changed += Post; };
            Unloaded += (_, _) => { card.Changed -= Fill; Secrets.Changed -= Post; };
            void Post() => AppHost.Post(Fill);
            Fill();
            all.Add(O.CardOf(holder, 18));
        }
        all.Add(O.CardOf(new KeysList(), 18));
        Children.Add(MainWindow.Framed("Accounts", "Sign-ins and keys for the widgets that need them. They're encrypted for your Windows account and stay on this PC.", [.. all]));
    }
}

/// <summary>Keys the person pastes: a row per service, opened to type in.</summary>
internal sealed class KeysList : ContentControl
{
    private string? _open;

    public KeysList()
    {
        Focusable = false;
        Loaded += (_, _) => Secrets.Changed += Post;
        Unloaded += (_, _) => Secrets.Changed -= Post;
        Fill();
    }

    private void Post() => AppHost.Post(Fill);

    private void Fill()
    {
        var rows = new List<UIElement?> { O.Title("Keys"), O.Note("Only for the widgets named. Each key is only sent to its own service.") };
        foreach (var k in ServiceKey.All)
        {
            var has = Secrets.Has(k);
            rows.Add(new Border { Height = 1, Background = Ui.White(0.07) });
            var words = W.Stack(2, Ui.Text(k.Title, 13, null, FontWeights.SemiBold), O.Note(k.Detail));
            rows.Add(W.Split(words, has ? O.Pill("Saved", true) : null, has && _open != k.Id ? O.Button("Remove", () => Secrets.Remove(k)) : null,
                O.Button(_open == k.Id ? "Cancel" : has ? "Replace" : "Add", () => { _open = _open == k.Id ? null : k.Id; Fill(); })));
            if (_open == k.Id) rows.Add(Form(k));
        }
        Content = W.Stack(11, [.. rows]);
    }

    private StackPanel Form(ServiceKey k)
    {
        var read = new Dictionary<string, Func<string>>();
        var fields = new List<UIElement?>();
        var note = O.Note("");
        note.Visibility = Visibility.Collapsed;
        foreach (var f in k.Fields)
        {
            Control box;
            if (f.Secret) { var p = O.Secret(f.Label); read[f.Id] = () => p.Password; box = p; }
            else { var t = O.Field(f.Placeholder, f.Id == "key" ? "" : Secrets.Get(k)?.GetValueOrDefault(f.Id) ?? ""); read[f.Id] = () => t.Text; box = t; }
            AutomationProperties.SetName(box, f.Label);
            box.Width = 330;
            fields.Add(O.Setting(f.Label + (f.Optional ? " (optional)" : ""), null, box));
        }
        fields.Add(note);
        fields.Add(W.Split(O.Link("Get a key", () => OpenIn.Url(k.Page)), O.Button("Save", () =>
        {
            var values = read.ToDictionary(r => r.Key, r => r.Value().Trim());
            var missing = k.Fields.FirstOrDefault(f => !f.Optional && values[f.Id].Length == 0);
            var bad = missing != null ? $"{missing.Label} is empty." : values.TryGetValue("host", out var host) && Secrets.Server(host, "x") == null ? "That server address can't be used. It has to start with https." : null;
            if (bad == null && Secrets.Set(k, values)) { _open = null; Fill(); return; }
            note.Text = bad ?? "Couldn't save it. Try again.";
            note.Foreground = Ui.Alert;
            note.Visibility = Visibility.Visible;
        }, primary: true)));
        return W.Stack(9, [.. fields]);
    }
}
