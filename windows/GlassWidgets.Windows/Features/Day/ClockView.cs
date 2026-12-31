using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GlassWidgets.Features.Day;

namespace GlassWidgets.Windows.Features.Day;

internal enum ClockStyle { Digital, Analog, Words }

/// <summary>What the clock looks like. It's here and not with the other data because its simple look is a drawing.</summary>
internal sealed class ClockStore : WidgetStore
{
    public ClockStyle Style { get; private set; }
    public bool Seconds { get; private set; }
    /// <summary>Goes up when the clock itself changed: a new time zone, 12 or 24 hours, waking up.</summary>
    public int Epoch { get; private set; }

    public ClockStore(bool sample) : base(sample, "clock")
    {
        if (sample) return;
        Style = Load("style", ClockStyle.Digital);
        Seconds = Load("seconds", false);
    }

    public override TimeSpan Interval => Never;
    public override TimeSpan GlanceInterval => Seconds && Style == ClockStyle.Analog ? DayClock.ToNextSecond(DateTime.UtcNow) : DayClock.ToNextMinute(DateTime.UtcNow);

    protected override void ActiveChanged(bool active)
    {
        DaySystem.ClockChanged -= Restart;
        if (!active) return;
        DaySystem.Watch();
        DaySystem.ClockChanged += Restart;
        Restart();
    }

    private void Restart() => Publish(() => Epoch++);

    public void SetStyle(ClockStyle s) { Save("style", s); Publish(() => Style = s); }
    public void SetSeconds(bool on) { Save("seconds", on); Publish(() => Seconds = on); }

    public override Glance Glance(DateTime now)
    {
        var date = $"{DayClock.Date(now, "dddd")}, {DayClock.DayMonth(now)}";
        var suffix = DayClock.Suffix(now);
        // The hands and words show the time themselves; the value is then only for screen readers.
        return Style switch
        {
            ClockStyle.Analog => new(DayClock.Full(now), date, Art: new Art.Drawing(() => new ClockFace { Seconds = Seconds, Now = now, Width = 100, Height = 100, Margin = new Thickness(-8) })),
            ClockStyle.Words => new(DayClock.Full(now), date, Art: new Art.Drawing(() => Words(now))),
            _ => new(DayClock.Time(now), date, suffix.Length > 0 ? suffix : null),
        };
    }

    private static Viewbox Words(DateTime now)
    {
        var (lead, hour) = ClockText.Words(DayClock.Local(now));
        var all = W.Stack(-6, lead.Length > 0 ? SimpleFont.Hero(lead, 21, Ui.Secondary) : null, SimpleFont.Hero(hour, 33));
        foreach (FrameworkElement line in all.Children) line.HorizontalAlignment = HorizontalAlignment.Center;
        var fit = DayUi.Shrink(all, HorizontalAlignment.Center);
        // Wider than the square a drawing gets.
        fit.Margin = new Thickness(-26, 0, -26, 0);
        return fit;
    }
}

/// <summary>A plain dial: twelve marks and two hands, and a thin third one when seconds are on.</summary>
internal sealed class ClockFace : FrameworkElement
{
    public bool Seconds { get; init; }
    public DateTime Now { get; init; }

    protected override void OnRender(DrawingContext dc)
    {
        var r = Math.Min(ActualWidth, ActualHeight) / 2;
        if (r <= 0) return;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var small = r < 30;
        var t = DayClock.Local(Now);
        Point At(double turn, double distance) { var a = turn * 2 * Math.PI - Math.PI / 2; return new(center.X + Math.Cos(a) * distance, center.Y + Math.Sin(a) * distance); }
        void Hand(double turn, double from, double to, double width, double opacity) =>
            dc.DrawLine(new Pen(Ui.White(opacity), width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, At(turn, from), At(turn, to));

        dc.DrawEllipse(Ui.White(0.05), null, center, r, r);
        if (!small) for (var i = 0; i < 60; i++) if (i % 5 != 0) Hand(i / 60.0, r * 0.93, r * 0.95, 0.8, 0.22);
        for (var i = 0; i < 12; i++)
        {
            var quarter = i % 3 == 0;
            Hand(i / 12.0, r * (quarter ? 0.82 : 0.87), r * 0.94, small ? 1 : quarter ? 1.8 : 1.2, quarter ? 0.85 : 0.4);
        }
        Hand((t.Hour % 12 + t.Minute / 60.0) / 12, 0, r * 0.5, small ? 2.4 : 4, 0.95);
        Hand(t.Minute / 60.0, 0, r * 0.76, small ? 1.6 : 2.6, 0.95);
        if (Seconds) Hand(t.Second / 60.0, -r * 0.14, r * 0.84, small ? 0.6 : 0.9, 0.6);
        var hub = small ? 1.8 : 3.4;
        dc.DrawEllipse(Ui.Primary, null, center, hub, hub);
        if (!small) dc.DrawEllipse(Ui.Ink, null, center, 1.2, 1.2);
    }
}

internal sealed class ClockView : FeatureView<ClockStore>
{
    private readonly Border _time = new(), _date = new() { VerticalAlignment = VerticalAlignment.Center }, _month = new() { VerticalAlignment = VerticalAlignment.Bottom };
    private readonly DockPanel _root;
    private (DateTime, int, ClockStyle)? _day;

