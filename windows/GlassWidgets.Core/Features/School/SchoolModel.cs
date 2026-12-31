using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace GlassWidgets.Features.School;

[JsonConverter(typeof(JsonStringEnumConverter<SchoolSource>))]
public enum SchoolSource { HomeAccess, Classroom }

[JsonConverter(typeof(JsonStringEnumConverter<SchoolState>))]
public enum SchoolState
{
    /// <summary>Not graded and not marked missing. Past its due date that only means "not graded yet".</summary>
    Open,
    Missing, Incomplete,
    /// <summary>Graded, turned in or excused. Kept so the other source's copy can be dropped.</summary>
    Done,
}

/// <summary>One piece of schoolwork, from either source.</summary>
public sealed record SchoolItem
{
    public string Title { get; init; } = "";
    public string Course { get; init; } = "";
    /// <summary>UTC. Work without a time is due on a day, kept as that day's midnight on this PC.</summary>
    public DateTime? Due { get; init; }
    /// <summary>Whether Due is a moment or just a day.</summary>
    public bool HasTime { get; init; }
    public SchoolState State { get; init; }
    public SchoolSource Source { get; init; }
    /// <summary>The assignment's page on Classroom, or its class's. Home Access items open the Classwork page.</summary>
    public string? Link { get; init; }
    /// <summary>Fingerprints of this item and the copies merged into it.</summary>
    public IReadOnlyList<string> Keys { get; init; } = [];

    /// <summary>What ticking it off remembers. Work that was ticked off and is then marked missing comes back.</summary>
    [JsonIgnore] public IEnumerable<string> Ticks => NeedsYou ? Keys.Select(k => k + "!") : Keys;
    [JsonIgnore] public bool NeedsYou => State is SchoolState.Missing or SchoolState.Incomplete;

    public static SchoolItem Of(string title, string course, DateTime? due, SchoolSource source, SchoolState state = SchoolState.Open, bool hasTime = false, string? link = null)
    {
        var day = due is { } d ? SchoolDay.Of(d).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "-";
        return new SchoolItem
        {
            Title = title, Course = course, Due = due, HasTime = hasTime, State = state, Source = source, Link = link,
            Keys = [SchoolText.Fingerprint($"{(source == SchoolSource.HomeAccess ? "h" : "c")}|{course}|{title}|{day}")],
        };
    }
}

/// <summary>Average is as the school shows it ("93.5", "B+"), or null before there is one.</summary>
public sealed record SchoolGrade(string Course, string? Average)
{
    [JsonIgnore] public double? Number => double.TryParse(Average, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : null;
}

/// <summary>Whose work Home Access shows. Mark is a fingerprint of the student's number there.</summary>
public sealed record SchoolStudent(string Mark, string Name);

/// <summary>What was last read, kept in one small encrypted file. Never changed once made.</summary>
public sealed record SchoolSnapshot
{
    public IReadOnlyList<SchoolGrade> Grades { get; init; } = [];
    public IReadOnlyList<SchoolItem> HomeItems { get; init; } = [];
    public DateTime? HomeReadAt { get; init; }
    public SchoolStudent? Student { get; init; }
    public IReadOnlyList<SchoolItem> ClassroomItems { get; init; } = [];
    public DateTime? ClassroomReadAt { get; init; }
    /// <summary>The Google account it was read from, its number in the sign-in window, and all the accounts there.</summary>
    public string? ClassroomEmail { get; init; }
    public int? ClassroomAccount { get; init; }
    public IReadOnlyList<string> ClassroomAccounts { get; init; } = [];
    /// <summary>Fingerprint to when it was ticked off.</summary>
    public IReadOnlyDictionary<string, DateTime> Hidden { get; init; } = new Dictionary<string, DateTime>();

