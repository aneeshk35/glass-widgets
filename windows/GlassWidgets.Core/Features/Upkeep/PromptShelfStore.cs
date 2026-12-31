using System.Text;

namespace GlassWidgets.Features.Upkeep;

/// <summary>
/// Prompts the person saved here, plus the commands and skills their agents already have. Of those, only names and
/// descriptions are read.
/// </summary>
public sealed class PromptShelfStore : WidgetStore
{
    public sealed record Saved(string Id, string Name, string Text);
    public enum Kind { Own, Command, Skill, CodexSkill }

    /// <param name="Text">What a click copies.</param>
    public sealed record Entry(string Id, Kind Kind, string Name, string Detail, string Text)
    {
        public string Icon => Kind switch { Kind.Own => "message", Kind.Command => "terminal", _ => "star" };
        public string Source => Kind switch { Kind.Own => "Yours", Kind.Command => "Command", Kind.Skill => "Skill", _ => "Codex" };
    }

    public PromptShelfStore(bool sample) : base(sample, "promptShelf")
    {
        Own = Load<List<Saved>>("own", []);
        Pinned = Load<List<string>>("pinned", []);
        ShowFound = Load("showFound", true);
        if (!sample) return;
        Looked = true;
        Own = [new("1", "Explain like I'm new", "Explain this file to someone new to the project."), new("2", "Careful review", "Review the change for bugs only. No style notes.")];
        Found = [new("c:deploy", Kind.Command, "/deploy", "Build, test and ship to staging", "/deploy "), new("s:release-notes", Kind.Skill, "/release-notes", "Write notes from merged work", "/release-notes ")];
        Pinned = ["own:2"];
    }

    public List<Saved> Own { get; private set; } = [];
    public List<Entry> Found { get; private set; } = [];
    public List<string> Pinned { get; private set; } = [];
    public bool ShowFound { get; private set; }
    public bool Looked { get; private set; }
    public string Query { get; set; } = "";

    public override TimeSpan Interval => TimeSpan.FromSeconds(60);

    public override Task Refresh()
    {
        var list = Scan();
        if (!Looked || !list.SequenceEqual(Found)) Publish(() => (Found, Looked) = (list, true));
        return Task.CompletedTask;
    }

    public override Glance Glance(DateTime now) => Entries.Count > 0 ? new($"{Entries.Count}", "ready to copy") : new("", "save a prompt", Art: new Art.Icon("library"));

    /// <summary>Pinned first in the order they were pinned, then the person's own, then what was found.</summary>
    public List<Entry> Entries
    {
        get
        {
            List<Entry> all = [.. Own.Select(o => new Entry("own:" + o.Id, Kind.Own, o.Name.Length > 0 ? o.Name : Line(o.Text), o.Name.Length > 0 ? Line(o.Text) : "", o.Text)), .. ShowFound ? Found : []];
            return [.. Pinned.Select(id => all.Find(e => e.Id == id)).OfType<Entry>(), .. all.Where(e => !Pinned.Contains(e.Id))];
        }
    }

    public List<Entry> Shown => Matches(Entries, Query);
    public static List<Entry> Matches(IEnumerable<Entry> entries, string query) => [.. entries.Where(e => Words.Matches($"{e.Name} {e.Detail} {e.Source} {(e.Kind == Kind.Own ? e.Text : "")}", query))];
    private static string Line(string text) => Words.FirstLine(text, 80) ?? Words.Start(text, 80);

    // ---- Editing. UI thread.

    public bool IsPinned(Entry e) => Pinned.Contains(e.Id);

    public void TogglePin(Entry e)
    {
        if (IsSample) return;
        Publish(() => { Pinned = IsPinned(e) ? [.. Pinned.Where(p => p != e.Id)] : [.. Pinned, e.Id]; Save("pinned", Pinned); });
    }

    /// <summary>Adds a prompt, or changes the one with this id. Blank ones aren't kept.</summary>
    public void Put(string? id, string name, string text)
    {
        (name, text) = (name.Trim(), text.Trim());
        if (IsSample || text.Length == 0) return;
        Publish(() =>
        {
            Own = Own.Any(o => o.Id == id) ? [.. Own.Select(o => o.Id == id ? new Saved(o.Id, name, text) : o)] : [.. Own, new Saved(Guid.NewGuid().ToString("N"), name, text)];
            Save("own", Own);
        });
    }

