using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace GlassWidgets.Features.Upkeep;

/// <summary>One permission question from Claude Code, held open until the person answers.</summary>
/// <param name="Id">The hook run that asked. An answer goes to that one only.</param>
/// <param name="Full">Everything the tool would be given, with nothing left out.</param>
/// <param name="Brief">The same without the agent's own description of it.</param>
/// <param name="Received">UTC.</param>
/// <param name="Log">Where the answer would show up if it's given in Claude Code instead.</param>
/// <param name="Input">The tool's input in one fixed form, to find this call in the log.</param>
public sealed record AgentAsk(string Id, string Session, string Tool, string Folder, string Full, string Brief, DateTime Received, string? Log, string Input)
{
    private static readonly string[] Order = ["command", "file_path", "notebook_path", "path", "url", "query", "pattern", "old_string", "new_string", "content"];
    private static readonly HashSet<string> Commands = ["Bash", "PowerShell", "Monitor"];
    private static readonly JsonSerializerOptions Spread = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Reads a hook's request. Null for anything that isn't a plain permission question.</summary>
    public static AgentAsk? From(string id, ReadOnlySpan<byte> request, DateTime received)
    {
        try
        {
            var e = J.Parse(Cli.WithoutMark(request));
            // These need more than a yes or no, so Claude Code asks them itself.
            if (e.Get("hook_event_name").Str != HookEdit.Event || e.Get("tool_name").Str is not { Length: > 0 } tool || tool is "AskUserQuestion" or "ExitPlanMode"
                || e.Get("session_id").Str is not { } session || e.Get("tool_input") is not { IsObject: true } input) return null;
            string? log = null;
            if (e.Get("transcript_path").Str is { } path && path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                log = e.Get("agent_id").Str is { } agent ? agent.IndexOfAny(['/', '\\', ':']) < 0 ? Path.Combine(path[..^6], "subagents", $"agent-{agent}.jsonl") : null : path;
            return Make(id, session, tool, e.Get("cwd").Str ?? "", input, received, log);
        }
        // Text that isn't valid Unicode can't be shown as it is, so it isn't shown at all.
        catch (InvalidOperationException) { return null; }
    }

    public static AgentAsk Make(string id, string session, string tool, string folder, JsonElement input, DateTime received, string? log = null) =>
        new(id, session, tool, Folders.Name(folder), Text(input, tool, everything: true), Text(input, tool, everything: false), received, log, Canonical(input));

    /// <summary>"Run a command", "Change a file"</summary>
    public string Title
    {
        get
        {
            switch (Tool)
            {
                case "Bash" or "PowerShell": return "Run a command";
                case "Monitor": return "Watch a command";
                case "Edit" or "MultiEdit" or "Write" or "NotebookEdit": return "Change a file";
                case "Read": return "Read a file";
                case "WebFetch": return "Open a web page";
                case "WebSearch": return "Search the web";
            }
            var parts = Tool.Split("__");
            return Visible(parts.Length >= 3 && parts[0] == "mcp" ? $"Use {parts[1]}: {string.Join(" ", parts[2..])}" : $"Use {Tool}");
        }
    }

    public static string Text(JsonElement input, string tool, bool everything)
    {
        // A repeated name counts too: nothing that was sent may be missing here.
        var fields = input.Members.OrderBy(m => Array.IndexOf(Order, m.Name) is >= 0 and var i ? i : int.MaxValue).ThenBy(m => m.Name, StringComparer.Ordinal)
            .Where(m => everything || m.Name != "description" || !Commands.Contains(tool)).ToList();
        if (fields.Count == 0) return "No details were given.";
        return Visible(string.Join("\n", fields.Select(m =>
        {
            var value = m.Value.Str ?? JsonSerializer.Serialize(m.Value, Spread).ReplaceLineEndings("\n");
            return m.Name == "command" ? value : m.Name + ":" + (value.Contains('\n') ? "\n" : " ") + value;
        })));
    }

    /// <summary>
    /// Characters that can't be seen, or that flip the direction of text, are written out, so what is read here is what
    /// would run.
    /// </summary>
    public static string Visible(string s)
    {
        var shown = new StringBuilder(s.Length);
        Rune? before = null;
        foreach (var r in s.EnumerateRunes())
        {
            var kind = Rune.GetUnicodeCategory(r);
            // U+FE0F belongs after an emoji.
            var fine = r.Value is '\n' or '\t' or ' ' || (r.Value == 0xFE0F && before is { } b && !b.IsAscii && (b.Value >= 0x1F000 || Rune.GetUnicodeCategory(b) is UnicodeCategory.OtherSymbol or UnicodeCategory.MathSymbol))
                || (!DrawnAsNothing(r.Value) && kind is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                    or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.Surrogate or UnicodeCategory.SpaceSeparator));
            // Windows line endings are nothing to worry about.
            if (r.Value == '\r') { before = r; continue; }
            if (before?.Value == '\r' && r.Value != '\n') shown.Append("‹U+D›");
            if (fine) shown.Append(r.ToString()); else shown.Append("‹U+").Append(r.Value.ToString("X", CultureInfo.InvariantCulture)).Append('›');
            before = r;
        }
        if (before?.Value == '\r') shown.Append("‹U+D›");
        return shown.ToString();
    }

    /// <summary>Their category says letter or mark, but nothing is drawn.</summary>
    private static bool DrawnAsNothing(int c) => c is 0xAD or 0x34F or 0x61C or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or (>= 0x180B and <= 0x180F) or (>= 0x200B and <= 0x200F) or (>= 0x202A and <= 0x202E)
        or (>= 0x2060 and <= 0x206F) or 0x2800 or 0x3164 or (>= 0xFE00 and <= 0xFE0F) or 0xFEFF or 0xFFA0 or (>= 0xFFF0 and <= 0xFFFC) or (>= 0x1BCA0 and <= 0x1BCA3) or (>= 0x1D173 and <= 0x1D17A) or (>= 0xE0000 and <= 0xE0FFF);

    /// <summary>The same JSON always gives the same text, whatever order its names came in.</summary>
    private static string Canonical(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => "{" + string.Join(",", e.Members.OrderBy(m => m.Name, StringComparer.Ordinal).Select(m => JsonSerializer.Serialize(m.Name) + ":" + Canonical(m.Value))) + "}",
        JsonValueKind.Array => "[" + string.Join(",", e.Items.Select(Canonical)) + "]",
        JsonValueKind.String => JsonSerializer.Serialize(e.GetString()),
        JsonValueKind.Number => e.Num?.ToString("R", CultureInfo.InvariantCulture) ?? e.GetRawText(),
        _ => e.GetRawText(),
    };

    /// <summary>Whether the log shows this call has been answered since it arrived.</summary>
    public bool AnsweredIn(IEnumerable<ReadOnlyMemory<byte>> lines)
    {
        HashSet<string> calls = [];
        foreach (var line in lines)
        {
            if (line.Span.IndexOf("\"tool_use"u8) < 0 && line.Span.IndexOf("\"tool_result"u8) < 0) continue;
            try
            {
                var e = J.Parse(line.Span);
                foreach (var b in e.Get("message", "content").Items)
                {
                    if (b.Get("type").Str == "tool_use" && b.Get("name").Str == Tool && b.Get("id").Str is { } id && Canonical(b.Get("input")) == Input) calls.Add(id);
                    else if (b.Get("type").Str == "tool_result" && b.Get("tool_use_id").Str is { } of && calls.Contains(of) && e.Get("timestamp").Date > Received) return true;
                }
            }
            catch (InvalidOperationException) { }
        }
        return false;
    }
}
