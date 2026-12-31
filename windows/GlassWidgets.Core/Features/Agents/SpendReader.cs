using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace GlassWidgets.Features.Agents;

/// <summary>One request to a model, as found in a log. Only counts, the model's name and the time are read.</summary>
/// <param name="Key">Stands for the message and request, so a copy in another log isn't counted again.</param>
internal sealed record SpendEvent(ulong Key, DateTime At, SpendUse Use, SpendTokens Tokens);

/// <summary>Follows one Claude Code or Codex log, reading only what was added since last time.</summary>
internal sealed class SpendFile
{
    public LogCursor Cursor { get; set; } = new();
    /// <summary>Codex names the model once per turn, and logs running totals.</summary>
    public string? Model { get; set; }
    public SpendTokens? Total { get; set; }
    public DateTime Touched { get; set; } = DateTime.UtcNow;

    /// <summary>False if the file can't be read. `unlogged` runs for Codex turns that say nothing about their tokens.</summary>
    public bool Read(string path, bool codex, Action<SpendEvent> each, long? tail = null, Action<DateTime>? unlogged = null)
    {
        Touched = DateTime.UtcNow;
        return Cursor.Read(path, tail, line =>
        {
            try
            {
                if (codex) { if (Codex(line, unlogged) is { } e) each(e); }
                else foreach (var e in Claude(line)) each(e);
            }
            catch (InvalidOperationException) { }       // text that can't be read as text
        });
    }

    internal static List<SpendEvent> Claude(ReadOnlySpan<byte> line)
    {
        // Most of a log is tool output; only replies carry a usage count.
        if (line.IndexOf("\"assistant\""u8) < 0 || line.IndexOf("\"usage\""u8) < 0) return [];
        var e = J.Parse(line);
        var m = e.Get("message");
        var u = m.Get("usage");
        if (e.Get("type").Str != "assistant" || e.Get("isApiErrorMessage").Bool == true || m.Get("model").Str is not { } model || model.StartsWith('<') || !u.IsObject || e.Get("timestamp").Date is not { } at) return [];
        var id = $"{m.Get("id").Str ?? e.Get("uuid").Str}|{e.Get("requestId").Str}";
        var (fast, us) = (u.Get("speed").Str == "fast", u.Get("inference_geo").Str == "us");
        var steps = u.Get("iterations").Items.ToList();
        var tokens = TokensOf(u);
        // Several steps can be summed into one reply; the price goes by each step's own prompt.
        var prompt = steps.Where(s => s.Get("type").Str == "message").Select(s => TokensOf(s).Prompt()).DefaultIfEmpty(tokens.Prompt()).Max();
        var all = new List<SpendEvent> { new(Hash(id), at, SpendUse.Of(model, prompt, fast, us), tokens) };
        // Advice from a second model and server-side compaction are billed, but not part of the reply's own totals.
        foreach (var (i, s) in steps.Index().Where(s => s.Item.Get("type").Str is "advisor_message" or "compaction"))
            all.Add(new(Hash($"{id}|{i}"), at, SpendUse.Of(s.Get("model").Str ?? model, TokensOf(s).Prompt(), us: us), TokensOf(s)));
        all.RemoveAll(a => a.Tokens == default);
        return all;
    }

    private static SpendTokens TokensOf(JsonElement u)
    {
        long N(params ReadOnlySpan<string> k) => Math.Max(u.Get(k).Int ?? 0, 0);
        var hour = N("cache_creation", "ephemeral_1h_input_tokens");
        // Older logs only have the total, which was always the five-minute kind.
        return new(N("input_tokens"), N("cache_read_input_tokens"), Math.Max(N("cache_creation", "ephemeral_5m_input_tokens"), N("cache_creation_input_tokens") - hour), hour,
            N("output_tokens"), N("server_tool_use", "web_search_requests"));
    }

