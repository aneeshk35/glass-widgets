using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace GlassWidgets.Windows;

/// <summary>
/// The detailed look of a widget. Build() returns the whole content from what the store holds now; it's called again
/// whenever the store changes (or every Tick), so it must be quick, free of side effects and never block.
/// </summary>
internal abstract class FeatureView : ContentControl
{
    protected FeatureView(WidgetStore store)
    {
        Data = store;
        Focusable = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        Loaded += (_, _) =>
        {
            if (_live) return;
            _live = true;
            Data.Changed += Queue;
            Rebuild();
        };
        Unloaded += (_, _) => { _live = false; Data.Changed -= Queue; _ticker?.Stop(); };
        AddHandler(LostMouseCaptureEvent, new MouseEventHandler((_, _) => { if (_held) { _held = false; Queue(); } }), true);
    }

    protected WidgetStore Data { get; }

    protected abstract UIElement Build();
    /// <summary>Redraw this often by itself, for countdowns. Read again after every redraw; null for never.</summary>
    protected virtual TimeSpan? Tick => null;

    private readonly Dictionary<string, FrameworkElement> _kept = [];
    private readonly HashSet<string> _asked = [];
    private bool _live, _queued, _held;
    private DispatcherTimer? _ticker;

    /// <summary>
    /// An element that survives redraws, made once per key: text fields, and buttons with a state of their own.
    /// Change it (its text, say) after getting it, not in `make`.
    /// </summary>
    protected T Keep<T>(string key, Func<T> make) where T : FrameworkElement
    {
        if (!_kept.TryGetValue(key, out var e) || e is not T) _kept[key] = e = make();
        switch (e.Parent)
        {
            case Panel p: p.Children.Remove(e); break;
            case Decorator d: d.Child = null; break;
            case ContentControl c: c.Content = null; break;
        }
        return (T)e;
    }

    /// <summary>For anything that can't be undone: the first click asks, a second one within a few seconds does it.</summary>
    protected Button Confirm(string key, string title, Action action, string sure = "Sure?", string? tip = null)
    {
        key = "confirm." + key;
        _asked.Add(key);
        var b = Keep(key, () =>
        {
            var chip = W.Chip(title, () => { }, tip: tip);
            DateTime? armed = null;
            chip.Click += (_, _) =>
            {
                var state = (ConfirmState)chip.Tag;
                if (armed is { } since)
                {
                    // Longer than a double-click, whose second half isn't an answer to a question nobody has read yet.
                    if ((DateTime.UtcNow - since).TotalSeconds < 0.7) return;
                    armed = null;
                    Show(chip, state.Title, false);
                    state.Action();
                    return;
                }
                var now = DateTime.UtcNow;
                armed = now;
                Show(chip, state.Sure, true);
                W.Later(3.5, () => { if (armed == now) { armed = null; Show(chip, ((ConfirmState)chip.Tag).Title, false); } });
            };
            return chip;
        });
        if (b.Tag is ConfirmState old && b.Content is TextBlock words && words.Text == old.Title) words.Text = title;
        // The newest action, so a button kept from an earlier drawing never acts on what was there then.
        b.Tag = new ConfirmState(title, sure, action);
        return b;

        static void Show(Button chip, string text, bool lit)
        {
            chip.Background = lit ? Ui.White(0.9) : Ui.Chip;
            var label = (TextBlock)chip.Content;
            label.Text = text;
            label.Foreground = lit ? Ui.Ink : Ui.Primary;
        }
    }

    private sealed record ConfirmState(string Title, string Sure, Action Action);

    /// <summary>Redraws soon. Several requests in one go are one redraw.</summary>
    public void Queue()
    {
        if (_queued) return;
        _queued = true;
        Dispatcher.BeginInvoke(() => { _queued = false; if (_live) Rebuild(); });
    }

