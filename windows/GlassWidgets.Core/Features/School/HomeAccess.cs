using System.Globalization;
using System.Text.RegularExpressions;

namespace GlassWidgets.Features.School;

/// <summary>Reads Home Access Center (eSchoolPLUS), the grade site many US districts run on their own address. The Classwork
/// page is plain HTML made by the server: one div.AssignmentClass per class.</summary>
public static partial class HomeAccess
{
    public sealed record Course(string Name, string? Average, IReadOnlyList<SchoolItem> Items);

    public enum PageKind
    {
        /// <summary>`Complete` is false when some of it couldn't be read, so what's missing isn't "nothing due".</summary>
        Classes,
        /// <summary>The right page without a class on it: summer, before the first report card, or a message instead.</summary>
        Empty,
        /// <summary>The sign-in page came back.</summary>
        SignedOut,
        /// <summary>Home Access asks which marking period to show, and only a person can answer.</summary>
        Choose,
        /// <summary>Not a page this app knows.</summary>
        Unknown,
    }

    public sealed record Page(PageKind Kind, IReadOnlyList<Course> Courses, bool Complete = false)
    {
        public Page(PageKind kind) : this(kind, []) { }
    }

    // ---- The address

    private static readonly HashSet<string> Pages = ["account", "content", "classes", "home", "student", "grades", "attendance", "registration", "error", "default.aspx"];