    public void Delete(Saved item)
    {
        if (IsSample) return;
        Publish(() =>
        {
            Own = [.. Own.Where(o => o.Id != item.Id)];
            Pinned = [.. Pinned.Where(p => p != "own:" + item.Id)];
            Save("own", Own);
            Save("pinned", Pinned);
        });
    }

    public void SetShowFound(bool on) => Publish(() => { ShowFound = on; Save("showFound", on); });

    // ---- Commands and skills

    private static List<Entry> Scan()
    {
        List<Entry> found = [.. Commands(Path.Combine(Folders.Claude, "commands")), .. Skills(Path.Combine(Folders.Claude, "skills"), Kind.Skill)];
        // Codex reads personal skills from .agents too.
        foreach (var dir in new[] { Folders.Codex, Path.Combine(Folders.Home, ".agents") })
            found.AddRange(Skills(Path.Combine(dir, "skills"), Kind.CodexSkill).Where(s => !found.Any(f => f.Id == s.Id)));
        return found;
    }

    private static List<string> Listing(Func<IEnumerable<string>> what)
    {
        try { return [.. what().Take(200)]; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>`commands\deploy.md` is /deploy, `commands\web\check.md` is /web:check.</summary>
    public static List<Entry> Commands(string root)
    {
        // The depth is limited because a linked folder can lead back to itself.
        var files = Listing(() => Directory.EnumerateFiles(root, "*.md", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4 }));
        return [.. files.Select(f =>
        {
            var name = "/" + Path.GetRelativePath(root, f)[..^3].Replace('\\', ':').Replace('/', ':');
            return new Entry("c:" + name, Kind.Command, name, Describe(f).Description, name + " ");
        }).OrderBy(e => e.Name, StringComparer.Ordinal)];
    }

    public static List<Entry> Skills(string root, Kind kind)
    {
        List<Entry> found = [];
        foreach (var dir in Listing(() => Directory.EnumerateDirectories(root)).Order(StringComparer.Ordinal))
        {
            var file = Path.Combine(dir, "SKILL.md");
            if (!File.Exists(file) || Describe(file) is not { Hidden: false } d) continue;
            var word = d.Name ?? Path.GetFileName(dir);
            // Claude Code runs a skill with a slash, Codex mentions it with a dollar sign.
            var name = (kind == Kind.CodexSkill ? "$" : "/") + word;
            found.Add(new((kind == Kind.CodexSkill ? "x:" : "s:") + word, kind, name, d.Description, name + " "));
        }
        return found;
    }

    public sealed record Described(string? Name = null, string Description = "", bool Hidden = false);

    private static Described Describe(string file)
    {
        using var f = Folders.Open(file);
        if (f == null) return new();
        try
        {
            var data = new byte[8 << 10];
            var n = f.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
            return Front(Encoding.UTF8.GetString(Cli.WithoutMark(data.AsSpan(0, n))));
        }
        catch (IOException) { return new(); }
    }

    /// <summary>The few lines between two "---" at the top of a skill or command file.</summary>
    public static Described Front(string text)
    {
        var d = new Described();
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (lines[0] != "---") return d;
        for (var i = 1; i < lines.Count && lines[i] != "---"; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon < 0 || lines[i][0] is ' ' or '#') continue;
            var value = lines[i][(colon + 1)..].Trim();
            var key = lines[i][..colon];
            if (value is ">" or ">-" or "|" or "|-" or ">+" or "|+" or "")
            {
                List<string> more = [];
                while (i + 1 < lines.Count && lines[i + 1].StartsWith(' ')) more.Add(lines[++i].Trim());
                value = string.Join(" ", more);
            }
            else if (value.Length > 1 && value[0] is '"' or '\'' && value[^1] == value[0]) value = value[1..^1];
            d = key switch
            {
                "name" => d with { Name = value.Length > 0 ? value : null },
                "description" => d with { Description = Words.Start(value, 160) },
                "user-invocable" => d with { Hidden = value.ToLowerInvariant() is "false" or "no" or "off" or "0" },
                _ => d,
            };
        }
        return d;
    }
}
