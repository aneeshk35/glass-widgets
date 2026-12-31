using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using GlassWidgets.Features.Agents;
using Microsoft.Win32.SafeHandles;

namespace GlassWidgets.Windows.Features.Agents;

/// <summary>
/// The Claude Code and Codex processes on this PC. Windows has no plain way to ask where a program runs, so its folder is
/// read from the program's own start-up block, the way Task Manager-like tools do. Nothing is changed in it. One caller at
/// a time.
/// </summary>
internal sealed class WindowsAgentProcesses : IAgentProcesses
{
    private sealed record Known(DateTime Started, AgentCommand.Found? What, string Folder);

    private readonly Dictionary<int, Known> _known = [];
    private List<AgentNative.Entry> _all = [];

    public IReadOnlyList<AgentProcess>? List()
    {
        if (AgentNative.Processes() is not { } all) return null;
        _all = all;
        var found = new List<(AgentProcess Process, AgentNative.Entry Entry, bool ByScript)>();
        var seen = new HashSet<int>();
        foreach (var e in all.Where(e => AgentCommand.MayBeAgent(e.Exe)))
        {
            // Reading its folder needs more rights than the rest, which a program run as administrator doesn't give.
            using var process = AgentNative.Open(e.Pid, memory: true) ?? AgentNative.Open(e.Pid, memory: false);
            if (process == null || AgentNative.StartOf(process) is not { } started) continue;
            seen.Add(e.Pid);
            if (_known.GetValueOrDefault(e.Pid) is not { } known || known.Started != started)
            {
                var what = AgentNative.PathOf(process) is { } path ? AgentCommand.Read(e.Exe, path, AgentNative.CommandLineOf(process)) : null;
                known = new(started, what, what == null ? "" : AgentPaths.Clean(AgentNative.FolderOf(process) ?? ""));
                // One that has only just started may still be setting itself up, so it's asked again next time.
                if (DateTime.UtcNow - started > TimeSpan.FromSeconds(10)) _known[e.Pid] = known;
            }
            if (known.What is { } w) found.Add((new(e.Pid, started, w.Tool, known.Folder, w.Session, w.Fork, w.Shared), e, w.ByScript));
        }
        foreach (var gone in _known.Keys.Where(k => !seen.Contains(k)).ToList()) _known.Remove(gone);
        // The npm version is a small script that starts the real program and waits for it: that's one session, not two.
        return [.. found.Where(f => !f.ByScript || !found.Exists(c => !c.ByScript && c.Entry.Parent == f.Entry.Pid && c.Process.Tool == f.Process.Tool && c.Process.Started >= f.Process.Started)).Select(f => f.Process)];
    }

    public DateTime? NewestChild(int pid)
    {
        var newest = DateTime.MinValue;
        foreach (var e in _all.Where(e => e.Parent == pid && e.Pid != pid))
        {
            using var child = AgentNative.Open(e.Pid, memory: false);
            if (child == null)
            {
                // Ended since the list was made, or Windows won't say anything about it.
                if (Marshal.GetLastPInvokeError() == AgentNative.Gone) continue;
                return null;
            }
            if (AgentNative.StartOf(child) is { } started && started > newest) newest = started;
        }
        return newest;
    }
}

/// <summary>Shows where a session runs.</summary>
internal static class AgentOpen
{
    /// <summary>Brings forward the window a session runs in, or opens its folder when there's no window to find.</summary>
    public static void Focus(AgentSession session)
    {
        if (AppPaths.IsTemporary) return;
        _ = Task.Run(() =>
        {
            try
            {
                if (session.WindowPid is { } pid && WindowOf(pid, session.Project) is { } window) { AgentNative.Show(window); return; }
                if (session.Folder.Length > 0) OpenIn.Folder(session.Folder);
            }
            catch (Exception e) { Log.Error(nameof(AgentOpen), e); }
        });
    }

