using System;
using System.Windows;
using System.Windows.Controls;
using GlassWidgets.Features.Day;
using Phase = GlassWidgets.Features.Day.FocusSessionStore.Phase;

namespace GlassWidgets.Windows.Features.Day;

internal sealed class FocusSessionView : FeatureView<FocusSessionStore>
{
    private readonly Border _top = new(), _lengths = new(), _start = new();
    private readonly TextBox _field;
    private readonly UIElement _setup;
    private string _task;

    // The running look is made once per state, then only counted down.
    private (Phase, bool, string)? _shown;
    private UIElement? _running;
    private RingGauge? _ring;
    private TextBlock? _time;

    public FocusSessionView(FocusSessionStore store) : base(store)
    {
        _task = store.Current.Task;
        _field = W.Field("Name your task", Store.Start, _task);
        _field.MaxLength = 200;
        _setup = W.Frame(_top, W.Stack(12, _field, _lengths, _start), 10);
    }

    // "3 today" goes at midnight, which a minute's look notices.
    protected override TimeSpan? Tick => Store.IsSample ? null : Store.NextTick ?? (Store.Current.Phase == Phase.Idle ? TimeSpan.FromMinutes(1) : null);

    protected override UIElement Build() => Store.Current.Phase == Phase.Idle ? Setup() : Running();

    private UIElement Setup()
    {
        (_shown, _running) = (null, null);
        if (_task != Store.Current.Task) _field.Text = _task = Store.Current.Task;
        var c = Store.Chosen;
        var custom = c.Minutes is not (25 or 50);
        var today = Store.Today(DateTime.UtcNow);
        _top.Child = W.HeaderNamed("Focus", Icons.Of("focusSession"), today > 0 ? W.Quiet($"{today} today") : null);
        Button Length(int minutes, bool chosen, string? tip = null) => W.Chip($"{minutes}", () => Store.Choose(Store.Chosen with { Minutes = minutes }), prominent: chosen, tip: tip ?? $"{minutes} minutes");
        _lengths.Child = W.Line(5, Length(25, c.Minutes == 25), Length(50, c.Minutes == 50), Length(c.Custom, custom, "Your own length. Change it with the buttons below or in the options."), Ui.Text("min", 10.5, Ui.Tertiary));
        var problem = Store.CommandProblem == null ? null : Icons.Make("warning", 11, Ui.Alert);
        if (problem != null) problem.ToolTip = $"Your command for the {Store.CommandProblem} didn't run";
        void Step(int by) { var next = FocusSessionStore.Step(Store.Chosen.Custom, by); Store.Choose(Store.Chosen with { Custom = next, Minutes = next }); }
        _start.Child = W.Split(W.Chip("Start", () => Store.Start(_field.Text), "play"), problem,
            custom ? W.Line(2, W.IconButton("minus", "Five minutes less", () => Step(-5)), W.IconButton("plus", "Five minutes more", () => Step(5))) : null);
        return _setup;
    }

    private UIElement Running()
    {
        var s = Store.Current;
        _task = s.Task;
        if (_field.Text != s.Task) _field.Text = s.Task;
        if (_running == null || _shown != (s.Phase, s.Paused, s.Task)) { _shown = (s.Phase, s.Paused, s.Task); _running = Make(s); }
        var left = s.SecondsLeft(DateTime.UtcNow);
        _time!.Text = DayCountdown.Text(left);
        _ring!.Value = s.Span > 0 ? left / s.Span : 0;
        _ring.InvalidateVisual();
        return _running;
    }

    private UIElement Make(FocusSessionStore.Session s)
    {
        _ring = W.Ring(0, 106, 4.5);
        _time = Ui.Text("", 25, null, FontWeights.Light, Ui.Display);
        var fit = DayUi.Shrink(_time, HorizontalAlignment.Center);
        fit.MaxWidth = 80;
        var press = W.Flat(Icons.Make(s.Paused ? "play" : "pause", 12, Ui.Secondary), Store.PauseOrResume, s.Paused ? "Resume" : "Pause");
        (press.Width, press.Height) = (34, 20);
        var inside = W.Stack(3, fit, press);
        inside.VerticalAlignment = VerticalAlignment.Center;
        inside.Margin = new Thickness(0, 9, 0, 0);
        var circle = new Grid { Width = 106, Height = 106, Children = { _ring, inside } };
        var label = Ui.Text(s.Phase == Phase.Rest ? "Break" : s.Task.Length == 0 ? "Focus" : s.Task, 12, s.Paused ? Ui.Secondary : Ui.Primary, FontWeights.SemiBold);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        var all = W.Stack(6, circle, label);
        all.VerticalAlignment = VerticalAlignment.Center;
        var end = W.IconButton("x", s.Phase == Phase.Rest ? "Skip the break" : "End this session", Store.Stop, 9);
        (end.HorizontalAlignment, end.VerticalAlignment, end.Margin) = (HorizontalAlignment.Right, VerticalAlignment.Top, new Thickness(0, -5, -5, 0));
        return new Grid { Children = { all, end } };
    }
}

internal static class FocusSessionOptions
{
    public static UIElement Make(FocusSessionStore store)
    {
        var c = store.Chosen;
        void Length(int by)
        {
            var now = store.Chosen;
            var next = Math.Clamp(now.Custom + by, 1, 180);
            store.Choose(now with { Custom = next, Minutes = now.Minutes == now.Custom ? next : now.Minutes });
        }
        TextBox Command(string name, string text, Func<FocusSessionStore.Choices, string, FocusSessionStore.Choices> set)
        {
            var f = O.Field("PowerShell command", text);
            System.Windows.Automation.AutomationProperties.SetName(f, name);
            // Kept once it's finished, not letter by letter: half a command could be a different one.
            f.LostKeyboardFocus += (_, _) => store.Choose(set(store.Chosen, f.Text.Trim()));
            f.PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) store.Choose(set(store.Chosen, f.Text.Trim())); };
            f.Unloaded += (_, _) => { if (f.Text.Trim() != text) store.Choose(set(store.Chosen, f.Text.Trim())); };
            return f;
        }
        return O.Stack(
            O.Setting("Your own length", $"{c.Custom} minutes", W.Line(6, O.Button("−", () => Length(-1)), O.Button("+", () => Length(1)))),
            O.Toggle("Break afterwards", c.TakesBreak, on => store.Choose(store.Chosen with { TakesBreak = on }), "5 minutes, 10 after a long session, 2 after a short one"),
            O.Toggle("Ring at the end", c.Sound, on => store.Choose(store.Chosen with { Sound = on }), "Beside the notification, and also while Do not disturb hides it"),
            DayUi.Divider(),
            W.Stack(6, O.Text("Run a command at the start"), Command("Command at the start", c.OnStart, (o, t) => o with { OnStart = t })),
            W.Stack(6, O.Text("Run a command at the end"), Command("Command at the end", c.OnEnd, (o, t) => o with { OnEnd = t })),
            store.CommandProblem != null ? O.Text($"Your command for the {store.CommandProblem} didn't run. Try it in a terminal.", 11.5, Ui.Alert) : null,
            O.Note("Windows doesn't let apps turn on Do not disturb. You can do that yourself:"),
            O.Link("Open notification settings", () => OpenIn.Settings("notifications")));
    }
}
