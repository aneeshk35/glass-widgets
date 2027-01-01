using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GlassWidgets.Features.BlockDeck;

namespace GlassWidgets.Windows.Features.BlockDeck;

/// <summary>
/// The widget in every state and size, without opening a window: nothing may fail or be cut off. With a folder in
/// GLASSWIDGETS_PICTURES, the drawings are saved there.
/// </summary>
internal sealed class BlockDeckViewSelfTest : SelfTest
{
    private static readonly (double Width, double Height)[] Sizes = [(164, 164), (253, 164), (342, 164), (431, 253), (520, 253), (342, 342), (698, 342)];

    public override Task Run()
    {
        var done = new TaskCompletionSource();
        var t = new Thread(() =>
        {
            try { Draw(); done.SetResult(); } catch (Exception e) { done.SetException(e); }
            finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return done.Task;
    }

    private void Draw()
    {
        var s = new BlockDeckStore(true).Status!;
        var longest = new BlockDeckLook("long", "The Incredibly Long Name of a Look Somebody Typed Without Ever Stopping to Think", "A category with a long name as well", false, "");
        foreach (var (name, state, status, busy, problem) in new (string, BlockDeckState, BlockDeckStatus?, bool, string?)[]
        {
            ("sample", BlockDeckState.Ready, s, false, null),
            ("dry", BlockDeckState.Ready, s with { Rain = false, Current = "rooftop-rain" }, false, null),
            ("loading", BlockDeckState.Loading, null, false, null),
            ("missing", BlockDeckState.Missing, null, false, null),
            ("busy", BlockDeckState.Ready, s, true, null),
            ("error", BlockDeckState.Ready, s, false, BlockDeckLink.Say(BlockDeckAnswer.SomeLeft, "--toggle")),
            ("update", BlockDeckState.Ready, s, false, BlockDeckLink.Say(BlockDeckAnswer.Unknown, "--next")),
            ("newer", BlockDeckState.Ready, s with { Api = 2 }, false, null),
            ("long", BlockDeckState.Ready, s with { Looks = [longest], Current = "long" }, false, null),
            ("long-error", BlockDeckState.Ready, s with { Looks = [longest], Current = "long" }, false, "BlockDeck is still working on the last thing."),
            ("off", BlockDeckState.Ready, s with { Current = "", Rain = false }, false, null),
            ("empty", BlockDeckState.Ready, s with { Current = "", Rain = false, Looks = [] }, false, null),
            ("gone", BlockDeckState.Ready, s with { Current = "a-look-that-was-deleted" }, false, null),
        })
        {
            var store = new BlockDeckDesk(true);
            store.Show(state, status, busy, problem);
            var row = new WrapPanel { Width = 1500, Background = Offscreen.Backdrop };
            var views = new List<(BlockDeckView View, double Width, double Height)>();
            foreach (var (width, height) in Sizes)
            {
                var glass = new GlassPanel(width, height, false, AppSettings.DefaultTint);
                var view = new BlockDeckView(store);
                glass.Holder.Child = view;
                view.Rebuild();
                row.Children.Add(glass);
                views.Add((view, width, height));
            }
            var simple = new GlassPanel(164, 164, true, AppSettings.DefaultTint);
            var glance = new GlanceView(store);
            simple.Holder.Child = glance;
            glance.Rebuild();
            row.Children.Add(simple);
            row.Measure(new Size(1500, 4000));
            row.Arrange(new Rect(row.DesiredSize));
            row.UpdateLayout();
            Check(glance.Broken == null, $"{name}: the simple look: {glance.Broken?.Message}");
            foreach (var (view, width, height) in views)
            {
                Check(view.Broken == null, $"{name} at {width}x{height}: {view.Broken?.Message}");
                Check(Math.Abs(view.ActualWidth - width) < 1 && Math.Abs(view.ActualHeight - height) < 1, $"{name} fills its glass: {view.ActualWidth}x{view.ActualHeight} of {width}x{height}");
                foreach (var problem2 in Trouble(view, new(0, 0, width, height))) Check(false, $"{name} at {width}x{height}: {problem2}");
                var buttons = Find<Button>(view).ToList();
                Check(status == null ? buttons.Count == (state == BlockDeckState.Missing ? 1 : 0) : buttons.Count(b => System.Windows.Automation.AutomationProperties.GetName(b) != "All looks") == (width < 230 ? 4 : 5), $"{name} at {width}x{height}: {buttons.Count} buttons");
                if (busy) Check(buttons.All(b => !b.IsEnabled), $"{name}: no button works meanwhile");
                Check(buttons.All(b => System.Windows.Automation.AutomationProperties.GetName(b).Length > 0), $"{name}: every button has a name");
            }
            if (Environment.GetEnvironmentVariable("GLASSWIDGETS_PICTURES") is { Length: > 0 } dir) Offscreen.Save(row, Path.Combine(Directory.CreateDirectory(dir).FullName, $"blockDeck-{name}.png"), 1);
        }
    }

    private static IEnumerable<T> Find<T>(DependencyObject d) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = VisualTreeHelper.GetChild(d, i);
            if (c is T t) yield return t;
            foreach (var x in Find<T>(c)) yield return x;
        }
    }

    /// <summary>Words outside the widget or on top of a button, and buttons on top of each other.</summary>
    private static IEnumerable<string> Trouble(FrameworkElement view, Rect room)
    {
        Rect At(FrameworkElement e) => e.TransformToAncestor(view).TransformBounds(new Rect(e.RenderSize));
        room.Inflate(1, 1);
        var buttons = Find<Button>(view).ToList();
        var words = Find<TextBlock>(view).Where(t => t.Text.Length > 0 && !buttons.Any(b => b.IsAncestorOf(t))).ToList();
        var all = buttons.Cast<FrameworkElement>().Concat(words).ToList();
        foreach (var e in all) if (!room.Contains(At(e))) yield return $"{(e as TextBlock)?.Text ?? "a button"} is outside: {At(e)}";
        for (var a = 0; a < all.Count; a++)
            for (var b = a + 1; b < all.Count; b++)
            {
                var both = Rect.Intersect(At(all[a]), At(all[b]));
                if (!both.IsEmpty && both.Width > 1 && both.Height > 1) yield return $"{(all[a] as TextBlock)?.Text ?? "a button"} and {(all[b] as TextBlock)?.Text ?? "a button"} overlap";
            }
    }
}