    /// <summary>The window of the program itself or of whatever started it: a terminal, an editor, the desktop app.</summary>
    private static IntPtr? WindowOf(int pid, string project)
    {
        if (AgentNative.Processes() is not { } all) return null;
        var byId = all.ToDictionary(e => e.Pid);
        var windows = AgentNative.Windows();
        DateTime? before = null;
        for (var steps = 0; steps < 16 && byId.TryGetValue(pid, out var e); steps++, pid = e.Parent)
        {
            // Everything started from the Start menu or by Windows ends up here, and those windows aren't its.
            if (e.Exe.ToLowerInvariant() is "explorer.exe" or "services.exe" or "svchost.exe" or "wininit.exe" or "winlogon.exe" or "sihost.exe") return null;
            using (var process = AgentNative.Open(e.Pid, memory: false))
            {
                var started = process == null ? null : AgentNative.StartOf(process);
                // A parent that's younger than its child is another program that got the number of one that ended.
                if (started > before) return null;
                before = started ?? before;
            }
            var mine = windows.Where(w => w.Pid == e.Pid).ToList();
            // A terminal like Windows Terminal isn't a parent of what runs in it. The program's hidden console window
            // belongs to the terminal's window, though.
            foreach (var console in mine.Where(w => w.Class == "PseudoConsoleWindow"))
                if (Native.GetAncestor(console.Handle, 3 /* the owner of all */) is var owner && owner != console.Handle && windows.Exists(w => w.Handle == owner && w.Visible)) return owner;
            // An editor can have several windows in one process, and their titles name the project.
            var shown = mine.Where(w => w.Visible && w.Title.Length > 0).ToList();
            if (shown.Count > 0) return (shown.Find(w => project.Length > 0 && w.Title.Contains(project, StringComparison.OrdinalIgnoreCase)) ?? shown[0]).Handle;
        }
        return null;
    }
}

/// <summary>What Windows says about processes and their windows.</summary>
internal static unsafe class AgentNative
{
    // ---- The list

    /// <param name="Exe">The program's file name.</param>
    public sealed record Entry(int Pid, int Parent, string Exe);

    /// <summary>Every process now, or null when Windows doesn't say.</summary>
    public static List<Entry>? Processes()
    {
        var list = CreateToolhelp32Snapshot(2 /* processes */, 0);
        if (list == new IntPtr(-1)) return null;
        try
        {
            var all = new List<Entry>();
            var e = new PROCESSENTRY32W { dwSize = (uint)sizeof(PROCESSENTRY32W) };
            for (var more = Process32FirstW(list, &e); more != 0; more = Process32NextW(list, &e)) all.Add(new((int)e.th32ProcessID, (int)e.th32ParentProcessID, new string(e.szExeFile)));
            return all.Count > 0 ? all : null;
        }
        finally { CloseHandle(list); }
    }

    // ---- One process

    /// <summary>The error for a process that has ended.</summary>
    public const int Gone = 87;

    public static SafeProcessHandle? Open(int pid, bool memory)
    {
        var h = OpenProcess(0x1000u /* limited information */ | (memory ? 0x10u /* read memory */ : 0), 0, (uint)pid);
        return h == IntPtr.Zero ? null : new SafeProcessHandle(h, true);
    }

    /// <summary>UTC. Null when it can't be told, and for one that has ended but is still held open by another program.</summary>
    public static DateTime? StartOf(SafeProcessHandle p)
    {
        long made, exited, kernel, user;
        return GetProcessTimes(p.DangerousGetHandle(), &made, &exited, &kernel, &user) != 0 && exited == 0 ? DateTime.FromFileTimeUtc(made) : null;
    }

    public static string? PathOf(SafeProcessHandle p)
    {
        const int most = 32768;
        var text = stackalloc char[most];
        uint length = most;
        return QueryFullProcessImageNameW(p.DangerousGetHandle(), 0, text, &length) != 0 ? new string(text, 0, (int)length) : null;
    }

    public static string? CommandLineOf(SafeProcessHandle p)
    {
        // As long as a command line can be, and the text's own header.
        var buffer = new byte[2 * 32768 + 64];
        fixed (byte* b = buffer)
        {
            uint size;
            if (NtQueryInformationProcess(p.DangerousGetHandle(), 60 /* command line */, b, (uint)buffer.Length, &size) != 0) return null;
            var s = (UNICODE_STRING*)b;
            var start = (byte*)s->Buffer;
            return start >= b && start + s->Length <= b + buffer.Length ? new string((char*)start, 0, s->Length / 2) : null;
        }
    }

