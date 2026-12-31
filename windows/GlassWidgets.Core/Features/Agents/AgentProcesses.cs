using System.Text;

namespace GlassWidgets.Features.Agents;

/// <summary>A running Claude Code or Codex.</summary>
/// <param name="Started">UTC. With the id it tells a process apart from a later one that got the same number.</param>
/// <param name="Folder">Where it runs, or "" when Windows didn't say.</param>
/// <param name="Session">The session id it was started with, if any.</param>
/// <param name="Fork">It copied that session and writes a log of its own.</param>
/// <param name="Shared">One process that runs all sessions of an app or editor (Codex).</param>
public sealed record AgentProcess(int Pid, DateTime Started, AgentTool Tool, string Folder = "", string? Session = null, bool Fork = false, bool Shared = false);

/// <summary>This PC's processes, as far as sessions need them.</summary>
public interface IAgentProcesses
{
    /// <summary>Null when they couldn't be listed.</summary>
    IReadOnlyList<AgentProcess>? List();
    /// <summary>When the newest program started by this process (and still running) began, UTC. MinValue without one, null when it can't be told.</summary>
    DateTime? NewestChild(int pid);
}

/// <summary>Tells from a program's path and command line whether it's a Claude Code or Codex session. Only the first words and
/// the session's id are looked at: the rest can hold what the person typed.</summary>
public static class AgentCommand
{
    public sealed record Found(AgentTool Tool, string? Session, bool Fork, bool Shared, bool ByScript);

    /// <summary>The programs worth asking about, as Windows names them.</summary>
    public static bool MayBeAgent(string exe) => Own(exe) != null || IsScriptHost(exe);

    private static AgentTool? Own(string exe) => Named(exe, "claude") ? AgentTool.Claude : Named(exe, "codex") ? AgentTool.Codex : null;
    private static bool IsScriptHost(string exe) => Named(exe, "node") || Named(exe, "bun") || Named(exe, "deno");
    private static bool Named(string exe, string name) => exe.Equals(name + ".exe", StringComparison.OrdinalIgnoreCase) || exe.Equals(name, StringComparison.OrdinalIgnoreCase);

    // Commands that manage things or serve another program rather than hold a conversation.
    private static readonly HashSet<string> NotClaude = ["mcp", "daemon", "update", "upgrade", "doctor", "install", "config", "plugin", "plugins", "agents", "stop", "logs", "attach", "auth",
        "setup-token", "remote-control", "rm", "--version", "-v", "--help", "-h", "--claude-in-chrome-mcp", "--chrome-native-host", "--computer-use-mcp", "--ripgrep"];
    private static readonly HashSet<string> NotCodex = ["sandbox", "login", "logout", "mcp", "mcp-server", "completion", "update", "features", "debug", "cloud", "apply", "app", "exec-server",
        "execpolicy", "--version", "-V", "--help", "-h"];

    /// <summary>Null when it's something else. `path` is the program's full path, `commandLine` may be null when Windows doesn't show it.</summary>
    public static Found? Read(string exe, string path, string? commandLine)
    {
        var args = Split(commandLine ?? "").Skip(1).ToList();
        var where = path.Replace('/', '\\');
        bool At(string part) => where.Contains(part, StringComparison.OrdinalIgnoreCase);
        var byScript = false;
        if (Own(exe) is not { } tool)
        {
            if (!IsScriptHost(exe)) return null;
            var i = args.FindIndex(a => !a.StartsWith('-') && a != "run");
            var script = i < 0 ? "" : args[i].Replace('/', '\\');
            if (script.Contains(@"\@anthropic-ai\claude-code\", StringComparison.OrdinalIgnoreCase)) tool = AgentTool.Claude;
            else if (script.Contains(@"\@openai\codex\", StringComparison.OrdinalIgnoreCase)) tool = AgentTool.Codex;
            else return null;
            args = args[(i + 1)..];
            byScript = true;
        }
        // The desktop apps' own programs have the same names as the command-line tools they bring along.
        else if (args.Exists(a => a.StartsWith("--type=", StringComparison.Ordinal))) return null;
        else if (tool == AgentTool.Claude && !At("claude-code") && (At(@"\AnthropicClaude\") || At(@"\WindowsApps\Claude_"))) return null;
        else if (tool == AgentTool.Codex && At(@"\WindowsApps\OpenAI.") && !At(@"\resources\")) return null;

        if (tool == AgentTool.Codex)
        {
            // "-c key=value" and "--config key=value" can come before the command.
            while (args.Count > 1 && args[0] is "-c" or "--config") args.RemoveRange(0, 2);
            if (args.Count > 0 && (NotCodex.Contains(args[0]) || args[0].StartsWith("--codex-run-as", StringComparison.Ordinal))) return null;
            return new(tool, null, false, args.Count > 0 && args[0] == "app-server", byScript);
        }
        if (args.Count > 0 && NotClaude.Contains(args[0])) return null;
        string? session = null;
        for (var i = 0; i < args.Count; i++)
        {
            var value = args[i] is "--resume" or "-r" or "--session-id" ? i + 1 < args.Count ? args[i + 1] : null
                : args[i].StartsWith("--resume=", StringComparison.Ordinal) ? args[i][9..] : args[i].StartsWith("--session-id=", StringComparison.Ordinal) ? args[i][13..] : null;
            if (value != null && Guid.TryParseExact(value, "D", out _)) session ??= value.ToLowerInvariant();
        }
        return new(tool, session, args.Contains("--fork-session"), false, byScript);
    }

    /// <summary>A command line taken apart the way Windows programs do it themselves.</summary>
    internal static List<string> Split(string line)
    {
        var all = new List<string>();
        var i = 0;
        while (i < line.Length)
        {
            while (i < line.Length && line[i] is ' ' or '\t') i++;
            if (i >= line.Length) break;
            var word = new StringBuilder();
            var quoted = false;
            if (all.Count == 0)
            {
                // Backslashes mean nothing special in the program's own name.
                for (; i < line.Length && (quoted || line[i] is not (' ' or '\t')); i++) { if (line[i] == '"') quoted = !quoted; else word.Append(line[i]); }
                all.Add(word.ToString());
                continue;
            }
            for (; i < line.Length && (quoted || line[i] is not (' ' or '\t')); i++)
            {
                if (line[i] == '"')
                {
                    if (quoted && i + 1 < line.Length && line[i + 1] == '"') { word.Append('"'); i++; } else quoted = !quoted;
                    continue;
                }
                var slashes = i;
                while (i < line.Length && line[i] == '\\') i++;
                slashes = i - slashes;
                if (slashes == 0) { word.Append(line[i]); continue; }
                // Before a quote, two backslashes are one and an odd one makes the quote an ordinary character.
                if (i < line.Length && line[i] == '"') { word.Append('\\', slashes / 2); if (slashes % 2 == 1) word.Append('"'); else i--; }
                else { word.Append('\\', slashes); i--; }
            }
            all.Add(word.ToString());
        }
        return all;
    }
}
