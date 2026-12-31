using System.Diagnostics;
using System.Text;

namespace GlassWidgets;

/// <summary>A command-line tool some widgets use when it's installed.</summary>
public sealed record CommandTool(string Id, string Title, string Website)
{
    public static readonly CommandTool Claude = new("claude", "Claude Code", "https://code.claude.com/docs/en/setup");
    public static readonly CommandTool Codex = new("codex", "Codex", "https://developers.openai.com/codex/cli");
    public static readonly CommandTool Gh = new("gh", "GitHub CLI", "https://cli.github.com");
    public static readonly CommandTool Git = new("git", "Git", "https://git-scm.com/downloads/win");
    public static readonly CommandTool Docker = new("docker", "Docker", "https://www.docker.com/products/docker-desktop/");
    public static readonly CommandTool Ollama = new("ollama", "Ollama", "https://ollama.com/download");
}

/// <summary>Runs command-line programs without a shell, so arguments are never re-read as code.</summary>
public static class Shell
{
    public sealed record Output(int Status, string Out, string Err, bool TimedOut = false)
    {
        public bool Ok => Status == 0 && !TimedOut;
        public System.Text.Json.JsonElement Json => J.Parse(Out);
    }

    /// <summary>Tests put a stand-in here; null runs the real program.</summary>
    public static Func<string, string[], Output?>? Stub { get; set; }

    private static readonly SemaphoreSlim Slots = new(6);

    /// <summary>
    /// Runs `tool` (a name looked up on the PATH, or a full path). Null if it isn't installed or can't be started.
    /// At most `limit` characters of each stream are kept: the first ones, or the last with `keepEnd` (logs).
    /// .cmd and .bat files are read by cmd.exe, which has no safe quoting, so arguments with special characters
    /// are refused for those (null): send such text through `input` instead.
    /// </summary>
    public static async Task<Output?> Run(string tool, string[] args, string? cwd = null, Dictionary<string, string>? env = null,
        string? input = null, double timeout = 20, int limit = 4 << 20, bool keepEnd = false)
    {
        if (Stub != null) return Stub(tool, args);
        if (AppPaths.IsTemporary && !AllowInTests) return null;
        if (Which(tool) is not { } path) return null;
        if (IsScript(path) && args.Any(a => a.Any(c => "\"%!^&|<>()\r\n".Contains(c)))) return null;
        await Slots.WaitAsync();
        try { return await Launch(path, args, cwd, env, input, timeout, limit, keepEnd); }
        finally { Slots.Release(); }
    }

    /// <summary>Lets a self-test run harmless real programs (git in a temp folder).</summary>
    public static bool AllowInTests { get; set; }

    private static bool IsScript(string path) => Path.GetExtension(path).ToLowerInvariant() is ".cmd" or ".bat";

    /// <summary>Runs text the person typed themselves, in PowerShell. Never pass anything built from file names,
    /// web replies or other data.</summary>
    public static Task<Output?> RunUserCommand(string command, string? cwd = null, double timeout = 30, int limit = 256 << 10) =>
        OperatingSystem.IsWindows()
            ? Run(Which("pwsh") ?? "powershell", ["-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
                Convert.ToBase64String(Encoding.Unicode.GetBytes("$ProgressPreference='SilentlyContinue'; [Console]::OutputEncoding=[Text.Encoding]::UTF8\n" + command + "\nif ($null -ne $LASTEXITCODE) { exit $LASTEXITCODE }"))], cwd, timeout: timeout, limit: limit)
            : Run("/bin/sh", ["-c", command], cwd, timeout: timeout, limit: limit);

