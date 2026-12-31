using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using GlassWidgets.Features.Accounts;
using Microsoft.Web.WebView2.Core;
using WebView = Microsoft.Web.WebView2.Wpf.WebView2;

namespace GlassWidgets.Windows.Features.Accounts;

/// <summary>
/// Signing in to websites inside this app, for widgets that show something from the person's own account.
///
/// The person signs in on the site's real page, in a window opened by their click that always shows the address. The
/// sign-in is kept by the web engine (Microsoft Edge WebView2, part of Windows 11) in a folder of this app's own,
/// apart from the person's browser, whose sign-ins are never read. Every `name` is a separate profile, like a separate
/// browser: what's signed in under "school" can't be seen under "ai-claude", and signing one out leaves the rest alone.
///
/// How to use it, from any thread:
///   if (!WebSignIn.Installed) show WebSignIn.MissingText and a button for WebSignIn.DownloadPage
///   await WebSignIn.SignIn("school", "https://school.example.com/login", "Sign in to your school", cookies => cookies.ContainsKey("session"))
///   var cookies = await WebSignIn.Cookies("school", "https://school.example.com/")     no window; empty when signed out
///   await WebSignIn.Hidden("school", async page => { await page.Open(url); return await page.Run(script); })
///   await WebSignIn.SignOut("school")
///
/// Send cookies only to the site they're from, over https, and never log them. A cookie that a site gave no end date is
/// gone when the app quits; the person then signs in again. If a site shows a check for robots, leave it to the person:
/// open the page with SignIn, never try to get past it.
/// </summary>
internal static class WebSignIn
{
    public const string DownloadPage = "https://developer.microsoft.com/microsoft-edge/webview2/";
    public const string MissingText = "Signing in needs Microsoft Edge WebView2, and it isn't installed on this PC. It's free and comes from Microsoft.";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static string Folder => AppPaths.File("WebView2");

    private static bool _installed;

