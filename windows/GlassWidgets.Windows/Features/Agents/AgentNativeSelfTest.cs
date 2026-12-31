using System;
using System.Threading.Tasks;
using GlassWidgets.Features.Agents;

namespace GlassWidgets.Windows.Features.Agents;

/// <summary>Checks what Windows says about a process against what this one knows about itself. Needs a real PC.</summary>
internal sealed class AgentNativeSelfTest : SelfTest
{
    public override Task Run()
    {
        var me = Environment.ProcessId;
        Check(AgentNative.Processes() is { } all && all.Exists(e => e.Pid == me && Environment.ProcessPath!.EndsWith(e.Exe, StringComparison.OrdinalIgnoreCase)), "this app is in the list");
        using (var process = AgentNative.Open(me, memory: true))
        {
            Check(process != null, "opens");
            if (process == null) return Task.CompletedTask;
            Check(AgentNative.StartOf(process) is { } started && started <= DateTime.UtcNow && started > DateTime.UtcNow.AddMinutes(-30), "when it started");
            Check(string.Equals(AgentNative.PathOf(process), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase), "its path");
            Check(AgentNative.CommandLineOf(process)?.Contains("--selftest") == true, "its command line");
            if (Environment.Is64BitProcess) Check(AgentPaths.Same(AgentNative.FolderOf(process) ?? "", Environment.CurrentDirectory), "its folder");
        }
        Check(AgentNative.Open(0, memory: false) == null, "one that can't be opened");
        var agents = new WindowsAgentProcesses();
        Check(agents.List() != null && agents.NewestChild(me) != null, "agents and their programs");
        Check(AgentNative.Windows().TrueForAll(w => w.Handle != IntPtr.Zero), "windows");
        return Task.CompletedTask;
    }
}
