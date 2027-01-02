using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace GlassWidgets.Windows;

/// <summary>
/// How widgets behave between the wallpaper and other windows, tried with a real mouse and keyboard on a real desktop:
/// `--desktop-test dir`. It moves the pointer and opens a Notepad window, so it's for a machine nobody is using.
/// </summary>
internal static class DesktopTest
{
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hWnd, char[] text, int max);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")] private static extern bool SystemParametersInfoW(uint action, uint value, IntPtr data, uint flags);

    private const uint LeftDown = 2, LeftUp = 4, RightDown = 8, RightUp = 16, KeyUp = 2;

    public static async Task Run(App app, Action<string> say, Action<string> problem, Action<string> shot)
    {
        void Check(bool good, string what) { if (good) say("ok   " + what); else problem(what); }
        List<(string Kind, IntPtr Handle)> Shown() => app.Dispatcher.Invoke(() => app.Windows.OfType<GlassWindow>().Select(w => (w.Feature.Kind, w.Handle)).ToList());
        var widgets = Shown();
        Check(widgets.Count == 3, $"three widgets are shown ({widgets.Count})");
        Native.POINT Middle(IntPtr h) { GetWindowRect(h, out var r); return new() { X = (r.Left + r.Right) / 2, Y = (r.Top + r.Bottom) / 2 }; }
        IntPtr Top(Native.POINT p) => Native.GetAncestor(Native.WindowFromPoint(p), 2);
        string Class(IntPtr h) { var t = new char[128]; return new string(t, 0, Math.Max(0, GetClassNameW(h, t, t.Length))); }
        string Seen() => string.Join(", ", widgets.Select(w => $"{w.Kind}: {Class(Top(Middle(w.Handle)))}"));
        bool AllSeen() => widgets.All(w => Top(Middle(w.Handle)) == w.Handle);
        void Move(Native.POINT p) { SetCursorPos(p.X, p.Y); mouse_event(1, 0, 0, 0, UIntPtr.Zero); Thread.Sleep(60); }
        void Click(Native.POINT p, bool right = false) { Move(p); mouse_event(right ? RightDown : LeftDown, 0, 0, 0, UIntPtr.Zero); Thread.Sleep(60); mouse_event(right ? RightUp : LeftUp, 0, 0, 0, UIntPtr.Zero); }
        void ShowDesktop() { keybd_event(0x5B, 0, 0, UIntPtr.Zero); keybd_event(0x44, 0, 0, UIntPtr.Zero); keybd_event(0x44, 0, KeyUp, UIntPtr.Zero); keybd_event(0x5B, 0, KeyUp, UIntPtr.Zero); }
        async Task<bool> Until(Func<bool> done, double seconds = 5)
        {
            for (var end = Stopwatch.StartNew(); end.Elapsed.TotalSeconds < seconds; await Task.Delay(100)) if (done()) return true;
            return done();
        }

        Check(await Until(AllSeen), "widgets are on the wallpaper; " + Seen());
        shot("1-wallpaper.png");

        // Another program's window over all of them, with wallpaper left free beside it.
        using var pad = Process.Start(new ProcessStartInfo("notepad.exe") { UseShellExecute = true });
        IntPtr other = IntPtr.Zero;
        await Until(() => { pad!.Refresh(); return (other = pad.MainWindowHandle) != IntPtr.Zero; }, 15);
        if (other == IntPtr.Zero) { problem("Notepad didn't open, so the rest wasn't tried"); return; }
        try
        {
            var rects = widgets.Select(w => { GetWindowRect(w.Handle, out var r); return r; }).ToList();
            var (left, top, right, bottom) = (rects.Min(r => r.Left), rects.Min(r => r.Top), rects.Max(r => r.Right), rects.Max(r => r.Bottom));
            Native.SetWindowPos(other, IntPtr.Zero, left, top, right - left, bottom - top, 0);
            Native.SetForegroundWindow(other);
            bool Covered() => widgets.All(w => Top(Middle(w.Handle)) == other);
            Check(await Until(Covered), "another window covers them; " + Seen());

            // A click on the wallpaper isn't Show desktop.
            var free = new Native.POINT { X = left / 2, Y = (top + bottom) / 2 };
            for (var y = 40; y < bottom && Class(Top(free)) is not ("Progman" or "WorkerW"); y += 40) free.Y = y;
            say($"clicking {Class(Top(free))}");
            Click(free);
            await Task.Delay(3000);
            Check(Covered(), "they stay behind it when the wallpaper is clicked; " + Seen());
            shot("2-wallpaper-clicked.png");

            var pressed = Stopwatch.StartNew();
            ShowDesktop();
            Check(await Until(AllSeen), $"Win+D shows them after {pressed.ElapsedMilliseconds} ms; " + Seen());
            await Task.Delay(3000);
            Check(AllSeen(), "and they stay; " + Seen());
            shot("3-show-desktop.png");
            var field = widgets.First(w => w.Kind == "quickCapture").Handle;
            GetWindowRect(field, out var f);
            Click(new() { X = (f.Left + f.Right) / 2, Y = f.Top + (f.Bottom - f.Top) * 2 / 5 });
            await Task.Delay(3000);
            Check(AllSeen(), "also after a click into a field of one; " + Seen());
            ShowDesktop();
            var back = await Until(Covered);
            if (!back) { ShowDesktop(); back = await Until(Covered); }     // the click may have made Windows forget what was open
            say(back ? "ok   the window is back over them" : "note: the window didn't come back; " + Seen());
        }
        finally { if (IsWindow(other)) pad!.Kill(); }
        await Until(AllSeen);

        // Dragging: it has to follow the pointer, not jump at the end. Servers only draw an outline unless asked, PCs don't.
        SystemParametersInfoW(0x25, 1, IntPtr.Zero, 2);     // SPI_SETDRAGFULLWINDOWS, and tell everyone
        await Task.Delay(500);
        var vitals = widgets.First(w => w.Kind == "vitals").Handle;
        GetWindowRect(vitals, out var before);
        var from = Middle(vitals);
        from.Y = before.Bottom - (before.Bottom - before.Top) / 4;
        Move(from);
        mouse_event(LeftDown, 0, 0, 0, UIntPtr.Zero);
        for (var i = 1; i <= 12; i++) Move(new() { X = from.X - i * 12, Y = from.Y });
        await Task.Delay(300);
        GetWindowRect(vitals, out var during);
        shot("4-dragging.png");
        mouse_event(LeftUp, 0, 0, 0, UIntPtr.Zero);
        await Task.Delay(1000);
        Check(Math.Abs(before.Left - during.Left - 144) < 40, $"a widget follows the pointer while it's dragged (moved {before.Left - during.Left} of 144)");

        // The right-click menu closes on a click elsewhere, though no window of the app was in front.
        bool MenuOpen() => app.Dispatcher.Invoke(() => app.Windows.OfType<GlassWindow>().Any(w => w.ContextMenu?.IsOpen == true));
        Click(Middle(vitals), right: true);
        Check(await Until(MenuOpen), "a right-click opens its menu");
        await Task.Delay(700);
        Check(MenuOpen(), "and it stays open");
        shot("5-menu.png");
        var empty = new Native.POINT { X = 60, Y = 40 };
        for (var y = 40; y < 700 && Class(Top(empty)) is not ("Progman" or "WorkerW"); y += 30) empty.Y = y;
        Click(empty);
        Check(await Until(() => !MenuOpen(), 3), "a click on the wallpaper closes it");
        Click(Middle(vitals), right: true);
        await Until(MenuOpen);
        await Task.Delay(500);
        keybd_event(0x1B, 0, 0, UIntPtr.Zero);
        keybd_event(0x1B, 0, KeyUp, UIntPtr.Zero);
        Check(await Until(() => !MenuOpen(), 3), "Esc closes it");
        // Its first entry for this widget turns the simple look on.
        Click(Middle(vitals), right: true);
        await Until(MenuOpen);
        await Task.Delay(500);
        var entry = app.Dispatcher.Invoke(() =>
        {
            var item = app.Windows.OfType<GlassWindow>().Select(w => w.ContextMenu!).First(m => m.IsOpen).Items.OfType<System.Windows.Controls.MenuItem>().First(i => i.Header is "Make this one simple");
            var p = item.PointToScreen(new Point(item.ActualWidth / 2, item.ActualHeight / 2));
            return new Native.POINT { X = (int)p.X, Y = (int)p.Y };
        });
        Click(entry);
        Check(await Until(() => app.Dispatcher.Invoke(() => app.Windows.OfType<GlassWindow>().Any(w => w.Feature.Kind == "vitals" && w.Simple))), "an entry in it works");
        widgets = Shown();
        Check(await Until(AllSeen), "widgets are still there after that; " + Seen());

        // Whoever was typing elsewhere goes on typing there once a widget's menu closes.
        using var pad2 = Process.Start(new ProcessStartInfo("notepad.exe") { UseShellExecute = true });
        IntPtr typing = IntPtr.Zero;
        await Until(() => { pad2!.Refresh(); return (typing = pad2.MainWindowHandle) != IntPtr.Zero; }, 15);
        if (typing == IntPtr.Zero) { problem("Notepad didn't open again, so the end wasn't tried"); return; }
        try
        {
            var clock = widgets.First(w => w.Kind == "clock").Handle;
            GetWindowRect(clock, out var c);
            Native.SetWindowPos(typing, IntPtr.Zero, 100, 0, Math.Max(200, c.Left - 200), 400, 0);
            Click(new() { X = 250, Y = 200 });
            await Task.Delay(500);
            say(Native.GetForegroundWindow() == typing ? "typing in Notepad" : "note: Notepad isn't in front");
            Click(Middle(clock), right: true);
            Check(await Until(MenuOpen), "the menu opens beside another program");
            await Task.Delay(500);
            keybd_event(0x1B, 0, 0, UIntPtr.Zero);
            keybd_event(0x1B, 0, KeyUp, UIntPtr.Zero);
            await Until(() => !MenuOpen(), 3);
            var back = await Until(() => Native.GetForegroundWindow() == typing, 2);
            Check(back, "the keyboard goes back to it" + (back ? "" : $", not to {Class(Native.GetForegroundWindow())}"));

            async Task OverAndUnder(string when)
            {
                var all = widgets.Select(w => { GetWindowRect(w.Handle, out var r); return r; }).ToList();
                Native.SetWindowPos(typing, IntPtr.Zero, all.Min(r => r.Left), all.Min(r => r.Top), all.Max(r => r.Right) - all.Min(r => r.Left), all.Max(r => r.Bottom) - all.Min(r => r.Top), 0);
                Native.SetForegroundWindow(typing);
                bool Under() => widgets.All(w => Top(Middle(w.Handle)) == typing);
                Check(await Until(Under), $"behind another window {when}; " + Seen());
                ShowDesktop();
                Check(await Until(AllSeen), $"shown by Win+D {when}; " + Seen());
                shot($"6-win-d-{when.Replace(' ', '-')}.png");
                ShowDesktop();
                Check(await Until(Under), $"behind it again {when}; " + Seen());
            }
            // The widget whose menu was open last once stayed hidden.
            await OverAndUnder("after a menu");

            // Explorer crashes now and then. Only where the whole machine is thrown away afterwards.
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") return;
            foreach (var p in Process.GetProcessesByName("explorer")) p.Kill();
            await Task.Delay(8000);
            if (Process.GetProcessesByName("explorer").Length == 0) { Process.Start("explorer.exe"); await Task.Delay(8000); }
            await OverAndUnder("after Explorer restarted");
        }
        finally { if (IsWindow(typing)) pad2!.Kill(); }
    }
}