    /// <summary>The folder it's in now. These places in its memory have been the same in every 64-bit Windows; anywhere else
    /// it's left unknown.</summary>
    public static string? FolderOf(SafeProcessHandle p)
    {
        if (sizeof(nint) != 8) return null;
        PROCESS_BASIC_INFORMATION info;
        uint size;
        if (NtQueryInformationProcess(p.DangerousGetHandle(), 0, &info, (uint)sizeof(PROCESS_BASIC_INFORMATION), &size) != 0 || info.PebBaseAddress == 0) return null;
        nint parameters;
        UNICODE_STRING folder;
        if (!Read(p, info.PebBaseAddress + 0x20, &parameters, sizeof(nint)) || parameters == 0 || !Read(p, parameters + 0x38, &folder, sizeof(UNICODE_STRING))) return null;
        if (folder.Length == 0 || folder.Length % 2 != 0 || folder.Buffer == 0) return null;
        var text = new char[folder.Length / 2];
        fixed (char* t = text) if (!Read(p, folder.Buffer, t, folder.Length)) return null;
        var path = new string(text);
        return Path.IsPathFullyQualified(path) ? path : null;
    }

    private static bool Read(SafeProcessHandle p, nint at, void* into, int bytes)
    {
        nuint got;
        return ReadProcessMemory(p.DangerousGetHandle(), at, into, (nuint)bytes, &got) != 0 && got == (nuint)bytes;
    }

    // ---- Windows

    public sealed record Window(IntPtr Handle, int Pid, string Class, string Title, bool Visible);

    /// <summary>Every window that isn't inside another, front to back.</summary>
    public static List<Window> Windows()
    {
        var handles = new List<IntPtr>();
        EnumWindowsProc add = (h, _) => { handles.Add(h); return true; };
        EnumWindows(add, IntPtr.Zero);
        GC.KeepAlive(add);
        var all = new List<Window>();
        var text = new char[256];
        foreach (var h in handles)
        {
            uint pid;
            _ = GetWindowThreadProcessId(h, &pid);
            // The text Windows keeps for the window, so one that has stopped responding can't hold this up.
            int length;
            fixed (char* t = text) length = InternalGetWindowText(h, t, text.Length);
            all.Add(new(h, (int)pid, Native.ClassOf(h), new string(text, 0, Math.Clamp(length, 0, text.Length)), IsWindowVisible(h) != 0));
        }
        return all;
    }

    /// <summary>To the front, out of the taskbar if it was minimized.</summary>
    public static void Show(IntPtr window)
    {
        if (IsIconic(window) != 0) ShowWindowAsync(window, 9 /* restore */);
        SetForegroundWindow(window);
    }

    // ---- From Windows' own headers

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public nuint th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        public fixed char szExeFile[260];
    }

    [StructLayout(LayoutKind.Sequential)] private struct UNICODE_STRING { public ushort Length, MaximumLength; public nint Buffer; }
    [StructLayout(LayoutKind.Sequential)] private struct PROCESS_BASIC_INFORMATION { public nint ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId; }

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr state);

    [DllImport("kernel32.dll")] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll")] private static extern int Process32FirstW(IntPtr list, PROCESSENTRY32W* entry);
    [DllImport("kernel32.dll")] private static extern int Process32NextW(IntPtr list, PROCESSENTRY32W* entry);
    [DllImport("kernel32.dll")] private static extern int CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, int inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern int GetProcessTimes(IntPtr process, long* made, long* exited, long* kernel, long* user);
    [DllImport("kernel32.dll")] private static extern int QueryFullProcessImageNameW(IntPtr process, uint flags, char* path, uint* length);
    [DllImport("kernel32.dll")] private static extern int ReadProcessMemory(IntPtr process, nint address, void* into, nuint size, nuint* got);
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(IntPtr process, int what, void* into, uint size, uint* got);
    [DllImport("user32.dll")] private static extern int EnumWindows(EnumWindowsProc each, IntPtr state);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, uint* pid);
    [DllImport("user32.dll")] private static extern int InternalGetWindowText(IntPtr window, char* text, int most);
    [DllImport("user32.dll")] private static extern int IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern int IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern int ShowWindowAsync(IntPtr window, int how);
    [DllImport("user32.dll")] private static extern int SetForegroundWindow(IntPtr window);
}