    public SchoolSnapshot WithoutHome() => this with { HomeItems = [], Grades = [], HomeReadAt = null, Student = null };
    public SchoolSnapshot WithoutClassroom() => this with { ClassroomItems = [], ClassroomReadAt = null, ClassroomEmail = null, ClassroomAccount = null, ClassroomAccounts = [] };
}

/// <summary>Days on this PC's clock. Moments are kept in UTC, but "due Friday" means Friday here.</summary>
public static class SchoolDay
{
    public static DateTime Local(DateTime utc, TimeZoneInfo? zone = null) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone ?? TimeZoneInfo.Local);
    public static DateOnly Of(DateTime utc, TimeZoneInfo? zone = null) => DateOnly.FromDateTime(Local(utc, zone));

    /// <summary>How long ago something was. A time well ahead of now was written while the PC's clock was wrong, so it's as good
    /// as never: taken for "just now", it would hold up the next check, and make an old answer look new, until the clock got there.</summary>
    public static TimeSpan Passed(DateTime then, DateTime now) => now - then is var t && t < TimeSpan.FromMinutes(-5) ? TimeSpan.MaxValue : t;

    /// <summary>When a day starts here. In a few places the clocks go forward at midnight, and then it starts at one.</summary>
    public static DateTime Start(DateOnly day, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var t = day.ToDateTime(TimeOnly.MinValue);
        while (zone.IsInvalidTime(t)) t = t.AddMinutes(15);
        return zone.IsAmbiguousTime(t) ? DateTime.SpecifyKind(t - zone.GetAmbiguousTimeOffsets(t).Max(), DateTimeKind.Utc) : TimeZoneInfo.ConvertTimeToUtc(t, zone);
    }
}

public static class SchoolText
{
    /// <summary>Short and one way, so settings never hold a class or assignment name.</summary>
    public static string Fingerprint(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)).AsSpan(0, 8));

    /// <summary>"today", "today 3 PM", "tomorrow", "Fri", "Jan 12".</summary>
    public static string Due(SchoolItem item, DateTime now, TimeZoneInfo? zone = null, CultureInfo? culture = null)
    {
        if (item.State == SchoolState.Missing) return "missing";
        if (item.State == SchoolState.Incomplete) return "incomplete";
        if (item.Due is not { } due) return "no date";
        culture ??= CultureInfo.CurrentCulture;
        var at = SchoolDay.Local(due, zone);
        switch (DateOnly.FromDateTime(at).DayNumber - SchoolDay.Of(now, zone).DayNumber)
        {
            // Classroom fills in 11:59 PM when the teacher sets no time.
            case 0: return !item.HasTime || at is { Hour: 23, Minute: 59 } or { Hour: 0, Minute: 0 } ? "today" : "today " + Clock(at, culture);
            case 1: return "tomorrow";
            case >= 2 and <= 6: return at.ToString("ddd", culture);
            default: return at.ToString(culture.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM"), culture);
        }
    }

    /// <summary>"3 PM", "3:30 PM" or "15:30", the way the person's Windows shows the time.</summary>
    private static string Clock(DateTime at, CultureInfo culture) => at.Minute == 0 && culture.DateTimeFormat.ShortTimePattern.Contains('h') ? at.ToString("h tt", culture).Trim() : at.ToString("t", culture);

    public static string Full(SchoolItem item, TimeZoneInfo? zone = null, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var parts = new List<string> { item.Title, item.Course };
        if (item.Due is { } due)
        {
            var at = SchoolDay.Local(due, zone);
            parts.Add($"Due {at.ToString("dddd", culture)}, {at.ToString(culture.DateTimeFormat.MonthDayPattern, culture)}" + (item.HasTime ? ", " + Clock(at, culture) : ""));
        }
        return string.Join("\n", parts.Where(p => p.Length > 0));
    }
}

