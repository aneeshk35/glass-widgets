using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using GlassWidgets.Features.LocalCode;
using Microsoft.Win32.SafeHandles;

namespace GlassWidgets.Windows.Features.LocalCode;

/// <summary>What's running on this PC, who listens on which port, and ending a server. Needs no administrator.</summary>
internal static unsafe class Programs
{
    // ---- Reading

    /// <summary>Every process with its parent and start. `Path` is only its file name; <see cref="Detailed"/> finds the rest.</summary>
    public static List<RunningProgram> Snapshot()
    {
        List<RunningProgram> found = [];
        var size = 1u << 20;
        // It grows while we ask, so give it room.
        for (var tries = 0; tries < 6; tries++)
        {
            var buffer = (byte*)NativeMemory.Alloc(size);
            try
            {
                var status = NtQuerySystemInformation(5, buffer, size, out var needed);
                if (status == StatusTooSmall) { size = Math.Max(size * 2, needed + (256u << 10)); continue; }
                if (status != 0) return found;
                for (var at = buffer; ;)
                {
                    var p = (SystemProcess*)at;
                    if ((int)p->Id > 4) found.Add(new((int)p->Id, (int)p->Parent, p->CreateTime, Text(p->ImageName), "", ""));
                    if (p->NextEntryOffset == 0) return found;
                    at += p->NextEntryOffset;
                }
            }
            finally { NativeMemory.Free(buffer); }
        }
        return found;
    }

    /// <summary>Adds the full path, command line and folder, as far as Windows shows them. Those of an administrator's programs stay partly unknown.</summary>
    public static RunningProgram Detailed(RunningProgram p)
    {
        using var full = OpenProcess(QueryLimited | ReadMemory, false, p.Id);
        using var h = full.IsInvalid ? OpenProcess(QueryLimited, false, p.Id) : full;
        // The id may belong to another program by now.
        if (h.IsInvalid || Started(h) != p.Start) return p;
        return p with { Path = FullPath(h) ?? p.Path, Command = CommandLineOf(h), Folder = full.IsInvalid ? "" : FolderOf(h) };
    }

    /// <summary>Everything running, with details.</summary>
    public static List<RunningProgram> All() => [.. Snapshot().Select(Detailed)];

    private static readonly AgentLogs Logs = new();

    /// <summary>Who is working where right now.</summary>
    public static Presence Present() => Presence.From(All(), Logs.Busy(DateTime.UtcNow), Environment.ProcessId, FolderTree.IsHeld);

    private static long Started(SafeProcessHandle h) => GetProcessTimes(h, out var made, out _, out _, out _) ? made : 0;

    private static string? FullPath(SafeProcessHandle h)
    {
        // Nearly always short, but Windows allows far longer ones.
        foreach (var most in new[] { 520, 32768 })
        {
            var text = new char[most];
            var length = most;
            fixed (char* t = text) if (QueryFullProcessImageNameW(h, 0, t, ref length)) return new string(text, 0, length);
        }
        return null;
    }

    private static string CommandLineOf(SafeProcessHandle h)
    {
        NtQueryInformationProcess(h, 60, null, 0, out var size);
        if (size is < 8 or > 1 << 20) return "";
        var buffer = new byte[size];
        fixed (byte* b = buffer) return NtQueryInformationProcess(h, 60, b, size, out _) == 0 ? Text(*(UnicodeString*)b) : "";
    }