    /// <summary>False when this PC has no WebView2. Asked again each time until it's there, so installing it is noticed.</summary>
    public static bool Installed
    {
        get
        {
            if (_installed || AppPaths.IsTemporary) return true;
            try { return _installed = !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString()); }
            catch (Exception e) when (e is WebView2RuntimeNotFoundException or DllNotFoundException or System.Runtime.InteropServices.COMException) { return false; }
        }
    }

    // ---- For widgets

    /// <summary>
    /// Shows `startUrl` and waits. True as soon as `done` says so about the cookies the site has set (looked at after
    /// every page and every second or so); the window then closes by itself. False when the person closed it first, or
    /// WebView2 isn't installed. Call it only from a click. With a window for this name already open, that one comes to
    /// the front instead.
    /// </summary>
    /// <param name="cookieUrl">The site whose cookies count, when signing in starts on another one.</param>
    /// <param name="note">A sentence under the address, about what this is for.</param>
    public static Task<bool> SignIn(string name, string startUrl, string title, Func<IReadOnlyDictionary<string, string>, bool> done, string? cookieUrl = null, string? note = null) => OnUi(async () =>
    {
        var (start, site) = (Https(startUrl), Https(cookieUrl ?? startUrl));
        CheckName(name);
        if (AppPaths.IsTemporary || !Installed) return false;
        await Cleared(name);
        if (Open.TryGetValue(name, out var already)) { already.Bring(); return await already.Result; }
        var w = new SignInWindow(title, note, start);
        Open[name] = w;
        try
        {
            w.Show();
            w.Activate();
            await w.Load(await Environment(), Options(await Environment(), name));
            return await w.WaitFor(site, done);
        }
        finally { Open.Remove(name); w.Finish(); }
    });

    /// <summary>The cookies a page of this site would be sent, by name. Shows nothing. Empty when signed out.</summary>
    public static Task<Dictionary<string, string>> Cookies(string name, string url) => Hidden(name, page => page.Cookies(url));

    /// <summary>
    /// A page nobody sees, signed in like the window of the same name, for as long as `work` runs. For sites that only
    /// answer their own pages: open one there and Run a script that fetches.
    /// </summary>
    public static Task<T> Hidden<T>(string name, Func<HiddenPage, Task<T>> work) => OnUi(async () =>
    {
        CheckName(name);
        if (AppPaths.IsTemporary) throw new InvalidOperationException("no web pages in tests");
        if (!Installed) throw new InvalidOperationException("WebView2 isn't installed");
        await Cleared(name);
        return await WithPage(name, work);
    });

    private static async Task<T> WithPage<T>(string name, Func<HiddenPage, Task<T>> work)
    {
        var turn = SignOuts.GetValueOrDefault(name);
        var engine = await Environment();
        // A parent that is no window on screen at all, which is how WebView2 is told to stay out of sight.
        var making = engine.CreateCoreWebView2ControllerAsync(new IntPtr(-3), Options(engine, name));
        CoreWebView2Controller control;
        try { control = await making.WaitAsync(Patience); }
        catch (TimeoutException)
        {
            // It may still come, and nobody else would ever close it.
            _ = making.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result.Close(); else _ = t.Exception; }, TaskScheduler.FromCurrentSynchronizationContext());
            throw;
        }
        var page = new HiddenPage(name, control);
        Pages.Add(page);
        try
        {
            if (turn != SignOuts.GetValueOrDefault(name)) throw new OperationCanceledException("signed out meanwhile");
            return await page.UnlessClosed(work(page));
        }
        finally { Pages.Remove(page); page.Close(); }
    }

    /// <summary>Forgets everything the site stored under this name: cookies, storage, history. True when it's really gone.</summary>
    public static Task<bool> SignOut(string name) => OnUi(async () =>
    {
        CheckName(name);
        if (AppPaths.IsTemporary) return true;
        if (Clearing.TryGetValue(name, out var already)) return await already;
        var clearing = Clearing[name] = Clear(name);
        try { return await clearing; }
        finally { Clearing.Remove(name); }
    });

    private static async Task<bool> Clear(string name)
    {
        SignOuts[name] = SignOuts.GetValueOrDefault(name) + 1;
        if (Open.TryGetValue(name, out var w)) w.Finish();
        // Anything still asking with the old sign-in would only bring it back.
        foreach (var p in Pages.Where(p => p.Name == name).ToList()) p.Close();
        if (!Installed) return !Directory.Exists(Folder);
        // With a limit, because signing in waits for this.
        return await WithPage(name, async page => { await page.Clear().WaitAsync(TimeSpan.FromMinutes(1)); return (await page.AllCookies()).Count == 0; });
    }

    /// <summary>Waits for a sign-out that's still going on. A window opened meanwhile would find the old sign-in and take it for a new one.</summary>
    private static async Task Cleared(string name)
    {
        if (!Clearing.TryGetValue(name, out var going)) return;
        try { await going; } catch (Exception) { }      // whoever asked for it says so
    }

    // ---- Shared. UI thread only.

    private static readonly Dictionary<string, SignInWindow> Open = [];
    private static readonly List<HiddenPage> Pages = [];
    private static readonly Dictionary<string, Task<bool>> Clearing = [];
    /// <summary>How often each name was signed out, so a page that was still being made then isn't used.</summary>
    private static readonly Dictionary<string, int> SignOuts = [];
    private static Task<CoreWebView2Environment>? _environment;

    /// <summary>The web engine, started when it's first needed.</summary>
    private static async Task<CoreWebView2Environment> Environment()
    {
        var starting = _environment ??= Start();
        try { return await starting; }
        catch { if (_environment == starting) _environment = null; throw; }

        static async Task<CoreWebView2Environment> Start()
        {
            // The Windows account isn't offered to sites: only what the person types counts.
            var e = await CoreWebView2Environment.CreateAsync(null, Folder, new CoreWebView2EnvironmentOptions { AllowSingleSignOnUsingOSPrimaryAccount = false });
            // It ends by itself after its last page, or crashes; the next use starts a new one.
            e.BrowserProcessExited += (_, _) => _environment = null;
            return e;
        }
    }

    private static CoreWebView2ControllerOptions Options(CoreWebView2Environment engine, string name)
    {
        var o = engine.CreateCoreWebView2ControllerOptions();
        o.ProfileName = name;
        return o;
    }

    private static void CheckName(string name)
    {
        if (name.Length is 0 or > 40 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) throw new ArgumentException("bad profile name", nameof(name));
    }

    internal static Uri Https(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https" && u.UserInfo.Length == 0 ? u : throw new ArgumentException("only https pages", nameof(url));

    /// <summary>WebView2 lives on the UI thread.</summary>
    private static Task<T> OnUi<T>(Func<Task<T>> work)
    {
        var ui = Application.Current.Dispatcher;
        return ui.CheckAccess() ? work() : ui.InvokeAsync(work).Task.Unwrap();
    }

    internal static Dictionary<string, string> ByName(IEnumerable<CoreWebView2Cookie> cookies)
    {
        var all = new Dictionary<string, string>(StringComparer.Ordinal);
        // The same name can be set for the site and for a part of it; the more exact one comes first.
        foreach (var c in cookies) all.TryAdd(c.Name, c.Value);
        return all;
    }

    /// <summary>What every page of ours may and may not do.</summary>
    internal static void Restrict(CoreWebView2 core)
    {
        var s = core.Settings;
        (s.AreDevToolsEnabled, s.IsStatusBarEnabled, s.IsPasswordAutosaveEnabled, s.IsGeneralAutofillEnabled, s.AreHostObjectsAllowed, s.IsWebMessageEnabled) = (false, false, false, false, false, false);
        core.NavigationStarting += (_, e) => { if (!Allowed(e.Uri)) e.Cancel = true; };
        core.PermissionRequested += (_, e) => { e.State = CoreWebView2PermissionState.Deny; e.Handled = true; };
        core.DownloadStarting += (_, e) => { e.Cancel = true; e.Handled = true; };
        core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        core.ServerCertificateErrorDetected += (_, e) => e.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
    }

    private static bool Allowed(string address) => address == "about:blank" || (Uri.TryCreate(address, UriKind.Absolute, out var u) && u.Scheme == "https");
}

