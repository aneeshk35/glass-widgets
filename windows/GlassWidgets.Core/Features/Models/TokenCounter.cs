using System.Globalization;
using System.Text;

namespace GlassWidgets.Features.Models;

public sealed record CountedText(string Source, TokenEstimate Estimate);

public enum CountTrouble { Empty, NotText, TooBig, TooMany, Folder, Unreadable, NothingCopied, Busy }

/// <summary>Tokens and price for text you paste or drop. The text is counted here and thrown away: it's never saved and
/// never leaves this PC.</summary>
public sealed class TokenCounterStore : WidgetStore
{
    public const int MaxBytes = 20 << 20, MaxFiles = 200;

    public TokenCounterStore(bool sample) : base(sample, "tokenCounter")
    {
        _modelId = Load<string?>("model", null);
        if (!sample) return;
        Models = [new("anthropic/claude-opus-5.6", "Claude Opus 5.6", "Anthropic", DateTime.UtcNow, 4, 20, 1_000_000)];
        Counted = new("handbook.md", TokenEstimate.Of(string.Concat(Enumerable.Range(0, 1240).Select(i => $"Section {i % 10}: the quick brown fox jumps over the lazy dog.\n"))));
    }

    private string? _modelId;
    /// <summary>Goes up with every new count, so an older one that ends later is thrown away.</summary>
    private int _job;

    public CountedText? Counted { get; private set; }
    public CountTrouble? Trouble { get; private set; }
    public bool Working { get; private set; }
    public List<ModelsEntry> Models { get; private set; } = [];
    /// <summary>When the prices were fetched.</summary>
    public DateTime? PricesAt { get; private set; }

    public static string Text(CountTrouble t) => t switch
    {
        CountTrouble.Empty => "That was empty.", CountTrouble.NotText => "That isn't a text file.", CountTrouble.TooBig => "That's over 20 MB, too big to count here.",
        CountTrouble.TooMany => "That's over 200 files, too many at once.", CountTrouble.Folder => "Drop files rather than a folder.", CountTrouble.NothingCopied => "There's no text on the clipboard.",
        CountTrouble.Busy => "Another app is using the clipboard.", _ => "Couldn't read that file.",
    };

    /// <summary>Only prices are fetched. They come from the list the Model Board uses.</summary>
    public override TimeSpan Interval => _behind ? TimeSpan.FromMinutes(10) : TimeSpan.FromHours(6);
    /// <summary>The list couldn't be fetched, so what's here is old or nothing.</summary>
    private bool _behind;

    public override async Task Refresh()
    {
        if (ModelsCatalog.Saved() is { } saved) Publish(() => { if (Models.Count == 0) Show(saved); });
        var latest = await ModelsCatalog.Latest(ModelsCatalog.Fresh);
        var behind = latest == null || DateTime.UtcNow - latest.At > ModelsCatalog.Fresh;
        Publish(() =>
        {
            if (latest != null) Show(latest);
            if (_behind != behind) { _behind = behind; UpdateActive(); }
        });
    }

    internal void Show(ModelsCatalog.Snapshot s) => (Models, PricesAt) = (s.Models, s.At);

    /// <summary>"Prices are 2d old", or null while they're fresh.</summary>
    public string? OldPrices(DateTime now) => PricesAt is { } at && now - at > ModelsCatalog.Stale ? $"Prices are {DateText.Short(at, now)} old" : null;

    public void Choose(ModelsEntry m)
    {
        Publish(() => _modelId = m.Id);
        Save<string?>("model", m.Id);
    }

    /// <summary>The model you picked, or the newest one from Anthropic, or simply the newest.</summary>
    public ModelsEntry? Model => Models.FirstOrDefault(m => m.Id == _modelId) ?? Models.FirstOrDefault(m => m.Maker == "Anthropic" && m.Input > 0) ?? Models.FirstOrDefault();