    public void Rebuild()
    {
        // Replacing a button while it's being pressed would swallow the click, so wait for the release.
        if (Mouse.Captured is DependencyObject held && held != this && IsAncestorOf(held)) { _held = true; return; }
        var typing = _kept.Values.FirstOrDefault(k => k.IsKeyboardFocused);
        UIElement content;
        _asked.Clear();
        try { content = Build(); }
        catch (Exception e) { Log.Error(GetType().Name, e); Broken = e; content = W.Hint("This widget hit a problem. It tries again by itself."); }
        if (!ReferenceEquals(Content, content)) Content = content;
        // Buttons of rows that are gone: their keys hold process ids and the like, so they'd pile up for as long as the app runs.
        foreach (var gone in _kept.Keys.Where(k => k.StartsWith("confirm.", StringComparison.Ordinal) && !_asked.Contains(k)).ToList()) _kept.Remove(gone);
        if (typing is { IsKeyboardFocused: false }) typing.Focus();
        _ticker?.Stop();
        if (!_live || Tick is not { } every) return;
        _ticker ??= NewTicker();
        _ticker.Interval = every;
        _ticker.Start();
    }

    /// <summary>What Build threw last, for the self-test.</summary>
    public Exception? Broken { get; private set; }

    private DispatcherTimer NewTicker()
    {
        var t = new DispatcherTimer();
        t.Tick += (_, _) => { if (AppHost.AnyVisible) Rebuild(); };
        return t;
    }
}

/// <summary>A FeatureView that knows its store's type.</summary>
internal abstract class FeatureView<TStore>(TStore store) : FeatureView(store) where TStore : WidgetStore
{
    protected TStore Store { get; } = store;
}

/// <summary>One widget: how to make its data, its view and its options.</summary>
internal sealed class Feature(string kind, Func<bool, WidgetStore> store, Func<WidgetStore, FeatureView> view, Func<UIElement>? options = null)
{
    private WidgetStore? _shared, _sample;

    public string Kind { get; } = kind;
    public WidgetSpec Spec { get; } = WidgetCatalog.Find(kind) ?? throw new ArgumentException("unknown widget " + kind);
    public WidgetStore Shared => _shared ??= store(false);
    /// <summary>Made-up data, for the gallery and offscreen drawings.</summary>
    public WidgetStore Sample => _sample ??= store(true);
    /// <summary>What's shown from the widget's right-click menu and the gear on its card. Made fresh each time.</summary>
    public Func<UIElement>? Options { get; } = options;

    public FeatureView Detailed(bool sample) => view(sample ? Sample : Shared);
    public GlanceView Simple(bool sample) => new(sample ? Sample : Shared);

    /// <summary>A widget whose store is only its own: `new Feature.Of&lt;ClockStore&gt;(...)`.</summary>
    public static Feature Of<TStore>(string kind, Func<bool, TStore> store, Func<TStore, FeatureView> view, Func<TStore, UIElement>? options = null) where TStore : WidgetStore
    {
        Feature? me = null;
        return me = new Feature(kind, store, s => view((TStore)s), options == null ? null : () => options((TStore)me!.Shared));
    }
}

/// <summary>A few related widgets. Give it a parameterless constructor; it's found by itself.</summary>
internal interface IFeatureGroup
{
    IEnumerable<Feature> Features { get; }
}

internal static class FeatureRegistry
{
    private static readonly Lazy<Dictionary<string, Feature>> All = new(() =>
        typeof(FeatureRegistry).Assembly.GetTypes().Where(t => typeof(IFeatureGroup).IsAssignableFrom(t) && t is { IsClass: true, IsAbstract: false })
            .SelectMany(t => ((IFeatureGroup)Activator.CreateInstance(t, true)!).Features).ToDictionary(f => f.Kind));

    public static Feature? Find(string kind) => All.Value.GetValueOrDefault(kind);
    /// <summary>In the catalog's order.</summary>
    public static IEnumerable<Feature> InOrder => WidgetCatalog.All.Select(s => Find(s.Id)).OfType<Feature>();
}
