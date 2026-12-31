using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GlassWidgets.Features.Upkeep;

/// <summary>
/// Adds and removes the hook's entry in Claude Code's settings text. Only the new characters are put in or taken out,
/// so the rest of the file keeps its order, spacing and numbers exactly. Pure functions: nothing here touches a file.
/// </summary>
public static class HookEdit
{
    public const string Event = "PermissionRequest";
    /// <summary>When Claude Code would give up on the script, in seconds.</summary>
    public const int HookTimeout = 600;

    /// <summary>How much had to be created, so removing takes out no more than that.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<Added>))]
    public enum Added { Entry, Event, Hooks }

    public static bool Contains(byte[] text, string command) => Parser.Parse(text) is { } root && Matches(root, command).Count > 0;

    /// <summary>Null when the text isn't valid JSON, or isn't shaped like a settings file.</summary>
    public static (byte[] Text, Added Added)? Install(byte[] text, string command)
    {
        var line = text.AsSpan().IndexOf("\r\n"u8) >= 0 ? "\r\n" : "\n";
        var bytes = text;
        if (bytes.All(b => b is 0x20 or 0x09 or 0x0A or 0x0D)) bytes = Encoding.UTF8.GetBytes("{}" + line);
        if (Parser.Parse(bytes) is not { IsObject: true } root) return null;
        if (Matches(root, command).Count > 0) return (text, Added.Entry);

        Added added;
        byte[] changed;
        var entry = EntryLines(command);
        // A repeated key makes it unclear which one Claude Code reads.
        var hooks = root.Members.Where(m => m.Key == "hooks").ToList();
        if (hooks.Count == 0)
        {
            added = Added.Hooks;
            changed = Insert(["\"hooks\": {", $"  \"{Event}\": [", .. entry.Select(l => "    " + l), "  ]", "}"], root, bytes, 1, line);
        }
        else
        {
            if (hooks.Count != 1 || hooks[0].Value is not { IsObject: true } events) return null;
            var ours = events.Members.Where(m => m.Key == Event).ToList();
            if (ours.Count == 0)
            {
                added = Added.Event;
                changed = Insert([$"\"{Event}\": [", .. entry.Select(l => "  " + l), "]"], events, bytes, 2, line);
            }
            else
            {
                if (ours.Count != 1 || ours[0].Value is not { IsArray: true } groups) return null;
                added = Added.Entry;
                changed = Insert(entry, groups, bytes, 3, line);
            }
        }
        // The change has to undo to exactly what was there, or it isn't made.
        return Parser.Parse(changed) != null && Uninstall(changed, command, added) is { } back && back.AsSpan().SequenceEqual(bytes) ? (changed, added) : null;
    }

    /// <summary>
    /// Takes out this app's entry and whatever Install had to create around it. Anything else, even something added
    /// next to it later, stays. Null when the text isn't valid JSON.
    /// </summary>
    public static byte[]? Uninstall(byte[] text, string command, Added added)
    {
        // One at a time: positions move with every cut.
        for (var i = 0; i < 50; i++)
        {
            if (Parser.Parse(text) is not { } root) return null;
            if (Matches(root, command).LastOrDefault() is not { } m) return text;
            text = Cut(m, text, added);
        }
        return null;
    }

    /// <summary>What will be added, for the person to read before agreeing.</summary>
    public static string Preview(string command) => Install("{}\n"u8.ToArray(), command) is { } r ? Encoding.UTF8.GetString(r.Text) : "";

    private static string[] EntryLines(string command) =>
    [
        "{", "  \"hooks\": [", "    {", "      \"type\": \"command\",",
        $"      \"command\": {JsonSerializer.Serialize(command, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })},",
        $"      \"timeout\": {HookTimeout},",
        // Without this, a script that fails or is stopped would refuse the tool instead of asking the person.
        "      \"onFailure\": \"continue\",",
        "      \"statusMessage\": \"Waiting for you in Glass Widgets\"", "    }", "  ]", "}",
    ];

    /// <summary>Puts lines in as the last item of an object or list.</summary>
    private static byte[] Insert(string[] lines, Node container, byte[] bytes, int depth, string line)
    {
        var pad = new string(' ', depth * 2);
        var body = string.Join(line, lines.Select(l => pad + l));
        // In an empty one it goes in front of any space inside the brackets, so taking it out restores that.
        var (at, text) = container.Spans is { Count: > 0 } s ? (s[^1].End, "," + line + body) : (container.Start + 1, line + body + line + pad[2..]);
        return [.. bytes[..at], .. Encoding.UTF8.GetBytes(text), .. bytes[at..]];
    }

    /// <param name="Path">From the outside in: each container and which of its items leads on.</param>
    private sealed record Match(Node Hooks, Node Event, Node List, (Node Container, int Index)[] Path);