    /// <summary>The ones with a price per token, biggest makers first.</summary>
    public List<(string Name, List<ModelsEntry> Models)> Makers =>
        [.. Models.Where(m => m.Input > 0 || m.Output > 0).GroupBy(m => m.Maker).Select(g => (Name: g.Key, Models: g.ToList())).OrderByDescending(g => g.Models.Count).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)];

    // ---- Counting. All of these are called on the UI thread.

    public void Clear() => Publish(() => { Interlocked.Increment(ref _job); (Counted, Trouble, Working) = (null, null, false); });

    public void Fail(CountTrouble why) => Publish(() => { Interlocked.Increment(ref _job); (Trouble, Working) = (why, false); });

    public Task Count(string text, string source) => Run(_ =>
        text.Length == 0 ? (null, CountTrouble.Empty) : text.Length > MaxBytes ? (null, CountTrouble.TooBig) : (new CountedText(source, TokenEstimate.Of(text)), null));

    public Task Count(IReadOnlyList<string> files) => Run(stale =>
    {
        if (files.Count > MaxFiles) return (null, CountTrouble.TooMany);
        var sum = new TokenEstimate();
        foreach (var path in files)
        {
            if (stale()) return (null, null);
            var (text, trouble) = Read(path);
            if (text == null) return (null, trouble);
            sum += TokenEstimate.Of(text);
        }
        return sum.Scalars == 0 ? (null, CountTrouble.Empty) : (new CountedText(files.Count == 1 ? Path.GetFileName(files[0]) : $"{files.Count} files", sum), null);
    });

    private Task Run(Func<Func<bool>, (CountedText?, CountTrouble?)> work)
    {
        var mine = Interlocked.Increment(ref _job);
        // Something newer was dropped, or it was cleared, while this was being counted.
        bool Stale() => Volatile.Read(ref _job) != mine;
        Publish(() => (Working, Trouble) = (true, null));
        return Task.Run(() =>
        {
            var (counted, trouble) = work(Stale);
            Publish(() =>
            {
                if (Stale()) return;
                Working = false;
                if (counted != null) Counted = counted; else Trouble = trouble;
            });
        });
    }

    internal static (string? Text, CountTrouble Trouble) Read(string path)
    {
        try
        {
            if (Directory.Exists(path)) return (null, CountTrouble.Folder);
            // Shared, since the file may well be open in the program that's writing it.
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (s.Length > MaxBytes) return (null, CountTrouble.TooBig);
            var data = new byte[s.Length];
            var n = s.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
            return Decode(data.AsSpan(0, n)) is { } text ? (text, default) : (null, CountTrouble.NotText);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { return (null, CountTrouble.Unreadable); }
    }

    /// <summary>UTF-8, or UTF-16 with its marker, or old Western text. Zero bytes mean it isn't text at all.</summary>
    internal static string? Decode(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith(Encoding.Unicode.Preamble) || data.StartsWith(Encoding.BigEndianUnicode.Preamble))
        {
            var wide = (data[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(data[2..]);
            return wide.Contains('\0') ? null : wide;
        }
        if (data.Contains((byte)0)) return null;
        if (data.StartsWith(Encoding.UTF8.Preamble)) data = data[3..];
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(data); }
        catch (DecoderFallbackException) { }
        // Pictures and archives without a zero byte are rare, but full of control characters.
        var start = data[..Math.Min(data.Length, 4096)];
        var odd = 0;
        foreach (var b in start) if (b < 0x20 && b is not (0x09 or 0x0A or 0x0C or 0x0D or 0x1B)) odd++;
        return odd * 50 > start.Length ? null : CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetString(data);
    }

    // ---- What to say

    public long? Tokens => Counted?.Estimate.Tokens(Model?.Maker ?? "");

    /// <summary>How much of a model's context the text takes: "0.5%", "12%", "too long".</summary>
    public static string Share(long tokens, long context)
    {
        if (context <= 0) return "unknown";
        var v = (double)tokens / context * 100;
        return v > 100 ? "too long" : v < 0.1 ? "<0.1%" : v.ToString(v < 9.95 ? "F1" : "F0", CultureInfo.InvariantCulture) + "%";
    }

    public override Glance Glance(DateTime now)
    {
        if (Tokens is not { } tokens) return new("", Working ? "counting" : Trouble != null ? "couldn't count that" : "count some text", Art: new Art.Icon("calculator"));
        return new(Format.Compact(tokens), Model is { } m ? $"tokens, {ModelsPrice.Cost(m.InputCost(tokens))}" : "tokens, roughly");
    }
}
