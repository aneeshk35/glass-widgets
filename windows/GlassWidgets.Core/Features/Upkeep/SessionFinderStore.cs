namespace GlassWidgets.Features.Upkeep;

/// <summary>Recent agent chats, ready to go on with.</summary>
public sealed class SessionFinderStore : WidgetStore
{
    public SessionFinderStore(bool sample) : base(sample, "sessionFinder")
    {
        if (!sample) return;
        var now = DateTime.UtcNow;
        PastChat Make(string id, bool codex, string title, string project, double ago) => new(id, codex, title, @"C:\code\" + project, now.AddSeconds(-ago));
        Chats = [Make("a", false, "Checkout redesign", "storefront", 700), Make("b", true, "Speed up the search endpoint", "api-server", 9000), Make("c", false, "Broken links in the docs", "docs-site", 30_000),
            Make("d", false, "Move settings to the new store", "storefront", 90_000), Make("e", true, "Add dark mode", "docs-site", 200_000)];
    }

    /// <summary>Null until the logs were looked at once.</summary>
    public List<PastChat>? Chats { get; private set; }
    public string? Note { get; private set; }
    public string Query { get; set; } = "";

    public override TimeSpan Interval => TimeSpan.FromSeconds(45);

    public override Task Refresh()
    {
        var list = SessionIndex.Shared.Chats();
        Publish(() => Chats = list);
        return Task.CompletedTask;
    }

    public List<PastChat> Shown => Matches(Chats ?? [], Query);
    public static List<PastChat> Matches(IEnumerable<PastChat> chats, string query) => [.. chats.Where(c => Words.Matches($"{c.Title} {c.Project} {(c.Codex ? "codex" : "claude")}", query))];

    /// <summary>"storefront", "docs-site · Codex"</summary>
    public static string Place(PastChat c) => c.Project.Length == 0 ? "Codex" : Words.Cut(c.Project, 16) + (c.Codex ? " · Codex" : "");

    public override Glance Glance(DateTime now)
    {
        if (Chats == null) return new("", "looking", Art: new Art.Icon("search"));
        if (Chats.Count == 0) return new("", "no chats yet", Art: new Art.Icon("message"));
        var today = Chats.Count(c => c.Updated.ToLocalTime().Date == now.ToLocalTime().Date);
        if (today > 0) return new($"{today}", today == 1 ? "agent chat today" : "agent chats today");
        return new("", $"last in {(Chats[0].Project.Length == 0 ? "Codex" : Words.Cut(Chats[0].Project, 13))}", Art: new Art.Icon("search"));
    }

    public void Open(PastChat chat)
    {
        if (IsSample) return;
        Say("Opening");
        Task.Run(() =>
        {
            var why = Cli.Open(chat);
            if (why != null) Say(why);
        });
    }

    private void Say(string text)
    {
        Publish(() => Note = text);
        Task.Delay(3500).ContinueWith(_ => Publish(() => { if (Note == text) Note = null; }), TaskScheduler.Default);
    }
}