    /// <summary>Every place this app's command is run from.</summary>
    private static List<Match> Matches(Node root, string command)
    {
        List<Match> found = [];
        if (!root.IsObject || root.Last("hooks") is not (var h, { IsObject: true } hooks) || hooks.Last(Event) is not (var e, { IsArray: true } groups)) return found;
        for (var g = 0; g < groups.Items.Count; g++)
        {
            if (!groups.Items[g].IsObject || groups.Items[g].Last("hooks") is not (_, { IsArray: true } handlers)) continue;
            for (var i = 0; i < handlers.Items.Count; i++)
                if (handlers.Items[i] is { IsObject: true } handler && handler.Last("command") is (_, { Text: { } c }) && c == command)
                    found.Add(new(hooks, groups, handlers, [(root, h), (hooks, e), (groups, g), (handlers, i)]));
        }
        return found;
    }

    private static byte[] Cut(Match m, byte[] bytes, Added added)
    {
        // From the inside out: drop the handler, then each thing around it that would be left empty.
        var level = 3;
        if (m.List.Count == 1)
        {
            level = 2;
            if (m.Event.Count == 1 && added != Added.Entry) level = m.Hooks.Count == 1 && added == Added.Hooks ? 0 : 1;
        }
        var (container, index) = m.Path[level];
        var spans = container.Spans;
        int from, to;
        if (index > 0) (from, to) = (spans[index - 1].End, spans[index].End);
        else if (spans.Count > 1) (from, to) = (spans[0].Start, spans[1].Start);
        else
        {
            from = container.Start + 1;
            // Our own closing line break and indent, and no more than that.
            to = spans[0].End;
            if (to < bytes.Length - 1 && bytes[to] == 0x0D && bytes[to + 1] == 0x0A) to++;
            if (to < bytes.Length && bytes[to] == 0x0A)
            {
                to++;
                for (var n = 0; n < level * 2 && to < container.End - 1 && bytes[to] == 0x20; n++) to++;
            }
        }
        return [.. bytes[..from], .. bytes[to..]];
    }

    // ---- A small strict JSON reader that remembers where everything is

    private sealed record Member(string Key, int Start, Node Value);

    private sealed record Node(int Start, int End, List<Member>? Object = null, List<Node>? Array = null, string? Text = null)
    {
        public bool IsObject => Object != null;
        public bool IsArray => Array != null;
        public List<Member> Members => Object ?? [];
        public List<Node> Items => Array ?? [];
        public int Count => Object?.Count ?? Array?.Count ?? 0;
        /// <summary>Where each item begins and ends.</summary>
        public List<(int Start, int End)> Spans => Object != null ? [.. Object.Select(m => (m.Start, m.Value.End))] : [.. Items.Select(n => (n.Start, n.End))];
        public (int Index, Node Value)? Last(string key) => Members.FindLastIndex(m => m.Key == key) is >= 0 and var i ? (i, Members[i].Value) : null;
    }

    private sealed class Parser(byte[] b)
    {
        private int _i;

        public static Node? Parse(byte[] text)
        {
            var mark = text.Length - Cli.WithoutMark(text).Length;
            // .NET checks the details (numbers, escapes, no comments); this only finds positions.
            try { using var _ = JsonDocument.Parse(text.AsMemory(mark), new JsonDocumentOptions { MaxDepth = 128 }); } catch (JsonException) { return null; }
            var p = new Parser(text) { _i = mark };
            try { return p.Value(); } catch (Exception e) when (e is IndexOutOfRangeException or InvalidOperationException or JsonException) { return null; }
        }

        private void Space() { while (_i < b.Length && b[_i] is 0x20 or 0x09 or 0x0A or 0x0D) _i++; }

        private Node Value()
        {
            Space();
            var start = _i;
            if (b[_i] is (byte)'{' or (byte)'[')
            {
                var isObject = b[_i++] == '{';
                List<Member> members = [];
                List<Node> items = [];
                for (Space(); b[_i] is not ((byte)'}' or (byte)']'); Space())
                {
                    if (b[_i] == ',') _i++;
                    if (!isObject) { items.Add(Value()); continue; }
                    Space();
                    var at = _i;
                    var key = Text();
                    Space();
                    _i++;   // the colon
                    members.Add(new(key, at, Value()));
                }
                _i++;
                return isObject ? new(start, _i, Object: members) : new(start, _i, Array: items);
            }
            if (b[_i] == '"') { var text = Text(); return new(start, _i, Text: text); }
            while (_i < b.Length && b[_i] is not ((byte)',' or (byte)']' or (byte)'}' or 0x20 or 0x09 or 0x0A or 0x0D)) _i++;
            return new(start, _i);
        }

        private string Text()
        {
            var start = _i++;
            while (b[_i] != '"') _i += b[_i] == '\\' ? 2 : 1;
            _i++;
            return JsonSerializer.Deserialize<string>(b.AsSpan(start, _i - start))!;
        }
    }
}
