using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace GlassWidgets.Windows.Features.Desk;

/// <summary>The Windows calls the Desk widgets need.</summary>
internal static class DeskNative
{
    // ---- Battery of this PC and of Bluetooth devices

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS { public byte Line, Flag, Percent, Saver; public uint Left, Full; }

    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

    public static GlassWidgets.Features.Desk.PcBattery? PcBattery() =>
        GetSystemPowerStatus(out var s) ? GlassWidgets.Features.Desk.Batteries.Pc(s.Line, s.Flag, s.Percent) : null;

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY { public Guid Set; public uint Id; }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_ID_List_SizeW(out uint length, string? filter, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_ID_ListW(string? filter, [Out] char[] buffer, uint length, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Get_DevNode_PropertyW(uint node, in DEVPROPKEY key, out uint type, out byte value, ref uint size, uint flags);

    /// <summary>The battery level that Windows keeps on parts of Bluetooth devices, the one its own Settings page shows.</summary>
    public static List<GlassWidgets.Features.Desk.BatteryNode> BatteryNodes()
    {
        const uint byEnumerator = 1, presentOnly = 0x100, typeByte = 3;
        var key = new DEVPROPKEY { Set = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), Id = 2 };
        var found = new List<GlassWidgets.Features.Desk.BatteryNode>();
        foreach (var bus in new[] { "BTHENUM", "BTHLE", "BTHLEDEVICE", "BTHHFENUM" })
        {
            if (CM_Get_Device_ID_List_SizeW(out var length, bus, byEnumerator | presentOnly) != 0 || length is < 2 or > 1 << 20) continue;
            var ids = new char[length];
            if (CM_Get_Device_ID_ListW(bus, ids, length, byEnumerator | presentOnly) != 0) continue;
            foreach (var id in new string(ids).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                uint size = 1;
                if (CM_Locate_DevNodeW(out var node, id, 0) == 0 && CM_Get_DevNode_PropertyW(node, key, out var type, out var level, ref size, 0) == 0 && type == typeByte && size == 1)
                    found.Add(new(id, level));
            }
        }
        return found;
    }

    // ---- Folders and the Recycle Bin

    private static readonly Guid FOLDERID_Screenshots = new("B7BEDE81-DF94-4682-A7D8-57A52620B86F");

    [DllImport("shell32.dll")] private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

    /// <summary>Where Windows saves screenshots (Win + Print Screen and Snipping Tool), wherever the person moved it. The folder is
    /// first made by the first screenshot, so it may not exist yet.</summary>
    public static string ScreenshotsFolder()
    {
        const uint evenIfMissing = 0x4000;      // KF_FLAG_DONT_VERIFY
        var path = IntPtr.Zero;
        try { if (SHGetKnownFolderPath(FOLDERID_Screenshots, evenIfMissing, IntPtr.Zero, out path) == 0 && Marshal.PtrToStringUni(path) is { Length: > 0 } p) return p; }
        finally { Marshal.FreeCoTaskMem(path); }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SHFILEOPSTRUCTW { public IntPtr Window; public uint Function; public IntPtr From, To; public ushort Flags; public int Aborted; public IntPtr Names, Title; }

    [DllImport("shell32.dll")] private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW op);

    /// <summary>Moves one file to the Recycle Bin. Where there's none (some network drives) Windows itself asks first.</summary>
    public static bool Recycle(string path)
    {
        const uint delete = 3;
        const ushort undo = 0x40, quiet = 0x4, noQuestions = 0x10, noErrors = 0x400, warnIfGone = 0x4000;
        // A list of paths, each ending in a zero, with one more zero at the end.
        var from = Marshal.StringToCoTaskMemUni(path + "\0");
        try
        {
            var op = new SHFILEOPSTRUCTW { Function = delete, From = from, Flags = undo | quiet | noQuestions | noErrors | warnIfGone };
            return SHFileOperationW(ref op) == 0 && op.Aborted == 0 && !File.Exists(path);
        }
        finally { Marshal.FreeCoTaskMem(from); }
    }

    /// <summary>Runs work that needs a thread of the kind the Windows shell expects, without blocking the widgets.</summary>
    public static System.Threading.Tasks.Task<T> OnShellThread<T>(Func<T> work)
    {
        var done = new System.Threading.Tasks.TaskCompletionSource<T>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        var t = new Thread(() => { try { done.SetResult(work()); } catch (Exception e) { done.SetException(e); } }) { IsBackground = true, Name = "Shell" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return done.Task;
    }

    // ---- Clipboard

    public const int WM_CLIPBOARDUPDATE = 0x031D;
    public const uint CF_DIB = 8, CF_UNICODETEXT = 13, CF_HDROP = 15, CF_DIBV5 = 17;

    [DllImport("user32.dll", SetLastError = true)] public static extern bool AddClipboardFormatListener(IntPtr window);
    [DllImport("user32.dll")] public static extern bool RemoveClipboardFormatListener(IntPtr window);
    [DllImport("user32.dll")] public static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] public static extern IntPtr GetClipboardOwner();
    [DllImport("user32.dll")] public static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern uint RegisterClipboardFormatW(string name);
    [DllImport("user32.dll")] public static extern bool OpenClipboard(IntPtr window);
    [DllImport("user32.dll")] public static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(IntPtr memory);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint DragQueryFileW(IntPtr drop, uint index, [Out] char[]? name, uint length);

    /// <summary>The bytes of one format, with the clipboard open. Null when it isn't there or is bigger than `limit`.</summary>
    public static byte[]? ClipboardBytes(uint format, long limit)
    {
        var handle = GetClipboardData(format);
        if (handle == IntPtr.Zero) return null;
        var size = (long)GlobalSize(handle);
        if (size <= 0 || size > limit) return null;
        var at = GlobalLock(handle);
        if (at == IntPtr.Zero) return null;
        try { var bytes = new byte[size]; Marshal.Copy(at, bytes, 0, bytes.Length); return bytes; }
        finally { GlobalUnlock(handle); }
    }

    /// <summary>The copied files, with the clipboard open. Null when there are none or more than `limit`.</summary>
    public static List<string>? ClipboardFiles(int limit)
    {
        var drop = GetClipboardData(CF_HDROP);
        if (drop == IntPtr.Zero) return null;
        var count = DragQueryFileW(drop, uint.MaxValue, null, 0);
        if (count == 0 || count > limit) return null;
        var files = new List<string>();
        for (uint i = 0; i < count; i++)
        {
            var name = new char[DragQueryFileW(drop, i, null, 0) + 1];
            var n = DragQueryFileW(drop, i, name, (uint)name.Length);
            if (n > 0) files.Add(new string(name, 0, (int)n));
        }
        return files.Count > 0 ? files : null;
    }
}

/// <summary>Calls back, on a background thread, whenever anything under a key of the current user changes. No polling.</summary>
internal sealed class RegistryWatch : IDisposable
{
    [DllImport("advapi32.dll")] private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key, bool subtree, uint filter, SafeWaitHandle signal, bool async);