    public ClockView(ClockStore store) : base(store)
    {
        var top = W.Split(_time, _date);
        top.Height = 38;
        _root = DayUi.Dock(top, null, _month);
    }

    protected override TimeSpan? Tick => Store.Seconds && Store.Style != ClockStyle.Words ? DayClock.ToNextSecond(DateTime.UtcNow) : DayClock.ToNextMinute(DateTime.UtcNow);

    protected override UIElement Build()
    {
        var now = DateTime.UtcNow;
        var local = DayClock.Local(now);
        _time.Child = Store.Style switch
        {
            ClockStyle.Analog => new ClockFace { Seconds = Store.Seconds, Now = now, Width = 38, Height = 38, HorizontalAlignment = HorizontalAlignment.Left },
            ClockStyle.Words => Words(local),
            _ => Digits(now),
        };
        // The date and the month stay as they are all day.
        if (_day == (local.Date, Store.Epoch, Store.Style)) return _root;
        _day = (local.Date, Store.Epoch, Store.Style);
        var date = W.Stack(0, Ui.Text(DayClock.Date(now, "ddd"), 10.5, Ui.Secondary, FontWeights.Medium), Ui.Text(Store.Style == ClockStyle.Analog ? DayClock.DayMonth(now, full: true) : DayClock.Date(now, "MMM"), 10.5, null, FontWeights.Medium));
        foreach (FrameworkElement line in date.Children) line.HorizontalAlignment = HorizontalAlignment.Right;
        _date.Child = date;
        _month.Child = Month(ClockText.MonthOf(local));
        return _root;
    }

    private UIElement Digits(DateTime now)
    {
        var time = Ui.Text(DayClock.Time(now), 33, null, FontWeights.Light, Ui.Display);
        time.LineHeight = 38;
        time.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        var suffix = DayClock.Suffix(now);
        TextBlock Small(string t) => Ui.Text(t, 9, Ui.Secondary, FontWeights.Medium);
        var beside = W.Stack(0, suffix.Length > 0 ? Small(suffix) : null, Store.Seconds ? Small(DayClock.Date(now, "ss")) : null);
        return DayUi.Shrink(W.Line(3, time, beside));
    }

    private static UIElement Words(DateTime local)
    {
        var (lead, hour) = ClockText.Words(local);
        return DayUi.Shrink(W.Stack(-3, lead.Length > 0 ? Ui.Text(lead, 13, Ui.Secondary, FontWeights.Light) : null, Ui.Text(hour, 17, null, FontWeights.Light)));
    }

    private static Grid Month(ClockText.Month month)
    {
        var g = new Grid();
        for (var i = 0; i < 7; i++) g.ColumnDefinitions.Add(new ColumnDefinition());
        void Put(UIElement e, int row, int column) { Grid.SetRow(e, row); Grid.SetColumn(e, column); g.Children.Add(e); }
        TextBlock Centered(TextBlock t) { (t.HorizontalAlignment, t.VerticalAlignment, t.TextTrimming) = (HorizontalAlignment.Center, VerticalAlignment.Center, TextTrimming.None); return t; }
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(11) });
        for (var i = 0; i < 7; i++) Put(Centered(Ui.Text(month.Letters[i], 7.5, Ui.Tertiary, FontWeights.SemiBold)), 0, i);
        foreach (var (week, row) in month.Weeks.Select((w, i) => (w, i + 1)))
        {
            g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(month.Weeks.Count > 5 ? 13.5 : 15) });
            for (var i = 0; i < 7; i++)
            {
                if (week[i] is not { } day) continue;
                var today = day == month.Today;
                if (today) { var dot = W.Dot(Ui.White(0.92), 14); dot.HorizontalAlignment = HorizontalAlignment.Center; Put(dot, row, i); }
                Put(Centered(Ui.Text($"{day}", 9, today ? Ui.Ink : Ui.White(0.75), today ? FontWeights.Bold : FontWeights.Normal)), row, i);
            }
        }
        return g;
    }
}

internal static class ClockOptions
{
    public static UIElement Make(ClockStore store)
    {
        var seconds = O.Toggle("Show seconds", store.Seconds, store.SetSeconds, "On the analog dial and the detailed clock");
        seconds.IsEnabled = store.Style != ClockStyle.Words;
        return O.Stack(
            O.Pick("Style", [(ClockStyle.Digital, "Digital"), (ClockStyle.Analog, "Analog"), (ClockStyle.Words, "Words")], store.Style, store.SetStyle),
            seconds,
            O.Note("12 or 24 hour time follows Windows Settings, under Time & language."));
    }
}
