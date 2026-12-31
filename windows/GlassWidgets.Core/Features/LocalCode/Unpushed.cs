namespace GlassWidgets.Features.LocalCode;

/// <param name="Detail">"4 changed · 2 to push"</param>
/// <param name="Since">When the oldest of this work was left there.</param>
public sealed record UnpushedRow(string Path, string Title, string Detail, DateTime? Since);

public sealed class UnpushedStore : WidgetStore
{
    private readonly Func<Presence> _presence;
    public IReadOnlyList<UnpushedRow> Rows { get; private set; } = [];
    public CodeScan? Scan { get; private set; }

    public UnpushedStore(bool sample, Func<Presence> presence) : base(sample, "unpushed")
    {
        _presence = presence;
        if (sample) LoadSample();
        else LocalFolders.Changed += () => { Publish(() => { }); if (Active) RefreshNow(); };
    }

    public override TimeSpan Interval => TimeSpan.FromSeconds(120);

    public override async Task Refresh()
    {
        var saved = LocalFolders.Saved;
        var scan = await LocalGit.Shared.Scan(saved, _presence().Agents);
        var next = From(scan.Repos.Where(r => !saved.Hides(r.Main)));
        Publish(() => { (Rows, Scan) = (next, scan); LocalFolders.Found(scan.Repos); });
    }

    public static List<UnpushedRow> From(IEnumerable<CodeRepo> repos)
    {
        List<UnpushedRow> rows = [];
        foreach (var repo in repos)
            foreach (var tree in repo.Trees.Where(t => t.Checked))
            {
                List<string> parts = [];
                List<DateTime?> dates = [];
                if (tree.Changes > 0) { parts.Add($"{tree.Changes} changed"); dates.Add(tree.ChangedSince); }
                if (!tree.PullMerged && tree.Ahead is > 0 and var ahead) { parts.Add($"{ahead} to push"); dates.Add(tree.AheadSince); }
                if (tree.IsMain && repo.StrayCommits > 0) { parts.Add($"{repo.StrayCommits} on {(repo.StrayBranches == 1 ? "another branch" : $"{repo.StrayBranches} other branches")}"); dates.Add(repo.StraySince); }
                if (!tree.HasCommits) { if (tree.IsMain) parts.Add("no commits yet"); }
                else if (!repo.HasRemote) { if (tree.IsMain) parts.Add("only on this PC"); }
                else if (tree is { IsMain: true, Branch: { } branch, HasUpstream: false, PullMerged: false } && (tree.Ahead ?? 0) == 0 && (!tree.InDefault || branch == repo.DefaultBranch)) parts.Add("no upstream");
                if (parts.Count == 0) continue;
                var title = tree.IsMain ? repo.Name : $"{repo.Name}/{tree.Branch ?? CodePath.Name(tree.Path)}";
                rows.Add(new(tree.Path, title, string.Join(" · ", parts), dates.Min()));
            }
        // Oldest first. Projects with no date (only the upstream is missing) are the least pressing.
        return [.. rows.OrderBy(r => r.Since ?? DateTime.MaxValue).ThenBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase)];
    }

    private void LoadSample()
    {
        static UnpushedRow Row(string name, string detail, double hours) => new(@"C:\Users\me\code\" + name, name, detail, DateTime.UtcNow.AddHours(-hours));
        Rows = [Row("portfolio", "only on this PC", 24 * 12), Row("orders", "2 to push", 75), Row("storefront", "6 changed · 1 to push", 27), Row("notes-cli", "1 changed", 3)];
        Scan = new() { Repos = [new("", @"C:\Users\me\code\orders")] };
    }

    public override Glance Glance(DateTime now)
    {
        if (Scan is not { } scan) return new("", "Looking…", Art: new Art.Icon("cloud"));
        if (LocalGlances.Missing(scan) is { } missing) return missing;
        if (Rows.Count == 0)
            // A tick is only for when everything was looked at.
            return scan.Caveat != null ? new("", "Couldn't check", Art: new Art.Icon("question")) : scan.Unseen > 0 ? new("", $"{scan.Unseen} not checked", Art: new Art.Icon("folder"))
                : new("", "All pushed", Art: new Art.Icon("check"));
        var oldest = Rows[0].Since is { } s ? DateText.Short(s, now) : "now";
        return new($"{Rows.Count}", oldest == "now" ? "to push" : $"to push · oldest {oldest}");
    }
}