    /// <summary>
    /// The folder a process works in. Windows has no call for that, so this reads it where the process itself keeps it.
    /// The places have been the same since Windows Vista; anything unexpected reads as "unknown".
    /// </summary>
    private static string FolderOf(SafeProcessHandle h)
    {
        if (!Environment.Is64BitProcess) return "";
        // A 32-bit program has a second copy, and that's the one it keeps up to date.
        nint old = 0;
        if (NtQueryInformationProcess(h, 26, &old, (uint)sizeof(nint), out _) == 0 && old != 0)
        {
            uint block32 = 0;
            UnicodeString32 name32;
            return Read(h, old + 0x10, &block32, 4) && block32 != 0 && Read(h, (nint)block32 + 0x24, &name32, (nuint)sizeof(UnicodeString32)) ? Remote(h, (nint)name32.Buffer, name32.Length) : "";
        }
        BasicInformation info;
        nint block = 0;
        UnicodeString name;
        return NtQueryInformationProcess(h, 0, &info, (uint)sizeof(BasicInformation), out _) == 0 && info.Peb != 0
            && Read(h, info.Peb + 0x20, &block, (nuint)sizeof(nint)) && block != 0 && Read(h, block + 0x38, &name, (nuint)sizeof(UnicodeString)) ? Remote(h, (nint)name.Buffer, name.Length) : "";
    }

    private static string Remote(SafeProcessHandle h, nint at, int bytes)
    {
        if (at == 0 || bytes is < 4 or > 65534 || bytes % 2 != 0) return "";
        var text = new char[bytes / 2];
        fixed (char* t = text) if (!Read(h, at, t, (nuint)bytes)) return "";
        var folder = new string(text);
        return !folder.Contains('\0') && CodePath.IsFull(folder) ? CodePath.Clean(folder) : "";
    }

    private static bool Read(SafeProcessHandle h, nint at, void* to, nuint size) => ReadProcessMemory(h, at, to, size, out var got) && got == size;

    private static string Text(UnicodeString s) => s.Buffer == null || s.Length == 0 ? "" : new string(s.Buffer, 0, s.Length / 2);

    // ---- Ports

    /// <summary>Every TCP port something listens on. Null when Windows won't say.</summary>
    public static List<Listener>? Listeners()
    {
        if (Table(2) is not { } v4) return null;
        // A PC can have IPv6 turned off.
        var v6 = Table(23) ?? [];
        return [.. Listener.Parse(v4, false), .. Listener.Parse(v6, true)];
    }

    private static byte[]? Table(int family)
    {
        var size = 32 << 10;
        for (var tries = 0; tries < 6; tries++)
        {
            var table = new byte[size];
            uint result;
            fixed (byte* t = table) result = GetExtendedTcpTable(t, ref size, false, family, 3, 0);
            if (result == 0) return table;
            if (result != 122) return null;
            size += 8 << 10;
        }
        return null;
    }

    /// <summary>The Windows service behind each process that hosts exactly one.</summary>
    public static Dictionary<int, string> Services()
    {
        Dictionary<int, string> found = [];
        var manager = OpenSCManagerW(null, null, 0x0004);
        if (manager == 0) return found;
        try
        {
            var size = 256u << 10;
            for (var tries = 0; tries < 4; tries++)
            {
                var buffer = (byte*)NativeMemory.Alloc(size);
                try
                {
                    uint next = 0;
                    if (!EnumServicesStatusExW(manager, 0, 0x30, 1, buffer, size, out var needed, out var count, ref next, null))
                    {
                        if (Marshal.GetLastPInvokeError() != 234) return found;
                        size += needed + (32u << 10);
                        continue;
                    }
                    HashSet<int> shared = [];
                    for (var i = 0; i < count; i++)
                    {
                        var s = ((ServiceStatus*)buffer)[i];
                        var id = (int)s.ProcessId;
                        if (id > 4 && !found.TryAdd(id, new string(s.Name))) shared.Add(id);
                    }
                    foreach (var id in shared) found.Remove(id);
                    return found;
                }
                finally { NativeMemory.Free(buffer); }
            }
            return found;
        }
        finally { CloseServiceHandle(manager); }
    }

    // ---- Stopping

    public enum Ending { Stopped, Gone, Refused, StillRunning }