    internal SpendEvent? Codex(ReadOnlySpan<byte> line, Action<DateTime>? unlogged)
    {
        if (line.IndexOf("\"token_count\""u8) < 0 && line.IndexOf("\"turn_context\""u8) < 0) return null;
        var e = J.Parse(line);
        var p = e.Get("payload");
        if (e.Get("type").Str == "turn_context") { Model = p.Get("model").Str ?? Model; return null; }
        var info = p.Get("info");
        if (e.Get("type").Str != "event_msg" || p.Get("type").Str != "token_count" || !info.IsObject || e.Get("timestamp").Date is not { } at) return null;
        (SpendTokens Tokens, long All)? Usage(string key)
        {
            var u = info.Get(key);
            if (!u.IsObject) return null;
            long N(string k) => Math.Max(u.Get(k).Int ?? 0, 0);
            // Codex counts cached tokens as part of the input; reasoning is part of the output.
            var read = Math.Min(N("cached_input_tokens"), N("input_tokens"));
            var write = Math.Min(N("cache_write_input_tokens"), N("input_tokens") - read);
            return (new(N("input_tokens") - read - write, read, write, Output: N("output_tokens")), N("total_tokens"));
        }
        var (last, sum) = (Usage("last_token_usage"), Usage("total_token_usage"));
        if ((sum ?? last) is not { } now) return null;
        var t = now.Tokens;
        if (t == default)
        {
            // The ChatGPT app logs a grand total only, which can't be priced.
            if (now.All > 0) unlogged?.Invoke(at);
            return null;
        }
        var before = Total;
        if (sum != null) Total = t;
        // The same numbers are logged again whenever only the rate limits changed.
        if (sum != null && before == t) return null;
        var spent = last?.Tokens ?? t;
        if (sum != null && before is { } b && t.Prompt() >= b.Prompt() && t.Output >= b.Output)
            spent = new(Math.Max(t.Input - b.Input, 0), Math.Max(t.Read - b.Read, 0), Math.Max(t.Write5 - b.Write5, 0), Output: Math.Max(t.Output - b.Output, 0));
        // A forked session starts with a copy of its parent's counts, which are the same to the token.
        var l = last?.Tokens ?? default;
        return new(Hash($"codex|{t.Input}|{t.Read}|{t.Write5}|{t.Output}|{l.Input}|{l.Read}|{l.Write5}|{l.Output}"), at, SpendUse.Of(Model ?? "codex", (last?.Tokens ?? spent).Prompt()), spent);
    }

    /// <summary>FNV-1a: the same on every start, unlike .NET's own hashes.</summary>
    internal static ulong Hash(string s)
    {
        var h = 0xcbf2_9ce4_8422_2325;
        foreach (var b in Encoding.UTF8.GetBytes(s)) h = unchecked((h ^ b) * 0x100_0000_01b3);
        return h;
    }
}

/// <summary>What was used on each of the last seven days, and how far each log has been read.</summary>
internal sealed class SpendLedger
{
    public const int Days = 7;
    private const int Current = 1;

    private sealed class Shape
    {
        public int Version { get; set; }
        public Dictionary<string, SpendFile> Files { get; set; } = [];
        public Dictionary<int, Dictionary<string, SpendTokens>> Used { get; set; } = [];
        public HashSet<int> Unlogged { get; set; } = [];
        /// <summary>Key, day and output of each request, 24 bytes each.</summary>
        public byte[] Seen { get; set; } = [];
    }

    /// <summary>By a number that stands for the path, so no names of projects are kept.</summary>
    private Dictionary<string, SpendFile> _files = [];
    /// <summary>Day number -> kind of request -> tokens.</summary>
    public Dictionary<int, Dictionary<string, SpendTokens>> Used { get; private set; } = [];
    /// <summary>Days with Codex work whose log had no token counts.</summary>
    public HashSet<int> Unlogged { get; private set; } = [];
    private Dictionary<ulong, (int Day, long Output)> _seen = [];