/// <summary>A web page without a window. See WebSignIn.Hidden. UI thread.</summary>
internal sealed class HiddenPage
{
    private readonly CoreWebView2Controller _control;
    private readonly CoreWebView2 _core;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string Name { get; }

    public HiddenPage(string name, CoreWebView2Controller control)
    {
        (Name, _control, _core) = (name, control, control.CoreWebView2);
        WebSignIn.Restrict(_core);
        _core.IsMuted = true;
        _core.NewWindowRequested += (_, e) => e.Handled = true;
        _core.ProcessFailed += (_, _) => Close();
    }

    /// <summary>Goes to a page and waits until it's there. False when that failed or took more than `seconds`.</summary>
    public async Task<bool> Open(string url, double seconds = 30)
    {
        var target = WebSignIn.Https(url).AbsoluteUri;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Completed(object? _, CoreWebView2NavigationCompletedEventArgs e) => done.TrySetResult(e.IsSuccess);
        _core.NavigationCompleted += Completed;
        try { _core.Navigate(target); return await done.Task.WaitAsync(TimeSpan.FromSeconds(seconds)); }
        catch (TimeoutException) { _core.Stop(); return false; }
        finally { if (!_closed.Task.IsCompleted) _core.NavigationCompleted -= Completed; }
    }

