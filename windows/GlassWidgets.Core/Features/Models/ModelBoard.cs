namespace GlassWidgets.Features.Models;

public enum BoardTab { New, Retiring }

/// <summary>The newest models and the ones about to be removed, from OpenRouter's public list.</summary>
public sealed class ModelBoardStore : WidgetStore
{
    public ModelBoardStore(bool sample) : base(sample, "modelBoard")
    {
        Makers = [.. Load<List<string>>("makers", [])];
        Seen = Load<DateTime?>("seen", null);
        if (sample) LoadSample();
    }

    public List<ModelsEntry> Models { get; private set; } = [];
    public DateTime? UpdatedAt { get; private set; }
    public bool Failed { get; private set; }
    /// <summary>Makers to show. Empty means all of them.</summary>
    public HashSet<string> Makers { get; private set; }
    /// <summary>Models newer than this get a dot.</summary>
    public DateTime? Seen { get; private set; }
    public BoardTab Tab { get; private set; }

    /// <summary>Every 6 hours, or sooner while the list couldn't be fetched.</summary>
    public override TimeSpan Interval => Failed ? TimeSpan.FromMinutes(10) : TimeSpan.FromHours(6);
    public override TimeSpan GlanceInterval => TimeSpan.FromMinutes(10);


    public override async Task Refresh()
    {
        // Show the saved list straight away; the fresh one can take a few seconds.
        if (ModelsCatalog.Saved() is { } saved) Publish(() => { if (Models.Count == 0) Show(saved); });
        var latest = await ModelsCatalog.Latest(ModelsCatalog.Fresh);
        var failed = latest == null || DateTime.UtcNow - latest.At > ModelsCatalog.Fresh;
        Publish(() =>
        {
            if (latest != null) Show(latest);
            if (Failed != failed) { Failed = failed; UpdateActive(); }
        });
    }

    internal void Show(ModelsCatalog.Snapshot s)
    {
        Models = s.Models;
        UpdatedAt = s.At;
        // Nothing is "new" the first time: you haven't looked before.
        if (Seen == null && Newest is { } newest) { Seen = newest; Save<DateTime?>("seen", newest); }
    }

    private DateTime? Newest => Models.Count > 0 ? Models[0].Created : null;

    /// <summary>Called when the pointer has rested on the widget and left it again.</summary>
    public void MarkSeen()
    {
        if (IsSample || Tab != BoardTab.New || Newest is not { } newest || newest <= Seen) return;
        Publish(() => Seen = newest);
        Save<DateTime?>("seen", newest);
    }

    public void SetTab(BoardTab t) => Publish(() => Tab = t);

    public void SetMaker(string maker, bool on) => SetMakers(on ? [.. Makers, maker] : [.. Makers.Where(m => m != maker)]);

    public void SetMakers(HashSet<string> makers)
    {
        Publish(() => Makers = makers);
        Save("makers", makers.Order(StringComparer.Ordinal).ToList());
    }

    public List<ModelsEntry> Shown => Makers.Count == 0 ? Models : [.. Models.Where(m => Makers.Contains(m.Maker))];

    public bool IsNew(ModelsEntry m) => m.Created > Seen;
    public int NewCount => Shown.TakeWhile(IsNew).Count();

    /// <summary>Soonest first. A date that has passed means it's gone, or that the date moved.</summary>
    public static List<ModelsEntry> Retiring(IEnumerable<ModelsEntry> models, DateTime now) =>
        [.. models.Where(m => m.DaysLeft(now) >= 0).OrderBy(m => m.DaysLeft(now)).ThenBy(m => m.Name, StringComparer.Ordinal)];

    /// <summary>Every maker with how many models it has, biggest first. Ones you picked stay in the list even when they have none now.</summary>
    public List<(string Name, int Count)> AllMakers =>
        [.. Models.Select(m => m.Maker).GroupBy(m => m).Select(g => (g.Key, g.Count())).Concat(Makers.Where(m => Models.All(e => e.Maker != m)).Select(m => (m, 0)))
            .OrderByDescending(m => m.Item2).ThenBy(m => m.Item1, StringComparer.OrdinalIgnoreCase)];

    public override Glance Glance(DateTime now)
    {
        if (Shown.FirstOrDefault() is not { } newest) return new("", Models.Count > 0 ? "none from your makers" : Failed ? "couldn't check" : "checking", Art: new Art.Icon("star"));
        var n = NewCount;
        if (n > 0) return new(n.ToString(), n == 1 ? newest.Name : "new models", Art: new Art.Dots(Math.Min(n, 12), Math.Max(5, Math.Min(n, 12))));
        return new(DateText.Short(newest.Created, now), newest.Name);
    }

    private void LoadSample()
    {
        var now = DateTime.UtcNow;
        ModelsEntry M(string name, string maker, double days, double input, double output, long context, double? expires = null) =>
            new("sample/" + name, name, maker, now.AddDays(-days).AddHours(-1), input, output, context) { Expires = expires is { } d ? ModelsCalendar.Day(now.AddDays(d)) : null };
        Models =
        [
            M("Kimi K3.2 Flash", "MoonshotAI", 1, 0.3, 1.2, 1_048_576), M("Claude Opus 5.6", "Anthropic", 5, 4, 20, 1_000_000), M("Claude Sonnet 5.6", "Anthropic", 5, 2, 10, 1_000_000),
            M("INTELLECT-4", "Prime Intellect", 8, 0.1, 0.4, 1_048_576), M("Codestral 2508", "Mistral", 400, 0.3, 0.9, 256_000, 4), M("GPT-4.1 Mini", "OpenAI", 600, 0.4, 1.6, 1_047_576, 18),
        ];
        Seen = now.AddDays(-6);
        UpdatedAt = now;
    }
}