/// <summary>Turns what the sources said into the short list the widget shows.</summary>
public static class SchoolPlan
{
    private static readonly HashSet<string> Generic = ["homework", "hw", "quiz", "test", "worksheet", "notes", "reading", "chapter", "ch", "unit", "lesson", "classwork", "cw", "lab", "essay",
        "review", "daily", "assignment", "warm", "up", "bell", "ringer", "exam", "project", "the", "a", "an", "of", "and", "for", "to", "on", "in", "day", "week", "part"];
    /// <summary>"Unit 5 test" and "Unit 5 test review" are two things.</summary>
    private static readonly HashSet<string> Kinds = ["test", "quiz", "exam", "midterm", "final", "review", "notes", "project", "essay", "lab", "report", "homework", "hw", "classwork", "cw",
        "worksheet", "reading", "outline", "draft", "rough", "packet", "study", "guide", "practice", "corrections", "retake", "makeup", "presentation", "poster", "reflection", "questions", "part"];
    private static readonly HashSet<string> CourseNoise = ["ap", "honors", "hon", "pre", "adv", "advanced", "period", "per", "p", "block", "sem", "s1", "s2", "a", "b", "i", "ii", "iii", "iv",
        "the", "of", "and", "class", "room", "fall", "spring"];
    private static readonly string[] Articles = ["the", "a", "an"];

