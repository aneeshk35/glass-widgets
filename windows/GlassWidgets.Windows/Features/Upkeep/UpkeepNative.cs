using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace GlassWidgets.Windows.Features.Upkeep;

/// <summary>The parts of Windows that WindowsPc uses.</summary>
internal static class UpkeepNative
{
    // ---- Processes

    public const uint Terminate = 0x0001, QueryLimited = 0x1000, Synchronize = 0x00100000;
    public const int SystemProcessInformation = 5, ProcessCommandLineInformation = 60;
    public const int LengthMismatch = unchecked((int)0xC0000004);

    [StructLayout(LayoutKind.Sequential)]
    public struct UnicodeString
    {
        public ushort Length, MaximumLength;
        public IntPtr Buffer;
    }

    /// <summary>One entry of SYSTEM_PROCESS_INFORMATION, as far as it's used here.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ProcessEntry
    {
        public uint NextEntryOffset, NumberOfThreads;
        public long WorkingSetPrivateSize;
        public uint HardFaultCount, NumberOfThreadsHighWatermark;
        public ulong CycleTime;
        public long CreateTime, UserTime, KernelTime;
        public UnicodeString ImageName;
        public int BasePriority;
        public IntPtr UniqueProcessId, InheritedFromUniqueProcessId;
        public uint HandleCount, SessionId;
    }

    [DllImport("ntdll.dll")] public static extern int NtQuerySystemInformation(int what, IntPtr buffer, int size, out int needed);
    [DllImport("ntdll.dll")] public static extern int NtQueryInformationProcess(SafeProcessHandle process, int what, IntPtr buffer, int size, out int needed);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] public static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long ended, out long kernel, out long user);
    [DllImport("kernel32.dll")] public static extern bool TerminateProcess(SafeProcessHandle process, uint code);
    [DllImport("kernel32.dll")] public static extern bool IsProcessCritical(SafeProcessHandle process, out bool critical);
    [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    public const uint WaitTimeout = 0x102;
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, char[] name, ref int size);
    [DllImport("kernel32.dll")] public static extern bool ProcessIdToSessionId(int pid, out uint session);

    // ---- Whose process it is

    [DllImport("advapi32.dll")] public static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll")] public static extern bool GetTokenInformation(SafeAccessTokenHandle token, int what, IntPtr buffer, int size, out int needed);
    public const uint TokenQuery = 0x0008;
    public const int TokenUser = 1;

    // ---- Windows on the screen

    public delegate bool EnumProc(IntPtr hwnd, IntPtr data);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc each, IntPtr data);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string? type, string? title);
    [DllImport("user32.dll")] public static extern bool PostMessageW(IntPtr hwnd, uint message, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern bool ShowWindowAsync(IntPtr hwnd, int command);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    public const uint WmClose = 0x0010;
    public const int SwRestore = 9;
    public const uint RootOwner = 3;

    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

    // ---- Power

    [DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint flags);
    public const uint Continuous = 0x80000000, SystemRequired = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    public struct PowerStatus
    {
        public byte AcLine, BatteryFlag, BatteryPercent, SystemFlag;
        public uint LifeTime, FullLifeTime;
    }

    [DllImport("kernel32.dll")] public static extern bool GetSystemPowerStatus(out PowerStatus status);
}
