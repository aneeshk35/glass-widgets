using System.Net;
using System.Text.RegularExpressions;

namespace GlassWidgets.Features.LocalCode;

/// <summary>Running commands the person typed themselves, and making sense of what they print.</summary>
public static partial class UserCommand
{
    /// <summary>
    /// PowerShell calls it a success when its own last command failed, as long as no program did. This passes the failure
    /// on. It goes after the person's text and changes nothing in it.
    /// </summary>
    public static string Checked(string command) => command + "\nif (-not $?) { if ($LASTEXITCODE) { exit $LASTEXITCODE }; exit 1 }";

    public static Task<Shell.Output?> Run(string command, double timeout) =>
        Shell.RunUserCommand(OperatingSystem.IsWindows() ? Checked(command) : command, AppPaths.Home, timeout);

    /// <summary>Lines with something on them, without colors and other terminal codes.</summary>
    public static List<string> Lines(string text)
    {
        if (text.Contains("#< CLIXML", StringComparison.Ordinal)) text = PlainErrors(text);
        List<string> lines = [];
        foreach (var line in TerminalCodes().Replace(text, "").Replace("\r\n", "\n").Split('\n'))
        {
            // A progress line rewrites itself after each return; only the last version counts.
            var last = line.Split('\r', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Replace('\t', ' ').Trim() ?? "";
            if (last.Length > 0) lines.Add(last.Length > 300 ? last[..300] : last);
        }
        return lines;
    }

    [GeneratedRegex("\u001B(\\[[0-9;?]*[ -/]*[@-~]|\\][^\u0007\u001B]*(\u0007|\u001B\\\\)|[@-Z\\\\-_])")] private static partial Regex TerminalCodes();

    /// <summary>Windows PowerShell hands its errors over as XML when nobody is watching. This gets the words back.</summary>
    private static string PlainErrors(string text)
    {
        var words = string.Concat(ErrorWords().Matches(text).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)));
        words = EscapedLetter().Replace(words, m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
        return TextAroundXml().Replace(text, "") + "\n" + words;
    }

    [GeneratedRegex("<S S=\"Error\">(.*?)</S>", RegexOptions.Singleline)] private static partial Regex ErrorWords();
    [GeneratedRegex("_x([0-9A-Fa-f]{4})_")] private static partial Regex EscapedLetter();
    [GeneratedRegex("#< CLIXML|<Objs .*?</Objs>", RegexOptions.Singleline)] private static partial Regex TextAroundXml();

    /// <summary>The lines of an error that say what went wrong. PowerShell breaks its sentence over several, and adds where it happened after it.</summary>
    public static List<string> Reasons(string text)
    {
        var lines = Lines(text);
        var place = lines.FindIndex(l => l.StartsWith("At line:", StringComparison.Ordinal) || l.StartsWith("+ ", StringComparison.Ordinal));
        return place > 0 ? [string.Join(" ", lines[..place])] : lines;
    }
}

public sealed record CommandSetup
{
    public string Command { get; init; } = "";
    public string Label { get; init; } = "";
    public string Unit { get; init; } = "";
    public int Seconds { get; init; } = 60;
    /// <summary>Light up when the output contains this.</summary>
    public string Alert { get; init; } = "";

    public bool IsEmpty => string.IsNullOrWhiteSpace(Command);

    /// <summary>Starting points. None of them run until the person saves.</summary>
    public static readonly (string Name, CommandSetup Setup)[] Presets =
    [
        ("Free disk space", new() { Command = "[math]::Round((Get-PSDrive C).Free / 1GB)", Label = "Free disk", Unit = "GB", Seconds = 300 }),
        ("Reviews waiting for you on GitHub", new() { Command = "gh search prs --review-requested=@me --state=open --json number --jq length", Label = "Reviews", Seconds = 300 }),
        ("Is a website up", new() { Command = @"curl.exe -s -o NUL -m 10 -w '%{http_code}\n' https://example.com", Label = "example.com", Seconds = 300, Alert = "000" }),
        ("Days until a date", new() { Command = "((Get-Date '2027-06-01') - (Get-Date).Date).Days", Label = "Until June 1", Unit = "days", Seconds = 3600 }),
        ("Days since a restart", new() { Command = "[math]::Floor(((Get-Date) - (Get-CimInstance Win32_OperatingSystem).LastBootUpTime).TotalDays)", Label = "Since restart", Unit = "days", Seconds = 3600 }),
    ];
}

