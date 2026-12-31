namespace GlassWidgets.Features.LocalCode;

/// <summary>A program that's running, as far as these widgets care.</summary>
/// <param name="Start">With the id, it names one process for good (ids are used again).</param>
/// <param name="Command">The whole command line; empty when Windows won't show it.</param>
/// <param name="Folder">The folder it works in; empty when Windows won't show it.</param>
public sealed record RunningProgram(int Id, int Parent, long Start, string Path, string Command, string Folder)
{
    /// <summary>"node" for "C:\Program Files\nodejs\node.exe".</summary>
    public string Name => ProgramName(Path);

    public static string ProgramName(string path)
    {
        var name = path[(path.LastIndexOfAny(['\\', '/']) + 1)..];
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }
}

/// <summary>A short message on a widget that goes away by itself. UI thread.</summary>
public sealed class PassingNote(WidgetStore store)
{
    private int _turn;
    public string? Text { get; private set; }
    public bool Alert { get; private set; }

    public void Say(string? text, bool alert = true, double seconds = 8)
    {
        var turn = ++_turn;
        store.Publish(() => (Text, Alert) = (text, alert));
        if (text != null) _ = Clear();

        async Task Clear()
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            AppHost.Post(() => { if (_turn == turn) store.Publish(() => Text = null); });
        }
    }
}

public static class CommandLine
{
    /// <summary>Splits a Windows command line into its words the way programs themselves do.</summary>
    public static List<string> Words(string line, int most = 24)
    {
        List<string> words = [];
        for (var i = 0; words.Count < most;)
        {
            while (i < line.Length && line[i] is ' ' or '\t') i++;
            if (i >= line.Length) break;
            var word = new System.Text.StringBuilder();
            var quoted = false;
            for (; i < line.Length && (quoted || line[i] is not (' ' or '\t')); i++)
            {
                if (line[i] == '"') { if (quoted && i + 1 < line.Length && line[i + 1] == '"') word.Append(line[++i]); else quoted = !quoted; continue; }
                if (line[i] != '\\') { word.Append(line[i]); continue; }
                var n = 0;
                while (i < line.Length && line[i] == '\\') { n++; i++; }
                // Backslashes only mean something in front of a quote. The first word is a path and has none that do.
                if (words.Count > 0 && i < line.Length && line[i] == '"') { word.Append('\\', n / 2); if (n % 2 == 1) word.Append('"'); else i--; }
                else { word.Append('\\', n); i--; }
            }
            words.Add(word.ToString());
        }
        return words;
    }
}
