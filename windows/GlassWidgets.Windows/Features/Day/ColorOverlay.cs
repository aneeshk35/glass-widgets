using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace GlassWidgets.Windows.Features.Day;

/// <summary>
/// Lets the person point at any pixel on any monitor. One window covers them all with a picture of the screen taken just
/// before, so nothing moves while aiming and the color picked is exactly the one seen; a magnifier follows the pointer.
/// It has a thread of its own that works in real pixels, because the rest of the app is scaled for the main monitor and
/// Windows would hand it stretched colors from the others.
/// </summary>
internal sealed class ColorOverlay : IDisposable
{
    private const int Cells = 11;
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(2);

    /// <summary>Null when the person changed their mind.</summary>
    public static Task<(byte R, byte G, byte B)?> Pick()
    {
        var done = new TaskCompletionSource<(byte, byte, byte)?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Win.SetThreadDpiAwarenessContext(Win.PerMonitorV2);
                using var overlay = new ColorOverlay();
                done.SetResult(overlay.Run());
            }
            catch (Exception e) { done.SetException(e); }
        }) { IsBackground = true, Name = "Color picker" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private readonly Rectangle _screen;
    // The picture of the screen, and its pixels: four bytes each, blue first, from the top left.
    private IntPtr _dc, _bitmap, _old, _bits;
    private IntPtr _window;
    private readonly Win.WndProc _proc;       // kept here, or it's collected while Windows still calls it
    private readonly string _class = $"GlassWidgetsColorPicker{Guid.NewGuid():N}";
    private ushort _registered;

    private Point _at;
    private Rectangle _loupe;
    private float _scale = 1;
    private (byte, byte, byte)? _pressed, _result;
    private bool _over, _gone;
    private Exception? _failure;
    private readonly DateTime _started = DateTime.UtcNow;

    private ColorOverlay()
    {
        _proc = Handle;
        _screen = new Rectangle(Win.GetSystemMetrics(76), Win.GetSystemMetrics(77), Win.GetSystemMetrics(78), Win.GetSystemMetrics(79));
    }

    private (byte, byte, byte)? Run()
    {
        TakePicture();
        var instance = Win.GetModuleHandleW(null);
        var c = new Win.WNDCLASSEX { cbSize = Marshal.SizeOf<Win.WNDCLASSEX>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc), hInstance = instance, hCursor = Win.LoadCursorW(IntPtr.Zero, 32515), lpszClassName = _class };
        _registered = Win.RegisterClassExW(ref c);
        if (_registered == 0) throw new Win32Exception();
        const int topmost = 0x8, toolWindow = 0x80, popup = unchecked((int)0x80000000);
        _window = Win.CreateWindowExW(topmost | toolWindow, _class, "Pick a color", popup, _screen.X, _screen.Y, _screen.Width, _screen.Height, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (_window == IntPtr.Zero) throw new Win32Exception();
        // Ended before it began: its loop would wait for an end that has already been.
        if (_over) throw new InvalidOperationException("The color picker couldn't start", _failure);
        if (Win.GetCursorPos(out var p)) Follow(new Point(p.X - _screen.X, p.Y - _screen.Y));
        Win.ShowWindow(_window, 5);
        Win.SetForegroundWindow(_window);
        Win.SetFocus(_window);
        if (Win.SetTimer(_window, 1, 40, IntPtr.Zero) == IntPtr.Zero) throw new Win32Exception();
        while (Win.GetMessageW(out var m, IntPtr.Zero, 0, 0) > 0) { Win.TranslateMessage(ref m); Win.DispatchMessageW(ref m); }
        return _failure == null ? _result : throw new InvalidOperationException("The color picker stopped", _failure);
    }

    private void TakePicture()
    {
        if (_screen.Width <= 0 || _screen.Height <= 0) throw new InvalidOperationException("no screen");
        var screen = Win.GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) throw new Win32Exception();
        try
        {
            _dc = Win.CreateCompatibleDC(screen);
            // A negative height puts the top row first.
            var info = new Win.BITMAPINFO { biSize = 40, biWidth = _screen.Width, biHeight = -_screen.Height, biPlanes = 1, biBitCount = 32 };
            _bitmap = Win.CreateDIBSection(screen, ref info, 0, out _bits, IntPtr.Zero, 0);
            if (_dc == IntPtr.Zero || _bitmap == IntPtr.Zero || _bits == IntPtr.Zero) throw new Win32Exception();
            _old = Win.SelectObject(_dc, _bitmap);
            const int copy = 0x00CC0020, withLayered = 0x40000000;
            if (!Win.BitBlt(_dc, 0, 0, _screen.Width, _screen.Height, screen, _screen.X, _screen.Y, copy | withLayered)) throw new Win32Exception();
            Win.GdiFlush();
        }
        finally { Win.ReleaseDC(IntPtr.Zero, screen); }
    }

    private Color? ColorAt(int x, int y)
    {
        if (x < 0 || y < 0 || x >= _screen.Width || y >= _screen.Height) return null;
        var v = Marshal.ReadInt32(_bits + (nint)(((long)y * _screen.Width + x) * 4));
        return Color.FromArgb((v >> 16) & 255, (v >> 8) & 255, v & 255);
    }

    // ---- What Windows says

    /// <summary>An error thrown through here would end the whole app, so none is.</summary>
    private IntPtr Handle(IntPtr window, uint message, IntPtr w, IntPtr l)
    {
        try { if (Hear(window, message, w, l)) return IntPtr.Zero; }
        catch (Exception e) { _failure ??= e; End(null); return IntPtr.Zero; }
        return Win.DefWindowProcW(window, message, w, l);
    }

    private bool Hear(IntPtr window, uint message, IntPtr w, IntPtr l)
    {
        var point = new Point((short)((long)l & 0xFFFF), (short)(((long)l >> 16) & 0xFFFF));
        switch (message)
        {
            case 0x0002: _gone = true; Win.PostQuitMessage(0); return true;                        // WM_DESTROY
            case 0x000F: Paint(window); return true;                                      // WM_PAINT
            case 0x0014: return true;                                                     // WM_ERASEBKGND
            case 0x02E0: return true;                                                     // WM_DPICHANGED: it covers every monitor and stays as it is
            case 0x0200: Follow(point); return true;                                      // WM_MOUSEMOVE
            case 0x0201: Follow(point); _pressed = Current(); return true;                // WM_LBUTTONDOWN
            // Only when the button comes up, so that no half of the click lands on what's underneath.
            case 0x0202: if (_pressed != null) End(_pressed); return true;                // WM_LBUTTONUP
            case 0x0205: End(null); return true;                                          // WM_RBUTTONUP
            case 0x0010: case 0x007E: End(null); return true;                             // WM_CLOSE, WM_DISPLAYCHANGE
            case 0x0006: if (((long)w & 0xFFFF) == 0) End(null); return true;             // WM_ACTIVATE, to another window
            case 0x0100: return Key((int)w);                                              // WM_KEYDOWN
            case 0x0113:                                                                  // WM_TIMER
                // Windows may refuse to give this window the keyboard, and Esc has to work all the same.
                if (Win.GetAsyncKeyState(0x1B) < 0 || DateTime.UtcNow - _started > Longest) End(null);
                return true;
            default: return false;
        }
    }

    private bool Key(int key)
    {
        switch (key)
        {
            case 0x1B: End(null); return true;
            case 0x0D: End(Current()); return true;
            case 0x25: Nudge(-1, 0); return true;
            case 0x26: Nudge(0, -1); return true;
            case 0x27: Nudge(1, 0); return true;
            case 0x28: Nudge(0, 1); return true;
            default: return false;
        }
    }

    /// <summary>Moves the real pointer, whose movement is then heard like any other.</summary>
    private void Nudge(int x, int y) => Win.SetCursorPos(_at.X + x + _screen.X, _at.Y + y + _screen.Y);

    private (byte, byte, byte)? Current() => ColorAt(_at.X, _at.Y) is { } c ? (c.R, c.G, c.B) : null;

    private void End((byte, byte, byte)? result)
    {
        if (_over) return;
        // First, because taking the window away tells it that it's no longer active.
        _over = true;
        _result = result;
        Win.DestroyWindow(_window);
    }

    // ---- The magnifier

    private void Follow(Point at)
    {
        _at = at;
        var monitor = Win.MonitorFromPoint(new Win.POINT { X = at.X + _screen.X, Y = at.Y + _screen.Y }, 2);
        var area = new Rectangle(Point.Empty, _screen.Size);
        var info = new Win.MONITORINFO { cbSize = Marshal.SizeOf<Win.MONITORINFO>() };
        if (Win.GetMonitorInfoW(monitor, ref info)) area = Rectangle.FromLTRB(info.left - _screen.X, info.top - _screen.Y, info.right - _screen.X, info.bottom - _screen.Y);
        _scale = Win.GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0 ? dpi / 96f : 1;
        var (wide, tall, gap) = (Cell * Cells + Pad * 2, Cell * Cells + Pad * 2 + Px(34), Px(20));
        // Below and to the right of the pointer, or on the other side near an edge of its monitor.
        var x = at.X + gap + wide > area.Right ? at.X - gap - wide : at.X + gap;
        var y = at.Y + gap + tall > area.Bottom ? at.Y - gap - tall : at.Y + gap;
        Redraw(_loupe);
        _loupe = new Rectangle(x, y, wide, tall);
        Redraw(_loupe);
    }

    private int Px(double v) => (int)Math.Round(v * _scale);
    private int Cell => Math.Max(4, Px(10));
    private int Pad => Px(8);

    private void Redraw(Rectangle r)
    {
        if (_window == IntPtr.Zero || r.IsEmpty) return;
        var area = new Win.RECT { left = r.Left, top = r.Top, right = r.Right, bottom = r.Bottom };
        Win.InvalidateRect(_window, ref area, false);
    }

    private void Paint(IntPtr window)
    {
        var dc = Win.BeginPaint(window, out var paint);
        try
        {
            if (dc == IntPtr.Zero) return;
            const int copy = 0x00CC0020;
            var r = paint.rcPaint;
            var saved = Win.SaveDC(dc);
            // The magnifier is drawn aside and put here in one go, so that nothing flickers.
            Win.ExcludeClipRect(dc, _loupe.Left, _loupe.Top, _loupe.Right, _loupe.Bottom);
            Win.BitBlt(dc, r.left, r.top, r.right - r.left, r.bottom - r.top, _dc, r.left, r.top, copy);
            Win.RestoreDC(dc, saved);
            if (_loupe.IsEmpty) return;
            var side = Win.CreateCompatibleDC(dc);
            var bitmap = Win.CreateCompatibleBitmap(dc, _loupe.Width, _loupe.Height);
            var old = Win.SelectObject(side, bitmap);
            try
            {
                Win.BitBlt(side, 0, 0, _loupe.Width, _loupe.Height, _dc, _loupe.Left, _loupe.Top, copy);
                using (var g = Graphics.FromHdc(side)) DrawLoupe(g);
                Win.BitBlt(dc, _loupe.Left, _loupe.Top, _loupe.Width, _loupe.Height, side, 0, 0, copy);
            }
            finally { Win.SelectObject(side, old); Win.DeleteObject(bitmap); Win.DeleteDC(side); }
        }
        finally { Win.EndPaint(window, ref paint); }
    }

    private void DrawLoupe(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var shape = Rounded(new RectangleF(0.5f, 0.5f, _loupe.Width - 1.5f, _loupe.Height - 1.5f), Px(12)))
        using (var fill = new SolidBrush(Color.FromArgb(28, 28, 30)))
        using (var rim = new Pen(Color.FromArgb(90, 255, 255, 255), Math.Max(1, _scale)))
        {
            g.FillPath(fill, shape);
            g.DrawPath(rim, shape);
        }

        g.SmoothingMode = SmoothingMode.None;
        var half = Cells / 2;
        using (var brush = new SolidBrush(Color.Black))
            for (var y = 0; y < Cells; y++)
                for (var x = 0; x < Cells; x++)
                {
                    // Past the edge of the screens there's nothing to show.
                    if (ColorAt(_at.X + x - half, _at.Y + y - half) is not { } c) continue;
                    brush.Color = c;
                    g.FillRectangle(brush, Pad + x * Cell, Pad + y * Cell, Cell, Cell);
                }
        var middle = new Rectangle(Pad + half * Cell, Pad + half * Cell, Cell, Cell);
        using (var dark = new Pen(Color.FromArgb(200, 0, 0, 0))) g.DrawRectangle(dark, middle.X - 2, middle.Y - 2, middle.Width + 3, middle.Height + 3);
        using (var light = new Pen(Color.White)) g.DrawRectangle(light, middle.X - 1, middle.Y - 1, middle.Width + 1, middle.Height + 1);

        if (Current() is not var (r, gr, b)) return;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        float top = Pad + Cells * Cell + Px(6), dot = Px(22);
        using (var fill = new SolidBrush(Color.FromArgb(r, gr, b))) g.FillEllipse(fill, Pad, top, dot, dot);
        using (var rim = new Pen(Color.FromArgb(90, 255, 255, 255))) g.DrawEllipse(rim, Pad, top, dot, dot);
        using var big = new Font("Segoe UI", Px(12), FontStyle.Bold, GraphicsUnit.Pixel);
        using var little = new Font("Segoe UI", Px(9.5), FontStyle.Regular, GraphicsUnit.Pixel);
        using var quiet = new SolidBrush(Color.FromArgb(150, 255, 255, 255));
        g.DrawString($"#{r:X2}{gr:X2}{b:X2}", big, Brushes.White, Pad + dot + Px(4), top - Px(4));
        g.DrawString("Esc to cancel", little, quiet, Pad + dot + Px(4), top + Px(10));
    }

    private static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var (p, d) = (new GraphicsPath(), radius * 2);
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public void Dispose()
    {
        _over = true;
        if (!_gone && _window != IntPtr.Zero) Win.DestroyWindow(_window);
        if (_registered != 0) Win.UnregisterClassW(_class, Win.GetModuleHandleW(null));
        if (_old != IntPtr.Zero) Win.SelectObject(_dc, _old);
        if (_bitmap != IntPtr.Zero) Win.DeleteObject(_bitmap);
        if (_dc != IntPtr.Zero) Win.DeleteDC(_dc);
        GC.KeepAlive(_proc);
    }

    private static class Win
    {
        public static readonly IntPtr PerMonitorV2 = new(-4);

        public delegate IntPtr WndProc(IntPtr window, uint message, IntPtr w, IntPtr l);

        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int left, top, right, bottom; }
        [StructLayout(LayoutKind.Sequential)] public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }
        /// <summary>The monitor's whole area, then its work area.</summary>
        [StructLayout(LayoutKind.Sequential)] public struct MONITORINFO { public int cbSize, left, top, right, bottom; public RECT work; public uint flags; }
        [StructLayout(LayoutKind.Sequential)] public struct BITMAPINFO { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant, colors; }
        [StructLayout(LayoutKind.Sequential)] public unsafe struct PAINTSTRUCT { public IntPtr hdc; public int fErase; public RECT rcPaint; public int fRestore, fIncUpdate; public fixed byte reserved[32]; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WNDCLASSEX
        {
            public int cbSize, style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra, cbWndExtra;
            public IntPtr hInstance, hIcon, hCursor, hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandleW(string? name);
        [DllImport("user32.dll")] public static extern IntPtr LoadCursorW(IntPtr instance, nint name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern ushort RegisterClassExW(ref WNDCLASSEX c);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool UnregisterClassW(string name, IntPtr instance);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateWindowExW(int exStyle, string name, string title, int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr data);
        [DllImport("user32.dll")] public static extern bool DestroyWindow(IntPtr window);
        [DllImport("user32.dll")] public static extern IntPtr DefWindowProcW(IntPtr window, uint message, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr window, int how);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] public static extern IntPtr SetFocus(IntPtr window);
        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetTimer(IntPtr window, nint id, uint milliseconds, IntPtr proc);
        [DllImport("user32.dll")] public static extern int GetMessageW(out MSG m, IntPtr window, uint min, uint max);
        [DllImport("user32.dll")] public static extern bool TranslateMessage(ref MSG m);
        [DllImport("user32.dll")] public static extern IntPtr DispatchMessageW(ref MSG m);
        [DllImport("user32.dll")] public static extern void PostQuitMessage(int code);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(POINT p, uint flags);
        [DllImport("user32.dll")] public static extern bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFO info);
        [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr monitor, int kind, out uint x, out uint y);
        [DllImport("user32.dll")] public static extern bool InvalidateRect(IntPtr window, ref RECT area, bool erase);
        [DllImport("user32.dll")] public static extern IntPtr BeginPaint(IntPtr window, out PAINTSTRUCT paint);
        [DllImport("user32.dll")] public static extern bool EndPaint(IntPtr window, ref PAINTSTRUCT paint);
        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr window, IntPtr dc);
        [DllImport("gdi32.dll", SetLastError = true)] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);
        [DllImport("gdi32.dll", SetLastError = true)] public static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFO info, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr thing);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr thing);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern int SaveDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern bool RestoreDC(IntPtr dc, int saved);
        [DllImport("gdi32.dll")] public static extern int ExcludeClipRect(IntPtr dc, int left, int top, int right, int bottom);
        [DllImport("gdi32.dll")] public static extern bool GdiFlush();
        [DllImport("gdi32.dll", SetLastError = true)] public static extern bool BitBlt(IntPtr dc, int x, int y, int width, int height, IntPtr from, int fromX, int fromY, int how);
    }
}
