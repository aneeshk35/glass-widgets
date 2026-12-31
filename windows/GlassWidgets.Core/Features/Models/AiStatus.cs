using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;

namespace GlassWidgets.Features.Models;

[JsonConverter(typeof(JsonStringEnumConverter<AiService>))]
public enum AiService { Claude, OpenAI, Cursor, Grok, GitHub }

/// <summary>In order of how much they matter.</summary>
public enum AiLevel { Unknown, Fine, Maintenance, Issues, Outage }

public sealed record AiHealth(AiLevel Level, string? Title = null) { public static readonly AiHealth Unknown = new(AiLevel.Unknown); }

/// <summary>Whether the big AI services are up, from their own public status pages.</summary>
public sealed class AiStatusStore : WidgetStore
{
    public static readonly AiService[] Everything = Enum.GetValues<AiService>();

    public AiStatusStore(bool sample) : base(sample, "aiStatus")
    {
        Hidden = [.. Load<List<AiService>>("hidden", [])];
        if (!sample) return;
        Health = Everything.ToDictionary(s => s, s => s == AiService.OpenAI ? new AiHealth(AiLevel.Issues, "Slow replies on several APIs") : new AiHealth(AiLevel.Fine));
        CheckedAt = DateTime.UtcNow;
    }

    /// <summary>Replaced, never changed in place: a refresh reads it from its own thread.</summary>
    public HashSet<AiService> Hidden { get; private set; }
    public Dictionary<AiService, AiHealth> Health { get; private set; } = [];
    /// <summary>When at least one page last answered.</summary>
    public DateTime? CheckedAt { get; private set; }

    /// <summary>Makes the simple look's drawing. The app sets it, since drawing needs Windows.</summary>
    public Func<IReadOnlyList<AiLevel>, bool, object>? Draw { get; init; }

    public List<AiService> Services => [.. Everything.Where(s => !Hidden.Contains(s))];
    public AiLevel LevelOf(AiService s) => Health.GetValueOrDefault(s)?.Level ?? AiLevel.Unknown;

    public override TimeSpan Interval => TimeSpan.FromMinutes(3);

    public static string Title(AiService s) => s.ToString();

    public static string Page(AiService s) => s switch
    {
        AiService.Claude => "https://status.claude.com", AiService.OpenAI => "https://status.openai.com", AiService.Cursor => "https://status.cursor.com",
        AiService.Grok => "https://status.x.ai", _ => "https://www.githubstatus.com",
    };

    // Cursor's page now forwards to one kept by xAI, which still lists Cursor on its own.
    private static string Feed(AiService s) => Page(s) + (s == AiService.Grok ? "/feed.xml" : "/api/v2/summary.json");

    public static string Word(AiLevel l) => l switch { AiLevel.Unknown => "no reply", AiLevel.Maintenance => "upkeep", AiLevel.Issues => "issues", AiLevel.Outage => "outage", _ => "" };
    public static bool Bad(AiLevel l) => l >= AiLevel.Issues;

    /// <summary>At least one service always stays on.</summary>
    public void SetShown(AiService service, bool on)
    {
        if (!on && Services.Count <= 1) return;
        Publish(() => Hidden = [.. Hidden.Where(h => h != service), .. on ? (AiService[])[] : [service]]);
        Save("hidden", Hidden.Order().ToList());
        RefreshNow();
    }

    public override async Task Refresh()
    {
        var found = await Task.WhenAll(Services.Select(async s => (Service: s, Health: await Check(s))));
        Publish(() => Show(found.ToDictionary(f => f.Service, f => f.Health), DateTime.UtcNow));
    }

    internal void Show(Dictionary<AiService, AiHealth> found, DateTime now)
    {
        Health = found;
        if (found.Values.Any(h => h.Level != AiLevel.Unknown)) CheckedAt = now;
    }

    private static async Task<AiHealth> Check(AiService service)
    {
        try
        {
            if (await Net.Send(Feed(service), limit: 8 << 20) is not { Ok: true } reply) return AiHealth.Unknown;
            if (service == AiService.Grok) return ReadFeed(reply.Data);
            var health = Summary(reply.Json);
            // OpenAI's summary gives the state but not what happened.
            if (service == AiService.OpenAI && Bad(health.Level) && await Net.Send("https://status.openai.com/api/v2/incidents.json", limit: 8 << 20) is { Ok: true } more
                && OpenIncident(more.Json.Get("incidents")) is { } incident) health = health with { Title = incident.Title };
            return health;
        }
        catch (InvalidOperationException) { return AiHealth.Unknown; }
    }

    // ---- Reading the pages

    private static readonly HashSet<string> Over = ["resolved", "postmortem", "completed", "scheduled"];

    /// <summary>The newest of the most serious incidents that aren't over.</summary>
    internal static AiHealth? OpenIncident(JsonElement incidents) =>
        incidents.Items.Where(i => !Over.Contains((i.Get("status").Str ?? "").ToLowerInvariant()) && i.Get("name").Str != null)
            .Select(i => (Level: (AiLevel)Math.Max((int)(Indicator(i.Get("impact").Str) ?? AiLevel.Issues), (int)AiLevel.Issues), At: i.Get("created_at").Date ?? DateTime.MinValue, Name: i.Get("name").Str!))
            .OrderByDescending(i => i.Level).ThenByDescending(i => i.At).Select(i => new AiHealth(i.Level, i.Name)).FirstOrDefault();