    public byte[] Save()
    {
        var seen = new byte[_seen.Count * 24];
        var at = seen.AsSpan();
        foreach (var (key, (day, output)) in _seen)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(at, key);
            BinaryPrimitives.WriteInt64LittleEndian(at[8..], day);
            BinaryPrimitives.WriteInt64LittleEndian(at[16..], output);
            at = at[24..];
        }
        return JsonSerializer.SerializeToUtf8Bytes(new Shape { Version = Current, Files = _files, Used = Used, Unlogged = Unlogged, Seen = seen });
    }

    /// <summary>An empty one when there's nothing usable: it's all counted again from the logs.</summary>
    public static SpendLedger Load(ReadOnlySpan<byte> data)
    {
        Shape? s = null;
        try { s = JsonSerializer.Deserialize<Shape>(data); } catch (JsonException) { }
        if (s is not { Version: Current, Files: not null, Used: not null, Unlogged: not null, Seen: not null } || s.Files.Values.Any(f => f?.Cursor == null) || s.Used.Values.Any(u => u == null)) return new();
        var ledger = new SpendLedger { _files = s.Files, Used = s.Used, Unlogged = s.Unlogged };
        for (var at = s.Seen.AsSpan(); at.Length >= 24; at = at[24..])
            ledger._seen[BinaryPrimitives.ReadUInt64LittleEndian(at)] = ((int)BinaryPrimitives.ReadInt64LittleEndian(at[8..]), BinaryPrimitives.ReadInt64LittleEndian(at[16..]));
        return ledger;
    }

    /// <summary>Days since 1970 by the wall clock here.</summary>
    public static int Day(DateTime utc, TimeZoneInfo? zone = null) => (int)Math.Floor((utc + (zone ?? TimeZoneInfo.Local).GetUtcOffset(utc) - DateTime.UnixEpoch).TotalDays);

    /// <summary>Lets go of days that are off the chart.</summary>
    public void Trim(int today)
    {
        var first = today - Days + 1;
        if (!Used.Keys.Any(d => d < first) && !_seen.Values.Any(s => s.Day < first) && !Unlogged.Any(d => d < first)) return;
        Used = Used.Where(u => u.Key >= first).ToDictionary();
        Unlogged.RemoveWhere(d => d < first);
        _seen = _seen.Where(s => s.Value.Day >= first).ToDictionary();
        // A log that's been quiet that long is read again from the start if it ever comes back; its old entries are off the
        // chart by then.
        var old = DateTime.UtcNow.AddDays(-(Days + 1));
        _files = _files.Where(f => f.Value.Touched > old).ToDictionary();
    }

    /// <summary>Reads what's new in one log. Returns whether anything was counted.</summary>
    /// <param name="size">The file's size when that's known for sure, to leave out ones with nothing new.</param>
    public bool Read(string path, bool codex, int today, long? size = null)
    {
        var id = SpendFile.Hash(path.ToLowerInvariant()).ToString("x16", CultureInfo.InvariantCulture);
        if (!_files.TryGetValue(id, out var file)) _files[id] = file = new();
        if (size == file.Cursor.Offset) { file.Touched = DateTime.UtcNow; return false; }
        var counted = false;
        file.Read(path, codex, e => counted |= Add(e, today), unlogged: at => { var day = Day(at); if (day > today - Days && day <= today) counted |= Unlogged.Add(day); });
        return counted;
    }

    /// <summary>Counts a request once. Its lines repeat the same usage; if a later one says more was written, the rest is added.</summary>
    public bool Add(SpendEvent e, int today)
    {
        var day = Day(e.At);
        if (day <= today - Days || day > today + 1) return false;
        var tokens = e.Tokens;
        if (_seen.TryGetValue(e.Key, out var s))
        {
            if (e.Tokens.Output <= s.Output) return false;
            tokens = new(Output: e.Tokens.Output - s.Output);
            day = s.Day;
        }
        _seen[e.Key] = (day, e.Tokens.Output);
        if (!Used.TryGetValue(day, out var used)) Used[day] = used = [];
        used[e.Use.Key] = used.GetValueOrDefault(e.Use.Key) + tokens;
        return true;
    }
}
