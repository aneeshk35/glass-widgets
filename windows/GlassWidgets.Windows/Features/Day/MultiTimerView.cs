using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using GlassWidgets.Features.Day;
using Item = GlassWidgets.Features.Day.MultiTimerStore.Item;

namespace GlassWidgets.Windows.Features.Day;

/// <summary>One timer: a small ring, its name, what's left and two buttons. Made once and then only counted down.</summary>
internal sealed class TimerLine
{
    private readonly Item _item;
    private readonly RingGauge? _ring;
    private readonly TextBlock _time;
    public FrameworkElement Element { get; }

    public TimerLine(MultiTimerStore store, Item item, DateTime now)
    {
        _item = item;
        var done = item.Finished != null;
        FrameworkElement mark;
        if (done) mark = Icons.Make("bell", 11, Ui.Alert);
        else { mark = _ring = W.Ring(0, 14, 2.5); _ring.Opacity = item.End == null ? 0.5 : 1; }
        mark.Width = 14;
        mark.Margin = new Thickness(0, 0, 8, 0);
        var name = Ui.Text(item.Title, 12, done || item.End != null ? Ui.Primary : Ui.Secondary, FontWeights.SemiBold);
        name.VerticalAlignment = VerticalAlignment.Center;
        var left = new DockPanel { Children = { mark, name } };
        _time = W.Number("", 12.5, done ? Ui.Alert : item.End == null ? Ui.Tertiary : Ui.Primary);
        var main = done ? W.IconButton("refresh", $"Start {item.Title} again", () => store.Restart(item.Id), 9.5)
            : W.IconButton(item.End == null ? "play" : "pause", $"{(item.End == null ? "Resume" : "Pause")} {item.Title}", () => store.PauseOrResume(item.Id), 9.5);
        var row = W.Split(left, _time, W.Line(2, main, W.IconButton("x", $"{(done ? "Clear" : "Delete")} {item.Title}", () => store.Remove(item.Id), 9)));
        row.Height = 20;
        Element = row;
        Show(now);
    }

    public void Show(DateTime now)
    {
        var left = _item.SecondsLeft(now);
        _time.Text = _item.Finished != null ? MultiTimerStore.DoneText(_item, now) : DayCountdown.Text(left);
        if (_ring == null) return;
        _ring.Value = _item.Length > 0 ? left / _item.Length : 0;
        _ring.InvalidateVisual();
    }
}

/// <summary>Timers that count down by themselves, as often as they need to.</summary>
internal sealed class TimerList(MultiTimerStore store, int most) : FeatureView<MultiTimerStore>(store)
{
    private List<Item> _items = [];
    private List<TimerLine> _lines = [];
    private StackPanel? _panel;

    // Every second while one runs, and every minute for "Done 5m ago".
    protected override TimeSpan? Tick => Store.Still != null ? null : Store.NextTick ?? (_items.Any(i => i.Finished != null) ? TimeSpan.FromMinutes(1) : null);

    protected override UIElement Build()
    {
        var now = Store.Still ?? DateTime.UtcNow;
        var items = MultiTimerStore.Shown(Store.Items, most);
        if (_panel != null && items.SequenceEqual(_items)) { foreach (var l in _lines) l.Show(now); return _panel; }
        _items = items;
        _lines = [.. items.Select(i => new TimerLine(Store, i, now))];
        return _panel = W.Stack(0, [.. _lines.Select(l => l.Element)]);
    }
}

internal sealed class MultiTimerView : FeatureView<MultiTimerStore>
{
    private const int MaxRows = 4;
    private readonly Border _top = new(), _body = new();
    private readonly TimerList _list;
    private readonly DockPanel _root;
    private string? _problem;

    public MultiTimerView(MultiTimerStore store) : base(store)
    {
        _list = new TimerList(store, MaxRows) { Margin = new Thickness(0, 5, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        TextBox? field = null;
        field = W.Field("tea 4m, 10:30, 1h 20m deploy", text =>
        {
            if (text.Trim().Length == 0) return;
            switch (Store.Add(text))
            {
                case MultiTimerStore.Added.Yes: field!.Text = ""; break;
                case MultiTimerStore.Added.Full: Say("Remove a timer first"); break;
                default: Say("Add a time, like 4m"); break;
            }
        });
        field.TextChanged += (_, _) => { if (_problem != null) Say(null); };
        _root = DayUi.Dock(_top, field, _body);
    }

    private void Say(string? problem) { _problem = problem; Queue(); }

    protected override UIElement Build()
    {
        var more = Store.Items.Count - MaxRows;
        _top.Child = W.HeaderNamed("Timers", Icons.Of("multiTimer"), _problem != null ? Ui.Text(_problem, 10.5, Ui.Alert) : more > 0 ? DayUi.Link($"+{more} more", () => DayUi.OpenOptions(Store), "See them all") : null);
        if (Store.Items.Count > 0) { if (_body.Child != _list) _body.Child = _list; return _root; }
        var chips = W.Line(6, [.. new[] { "5m", "10m", "25m", "1h" }.Select(t => W.Chip(t, () => Store.Add(t), tip: $"Start a timer for {t}"))]);
        var start = W.Stack(8, Ui.Text("Start one now, or type your own", 12, Ui.Secondary), chips);
        start.VerticalAlignment = VerticalAlignment.Center;
        _body.Child = start;
        return _root;
    }
}

internal static class MultiTimerOptions
{
    public static UIElement Make(MultiTimerStore store) => O.Stack(
        store.Items.Count > 0 ? DayUi.Scroll(new TimerList(store, MultiTimerStore.Most), 190) : null,
        store.Items.Count > 0 ? DayUi.Divider() : null,
        O.Toggle("Ring when a timer ends", store.Sound, store.SetSound, "Beside the notification, and also while Do not disturb hides it"),
        O.Note("Type a name and a length in any order: tea 4m, 90s, 1h20, 10:30. A number by itself is minutes."),
        O.Note("Timers keep time while your PC sleeps, but can only ring once it's awake."));
}