    /// <summary>Ends a server and the workers it started, once it's certain the id still means the same server. Windows has
    /// no polite way to ask a program without a window, so this is only offered for dev servers, never for databases. Blocks for up to five seconds.</summary>
    public static Ending End(LocalServer server)
    {
        if (server.Id <= 4 || server.Id == Environment.ProcessId) return Ending.Refused;
        using var h = OpenProcess(Terminate | QueryLimited | Synchronize, false, server.Id);
        // 87 is what Windows says about an id nobody has.
        if (h.IsInvalid) return Marshal.GetLastPInvokeError() == 87 ? Ending.Gone : Ending.Refused;
        // From here on the open handle keeps meaning this one process, whatever happens to its id.
        if (Started(h) != server.Start || WaitForSingleObject(h, 0) == 0) return Ending.Gone;
        if (Listeners()?.Any(l => l.Process == server.Id && l.Port == server.Port) != true) return Ending.Gone;
        var all = Snapshot();
        if (all.FirstOrDefault(p => p.Id == server.Id && p.Start == server.Start) is not { } program) return Ending.Gone;
        List<SafeProcessHandle> workers = [];
        try
        {
            foreach (var w in LocalServers.WithWorkers(program, all).Skip(1))
            {
                var worker = OpenProcess(Terminate | QueryLimited, false, w.Id);
                if (!worker.IsInvalid && Started(worker) == w.Start) workers.Add(worker); else worker.Dispose();
            }
            // The server first, or it would start new workers.
            if (!TerminateProcess(h, 1)) return Ending.Refused;
            foreach (var w in workers) TerminateProcess(w, 1);
        }
        finally { foreach (var w in workers) w.Dispose(); }
        return WaitForSingleObject(h, 5000) == 0 ? Ending.Stopped : Ending.StillRunning;
    }

    /// <summary>Runs work on a thread that's last in line for the processor and the disk.</summary>
    public static void Quietly(Action work)
    {
        var thread = new Thread(() =>
        {
            SetThreadPriority(GetCurrentThread(), 0x00010000);
            try { work(); } catch (Exception e) { Log.Error("Quietly", e); }
        }) { IsBackground = true, Name = "Disk look" };
        thread.Start();
    }

    // ---- Windows

    private const int StatusTooSmall = unchecked((int)0xC0000004);
    private const uint Terminate = 0x0001, ReadMemory = 0x0010, QueryLimited = 0x1000, Synchronize = 0x00100000;

    [StructLayout(LayoutKind.Sequential)] private struct UnicodeString { public ushort Length, Maximum; public char* Buffer; }
    [StructLayout(LayoutKind.Sequential)] private struct UnicodeString32 { public ushort Length, Maximum; public uint Buffer; }
    [StructLayout(LayoutKind.Sequential)] private struct BasicInformation { public nint ExitStatus, Peb, Affinity, Priority, Id, Parent; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemProcess
    {
        public uint NextEntryOffset, Threads;
        public long PrivateSize;
        public uint HardFaults, ThreadsHigh;
        public ulong Cycles;
        public long CreateTime, UserTime, KernelTime;
        public UnicodeString ImageName;
        public int Priority;
        public nint Id, Parent;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public char* Name, Title;
        public uint Type, State, Controls, Exit, ServiceExit, CheckPoint, WaitHint, ProcessId, Flags;
    }

    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int what, void* buffer, uint size, out uint needed);
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(SafeProcessHandle process, int what, void* buffer, uint size, out uint needed);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(SafeProcessHandle process, out long made, out long ended, out long kernel, out long user);
    [DllImport("kernel32.dll")] private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, char* name, ref int size);
    [DllImport("kernel32.dll")] private static extern bool ReadProcessMemory(SafeProcessHandle process, nint at, void* buffer, nuint size, out nuint read);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(SafeProcessHandle process, uint code);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    [DllImport("kernel32.dll")] private static extern nint GetCurrentThread();
    [DllImport("kernel32.dll")] private static extern bool SetThreadPriority(nint thread, int priority);
    [DllImport("iphlpapi.dll")] private static extern uint GetExtendedTcpTable(void* table, ref int size, bool order, int family, int what, uint reserved);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern nint OpenSCManagerW(string? machine, string? database, uint access);
    [DllImport("advapi32.dll")] private static extern bool CloseServiceHandle(nint handle);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool EnumServicesStatusExW(nint manager, int level, uint type, uint state, void* services, uint size, out uint needed, out uint count, ref uint next, char* group);
}