    /// <summary>Lower case, without accents: "Vocabulario Nº 3" as "vocabulario", "nº", "3".</summary>
    public static List<string> Words(string s)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        // Half an emoji, or a code that stands for no character, would make Normalize throw.
        var proper = string.Concat(s.ToLowerInvariant().Replace('\uFFFE', ' ').EnumerateRunes());
        foreach (var c in proper.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetter(c) || char.IsNumber(c)) word.Append(c);
            else if (word.Length > 0) { words.Add(word.ToString()); word.Clear(); }
        }
        if (word.Length > 0) words.Add(word.ToString());
        return words;
    }

    private static bool IsNumber(string s) => s.All(char.IsAsciiDigit);

    /// <summary>"AP Biology" and "Bio P3 (Smith)" can be the same class; "Physics" and "Algebra II" can't.</summary>
    public static bool SameCourse(string a, string b) => SameCourse(CourseWords(a), CourseWords(b));

    private static List<string> CourseWords(string s) => [.. Words(s).Where(w => w.Length > 1 && !CourseNoise.Contains(w) && !IsNumber(w))];

    private static bool SameCourse(List<string> x, List<string> y) =>
        x.Any(p => y.Any(q => p == q || (Math.Min(p.Length, q.Length) >= 3 && (p.StartsWith(q, StringComparison.Ordinal) || q.StartsWith(p, StringComparison.Ordinal)))));

    /// <summary>An item with its words, which are only looked for once however many others it's held against. Everything is
    /// matched again for every redraw.</summary>
    private sealed class Candidate(SchoolItem item)
    {
        private HashSet<string>? _title;
        private List<string>? _course;
        public SchoolItem Item => item;
        public HashSet<string> Title => _title ??= [.. Words(item.Title).Except(Articles)];
        public List<string> Course => _course ??= CourseWords(item.Course);
    }

    /// <summary>Whether two items are the same assignment seen in two places: 0 for the same title on the same day, 1 for the
    /// same title a day apart, 2 for nearly the same title on the same day, null for no.</summary>
    public static int? Match(SchoolItem a, SchoolItem b, TimeZoneInfo? zone = null) => Match(new Candidate(a), new Candidate(b), zone);

    private static int? Match(Candidate first, Candidate second, TimeZoneInfo? zone = null)
    {
        SchoolItem a = first.Item, b = second.Item;
        var sameDay = false;
        if (a.Due is { } from && b.Due is { } to)
        {
            // Most pairs end here, before the slow calendar work. Neighbouring days are never 50 hours apart.
            if (Math.Abs((from - to).TotalSeconds) >= 180_000) return null;
            var days = Math.Abs(SchoolDay.Of(from, zone).DayNumber - SchoolDay.Of(to, zone).DayNumber);
            if (days > 1) return null;
            sameDay = days == 0;
        }
        HashSet<string> x = first.Title, y = second.Title;
        if (!x.Overlaps(y)) return null;
        var shared = x.Where(y.Contains).ToList();
        var differing = x.Where(w => !y.Contains(w)).Concat(y.Where(w => !x.Contains(w))).ToList();
        // Finished work only stands for an open copy that is surely the same: "Bell ringer" comes every day.
        var finished = (a.State == SchoolState.Done) != (b.State == SchoolState.Done);
        if (differing.Count > 0)
        {
            // "Homework 5" is never "Homework 6", nor "World War I" "World War II".
            if (!sameDay || finished || (double)shared.Count / (shared.Count + differing.Count) < 0.75
                || !differing.All(w => w.Length > 2 && !Kinds.Contains(w) && !w.Any(char.IsNumber) && w != "iii")) return null;
        }
        else if (finished && !sameDay) return null;
        // Class names that don't match ("Smith 3rd" for "AP Biology") need a title that says something by itself.
        if (!SameCourse(first.Course, second.Course) && !(differing.Count == 0 && shared.Count(w => !Generic.Contains(w) && !IsNumber(w)) >= 2)) return null;
        return differing.Count > 0 ? 2 : sameDay ? 0 : 1;
    }

    /// <summary>One list out of both sources. Home Access is the gradebook, so what it says was graded or is missing stands.
    /// Classroom knows the time and the link, and what was turned in or is missing among the work the gradebook hasn't got to.</summary>
    public static List<SchoolItem> Merge(IReadOnlyList<SchoolItem> home, IReadOnlyList<SchoolItem> classroom)
    {
        var pairs = new List<(int Rank, int Home, int Classroom)>();
        List<Candidate> ours = [.. home.Select(i => new Candidate(i))], theirs = [.. classroom.Select(i => new Candidate(i))];
        for (var h = 0; h < home.Count; h++) for (var c = 0; c < classroom.Count; c++) if (Match(ours[h], theirs[c]) is { } rank) pairs.Add((rank, h, c));
        var all = home.ToList();
        HashSet<int> taken = [], used = [];
        // The surest matches first, so a near miss never takes the place of the real one.
        foreach (var (_, h, c) in pairs.Order())
        {
            if (taken.Contains(h) || used.Contains(c)) continue;
            taken.Add(h);
            used.Add(c);
            SchoolItem mine = all[h], other = classroom[c];
            var better = other.Due != null && (other.HasTime || mine.Due == null);
            all[h] = mine with
            {
                Keys = [.. mine.Keys, .. other.Keys], Link = other.Link, State = mine.State == SchoolState.Open ? other.State : mine.State,
                Due = better ? other.Due : mine.Due, HasTime = better ? other.HasTime : mine.HasTime,
            };
        }
        all.AddRange(classroom.Where((_, c) => !used.Contains(c)));
        return all;
    }

    /// <summary>Missing first (newest first), then what's due from today on, soonest first. `back` is how many days missing work
    /// is shown for; null is for ever. Work that fell due after `since`, the last check, stays even past midnight: whether it
    /// was handed in isn't known yet.</summary>
    public static (List<SchoolItem> Missing, List<SchoolItem> Due) List(IEnumerable<SchoolItem> items, IReadOnlySet<string> hidden, IReadOnlySet<string> muted, int days, DateTime now,
        int? back = null, DateTime? since = null, TimeZoneInfo? zone = null)
    {
        var day = SchoolDay.Of(now, zone);
        DateTime today = SchoolDay.Start(day, zone), end = SchoolDay.Start(day.AddDays(days + 1), zone), from = since < today ? since.Value : today;
        var start = back is { } b ? SchoolDay.Start(day.AddDays(-b), zone) : DateTime.MinValue;
        var shown = items.Where(i => !i.Ticks.Any(hidden.Contains) && !muted.Contains(SchoolText.Fingerprint(i.Course))).ToList();
        return ([.. shown.Where(i => i.NeedsYou && (i.Due ?? now) >= start).OrderByDescending(i => i.Due ?? DateTime.MinValue).ThenBy(i => i.Title, StringComparer.Ordinal)],
            [.. shown.Where(i => i.State == SchoolState.Open && i.Due >= from && i.Due < end).OrderBy(i => i.Due).ThenBy(i => i.Title, StringComparer.Ordinal)]);
    }

    /// <summary>Up to `rows` of them. Missing work goes first, but never pushes out everything that's due soon.</summary>
    public static List<SchoolItem> Top(IReadOnlyList<SchoolItem> missing, IReadOnlyList<SchoolItem> due, int rows) =>
        [.. missing.Take(Math.Min(missing.Count, Math.Max(rows / 2, rows - due.Count))).Concat(due).Take(rows)];
}
