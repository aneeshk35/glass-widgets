using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using GlassWidgets.Features.LocalCode;

namespace GlassWidgets.Windows.Features.LocalCode;

/// <summary>Asks Windows about this very process, so the answers are known beforehand. Runs on Windows only.</summary>
internal sealed class LocalCodeWindowsSelfTest : SelfTest
{
    public override Task Run()
    {
        Check(ActionButtons.Icons.All(Icons.Codes.ContainsKey), "every icon offered for buttons exists");

        using var me = Process.GetCurrentProcess();
        var all = Programs.Snapshot();
        var mine = all.FirstOrDefault(p => p.Id == Environment.ProcessId);
        if (mine == null) { Check(false, "this process is in the list"); return Task.CompletedTask; }
        Check(all.Count > 10, "so are others");
        Equal(mine.Start, me.StartTime.ToUniversalTime().ToFileTimeUtc(), "when it started");
        mine = Programs.Detailed(mine);
        Check(CodePath.Same(mine.Path, Environment.ProcessPath!), "its path");
        Check(CodePath.Same(mine.Folder, Environment.CurrentDirectory), "the folder it works in: " + (mine.Folder.Length == 0 ? "unknown" : "another one"));
        Check(CommandLine.Words(mine.Command).Count > 0, "its command");

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Check(Programs.Listeners()?.Contains(new Listener(Environment.ProcessId, port, "127.0.0.1")) == true, "a port it listens on");
            Equal(Programs.End(new(Environment.ProcessId, mine.Start, port, null, "", "", false)), Programs.Ending.Refused, "it never ends itself");
        }
        finally { listener.Stop(); }
        Check(Programs.Services().Count > 0, "Windows services");

        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"glass-localcode-{Guid.NewGuid():N}", "a", "b")).Parent!.Parent!.FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "a", "b", "keep.txt"), "x");
            Check(!FolderTree.IsHeld(folder), "nobody works in a new folder");
            Equal(FolderTree.Unlink(folder), null, "a folder without links");
            Check(FolderTree.Recycle(folder) != null && File.Exists(Path.Combine(folder, "a", "b", "keep.txt")), "tests never clear anything");
            // Making a symbolic link needs a right that not every account has.
            try { Directory.CreateSymbolicLink(Path.Combine(folder, "a", "link"), Path.GetTempPath()); } catch (Exception e) when (CodePath.IsFileTrouble(e)) { return Task.CompletedTask; }
            Check(FolderTree.Unlink(folder) == null && Path.Exists(Path.Combine(folder, "a", "link")), "symbolic links are left to git");
        }
        finally
        {
            var link = Path.Combine(folder, "a", "link");
            if (CodePath.LinkTarget(link) != null) Directory.Delete(link, recursive: false);
            Directory.Delete(folder, recursive: true);
        }
        return Task.CompletedTask;
    }
}
