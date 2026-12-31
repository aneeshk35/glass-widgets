using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using GlassLink;
using Forms = System.Windows.Forms;

namespace GlassWidgets.Windows;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Checks and drawings on made-up data, in a folder of their own. None of them needs the running copy to quit.
        if (args.Length > 0 && Offscreen.Handles(args)) return Offscreen.Run(args);

        // One copy per user: a second launch asks the first one to show its window.
        using var mutex = new Mutex(true, @"Local\GlassWidgets.SingleInstance", out var first);
        using var wake = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\GlassWidgets.ShowWindow");
        if (!first) { wake.Set(); return 0; }
        // Before anything reads the data folder; inside the mutex so two launches can't race the move.
        AppSettings.MigrateFromRoaming();
        var app = new App { Quiet = args.Contains("--quiet") };
        ThreadPool.RegisterWaitForSingleObject(wake, (_, _) => app.Dispatcher.BeginInvoke(() => App.ShowMain()), null, -1, false);
        app.Run();
        return 0;
    }
}

/// <summary>The tray app: widgets on the desktop, the app window, and the link to other computers.</summary>
internal sealed class App : System.Windows.Application
{
    /// <summary>The link to other computers. Null in tests and drawings.</summary>
    public static LinkService? Link { get; private set; }
    /// <summary>Started at login: no window.</summary>
    public bool Quiet { get; init; }

    private Forms.NotifyIcon? _tray;
    private bool _started;

