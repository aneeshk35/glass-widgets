using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace GlassWidgets.Windows;

/// <summary>
/// Checks and drawings for development, all on made-up data in a temporary folder:
///   --selftest [groups]              every self-test
///   --widget-sheet dir [kinds]       both looks of every widget as pictures
///   --window-preview dir             every page of the app window as a picture
///   --smoke dir [seconds]            the real app with every widget on, for a while, then a picture of the screen
///   --desktop-test dir               widgets between the wallpaper and other windows, with a real mouse (see DesktopTest)
/// Each writes report.txt in dir and ends with 0 when nothing went wrong.
/// </summary>
internal static class Offscreen
{
    private static readonly string[] Modes = ["--selftest", "--widget-sheet", "--window-preview", "--smoke", "--desktop-test"];
    public static bool Handles(string[] args) => Modes.Contains(args[0]);

    private static readonly StringBuilder Report = new();
    private static int _problems;
    private static void Say(string line) { Report.AppendLine(line); Console.WriteLine(line); }
    private static void Problem(string line) { _problems++; Say("FAIL " + line); }

    public static int Run(string[] args)
    {
        AppPaths.UseTemporary(args[0].Trim('-'));
        if (args[0] == "--selftest")
        {
            Secrets.Protector = new Native.DpapiProtector();
            return SelfTests.RunAll([typeof(SelfTests).Assembly, typeof(Offscreen).Assembly], args[1..]).GetAwaiter().GetResult();
        }
        var dir = Directory.CreateDirectory(args.Length > 1 ? args[1] : "out").FullName;
        // The app object without its normal start, except in --smoke.
        var app = new App { Quiet = true };
        app.DispatcherUnhandledException += (_, e) => { Problem($"{e.Exception.GetType().Name}: {e.Exception.Message}\n{e.Exception.StackTrace}"); e.Handled = true; };
        if (args[0] == "--smoke") Smoke(app, dir, args.Length > 2 && int.TryParse(args[2], out var s) ? s : 20);
        else if (args[0] == "--desktop-test") Desktop(app, dir);
        else
        {
            app.Prepare();
            var job = args[0] == "--widget-sheet" ? (Action)(() => Widgets(dir, args.Skip(2).ToHashSet())) : () => MainWindow.Pages(dir, Save, Problem);
            app.Startup += (_, e) => { };
            app.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => { try { job(); } catch (Exception e) { Problem(e.ToString()); } Dispatcher.ExitAllFrames(); });
            Dispatcher.Run();
        }
        foreach (var log in new[] { "error.log" }.Select(AppPaths.File).Where(File.Exists)) Problem("logged:\n" + File.ReadAllText(log));
        Say(_problems == 0 ? "no problems" : $"{_problems} problems");
        File.WriteAllText(Path.Combine(dir, "report.txt"), Report.ToString());
        return _problems == 0 ? 0 : 1;
    }

    // ---- Drawing

    /// <summary>Something like a wallpaper, so the glass has something to sit on.</summary>
    public static Brush Backdrop => new LinearGradientBrush(new GradientStopCollection
        { new(Color.FromRgb(38, 52, 74), 0), new(Color.FromRgb(92, 84, 110), 0.45), new(Color.FromRgb(168, 108, 92), 0.8), new(Color.FromRgb(214, 160, 120), 1) }, new Point(0, 0), new Point(1, 1));

    public static void Save(FrameworkElement e, string path, double scale = 2)
    {
        // Several passes, for content that's made when it's loaded or measured.
        for (var i = 0; i < 3; i++)
        {
            e.Measure(new Size(e.Width > 0 ? e.Width : 4000, e.Height > 0 ? e.Height : 20000));
            e.Arrange(new Rect(e.DesiredSize));
            e.UpdateLayout();
            e.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        }
        var bmp = new RenderTargetBitmap((int)Math.Ceiling(e.ActualWidth * scale), (int)Math.Ceiling(e.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bmp.Render(e);
        var png = new PngBitmapEncoder { Frames = { BitmapFrame.Create(bmp) } };
        using var s = File.Create(path);
        png.Save(s);
    }

    /// <summary>Gives a drawing a window to belong to, far off any screen, so Loaded runs like in the real app. On a canvas, so it can be taller than the screen.</summary>
    public static Window Host(FrameworkElement e)
    {
        var w = new Window { Content = new Canvas { Children = { e } }, Width = 200, Height = 200, WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, Left = -20000, Top = -20000, WindowStartupLocation = WindowStartupLocation.Manual };
        w.Show();
        return w;
    }

    private static void Widgets(string dir, HashSet<string> only)
    {
        var missing = WidgetCatalog.All.Where(s => FeatureRegistry.Find(s.Id) == null).Select(s => s.Id).ToList();
        if (missing.Count > 0) Problem("not built: " + string.Join(", ", missing));
        var features = FeatureRegistry.InOrder.Where(f => only.Count == 0 || only.Contains(f.Kind)).ToList();
        foreach (var f in features)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Background = Backdrop };
            FeatureView detailed = f.Detailed(sample: true);
            var simple = f.Simple(sample: true);
            foreach (var (view, plain) in new (UIElement, bool)[] { (detailed, false), (simple, true) })
            {
                var glass = new GlassPanel((plain ? 1 : f.Spec.Columns) * DesktopGrid.Step - DesktopGrid.Gap, DesktopGrid.Unit, plain, AppSettings.DefaultTint);
                glass.Holder.Child = view;
                row.Children.Add(glass);
            }
            var w = Host(row);
            Save(row, Path.Combine(dir, f.Kind + ".png"));
            if ((detailed.Broken ?? simple.Broken) is { } broken) Problem($"{f.Kind}: {broken}");
            Overflow(f.Kind, detailed);
            w.Close();
            if (f.Options == null) continue;
            var options = OptionsWindow.Content(f);
            var o = Host(options);
            Save(options, Path.Combine(dir, f.Kind + "-options.png"), 1.5);
            o.Close();
        }
        Say($"drew {features.Count} widgets");
        var icons = new WrapPanel { Width = 900, Background = O.Page };
        foreach (var name in Icons.All)
        {
            var cell = W.Stack(4, Icons.Make(name, 22), Ui.Text(name, 9, Ui.Secondary));
            cell.Width = 74; cell.Margin = new Thickness(4, 8, 4, 0);
            ((TextBlock)cell.Children[1]).TextAlignment = TextAlignment.Center;
            icons.Children.Add(cell);
        }
        var i = Host(icons);
        Save(icons, Path.Combine(dir, "_icons.png"), 1.5);
        i.Close();
    }

    /// <summary>Content that needs more height than a widget has is cut off, so it counts as a problem.</summary>
    private static void Overflow(string kind, FeatureView view)
    {
        if (view.Content is not FrameworkElement content) return;
        double w = view.ActualWidth, h = view.ActualHeight;
        void Walk(DependencyObject d)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            {
                var c = VisualTreeHelper.GetChild(d, i);
                if (c is TextBlock { IsVisible: true, ActualHeight: > 0 } t && t.Text.Length > 0)
                {
                    var b = t.TransformToAncestor(view).TransformBounds(new Rect(t.RenderSize));
                    if (b.Bottom > h + 3 || b.Right > w + 3 || b.Left < -3 || b.Top < -3) Problem($"{kind}: \"{t.Text}\" is outside the widget ({b.Left:0},{b.Top:0})-({b.Right:0},{b.Bottom:0}) of {w:0}x{h:0}");
                }
                Walk(c);
            }
        }
        Walk(content);
    }

    // ---- The real thing

    private static void Smoke(App app, string dir, int seconds)
    {
        new AppSettings { Version = 2, Welcomed = true, Enabled = [.. FeatureRegistry.InOrder.Select(f => f.Kind)] }.Save();
        app.Startup += (_, _) =>
        {
            async void Watch()
            {
                try
                {
                    var m = WidgetManager.Current!;
                    await Task.Delay(TimeSpan.FromSeconds(seconds / 2.0));
                    Shot(Path.Combine(dir, "desktop-detailed.png"));
                    m.SetSimpleLook(true);
                    m.Arrange(Arrangement.Centered);
                    await Task.Delay(TimeSpan.FromSeconds(seconds / 4.0));
                    Shot(Path.Combine(dir, "desktop-simple.png"));
                    foreach (var page in MainWindow.PageIds) { App.ShowMain(page); await Task.Delay(400); }
                    Shot(Path.Combine(dir, "desktop-window.png"));
                    foreach (var f in FeatureRegistry.InOrder.Where(f => f.Options != null)) { OptionsWindow.Show(f); await Task.Delay(60); }
                    m.SetSimpleLook(false);
                    foreach (var f in FeatureRegistry.InOrder) m.SetOn(f.Kind, false);
                    await Task.Delay(TimeSpan.FromSeconds(seconds / 4.0));
                    using var me = System.Diagnostics.Process.GetCurrentProcess();
                    Say($"{FeatureRegistry.InOrder.Count()} widgets ran; {me.WorkingSet64 >> 20} MB, {me.TotalProcessorTime.TotalSeconds:0.0} s of CPU in {seconds} s");
                }
                catch (Exception e) { Problem(e.ToString()); }
                app.Shutdown();
            }
            app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, Watch);
        };
        app.Run();
    }

    private static void Desktop(App app, string dir)
    {
        new AppSettings { Version = 2, Welcomed = true, Enabled = ["clock", "vitals", "quickCapture"] }.Save();
        app.Startup += (_, _) => Task.Run(async () =>
        {
            try
            {
                await Task.Delay(4000);
                await DesktopTest.Run(app, Say, Problem, name => Shot(Path.Combine(dir, name)));
            }
            catch (Exception e) { Problem(e.ToString()); }
            _ = app.Dispatcher.BeginInvoke(app.Shutdown);
        });
        app.Run();
    }

    private static void Shot(string path)
    {
        try
        {
            var b = System.Windows.Forms.SystemInformation.VirtualScreen;
            using var bmp = new System.Drawing.Bitmap(b.Width, b.Height);
            using (var g = System.Drawing.Graphics.FromImage(bmp)) g.CopyFromScreen(b.Location, System.Drawing.Point.Empty, b.Size);
            bmp.Save(path);
        }
        catch (Exception e) { Say("no picture of the screen: " + e.Message); }
    }
}