/// <param name="Problem">Null when it worked.</param>
public sealed record CommandResult(string Hero, IReadOnlyList<string> Rest, string? Problem, bool Alert, DateTime At)
{
    public static CommandResult Read(Shell.Output? o, string alert, DateTime at)
    {
        if (o == null) return new("", [], "PowerShell didn't start", false, at);
        List<string> lines = UserCommand.Lines(o.Out), errors = UserCommand.Reasons(o.Err);
        var wanted = alert.Trim();
        var hit = wanted.Length > 0 && lines.Concat(errors).Any(l => l.Contains(wanted, StringComparison.CurrentCultureIgnoreCase));
        if (o.TimedOut) return new("", [.. lines.Concat(errors).TakeLast(3)], "Stopped after 30 s", hit, at);
        if (o.Status != 0) return new("", [.. (errors.Count == 0 ? lines : errors).TakeLast(3)], $"Exit {o.Status}", hit, at);
        return new(lines.FirstOrDefault() ?? "", [.. lines.Skip(1).TakeLast(3)], null, hit, at);
    }

    /// <summary>What to keep showing after a failure. Not when the output has the text they want to be told about: then the failure is the news.</summary>
    public static CommandResult? StillShown(CommandResult? good, CommandResult after) => after.Problem != null && !after.Alert && good is { Hero.Length: > 0 } ? good : null;
}

/// <param name="words">Draws a longer output for the simple look.</param>
public sealed class MyCommandStore : WidgetStore
{
    private const double Timeout = 30;
    private readonly Func<string, object> _words;
    /// <summary>A command that never ends would otherwise be started again and again.</summary>
    private DateTime _skipUntil;

    public CommandSetup Setup { get; private set; }
    public CommandResult? Result { get; private set; }
    /// <summary>The last one that worked, shown dimmed when a later run fails.</summary>
    public CommandResult? Good { get; private set; }
    public bool Running { get; private set; }

    public MyCommandStore(bool sample, Func<string, object> words) : base(sample, "myCommand")
    {
        _words = words;
        Setup = Load("setup", new CommandSetup());
        if (!sample) return;
        Setup = new() { Command = "Get-PSDrive C", Label = "Free disk", Unit = "GB", Seconds = 300 };
        Result = new("214", ["460 GB in all", "53% used"], null, false, DateTime.UtcNow);
    }

    public override TimeSpan Interval => Setup.IsEmpty ? Never : TimeSpan.FromSeconds(Math.Clamp(Setup.Seconds, 5, 3600));
    public string Title => Setup.Label.Length == 0 ? "My command" : Setup.Label;

    public void Change(CommandSetup next)
    {
        if (IsSample) return;
        Publish(() =>
        {
            if (next.Command != Setup.Command) (Result, Good) = (null, null);
            Setup = next;
            _skipUntil = default;
        });
        Save("setup", next);
        UpdateActive();
        if (Active) RefreshNow();
    }

    /// <summary>Someone pressed refresh, so don't wait out a pause after a timeout.</summary>
    public void RunAgain() { _skipUntil = default; RefreshNow(); }

    public override async Task Refresh()
    {
        var setup = Setup;
        if (setup.IsEmpty || DateTime.UtcNow < _skipUntil) return;
        Publish(() => Running = true);
        Shell.Output? o = null;
        try { o = await UserCommand.Run(setup.Command, Timeout); }
        finally
        {
            var next = CommandResult.Read(o, setup.Alert, DateTime.UtcNow);
            Publish(() =>
            {
                Running = false;
                // Edited while it ran: that answer belongs to the old command.
                if (setup.Command != Setup.Command) return;
                if (o is { TimedOut: true }) _skipUntil = DateTime.UtcNow.AddMinutes(5);
                Result = next;
                if (next.Problem == null) Good = next;
            });
        }
    }

    public override Glance Glance(DateTime now)
    {
        if (Setup.IsEmpty) return new("", "Set a command", Art: new Art.Icon("terminal"));
        if (Result is not { } r) return new("", Title, Art: new Art.Icon("terminal"));
        var unit = Setup.Unit.Length == 0 ? null : Setup.Unit;
        if (r.Problem is { } problem)
        {
            if (CommandResult.StillShown(Good, r) is not { Hero.Length: <= 12 } old) return new("", problem, Art: new Art.Icon("warning"), Alert: true);
            var age = DateText.Short(old.At, now);
            return new(old.Hero, age == "now" ? problem : $"{problem}, {age} old", unit, Alert: true);
        }
        if (r.Hero.Length == 0) return new("", $"{Title}: no output", Art: new Art.Icon("check"), Alert: r.Alert);
        if (r.Hero.Length > 12) { var text = r.Hero; return new("", Title, Art: new Art.Drawing(() => _words(text)), Alert: r.Alert); }
        return new(r.Hero, Title, unit, Alert: r.Alert);
    }
}
