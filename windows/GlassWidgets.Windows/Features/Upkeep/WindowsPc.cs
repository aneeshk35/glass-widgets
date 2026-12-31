using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using GlassWidgets.Features.Upkeep;
using Microsoft.Win32.SafeHandles;
using static GlassWidgets.Windows.Features.Upkeep.UpkeepNative;

namespace GlassWidgets.Windows.Features.Upkeep;

/// <summary>Processes, windows and power of this PC. Any thread but the UI's.</summary>
internal sealed class WindowsPc : IPc
{
    // ---- Looking at processes

    private readonly Lock _gate = new();
    /// <summary>Whose it is and where its program is never changes, so each process is only opened once.</summary>
    private Dictionary<ProcId, (bool Mine, string Path)> _known = [];
    private readonly SecurityIdentifier? _me = WindowsIdentity.GetCurrent().User;
    private readonly uint _session = ProcessIdToSessionId(Environment.ProcessId, out var s) ? s : uint.MaxValue;

    public IReadOnlyList<Proc> Processes()
    {
        lock (_gate)
        {
            var size = 1 << 20;
            for (var tries = 0; tries < 6; tries++)
            {
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    var status = NtQuerySystemInformation(SystemProcessInformation, buffer, size, out var needed);
                    // More may have started by the next try.
                    if (status == LengthMismatch) { size = Math.Max(size * 2, needed + (64 << 10)); continue; }
                    return status == 0 ? Read(buffer) : [];
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            return [];
        }
    }

    private List<Proc> Read(IntPtr at)
    {
        List<Proc> all = [];
        Dictionary<ProcId, (bool, string)> known = [];
        while (true)
        {
            var e = Marshal.PtrToStructure<ProcessEntry>(at);
            var id = new ProcId((int)e.UniqueProcessId, e.CreateTime);
            // Zero is the idle time, not a program. One without threads has already ended.
            if (id.Pid != 0 && e.NumberOfThreads > 0)
            {
                var file = e.ImageName.Buffer == IntPtr.Zero ? "" : Marshal.PtrToStringUni(e.ImageName.Buffer, e.ImageName.Length / 2);
                if (!_known.TryGetValue(id, out var k)) k = e.SessionId == _session ? Identify(id) : default;
                known[id] = k;
                all.Add(new(id, (int)e.InheritedFromUniqueProcessId, NameOf(file), k.Mine, k.Mine ? k.Path : "", TimeSpan.FromTicks(e.UserTime + e.KernelTime), e.WorkingSetPrivateSize));
            }
            if (e.NextEntryOffset == 0) break;
            at += (int)e.NextEntryOffset;
        }
        _known = known;
        return all;
    }

    private static string NameOf(string file) => file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file;

    private (bool Mine, string Path) Identify(ProcId id)
    {
        using var h = Open(id, QueryLimited);
        return h == null || !IsMine(h) ? default : (true, PathOf(h) ?? "");
    }

    /// <summary>Opens exactly this process, or null when it has ended, its id went to another one, or Windows says no.</summary>
    private static SafeProcessHandle? Open(ProcId id, uint access)
    {
        var h = OpenProcess(access | QueryLimited, false, id.Pid);
        if (!h.IsInvalid && GetProcessTimes(h, out var created, out _, out _, out _) && created == id.Start) return h;
        h.Dispose();
        return null;
    }

    private bool IsMine(SafeProcessHandle h)
    {
        if (_me == null || !OpenProcessToken(h, TokenQuery, out var token)) return false;
        using (token)
        {
            GetTokenInformation(token, TokenUser, IntPtr.Zero, 0, out var size);
            if (size <= 0) return false;
            var buffer = Marshal.AllocHGlobal(size);
            try { return GetTokenInformation(token, TokenUser, buffer, size, out _) && _me == new SecurityIdentifier(Marshal.ReadIntPtr(buffer)); }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    private static string? PathOf(SafeProcessHandle h)
    {
        var name = new char[32768];
        var size = name.Length;
        return QueryFullProcessImageNameW(h, 0, name, ref size) ? new string(name, 0, size) : null;
    }

    public string CommandLine(ProcId id)
    {
        using var h = Open(id, QueryLimited);
        if (h == null || !IsMine(h)) return "";
        // The longest one Windows allows, and the header in front of it.
        const int size = 66 << 10;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (NtQueryInformationProcess(h, ProcessCommandLineInformation, buffer, size, out _) != 0) return "";
            var text = Marshal.PtrToStructure<UnicodeString>(buffer);
            return text.Buffer == IntPtr.Zero ? "" : Marshal.PtrToStringUni(text.Buffer, text.Length / 2);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public bool IsAlive(ProcId id)
    {
        using var h = Open(id, Synchronize);
        return h != null ? IsRunning(h) : Processes().Any(p => p.Id == id);
    }

    private static bool IsRunning(SafeProcessHandle h) => WaitForSingleObject(h, 0) == WaitTimeout;

    // ---- Windows on the screen

    /// <summary>Every program with a user interface has some of these, so they don't mean it has a window.</summary>
    private static readonly string[] Helpers = ["IME", "MSCTFIME UI", "CicMarshalWndClass", "GDI+ Hook Window Class", "tooltips_class32", "Base_PowerMessageWindow", "Chrome_SystemMessageWindow", ".NET-BroadcastEventWindow", "PseudoConsoleWindow", "ConsoleWindowClass"];

    private static List<(IntPtr Window, int Pid, bool Visible, string Type)> Windows()
    {
        List<(IntPtr, int, bool, string)> found = [];
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            var type = Native.ClassOf(hwnd);
            // Store apps sit inside a frame that belongs to Windows.
            if (type == "ApplicationFrameWindow" && FindWindowExW(hwnd, IntPtr.Zero, "Windows.UI.Core.CoreWindow", null) is var inner && inner != IntPtr.Zero) GetWindowThreadProcessId(inner, out pid);
            found.Add((hwnd, pid, IsWindowVisible(hwnd) && GetWindowRect(hwnd, out var r) && r.Right > r.Left && r.Bottom > r.Top, type));
            return true;
        }, IntPtr.Zero);
        return found;
    }

    public (HashSet<int> Visible, HashSet<int> Any) WindowOwners()
    {
        var all = Windows();
        // Windows names one of the programs in a console as its owner, but the console isn't that program's own window.
        return ([.. all.Where(w => w.Visible && w.Type != "ConsoleWindowClass").Select(w => w.Pid)], [.. all.Where(w => w.Visible || !Helpers.Any(h => w.Type.StartsWith(h, StringComparison.Ordinal))).Select(w => w.Pid)]);
    }

    public bool Focus(ProcId id)
    {
        var tree = new ProcTree(Processes());
        if (tree.Find(id) is not { } start) return false;
        var windows = Windows();
        foreach (var p in tree.Above(start).Prepend(start))
        {
            // Terminals opened from this app are its children, and its own windows aren't where the agent is.
            if (Procs.IsSelf(p) || p.Name.Equals("explorer", StringComparison.OrdinalIgnoreCase)) return false;
            List<int> pids = [p.Id.Pid, .. tree.Children(p).Where(c => c.Name.ToLowerInvariant() is "conhost" or "openconsole").Select(c => c.Id.Pid)];
            var mine = windows.Where(w => pids.Contains(w.Pid)).ToList();
            var target = mine.FirstOrDefault(w => w.Visible).Window;
            // Windows Terminal keeps a hidden window for each console, and that one is owned by the terminal's own.
            if (target == IntPtr.Zero && mine.FirstOrDefault(w => w.Type == "PseudoConsoleWindow").Window is var console && console != IntPtr.Zero
                && Native.GetAncestor(console, RootOwner) is var owner && owner != console && IsWindowVisible(owner)) target = owner;
            if (target == IntPtr.Zero) continue;
            if (IsIconic(target)) ShowWindowAsync(target, SwRestore);
            return SetForegroundWindow(target);
        }
        return false;
    }

    // ---- Closing and ending

    /// <summary>Opens a process only when it's still exactly this one, this user's, and nothing Windows or this app needs.</summary>
    private SafeProcessHandle? OpenChecked(ProcId id, string path, uint access)
    {
        var h = Open(id, access | Synchronize);
        if (h == null) return null;
        var now = PathOf(h) ?? "";
        var p = new Proc(id, 0, NameOf(Path.GetFileName(now)), IsMine(h) && ProcessIdToSessionId(id.Pid, out var session) && session == _session, now, default, 0);
        if (IsRunning(h) && Folders.Same(now, path) && !Procs.IsProtected(p) && !(IsProcessCritical(h, out var critical) && critical)) return h;
        h.Dispose();
        return null;
    }

    public bool AskToClose(ProcId id, string path)
    {
        // The id can't go to another program while this is open.
        using var h = OpenChecked(id, path, 0);
        if (h == null) return false;
        var asked = 0;
        foreach (var w in Windows().Where(w => w.Visible && w.Pid == id.Pid)) if (PostMessageW(w.Window, WmClose, IntPtr.Zero, IntPtr.Zero)) asked++;
        return asked > 0;
    }

    public bool End(ProcId id, string path)
    {
        using var h = OpenChecked(id, path, Terminate);
        return h != null && TerminateProcess(h, 1);
    }

    public bool EndTree(ProcId id)
    {
        if (id.Pid <= 4 || id.Pid == Environment.ProcessId) return false;
        HashSet<ProcId> ours = [id];
        var visible = WindowOwners().Visible;
        // A program can start another one while it's being ended, so look again until nothing new shows up.
        for (var round = 0; round < 4; round++)
        {
            var tree = new ProcTree(Processes());
            var before = ours.Count;
            for (var more = true; more;)
            {
                more = false;
                foreach (var p in tree.All)
                {
                    if (!p.Mine || ours.Contains(p.Id) || p.Id.Pid == Environment.ProcessId) continue;
                    // The parent may have ended a moment ago; its id still tells whose child this is.
                    var parent = tree.Parent(p)?.Id ?? ours.FirstOrDefault(o => o.Pid == p.Parent && o.Start <= p.Id.Start);
                    if (parent.Pid == 0 || !ours.Contains(parent)) continue;
                    // A browser it opened for the person, or a tool that other work shares.
                    if (visible.Contains(p.Id.Pid) || JanitorStore.IsShared(p.Name) && p.Name.ToLowerInvariant() is not ("conhost" or "openconsole")) continue;
                    ours.Add(p.Id);
                    more = true;
                }
            }
            if (round > 0 && ours.Count == before) break;
            // The one that starts the others goes first.
            foreach (var one in ours)
            {
                using var h = Open(one, Terminate | Synchronize);
                if (h != null && IsRunning(h) && IsMine(h)) TerminateProcess(h, 1);
            }
            Thread.Sleep(60);
        }
        return !IsAlive(id);
    }

    // ---- The rest

    private readonly Dictionary<string, string?> _names = new(StringComparer.OrdinalIgnoreCase);

    public string? AppName(string path)
    {
        lock (_names)
        {
            if (_names.TryGetValue(path, out var known)) return known;
            string? name = null;
            try { name = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
            if (name is not { Length: > 0 and <= 60 } || name is "Electron") name = null;
            if (_names.Count > 500) _names.Clear();
            return _names[path] = name;
        }
    }

    public (TimeSpan Cpu, long Memory, long Total)? Whole()
    {
        var m = new Native.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<Native.MEMORYSTATUSEX>() };
        // Windows counts idle time as part of the kernel's.
        if (!Native.GetSystemTimes(out var idle, out var kernel, out var user) || !Native.GlobalMemoryStatusEx(ref m)) return null;
        return (TimeSpan.FromTicks(kernel - idle + user), (long)(m.ullTotalPhys - m.ullAvailPhys), (long)m.ullTotalPhys);
    }

    public double? Battery() => GetSystemPowerStatus(out var s) && s.AcLine == 0 && (s.BatteryFlag & 128) == 0 && s.BatteryPercent <= 100 ? s.BatteryPercent / 100.0 : null;

    private readonly Lock _awakeGate = new();
    private readonly AutoResetEvent _ask = new(false), _answer = new(false);
    private Thread? _awake;
    private volatile bool _wanted, _worked;

    /// <summary>Windows ties this wish to the thread that made it, so one thread makes them all and stays.</summary>
    public bool StayAwake(bool on)
    {
        lock (_awakeGate)
        {
            if (_awake == null)
            {
                if (!on) return true;
                _awake = new Thread(() =>
                {
                    while (_ask.WaitOne())
                    {
                        _worked = SetThreadExecutionState(_wanted ? Continuous | SystemRequired : Continuous) != 0;
                        _answer.Set();
                    }
                }) { IsBackground = true, Name = "Keep awake" };
                _awake.Start();
            }
            _wanted = on;
            _ask.Set();
            _answer.WaitOne();
            return _worked;
        }
    }

    public bool Terminal(string folder, params string[] command) => OpenIn.Terminal(folder, command);
}
