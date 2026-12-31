using System.Globalization;
using System.Text;

namespace GlassWidgets.Features.Upkeep;

/// <summary>
/// The one-time hook that lets the Approval Inbox answer Claude Code's permission questions: a small PowerShell script
/// in the app's own folder, and one entry in Claude Code's settings that runs it. They talk through files (see
/// ApprovalBox), so nothing listens on the network.
/// </summary>
public static class AgentHook
{
    public static string Script => AppPaths.File("agent-permission.ps1");

    public static string Settings => Path.Combine(Folders.Claude, "settings.json");

    /// <summary>
    /// What Claude Code runs. It hands the line to Git Bash, or to PowerShell without it, so it has to mean the same in
    /// both: forward slashes, and single quotes when the path has a sign that double quotes would act on. Null when no
    /// quoting is safe.
    /// </summary>
    public static string? CommandFor(string script)
    {
        var path = script.Replace('\\', '/');
        if (path.StartsWith("//") || path.Any(c => char.IsControl(c) || c is '"' or '\u201C' or '\u201D' or '\u201E')) return null;
        var quote = path.Any(c => c is '$' or '`' or '!') ? "'" : "\"";
        if (quote == "'" && path.Any(c => c is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B')) return null;
        return $"powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File {quote}{path}{quote}";
    }

    public static string? Command => CommandFor(Script);

    /// <summary>Whether Claude Code's settings run this app's script. Only reads.</summary>
    public static bool IsInstalled(string? settings = null, string? command = null) =>
        (command ?? Command) is { } c && Folders.Read(settings ?? Settings) is { } text && HookEdit.Contains(text, c);

    public enum Failure { Unreadable, NotValid, Changed, CantWrite, BadPath }

    public static string Words(Failure f) => f switch
    {
        Failure.Unreadable => "Claude Code's settings file couldn't be read. Nothing was changed.",
        Failure.NotValid => "Claude Code's settings file isn't valid JSON, so it was left alone. Fix it, then try again.",
        Failure.Changed => "The settings file changed a moment ago. Nothing was written. Try again.",
        Failure.BadPath => "Your user folder's name has a character that Claude Code's settings can't hold safely. Nothing was changed.",
        _ => "The settings file couldn't be written. Nothing was changed.",
    };

    /// <summary>What was added, for removing it later, and the name of the backup if one was needed.</summary>
    public sealed record Result(HookEdit.Added Added, string? Backup, Failure? Failed = null);

    /// <summary>Writes the script, then adds the entry.</summary>
    public static Result Install(string? settings = null, string? script = null)
    {
        script ??= Script;
        if (CommandFor(script) is not { } command) return new(default, null, Failure.BadPath);
        if (!WriteScript(script)) return new(default, null, Failure.CantWrite);
        return Edit(settings ?? Settings, text => HookEdit.Install(text, command));
    }

    public static Result Uninstall(HookEdit.Added added, string? settings = null, string? script = null)
    {
        script ??= Script;
        if (CommandFor(script) is not { } command) return new(default, null, Failure.BadPath);
        var result = Edit(settings ?? Settings, text => HookEdit.Uninstall(text, command, added) is { } t ? (t, added) : null);
        if (result.Failed == null) try { File.Delete(script); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return result;
    }

    /// <summary>Changes the file through a copy that's swapped into place, after saving a dated backup beside it.</summary>
    private static Result Edit(string file, Func<byte[], (byte[] Text, HookEdit.Added Added)?> change)
    {
        string? temp = null, backup = null;
        try
        {
            // Often a link into a folder of settings kept elsewhere. Writing goes to the real file, so the link survives.
            // On Windows, asking about a file that isn't there is an error.
            if (File.Exists(file)) file = new FileInfo(file).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? file;
            var exists = File.Exists(file);
            byte[] before = [];
            if (exists) { if (Folders.Read(file) is not { } text) return new(default, null, Failure.Unreadable); before = text; }
            if (change(before) is not { } r) return new(default, null, Failure.NotValid);
            if (r.Text.AsSpan().SequenceEqual(before)) return new(r.Added, null);
            var dir = Path.GetDirectoryName(file)!;
            Directory.CreateDirectory(dir);
            if (exists)
            {
                var name = $"{Path.GetFileName(file)}.glasswidgets-{DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)}";
                backup = Path.Combine(dir, name);
                for (var n = 2; File.Exists(backup); n++) backup = Path.Combine(dir, $"{name}-{n}");
                File.Copy(file, backup);
            }
            temp = Path.Combine(dir, $".{Path.GetFileName(file)}.glasswidgets-{Guid.NewGuid():N}.tmp");
            using (var s = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { s.Write(r.Text); s.Flush(flushToDisk: true); }
            // Claude Code writes this file too. If it did since it was read, start over.
            if (exists ? Folders.Read(file) is not { } now || !now.AsSpan().SequenceEqual(before) : File.Exists(file))
            {
                File.Delete(temp);
                if (backup != null) File.Delete(backup);
                return new(default, null, Failure.Changed);
            }
            // Replace, not Move: it keeps who may read the file.
            if (exists) File.Replace(temp, file, null, ignoreMetadataErrors: true); else File.Move(temp, file);
            return new(r.Added, backup == null ? null : Path.GetFileName(backup));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Windows can lose the old file when swapping goes wrong halfway. The backup is then the only copy.
            try { if (backup != null) { if (File.Exists(file)) File.Delete(backup); else File.Move(backup, file); } if (temp != null) File.Delete(temp); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
            return new(default, null, Failure.CantWrite);
        }
    }

    /// <summary>Writes the script if it's missing or from another version of the app.</summary>
    public static bool WriteScript(string? path = null)
    {
        var data = Encoding.ASCII.GetBytes(Source.ReplaceLineEndings("\r\n"));
        return Folders.Read(path ?? Script) is { } old && old.AsSpan().SequenceEqual(data) || AppPaths.WriteSafely(path ?? Script, data);
    }

    /// <summary>
    /// Prints a decision only when the person clicked one. In every other case it says nothing, and Claude Code asks as
    /// it always does. Works in the PowerShell that comes with Windows, which reads a file without a mark as ANSI, so it
    /// has to stay plain ASCII.
    /// </summary>
    public static readonly string Source = $$"""
        # Glass Widgets: lets the Approval Inbox widget answer Claude Code's permission questions.
        # Claude Code runs this when it's about to ask for permission, with the request on standard input. The request
        # goes to the app as a file in the "approvals" folder next to this script, which only you can open. If the app
        # is off, or nobody answers there, this prints nothing and Claude Code asks as usual.
        $ErrorActionPreference = 'Stop'
        $waiting = $null
        $base = $null
        try {
            # A "claude -p" run has nobody to ask, so Claude Code refuses at once. Waiting would only slow it down.
            if ($env:CLAUDE_CODE_ENTRYPOINT -ceq 'sdk-cli') { exit 0 }
            $box = [IO.Path]::Combine($PSScriptRoot, 'approvals')
            $alive = [IO.Path]::Combine($box, 'alive')
            if (-not [IO.File]::Exists($alive)) { exit 0 }
            $note = [IO.File]::ReadAllText($alive)
            if ($note -cnotmatch '\A1 ([0-9]{1,10}) ([0-9]{1,20}) ([0-9a-f]{32})\n\z') { exit 0 }
            $started = [long]$Matches[2]
            $nonce = $Matches[3]
            # After a crash the note is still there, and its process id may belong to another program.
            $app = [Diagnostics.Process]::GetProcessById([int]$Matches[1])
            if ($app.StartTime.ToFileTimeUtc() -ne $started) { exit 0 }

            $request = New-Object IO.MemoryStream
            $stdin = [Console]::OpenStandardInput()
            $stdin.CopyTo($request)
            if ($request.Length -lt 2 -or $request.Length -gt {{ApprovalBox.Most}}) { exit 0 }

            $id = [Guid]::NewGuid().ToString('N')
            $base = [IO.Path]::Combine($box, $id)
            $head = [Text.Encoding]::ASCII.GetBytes("1 $id $nonce`n")
            $file = New-Object IO.FileStream("$base.tmp", [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
            try {
                $file.Write($head, 0, $head.Length)
                $request.WriteTo($file)
            } finally { $file.Dispose() }
            # Windows deletes this one when this script ends, however it ends. That tells the app nobody waits any more.
            $share = [IO.FileShare]::Read -bor [IO.FileShare]::Delete
            $waiting = New-Object IO.FileStream("$base.wait", [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, $share, 1, [IO.FileOptions]::DeleteOnClose)
            [IO.File]::Move("$base.tmp", "$base.ask")

            $clock = [Diagnostics.Stopwatch]::StartNew()
            $seen = $false
            $look = 1
            while ($clock.Elapsed.TotalSeconds -lt {{ApprovalBox.ScriptLimit}}) {
                if ([IO.File]::Exists("$base.answer")) {
                    $answer = [IO.File]::ReadAllText("$base.answer")
                    if ($answer -ceq "1 $id $nonce allow`n") {
                        [Console]::Out.Write('{{Allow}}')
                    } elseif ($answer -ceq "1 $id $nonce deny`n") {
                        [Console]::Out.Write('{{Deny}}')
                    }
                    break
                }
                if (-not $seen) {
                    $seen = [IO.File]::Exists("$base.seen")
                    if (-not $seen -and $clock.Elapsed.TotalSeconds -gt {{ApprovalBox.SeenLimit}}) { break }
                }
                if ($clock.Elapsed.TotalSeconds -gt $look) {
                    $look = $clock.Elapsed.TotalSeconds + 1
                    if ($app.HasExited -or -not [IO.File]::Exists($alive)) { break }
                }
                [Threading.Thread]::Sleep(120)
            }
        } catch {
        } finally {
            if ($waiting) { try { $waiting.Dispose() } catch { } }
            if ($base) { foreach ($end in 'tmp', 'ask', 'seen', 'answer') { try { [IO.File]::Delete("$base.$end") } catch { } } }
        }
        exit 0

        """;

    public const string Allow = """{"hookSpecificOutput":{"hookEventName":"PermissionRequest","decision":{"behavior":"allow"}}}""";
    public const string Deny = """{"hookSpecificOutput":{"hookEventName":"PermissionRequest","decision":{"behavior":"deny","message":"The user said no to this in Glass Widgets."}}}""";
}