    private static AiLevel? Indicator(string? s) => s switch
    {
        "none" => AiLevel.Fine, "maintenance" => AiLevel.Maintenance, "minor" => AiLevel.Issues, "major" or "critical" => AiLevel.Outage, _ => null,
    };

    /// <summary>The common status page format. Anything that doesn't look like it counts as "couldn't check".</summary>
    internal static AiHealth Summary(JsonElement json)
    {
        if (Indicator(json.Get("status", "indicator").Str) is not { } worst) return AiHealth.Unknown;
        string? title = null;
        var troubled = json.Get("components").Items
            .Where(c => c.Get("status").Str is "degraded_performance" or "partial_outage" or "major_outage" && c.Get("group").Bool != true).ToList();
        if (troubled.Count > 0 && troubled[0].Get("name").Str is { } first)
        {
            if (worst < AiLevel.Issues) worst = AiLevel.Issues;
            title = troubled.Count == 1 ? $"Trouble with {first}" : $"Trouble with {first} and {troubled.Count - 1} more";
        }
        if (OpenIncident(json.Get("incidents")) is { } incident)
        {
            if (worst < incident.Level) worst = incident.Level;
            title = incident.Title;
        }
        return worst == AiLevel.Fine ? new AiHealth(worst) : new AiHealth(worst, title ?? json.Get("status", "description").Str);
    }

    /// <summary>These belong to Cursor's own page.</summary>
    private static readonly string[] Elsewhere = ["grok build", "grok bot", "ide", "origin", "third-party model providers"];

    /// <summary>xAI only publishes a feed of incidents, past and present.</summary>
    internal static AiHealth ReadFeed(byte[] data)
    {
        XDocument doc;
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(data), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            doc = XDocument.Load(reader);
        }
        catch (XmlException) { return AiHealth.Unknown; }
        if (!doc.Descendants("channel").Any()) return AiHealth.Unknown;
        var found = new AiHealth(AiLevel.Fine);
        foreach (var item in doc.Descendants("item"))
        {
            var categories = item.Elements("category").Select(c => c.Value.Trim().ToLowerInvariant()).ToHashSet();
            if (categories.Overlaps(Over) || (item.Element("description")?.Value ?? "").Contains("STATUS: RESOLVED", StringComparison.OrdinalIgnoreCase)) continue;
            var title = (item.Element("title")?.Value ?? "").Trim();
            if (title.StartsWith('[') && title.IndexOf(']') is > 0 and var end)
            {
                var part = title[1..end].ToLowerInvariant();
                if (Elsewhere.Any(e => part == e || part.StartsWith(e + ":", StringComparison.Ordinal) || part.StartsWith(e + " ", StringComparison.Ordinal))) continue;
                title = title[(end + 1)..].Trim();
            }
            var level = categories.Contains("outage") ? AiLevel.Outage : categories.Contains("maintenance") ? AiLevel.Maintenance : categories.Contains("info") ? AiLevel.Fine : AiLevel.Issues;
            if (level > found.Level) found = new AiHealth(level, title.Length > 0 ? title : null);
        }
        return found;
    }

    // ---- What to say

    /// <summary>The service that needs mentioning first.</summary>
    public (AiService Service, AiHealth Health)? Worst =>
        Services.Where(s => Bad(LevelOf(s))).OrderByDescending(LevelOf).Select(s => ((AiService, AiHealth)?)(s, Health[s])).FirstOrDefault();

    /// <summary>A service that's down on purpose.</summary>
    private AiService? Resting => Services.Where(s => LevelOf(s) == AiLevel.Maintenance).Select(s => (AiService?)s).FirstOrDefault();

    private int UnknownCount => Services.Count(s => LevelOf(s) == AiLevel.Unknown);

    /// <summary>One or two lines under the list.</summary>
    public string Line(DateTime now)
    {
        if (Health.Count == 0) return "Checking";
        if (Worst is { } worst) return worst.Health.Title ?? $"{Title(worst.Service)} reports trouble";
        if (UnknownCount == Services.Count) return CheckedAt is { } at ? $"Couldn't check. Last reply {ModelsWords.Ago(at, now)}." : "Couldn't check. No reply yet.";
        if (UnknownCount > 0) return Resting == null ? "The others are working" : $"{UnknownCount} didn't reply";
        return Resting is { } s ? $"{Title(s)} has planned upkeep" : "All working";
    }

    public override Glance Glance(DateTime now)
    {
        var levels = Services.Select(LevelOf).ToList();
        var bad = levels.Count(Bad);
        Glance Say(string caption, bool alert = false) => new("", caption, Art: Draw is { } draw ? new Art.Drawing(() => draw(levels, Health.Count == 0)) : new Art.Icon("health"), Alert: alert);
        if (Health.Count == 0) return Say("checking");
        if (Worst is { } worst) return Say(bad > 1 ? $"{bad} have trouble" : $"{Title(worst.Service)} {Word(worst.Health.Level)}", true);
        if (UnknownCount == levels.Count) return Say("couldn't check");
        if (UnknownCount > 0) return Say($"{UnknownCount} didn't reply");
        return Say(Resting is { } s ? $"{Title(s)} upkeep" : "all working");
    }
}
