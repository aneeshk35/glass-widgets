using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace GlassWidgets.Windows;

/// <summary>Opening things elsewhere on the PC. Does nothing in tests and drawings.</summary>
internal static class OpenIn
{
    private static bool Start(ProcessStartInfo info)
    {
        if (AppPaths.IsTemporary) return false;
        try { using var p = Process.Start(info); return true; }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException or InvalidOperationException) { return false; }
    }

    /// <summary>Links come from web replies too, so only web pages open here.</summary>
    public static bool Url(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" && u.UserInfo.Length == 0 && Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true });

    /// <summary>A page of Windows Settings: "privacy-microphone".</summary>
    public static bool Settings(string page) => page.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') && Start(new ProcessStartInfo("ms-settings:" + page) { UseShellExecute = true });

    /// <summary>Shows a file or folder in File Explorer, selected.</summary>
    public static bool Explorer(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Contains('"') || !Path.Exists(path)) return false;
        path = Path.GetFullPath(path);
        return Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"/select,\"{path}\""));
    }

    /// <summary>Opens a folder in File Explorer.</summary>
    public static bool Folder(string path) => Directory.Exists(path) && !path.Contains('"') && Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"\"{Path.GetFullPath(path)}\""));

    /// <summary>Opens a folder or file in the person's code editor, or File Explorer without one.</summary>
    public static bool Editor(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return false;     // it would be read as an option, or found in the wrong folder
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string[] editors = [Path.Combine(local, @"Programs\cursor\Cursor.exe"), Path.Combine(local, @"Programs\Microsoft VS Code\Code.exe"), Path.Combine(programs, @"Microsoft VS Code\Code.exe"),
            Path.Combine(local, @"Programs\Windsurf\Windsurf.exe"), Path.Combine(local, @"Programs\Zed\Zed.exe")];
        foreach (var e in editors.Where(File.Exists))
        {
            var info = new ProcessStartInfo(e) { UseShellExecute = false };
            info.ArgumentList.Add(path);
            if (Start(info)) return true;
        }
        return Directory.Exists(path) ? Folder(path) : Explorer(path);
    }

    /// <summary>
    /// Opens a new terminal window in `folder`, running `command` (a program and its arguments, quoted here) if there is
    /// one. The window stays open afterwards.
    /// </summary>
    public static bool Terminal(string folder, params string[] command)
    {
        if (!Directory.Exists(folder)) return false;
        // Always a full path: a bare name is looked up in `folder` first, and a project could have its own powershell.exe.
        var shell = Shell.Which("pwsh") ?? Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var args = new List<string> { "-NoLogo", "-NoExit" };
        if (command.Length > 0)
            // Encoded, so nothing in the command is read by the terminal or by cmd on the way.
            args.AddRange(["-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes("& " + string.Join(" ", command.Select(Shell.Quote))))]);
        // PowerShell itself, not wt.exe: Windows opens it in the person's default terminal.
        var info = new ProcessStartInfo(shell) { UseShellExecute = true, WorkingDirectory = folder };
        foreach (var a in args) info.ArgumentList.Add(a);
        return Start(info);
    }
}