    /// <summary>Runs an expression in the page and waits for its promise. The text it gives, or null.</summary>
    public async Task<string?> Run(string script, double seconds = 30)
    {
        var ask = JsonSerializer.Serialize(new { expression = script, awaitPromise = true, returnByValue = true });
        try { return J.Parse(await _core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", ask).WaitAsync(TimeSpan.FromSeconds(seconds))).Get("result", "value").Str; }
        catch (Exception e) when (e is TimeoutException or System.Runtime.InteropServices.COMException) { return null; }
    }

    public async Task<Dictionary<string, string>> Cookies(string url) => WebSignIn.ByName(await _core.CookieManager.GetCookiesAsync(WebSignIn.Https(url).AbsoluteUri));
    /// <summary>Those of every site under this name.</summary>
    public async Task<IReadOnlyList<CoreWebView2Cookie>> AllCookies() => await _core.CookieManager.GetCookiesAsync("");
    public Task Clear() => _core.Profile.ClearBrowsingDataAsync();

    /// <summary>Waits for work, but not after the page was closed: the web engine never finishes what it was asked then.</summary>
    internal async Task<T> UnlessClosed<T>(Task<T> work)
    {
        if (await Task.WhenAny(work, _closed.Task) == work) return await work;
        _ = work.ContinueWith(t => t.Exception, TaskScheduler.Default);
        throw new OperationCanceledException("the page was closed");
    }

    public void Close()
    {
        if (!_closed.TrySetResult()) return;
        try { _control.Close(); } catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
    }
}

/// <summary>The sign-in window. The bar on top shows where the page really is from, whatever the page itself says.</summary>
internal sealed class SignInWindow
{
    private readonly WebView _web = new() { DefaultBackgroundColor = System.Drawing.Color.FromArgb(28, 28, 30) };
    private readonly TextBlock _address = Ui.Text("", 13, null, FontWeights.SemiBold), _note = O.Note("");
    private readonly ContentControl _lock = new() { Focusable = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 8, 0) };
    private readonly Button _back;
    private readonly Window _window;
    private readonly string _title;
    private readonly Uri? _start;
    private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<SignInWindow> _children = [];
    private CoreWebView2? _core;
    private bool _closed, _gone;

    public Task<bool> Result => _result.Task;

    public SignInWindow(string title, string? note, Uri? start)
    {
        (_title, _start) = (title, start);
        _back = W.IconButton("chevronLeft", "Back", () => { if (_core?.CanGoBack == true) _core.GoBack(); }, 11);
        _back.Margin = new Thickness(0, 0, 8, 0);
        _note.Text = note ?? "";
        _note.Visibility = string.IsNullOrEmpty(note) ? Visibility.Collapsed : Visibility.Visible;
        var line = new DockPanel();
        line.Children.Add(_back);
        line.Children.Add(_lock);
        line.Children.Add(_address);
        _address.VerticalAlignment = VerticalAlignment.Center;
        var top = W.Split(line, start == null ? null : O.Link("Start over", () => _core?.Navigate(start.AbsoluteUri)));
        var bar = new Border { Child = W.Stack(6, top, _note), Padding = new Thickness(14, 10, 14, 10), BorderBrush = O.Line, BorderThickness = new Thickness(0, 0, 0, 1) };
        DockPanel.SetDock(bar, Dock.Top);
        _window = OptionsWindow.Make(title, new DockPanel { Children = { bar, _web } });
        (_window.Width, _window.Height, _window.MinWidth, _window.MinHeight, _window.WindowStartupLocation) = (520, 760, 380, 420, WindowStartupLocation.CenterScreen);
        _window.Closed += (_, _) => { _gone = true; Finish(); };
        ShowAddress(start?.AbsoluteUri);
    }

    public void Show() => _window.Show();
    public void Activate() => _window.Activate();
    public void Bring() { if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal; _window.Activate(); }

    /// <summary>Starts the page. Without a start address (a window the site itself opened) the site fills it.</summary>
    public async Task Load(CoreWebView2Environment engine, CoreWebView2ControllerOptions options)
    {
        try { await _web.EnsureCoreWebView2Async(engine, options); }
        catch (Exception) when (_closed) { }        // the person closed the window before the page was ready
        if (_closed) return;
        var core = _core = _web.CoreWebView2;
        WebSignIn.Restrict(core);
        core.SourceChanged += (_, _) => ShowAddress(core.Source);
        core.HistoryChanged += (_, _) => _back.IsEnabled = core.CanGoBack;
        core.WindowCloseRequested += (_, _) => Finish();
        core.ProcessFailed += (_, e) => { if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited) Finish(); };
        // "Continue with …" buttons open a second window. It belongs to the same profile and shows its address too.
        core.NewWindowRequested += async (_, e) =>
        {
            e.Handled = true;
            if (_children.Count >= 3) return;
            var wait = e.GetDeferral();
            var child = new SignInWindow(_title, null, null);
            _children.Add(child);
            child._window.Owner = _window;
            child._window.Closed += (_, _) => _children.Remove(child);
            try
            {
                var same = engine.CreateCoreWebView2ControllerOptions();
                same.ProfileName = core.Profile.ProfileName;
                child.Show();
                await child.Load(engine, same);
                if (child._core != null) e.NewWindow = child._core;
            }
            catch (Exception x) { Log.Error("WebSignIn", x); child.Finish(); }
            finally { wait.Complete(); }
        };
        _back.IsEnabled = false;
        if (_start != null) core.Navigate(_start.AbsoluteUri);
    }

    /// <summary>Looks at the cookies after every page and now and then until `done` is content. False when the window is closed first.</summary>
    public async Task<bool> WaitFor(Uri site, Func<IReadOnlyDictionary<string, string>, bool> done)
    {
        if (_core is not { } core || _closed) return false;
        var busy = false;
        async void Look()
        {
            if (busy || _closed) return;
            busy = true;
            try { if (done(WebSignIn.ByName(await core.CookieManager.GetCookiesAsync(site.AbsoluteUri)))) _result.TrySetResult(true); }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException) { }      // closing
            catch (Exception e) { Log.Error("WebSignIn", e); }
            finally { busy = false; }
        }
        core.NavigationCompleted += (_, _) => Look();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        timer.Tick += (_, _) => Look();
        timer.Start();
        try { return await _result.Task; }
        finally { timer.Stop(); }
    }

    /// <summary>Closes the window and those it opened. Safe to call again.</summary>
    public void Finish()
    {
        if (_closed) return;
        _closed = true;
        _result.TrySetResult(false);
        foreach (var c in _children.ToList()) c.Finish();
        if (!_gone) _window.Close();
        _web.Dispose();
    }

    private void ShowAddress(string? address)
    {
        var host = AiSites.HostShown(address);
        _address.Text = host ?? "Opening…";
        _address.ToolTip = host != null && new Uri(address!) is var u ? $"https://{u.IdnHost}{u.AbsolutePath}" : null;
        _lock.Content = host == null ? null : Icons.Make("lock", 11, Ui.Secondary);
        _window.Title = host == null ? _title : $"{host} · {_title}";
    }
}
