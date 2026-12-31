using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using GlassWidgets.Features.LocalCode;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace GlassWidgets.Windows.Features.LocalCode;

/// <summary>What .NET can't do with folders: junctions, folders in use, and the Recycle Bin.</summary>
internal static class FolderTree
{
    // ---- In use

    /// <summary>Whether some program works in this folder, even one we may not look into. Windows then refuses to delete it.</summary>
    public static bool IsHeld(string folder)
    {
        // Only asks for the right to delete; nothing is deleted. 32: another program doesn't allow that.
        using var h = CreateFileW(folder, 0x00010000, 7, 0, 3, 0x02000000, 0);
        return h.IsInvalid && Marshal.GetLastPInvokeError() == 32;
    }

    // ---- Junctions

    private const uint Junction = 0xA0000003;

    /// <summary>
    /// Takes away the junctions in a folder that lead out of it, and never what they lead to. Returns what's in the way, or
    /// null. git deletes a worktree folder by folder, and older versions walk through a junction as if it were one.
    /// </summary>
    public static string? Unlink(string tree)
    {
        try
        {
            List<string> links = [];
            Stack<string> folders = new([tree]);
            var everything = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
            while (folders.TryPop(out var folder))
                foreach (var d in new DirectoryInfo(folder).EnumerateDirectories("*", everything))
                {
                    if (!d.Attributes.HasFlag(FileAttributes.ReparsePoint)) { folders.Push(d.FullName); continue; }
                    var tag = Tag(d.FullName);
                    if (tag == 0) return "couldn't check its links";
                    // Marks that don't stand for another place, like OneDrive's, are on ordinary folders.
                    if ((tag & 0x20000000) == 0) { folders.Push(d.FullName); continue; }
                    // git handles symbolic links itself, and they may be part of the project.
                    if (tag != Junction) continue;
                    if (CodePath.LinkTarget(d.FullName) is not { } target) return "a disk is mounted in it";
                    if (!CodePath.IsInside(target, tree)) links.Add(d.FullName);
                }
            // Not recursive, so this only ever removes the junction itself.
            foreach (var link in links) if (Tag(link) == Junction) Directory.Delete(link, recursive: false);
            return null;
        }
        catch (Exception e) when (CodePath.IsFileTrouble(e)) { return "couldn't check its links"; }
    }

