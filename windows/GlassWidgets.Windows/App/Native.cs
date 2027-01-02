using System;
using System.Runtime.InteropServices;
using GlassLink;

namespace GlassWidgets.Windows;

internal static class Native
{
    // ---- Window placement: keep widgets under every normal window and out of Alt+Tab.

    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_NOACTIVATE = 0x08000000;
    public const int WS_EX_TOPMOST = 0x00000008;
    public const int WM_WINDOWPOSCHANGING = 0x0046, WM_SYSCOMMAND = 0x0112, WM_MOVING = 0x0216, SC_CLOSE = 0xF060;
    public const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;
    public static readonly IntPtr HWND_BOTTOM = new(1), HWND_TOPMOST = new(-1), HWND_NOTOPMOST = new(-2);

    [StructLayout(LayoutKind.Sequential)]
    public struct WINDOWPOS
    {
        public IntPtr hwnd, hwndInsertAfter;
        public int x, y, cx, cy;
        public uint flags;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr value);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    // ---- What's in front of the widgets

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint process);
    public static bool PointerIsOnThisApp()
    {
        if (!GetCursorPos(out var p)) return true;
        _ = GetWindowThreadProcessId(WindowFromPoint(p), out var process);
        return process == Environment.ProcessId;
    }
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);
    public delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);
    [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hWnd, char[] text, int max);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string? type, string? title);

    public static string ClassOf(IntPtr hwnd)
    {
        var text = new char[128];
        return new string(text, 0, Math.Max(0, GetClassNameW(hwnd, text, text.Length)));
    }

    /// <summary>
    /// Whether "Show desktop" (Win+D) has raised the desktop over the windows. `marker` is the title of a window that's
    /// always at the bottom of the stack: normally the desktop is even lower. Just clicking the wallpaper raises nothing.
    /// </summary>
    public static bool DesktopIsRaised(string marker)
    {
        const string icons = "SHELLDLL_DefView";
        // The window that holds the icons: the shell's own, or one Windows made for them.
        IntPtr shell = GetShellWindow(), desktop = shell != IntPtr.Zero && FindWindowExW(shell, IntPtr.Zero, icons, null) != IntPtr.Zero ? shell : IntPtr.Zero;
        for (var w = IntPtr.Zero; desktop == IntPtr.Zero && (w = FindWindowExW(IntPtr.Zero, w, "WorkerW", null)) != IntPtr.Zero;)
            if (IsWindowVisible(w) && FindWindowExW(w, IntPtr.Zero, icons, null) != IntPtr.Zero) desktop = w;
        return desktop != IntPtr.Zero && FindWindowExW(IntPtr.Zero, desktop, null, marker) != IntPtr.Zero;
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    /// <summary>A dark title bar, for the app's normal windows.</summary>
    public static void DarkTitleBar(IntPtr hwnd) { var on = 1; try { DwmSetWindowAttribute(hwnd, 20, ref on, 4); } catch (DllNotFoundException) { } }

    // ---- Known folders

    private static readonly Guid FOLDERID_Downloads = new("374DE290-123F-4565-9164-39C4925E467B");

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint flags, IntPtr token, out IntPtr path);

    /// <summary>
    /// The user's real Downloads folder. Users can move it (Properties → Location), and only the
    /// known-folder registration follows, so %USERPROFILE%\Downloads is just the fallback.
    /// </summary>
    public static string DownloadsFolder()
    {
        var path = IntPtr.Zero;
        try
        {
            if (SHGetKnownFolderPath(FOLDERID_Downloads, 0, IntPtr.Zero, out path) == 0 && Marshal.PtrToStringUni(path) is { Length: > 0 } p)
                return p;
        }
        catch { }
        finally { Marshal.FreeCoTaskMem(path); }   // the shell allocates it even when the call fails
        return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    // ---- System status

    [DllImport("kernel32.dll")] public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX status);

    // ---- DPAPI, so the private key on disk is only readable by this Windows user.

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB { public int cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DATA_BLOB dataIn, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, ref DATA_BLOB dataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref DATA_BLOB dataIn, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, ref DATA_BLOB dataOut);

    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr mem);

    private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    public sealed class DpapiProtector : IKeyProtector, IProtector
    {
        public byte[] Protect(byte[] data) => Run(data, protect: true);
        public byte[] Unprotect(byte[] data) => Run(data, protect: false);

        private static byte[] Run(byte[] data, bool protect)
        {
            var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                var input = new DATA_BLOB { cbData = data.Length, pbData = handle.AddrOfPinnedObject() };
                var output = new DATA_BLOB();
                var ok = protect
                    ? CryptProtectData(ref input, "Glass Widgets identity", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref output)
                    : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref output);
                if (!ok) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                var result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, output.cbData);
                LocalFree(output.pbData);
                return result;
            }
            finally { handle.Free(); }
        }
    }
}