    /// <summary>What every mode needs: dark controls, and stores that know the UI thread.</summary>
    public void Prepare()
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Resources.MergedDictionaries.Add(O.Theme);
        AppHost.Post = a => Dispatcher.BeginInvoke(a);
        AppHost.OnUi = Dispatcher.CheckAccess;
        Secrets.Protector = new Native.DpapiProtector();
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Prepare();
        DispatcherUnhandledException += OnUnhandledException;
        var settings = AppSettings.Load();
        Link = new LinkService(new LinkOptions
        {
            Os = "windows",
            DeviceName = Environment.MachineName,
            DataDirectory = AppSettings.Directory,
            ReceivedFilesDirectory = Path.Combine(Native.DownloadsFolder(), "Glass Widgets"),
            Status = new WindowsStatus(),
            KeyProtector = new Native.DpapiProtector(),
        });
        Link.PairingRequested += () => Dispatcher.BeginInvoke(ShowDevices);
        Link.ClipReceived += item => Dispatcher.BeginInvoke(() =>
        {
            // ShowBalloonTip throws on empty text, and nothing stops a peer from sending an empty clip.
            var body = !string.IsNullOrWhiteSpace(item.Text) ? Preview(item.Text) : item.Png != null ? "An image is ready to copy" : null;
            if (body != null) Notify($"From {item.Device}", body);
        });
        var manager = new WidgetManager(settings);
        manager.Changed += FollowLink;
        FollowLink();
        CreateTray();
        manager.ShowEnabled();
        if (!settings.Welcomed)
        {
            settings.Welcomed = true;
            settings.Save();
            if (!Quiet) ShowMain();
        }
        else if (!Quiet && settings.Enabled.Count == 0) ShowMain();
        _started = true;
    }

    private static readonly string[] LinkWidgets = ["clipboard", "dropShelf", "peerStatus"];
    private static bool _linkRunning;

    /// <summary>
    /// The link opens a network port and announces this PC, so it only runs once a widget needs it, a computer is
    /// paired, or the Devices page is open. It then keeps running until the app quits.
    /// </summary>
    private static void FollowLink() { if (LinkWidgets.Any(k => WidgetManager.Current?.IsOn(k) == true) || Link?.Devices.Count > 0) StartLink(); }
    public static void StartLink() { if (_linkRunning || Link == null) return; _linkRunning = true; Link.Start(); }

    private static string Preview(string text)
    {
        if (text.Length <= 120) return text;
        var cut = char.IsHighSurrogate(text[119]) ? 119 : 120;   // don't split an emoji in half
        return text[..cut] + "…";
    }

    /// <summary>A small message from the tray icon. Never put anything private in it: it can show on the lock screen.</summary>
    public static void Notify(string title, string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return;
        AppHost.Post(() => (Current as App)?._tray?.ShowBalloonTip(4000, title, body, Forms.ToolTipIcon.None));
    }

    /// <summary>
    /// Last resort: one failing UI callback shouldn't take the app down. Logged so it can still be fixed. During
    /// startup it isn't swallowed, since a half-started app with no tray icon would sit invisible.
    /// </summary>
    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("UI", e.Exception);
        if (_started) e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        WidgetManager.Current?.Dispose();
        Link?.Dispose();
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        base.OnExit(e);
    }

    // ---- The app window

    private static MainWindow? _main;

    /// <summary>Opens the app window, on a page if one is named: "widgets", "accounts", "devices", "appearance", "general".</summary>
    public static void ShowMain(string? page = null)
    {
        if (WidgetManager.Current is not { } manager) return;
        if (_main == null)
        {
            var w = _main = new MainWindow(manager);
            w.Closed += (_, _) => { if (_main == w) _main = null; };
        }
        if (page != null) _main.Go(page);
        _main.Show();
        if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
        // Windows may refuse focus to a background app; raising it still puts it in view.
        if (!_main.IsActive) { _main.Topmost = true; _main.Topmost = false; }
        _main.Activate();
    }

    public static void ShowDevices() => ShowMain("devices");

    // ---- Tray

    private void CreateTray()
    {
        _tray = new Forms.NotifyIcon { Icon = MakeIcon(), Text = "Glass Widgets", Visible = true };
        _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowMain(); };
        var menu = new Forms.ContextMenuStrip();
        menu.Opening += (_, _) => BuildMenu(menu);
        BuildMenu(menu);
        _tray.ContextMenuStrip = menu;
    }

    private void BuildMenu(Forms.ContextMenuStrip menu)
    {
        if (WidgetManager.Current is not { } m) return;
        menu.Items.Clear();
        Forms.ToolStripMenuItem Item(string title, Action onClick, bool on = false)
        {
            var i = new Forms.ToolStripMenuItem(title) { Checked = on };
            i.Click += (_, _) => onClick();
            return i;
        }
        menu.Items.Add(Item("Open Glass Widgets…", () => ShowMain()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        foreach (var group in FeatureRegistry.InOrder.GroupBy(f => f.Spec.Category).OrderBy(g => g.Key))
        {
            var sub = new Forms.ToolStripMenuItem(WidgetCatalog.TitleOf(group.Key));
            foreach (var f in group) sub.DropDownItems.Add(Item(f.Spec.Title, () => m.SetOn(f.Kind, !m.IsOn(f.Kind)), m.IsOn(f.Kind)));
            menu.Items.Add(sub);
        }
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(Item("Simple look", () => m.SetSimpleLook(!m.Settings.SimpleLook), m.Settings.SimpleLook));
        menu.Items.Add(Item("Clean Up", () => m.Arrange(Arrangement.Nearest)));
        if (m.CanUndo) menu.Items.Add(Item("Undo Clean Up", m.Undo));
        menu.Items.Add(Item("Lock positions", () => { m.Settings.Locked = !m.Settings.Locked; m.Settings.Save(); }, m.Settings.Locked));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(Item("Quit Glass Widgets", Shutdown));
    }

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool StartsWithWindows
    {
        get
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue("GlassWidgets") != null;
        }
        set
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue("GlassWidgets", $"\"{Environment.ProcessPath}\" --quiet");
            else key.DeleteValue("GlassWidgets", false);
        }
    }

    /// <summary>A 2x2 grid of rounded squares, like the Mac menu bar icon.</summary>
    private static Icon MakeIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(System.Drawing.Color.Transparent);
            using var brush = new SolidBrush(System.Drawing.Color.White);
            foreach (var (x, y) in new[] { (3, 3), (17, 3), (3, 17), (17, 17) })
            {
                using var path = new System.Drawing.Drawing2D.GraphicsPath();
                const int s = 12, r = 4;
                path.AddArc(x, y, r, r, 180, 90);
                path.AddArc(x + s - r, y, r, r, 270, 90);
                path.AddArc(x + s - r, y + s - r, r, r, 0, 90);
                path.AddArc(x, y + s - r, r, r, 90, 90);
                path.CloseFigure();
                g.FillPath(brush, path);
            }
        }
        return Icon.FromHandle(bmp.GetHicon());
    }
}