    /// <summary>What kind of link a folder is; 0 when it can't be read.</summary>
    private static uint Tag(string path)
    {
        using var h = FindFirstFileW(@"\\?\" + path, out var found);
        return !h.IsInvalid && (found.Attributes & (uint)FileAttributes.ReparsePoint) != 0 ? found.Tag : 0;
    }

    // ---- Recycle Bin

    /// <summary>
    /// Moves a folder to the Recycle Bin. When Windows would delete it for good instead, nothing happens. Returns what went
    /// wrong, or null. Blocks until it's done, and works from any thread.
    /// </summary>
    public static string? Recycle(string path)
    {
        if (AppPaths.IsTemporary || CodePath.Split(path).Parts.Count < 2) return "That folder can't be cleared";
        if (BinProblem(path) is { } no) return no;
        string? problem = "Windows couldn't move it to the Recycle Bin";
        var thread = new Thread(() =>
        {
            try { problem = Move(path); }
            catch (Exception e) when (e is COMException or InvalidCastException or FileNotFoundException or UnauthorizedAccessException) { Log.Error("Recycle", e); }
        }) { IsBackground = true, Name = "Recycle" };
        // The part of Windows that does this only works on such a thread.
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return problem;
    }

    private static string? Move(string path)
    {
        var operation = (IFileOperation)new FileOperation();
        IShellItem? item = null;
        try
        {
            // To the bin or not at all, without questions, and stopping at the first problem. If Windows still means to delete it
            // for good, the last flag makes it ask the person first.
            operation.SetOperationFlags(0x00080000 | 0x00100000 | 0x20000000 | 0x0004 | 0x0010 | 0x0040 | 0x0400 | 0x4000);
            var kind = typeof(IShellItem).GUID;
            SHCreateItemFromParsingName(path, null, ref kind, out item);
            operation.DeleteItem(item, new OnlyToBin());
            var result = operation.PerformOperations();
            if (result >= 0 && !operation.GetAnyOperationsAborted() && !Directory.Exists(path)) return null;
            return Directory.Exists(path) ? "Windows couldn't move it to the Recycle Bin. A file in it may be open" : "Only part of it went to the Recycle Bin";
        }
        finally
        {
            if (item != null) Marshal.ReleaseComObject(item);
            Marshal.ReleaseComObject(operation);
        }
    }

    /// <summary>A bin that's turned off or full can't take it. Windows would then delete it for good.</summary>
    private static string? BinProblem(string path)
    {
        var volume = new char[64];
        if (!GetVolumeNameForVolumeMountPointW(CodePath.Split(path).Root, volume, volume.Length)) return "That drive has no Recycle Bin";
        var name = new string(volume).TrimEnd('\0').Trim('\\');
        var id = name[(name.IndexOf('{') is >= 0 and var at ? at : 0)..];
        using var settings = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\" + id);
        if (settings?.GetValue("NukeOnDelete") is 1) return "This drive's Recycle Bin is turned off, so nothing was cleared";
        if (settings?.GetValue("MaxCapacity") is int most and > 0 && DiskFiles.Size(CodePath.Parent(path), CodePath.Name(path)) is { } bytes && bytes >> 20 >= most) return "It's bigger than the Recycle Bin, so nothing was cleared";
        return null;
    }

    /// <summary>Is asked before each thing goes, and says no unless it's going to the bin.</summary>
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class OnlyToBin : IFileOperationProgressSink
    {
        private const int No = unchecked((int)0x80004004);
        public int StartOperations() => 0;
        public int FinishOperations(int result) => 0;
        public int PreRenameItem(uint flags, IShellItem item, string? name) => No;
        public int PostRenameItem(uint flags, IShellItem item, string? name, int result, IShellItem? made) => 0;
        public int PreMoveItem(uint flags, IShellItem item, IShellItem folder, string? name) => No;
        public int PostMoveItem(uint flags, IShellItem item, IShellItem folder, string? name, int result, IShellItem? made) => 0;
        public int PreCopyItem(uint flags, IShellItem item, IShellItem folder, string? name) => No;
        public int PostCopyItem(uint flags, IShellItem item, IShellItem folder, string? name, int result, IShellItem? made) => 0;
        public int PreDeleteItem(uint flags, IShellItem item) => (flags & 0x80) != 0 ? 0 : No;
        public int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? made) => 0;
        public int PreNewItem(uint flags, IShellItem folder, string? name) => No;
        public int PostNewItem(uint flags, IShellItem folder, string? name, string? template, uint attributes, int result, IShellItem? made) => 0;
        public int UpdateProgress(uint total, uint done) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    // ---- Windows

    [ComImport, Guid("3AD05575-8857-4850-9277-11B85BDB8E09")] private class FileOperation;

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IBindCtx? context, ref Guid handler, ref Guid kind, out nint made);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint form, out nint name);
        void GetAttributes(uint mask, out uint attributes);
        void Compare(IShellItem other, uint hint, out int order);
    }

    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        uint Advise(IFileOperationProgressSink sink);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        void SetProgressDialog(nint dialog);
        void SetProperties(nint properties);
        void SetOwnerWindow(nint window);
        void ApplyPropertiesToItem(IShellItem item);
        void ApplyPropertiesToItems(nint items);
        void RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink? sink);
        void RenameItems(nint items, [MarshalAs(UnmanagedType.LPWStr)] string name);
        void MoveItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, IFileOperationProgressSink? sink);
        void MoveItems(nint items, IShellItem folder);
        void CopyItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, IFileOperationProgressSink? sink);
        void CopyItems(nint items, IShellItem folder);
        void DeleteItem(IShellItem item, IFileOperationProgressSink? sink);
        void DeleteItems(nint items);
        void NewItem(IShellItem folder, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string? template, IFileOperationProgressSink? sink);
        [PreserveSig] int PerformOperations();
        [return: MarshalAs(UnmanagedType.Bool)] bool GetAnyOperationsAborted();
    }

    [ComImport, Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int result);
        [PreserveSig] int PreRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IShellItem? made);
        [PreserveSig] int PreMoveItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostMoveItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IShellItem? made);
        [PreserveSig] int PreCopyItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostCopyItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IShellItem? made);
        [PreserveSig] int PreDeleteItem(uint flags, IShellItem item);
        [PreserveSig] int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? made);
        [PreserveSig] int PreNewItem(uint flags, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostNewItem(uint flags, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, [MarshalAs(UnmanagedType.LPWStr)] string? template, uint attributes, int result, IShellItem? made);
        [PreserveSig] int UpdateProgress(uint total, uint done);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    // Its dates are pairs of 32-bit numbers, so nothing in it lines up on 8 bytes.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
    private struct FoundFile
    {
        public uint Attributes;
        public long Made, Read, Written;
        public uint SizeHigh, SizeLow, Tag, Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string ShortName;
    }

    private sealed class SafeFindHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => FindClose(handle);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint how, uint flags, nint template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern SafeFindHandle FindFirstFileW(string path, out FoundFile found);
    [DllImport("kernel32.dll")] private static extern bool FindClose(nint handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool GetVolumeNameForVolumeMountPointW(string root, [Out] char[] name, int size);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)] private static extern void SHCreateItemFromParsingName(string path, IBindCtx? context, ref Guid kind, out IShellItem item);
}