    private const uint Names = 1, Values = 4, AnyThread = 0x10000000;
    private readonly Lock _gate = new();
    private readonly RegistryKey _key;
    private readonly AutoResetEvent _signal = new(false);
    private readonly Action _changed;
    private RegisteredWaitHandle? _wait;
    private bool _closed;

    /// <summary>Null when the key doesn't exist or can't be watched.</summary>
    public static RegistryWatch? Of(string path, Action changed)
    {
        var key = Registry.CurrentUser.OpenSubKey(path);
        if (key == null) return null;
        var w = new RegistryWatch(key, changed);
        if (w.Arm()) { w._wait = ThreadPool.RegisterWaitForSingleObject(w._signal, w.Fired, null, Timeout.Infinite, executeOnlyOnce: false); return w; }
        w.Dispose();
        return null;
    }

    private RegistryWatch(RegistryKey key, Action changed) => (_key, _changed) = (key, changed);

    /// <summary>Windows tells once; asking again before reading means no change in between is missed.</summary>
    private bool Arm() => RegNotifyChangeKeyValue(_key.Handle, true, Names | Values | AnyThread, _signal.SafeWaitHandle, true) == 0;

    private void Fired(object? _, bool timedOut)
    {
        lock (_gate) { if (_closed) return; Arm(); }
        _changed();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _wait?.Unregister(null);
            _key.Dispose();
            _signal.Dispose();
        }
    }
}