    /// <summary>The site's root from any address on it, such as "https://hac.example.org/HomeAccess". Always https. Null when it
    /// isn't a web address.</summary>
    public static string? Base(string typed)
    {
        var text = typed.Trim();
        if (text.Length == 0 || text.Any(char.IsWhiteSpace)) return null;
        if (!text.Contains("://")) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http") || u.UserInfo.Length > 0 || !IsHost(u.Host)) return null;
        // An http address is asked for over https; its own port wouldn't answer there.
        var port = u.Scheme == "https" && !u.IsDefaultPort ? ":" + u.Port.ToString(CultureInfo.InvariantCulture) : "";
        var parts = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        List<string> root;
        if (parts.FindIndex(p => p.Equals("homeaccess", StringComparison.OrdinalIgnoreCase)) is >= 0 and var i) root = parts[..(i + 1)];
        else if (parts.FindIndex(p => Pages.Contains(p.ToLowerInvariant())) is >= 0 and var page) root = parts[..page];
        else root = parts.Count == 0 ? ["HomeAccess"] : [.. parts.Where(p => !p.Contains('.'))];
        if (!root.All(p => p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '~' or '.'))) return null;
        return $"https://{u.Host.ToLowerInvariant()}{port}{string.Concat(root.Select(p => "/" + p))}";
    }

    private static bool IsHost(string host)
    {
        var labels = host.Split('.');
        return labels.Length >= 2 && host.Length <= 253 && !labels[^1].All(char.IsAsciiDigit) && labels.All(l => l.Length is >= 1 and <= 63 && l.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    }

    public static Uri Assignments(string root) => new(root + "/Content/Student/Assignments.aspx");
    /// <summary>The page people see. Signed out, it leads to the sign-in page and back.</summary>
    public static Uri Classwork(string root) => new(root + "/Classes/Classwork");
    public static Uri Registration(string root) => new(root + "/Content/Student/Registration.aspx");

    private static readonly string[] SignInPaths = ["/logon", "/login", "/signin", "/sign-in", "/saml", "/adfs", "/sso", "sessiontimeout", "/logoff", "/logout"];

    /// <summary>Whether an address is one of the site's own, or a school sign-in service's, sign-in pages.</summary>
    public static bool IsSignIn(string path) => SignInPaths.Any(p => path.Contains(p, StringComparison.OrdinalIgnoreCase));

    // ---- The page

    public static Page Parse(byte[] data)
    {
        var root = SchoolHtml.Parse(data);
        var blocks = root.All(n => n.Tag == "div" && n.Has("AssignmentClass")).ToList();
        if (blocks.Count == 0)
        {
            if (root.First(n => (n.Tag == "input" && (n["name"] ?? "").StartsWith("logondetails", StringComparison.OrdinalIgnoreCase))
                || (n.Tag == "input" && "password".Equals(n["type"], StringComparison.OrdinalIgnoreCase))
                || (n.Tag == "form" && IsSignIn(n["action"] ?? ""))) != null) return new(PageKind.SignedOut);
            var selects = root.All(n => n.Tag == "select").Select(n => (n["name"] ?? n.Id).ToLowerInvariant()).ToList();
            if (selects.Any(s => s.Contains("ddlmarkingperiods"))) return new(PageKind.Choose);
            // With a table or a class heading there is something to read, only not in a way known here.
            var other = root.First(n => n.Id.Contains("CourseAssignments") || n.Has("sg-asp-table-data-row") || n.Has("sg-header-heading"));
            return new(other == null && selects.Any(s => s.Contains("ddlreportcardruns")) ? PageKind.Empty : PageKind.Unknown);
        }
        var courses = new List<Course>();
        int tables = 0, understood = 0;
        var complete = true;
        foreach (var block in blocks)
        {
            var heading = block.First(n => n.Tag == "a" && n.Has("sg-header-heading")) ?? block.First(n => n.Has("sg-header-heading") && !n.Has("sg-right"));
            var name = heading == null ? "" : CourseName(heading.VisibleText);
            if (name.Length == 0) { complete = false; continue; }
            if (block.First(n => n.Has("sg-header"))?.VisibleText.Contains("dropped as of", StringComparison.OrdinalIgnoreCase) == true) continue;
            var average = block.First(n => n.Id.Contains("lblHdrAverage")) ?? block.First(n => n.Tag == "span" && n.Has("sg-header-heading") && n != heading);
            var items = new List<SchoolItem>();
            foreach (var table in block.All(n => n.Tag == "table"))
            {
                if (ColumnsOf(table) is not { } columns)
                {
                    if (table.Id.Contains("CourseAssignments") && Rows(table).Skip(1).Any()) tables++;
                    continue;
                }
                tables++;
                understood++;
                complete &= Read(table, columns, name, items);
            }
            // Two sections can share a name; keep both so their averages do too.
            var copies = courses.Count(c => c.Name == name || c.Name.StartsWith(name + " (", StringComparison.Ordinal));
            courses.Add(new Course(copies == 0 ? name : $"{name} ({copies + 1})", average == null ? null : Average(average.VisibleText), items));
        }
        if (courses.Count == 0 || (tables > 0 && understood == 0)) return new(PageKind.Unknown);
        return new(PageKind.Classes, courses, complete && tables == understood);
    }

    [GeneratedRegex(@"^\S+\s+-\s+\S+\s+(?=\S)")] private static partial Regex CourseCode { get; }
    [GeneratedRegex(@"^[0-9]*\.?[0-9]+$")] private static partial Regex PlainNumber { get; }
    [GeneratedRegex("^[A-F][+-]?$")] private static partial Regex Letter { get; }

    /// <summary>"0520 - 3    AP Biology" as "AP Biology".</summary>
    public static string CourseName(string text) => CourseCode.Match(text) is { Success: true } m ? text[m.Length..] : text;

    /// <summary>Which student the page around the classwork is for. Only a fingerprint of their number is kept.</summary>
    public static string? StudentMark(byte[] data) =>
        SchoolHtml.Parse(data).First(n => n.Has("sg-banner") && !string.IsNullOrEmpty(n["data-student-id"]))?["data-student-id"] is { } id ? SchoolText.Fingerprint(id) : null;

    /// <summary>The name on the registration page, the only thing taken from it.</summary>
    public static string StudentName(byte[] data)
    {
        var name = SchoolHtml.Parse(data).First(n => n.Id == "plnMain_lblRegStudentName")?.VisibleText ?? "";
        return name.Length > 80 ? name[..80] : name;
    }

    /// <summary>"Average 93.50" as "93.5", "Classwork Average 87.00%" as "87", "Average" as null. The school's own digits, never
    /// rounded: 89.95 isn't an A yet.</summary>
    public static string? Average(string text)
    {
        if (text.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() is not { } last || last.Equals("average", StringComparison.OrdinalIgnoreCase) || last.EndsWith(':')) return null;
        if (last.EndsWith('%')) last = last[..^1];
        if (PlainNumber.IsMatch(last)) return last.Contains('.') ? last.TrimEnd('0').TrimEnd('.') is { Length: > 0 } n ? n : "0" : last;
        return last.Length <= 3 && last.Any(char.IsLetter) ? last : null;
    }

    /// <summary>One decimal, rounded down.</summary>
    public static string Number(double n) => (Math.Floor(n * 10 + 0.000_001) / 10).ToString("0.#", CultureInfo.InvariantCulture);

    private readonly record struct Columns(int Due, int Title, int Score);

    /// <summary>The table's own rows, not those of tables inside it.</summary>
    private static IEnumerable<SchoolHtml.Node> Rows(SchoolHtml.Node table) => table.All(n => n.Tag == "tr", "tr", "table");
    private static List<SchoolHtml.Node> Cells(SchoolHtml.Node row) => [.. row.Inside.Where(n => n.Tag is "td" or "th")];

    /// <summary>Districts turn columns on, off and around, so they're found by their headings.</summary>
    private static Columns? ColumnsOf(SchoolHtml.Node table)
    {
        if ((Rows(table).FirstOrDefault(r => r.Has("sg-asp-table-header-row")) ?? Rows(table).FirstOrDefault()) is not { } header) return null;
        var names = Cells(header).Select(c => string.Concat(c.VisibleText.ToLowerInvariant().Where(l => char.IsLetter(l) || l == ' ')).Trim()).ToList();
        int due = names.FindIndex(n => n is "date due" or "due date" or "due"), title = names.FindIndex(n => n is "assignment" or "assignment name" or "classwork" or "title" or "description"),
            score = names.FindIndex(n => n is "score" or "grade" or "mark" or "points earned");
        return due < 0 || title < 0 || score < 0 ? null : new Columns(due, title, score);
    }

    /// <summary>Adds the table's work to `items`. False when some of it wasn't understood.</summary>
    private static bool Read(SchoolHtml.Node table, Columns columns, string course, List<SchoolItem> items)
    {
        var complete = true;
        foreach (var row in Rows(table))
        {
            if (row.Has("sg-asp-table-header-row")) continue;
            var cells = Cells(row);
            if (cells.Count <= Math.Max(columns.Due, Math.Max(columns.Title, columns.Score))) continue;
            var title = cells[columns.Title].First(n => n.Tag == "a")?.VisibleText ?? "";
            if (title.Length == 0) title = cells[columns.Title].VisibleText;
            // A star after the name marks a dropped score.
            title = title.TrimEnd('*', ' ');
            if (title.Length == 0) continue;
            var state = State(cells[columns.Score].VisibleText);
            var written = cells[columns.Due].VisibleText;
            var due = Day(written);
            // A mark nobody here knows, or a date written some other way, would otherwise drop the work without a word.
            if (state == null || (due == null && state == SchoolState.Open && written.Any(char.IsNumber))) complete = false;
            items.Add(SchoolItem.Of(title, course, due, SchoolSource.HomeAccess, state ?? SchoolState.Open));
        }
        return complete;
    }

    private static readonly char[] MarkEnds = [' ', '(', ')', '*', ',', ';', ':', '/'];
    private static readonly HashSet<string> MissingMarks = ["M", "MI", "MS", "MIS", "MISS", "MSG", "Z", "NTI", "NHI"], IncompleteMarks = ["I", "INC", "INCOMPLETE"],
        NotYet = ["PENDING", "NG", "NYG", "TBD", "TBA", "UNGRADED", "UPCOMING"],
        /* Excused, passed, or handed in: nothing left for the student to do. */
        Finished = ["X", "EX", "EXC", "EXE", "EXM", "EXEMPT", "EXCUSED", "WAIVED", "DROPPED", "P", "PASS", "S", "U", "CR", "NC", "FAIL", "L", "LT", "LATE", "COMPLETE", "COMPLETED", "DONE",
            "TURNED", "SUBMITTED", "COLLECTED"];

    /// <summary>What the Score column says. Districts write marks their own way; "X" is widely "excused", so it never counts as
    /// missing. An empty score only means it isn't graded yet. Null for a mark that isn't known here.</summary>
    public static SchoolState? State(string score)
    {
        var s = score.ToUpperInvariant().Trim(' ', '.', '(', ')', '*');
        if (s is "" or "-" or "--") return SchoolState.Open;
        if (s.Contains("MISSING") || s.Contains("NOT TURNED IN") || s.Contains("NOT HANDED IN")) return SchoolState.Missing;
        // "M (0)" is missing too, whatever number stands beside the mark.
        var marks = s.Split(MarkEnds, StringSplitOptions.RemoveEmptyEntries);
        if (marks.Any(MissingMarks.Contains)) return SchoolState.Missing;
        if (marks.Any(IncompleteMarks.Contains)) return SchoolState.Incomplete;
        // Words like "Not graded" or "Pending" aren't a grade, so the work stays on the list.
        if (s.StartsWith("NOT ", StringComparison.Ordinal) || s.StartsWith("NO ", StringComparison.Ordinal) || NotYet.Contains(s)) return SchoolState.Open;
        if (s.Any(char.IsNumber) || marks.Any(Finished.Contains) || s == "N/A") return SchoolState.Done;
        return Letter.IsMatch(s) ? SchoolState.Done : null;
    }

    /// <summary>"9/8/2026", "09/08/26 11:59 PM" as that day, at midnight here. The site writes ordinary US dates whatever
    /// Windows is set to.</summary>
    public static DateTime? Day(string text)
    {
        var p = (text.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "").Split('/');
        if (p.Length != 3) return null;
        var n = new int[3];
        for (var i = 0; i < 3; i++) if (!int.TryParse(p[i], NumberStyles.None, CultureInfo.InvariantCulture, out n[i])) return null;
        var year = n[2] < 100 ? 2000 + n[2] : n[2];
        if (year is < 2000 or > 2100 || n[0] is < 1 or > 12 || n[1] < 1 || n[1] > DateTime.DaysInMonth(year, n[0])) return null;
        return SchoolDay.Start(new DateOnly(year, n[0], n[1]));
    }
}