    /// <summary>The full path of a program on the PATH, or null.</summary>
    public static string? Which(string name)
    {
        if (Path.IsPathFullyQualified(name)) return File.Exists(name) ? name : null;
        if (name.IndexOfAny(['/', '\\', ':']) >= 0) return null;
        var home = AppPaths.Home;
        var dirs = new List<string>();
        // The PATH now, not only the one this app started with: a tool installed since then may have added to it.
        foreach (var target in OperatingSystem.IsWindows() ? new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine } : [EnvironmentVariableTarget.Process])
            dirs.AddRange((Environment.GetEnvironmentVariable("PATH", target) ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        dirs.Add(Path.Combine(home, ".local", "bin"));
        if (OperatingSystem.IsWindows()) dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));
        string[] endings = !OperatingSystem.IsWindows() ? [""] : Path.HasExtension(name) ? [""] : [".exe", ".com", ".cmd", ".bat"];
        foreach (var dir in dirs.Select(d => Environment.ExpandEnvironmentVariables(d.Trim('"'))).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // A relative entry would run whatever is in the current folder.
            if (!Path.IsPathFullyQualified(dir)) continue;
            foreach (var end in endings)
            {
                try { var p = Path.Combine(dir, name + end); if (File.Exists(p)) return p; } catch (ArgumentException) { }
            }
        }
        return null;
    }

    private static async Task<Output?> Launch(string path, string[] args, string? cwd, Dictionary<string, string>? env, string? input, double timeout, int limit, bool keepEnd)
    {
        var utf8 = new UTF8Encoding(false);
        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = utf8, StandardErrorEncoding = utf8, StandardInputEncoding = utf8,
            WorkingDirectory = cwd ?? AppPaths.Home,
        };
        foreach (var a in args) info.ArgumentList.Add(a);
        info.Environment["TERM"] = "dumb";
        info.Environment["NO_COLOR"] = "1";
        // Reading a repo must never take the lock an agent's own git command needs.
        info.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var (k, v) in env ?? []) info.Environment[k] = v;
        using var p = new Process { StartInfo = info };
        try { if (!p.Start()) return null; }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return null; }
        var outText = Collect(p.StandardOutput, limit, keepEnd);
        var errText = Collect(p.StandardError, limit, keepEnd);
        _ = Task.Run(async () =>
        {
            try { if (input != null) await p.StandardInput.WriteAsync(input); p.StandardInput.Close(); } catch { }
        });
        var timedOut = false;
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(timeout)))
        {
            try { await p.WaitForExitAsync(stop.Token); }
            catch (OperationCanceledException)
            {
                timedOut = true;
                try { p.Kill(entireProcessTree: true); await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            }
        }
        // A background child can keep the pipes open after the program itself is done.
        await Task.WhenAny(Task.WhenAll(outText.Done, errText.Done), Task.Delay(1000));
        int status;
        try { status = p.HasExited ? p.ExitCode : -1; } catch { status = -1; }
        return new Output(status, outText.Text, errText.Text, timedOut);
    }

    private static Collector Collect(StreamReader reader, int limit, bool keepEnd) => new(reader, limit, keepEnd);

    private sealed class Collector
    {
        private readonly StringBuilder _all = new();
        private readonly int _limit;
        private readonly bool _keepEnd;
        public Task Done { get; }

        public Collector(StreamReader reader, int limit, bool keepEnd)
        {
            (_limit, _keepEnd) = (limit, keepEnd);
            Done = Task.Run(async () =>
            {
                var chunk = new char[8192];
                try
                {
                    for (int n; (n = await reader.ReadAsync(chunk)) > 0;)
                        lock (_all)
                        {
                            if (_keepEnd) { _all.Append(chunk, 0, n); if (_all.Length > limit * 2L) _all.Remove(0, _all.Length - limit); }
                            else if (_all.Length < limit) _all.Append(chunk, 0, Math.Min(n, limit - _all.Length));
                        }
                }
                catch { }
            });
        }

        public string Text { get { lock (_all) { return _keepEnd && _all.Length > _limit ? _all.ToString(_all.Length - _limit, _limit) : _all.ToString(); } } }
    }

    /// <summary>One argument quoted for PowerShell, for commands that are shown or copied.</summary>
    public static string Quote(string s) =>
        s.Length > 0 && s.All(c => char.IsAsciiLetterOrDigit(c) || "-_./:\\=+".Contains(c)) ? s
            // PowerShell ends such text at any of these five, not only at the plain one.
            : "'" + string.Concat(s.Select(c => c is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B' ? $"{c}{c}" : $"{c}")) + "'";
}
