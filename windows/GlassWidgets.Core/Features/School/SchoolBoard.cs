namespace GlassWidgets.Features.School;

/// <summary>What the widget says, worked out from what's known. No system access, so it can be tested.</summary>
public sealed class SchoolBoard
{
    public enum Act { SignInHome, SignInClassroom, OpenHome, OpenClassroom, Account, SwitchStudent, Retry }

    /// <summary>Something about a source the person should know, with at most one thing to click. Age is how old what's shown is,
    /// when it isn't fresh.</summary>
    public sealed record Notice(string Text, string? Age = null, string? Button = null, Act? Action = null, bool SignedOut = false);

    public IReadOnlyList<SchoolItem> Missing { get; }
    public IReadOnlyList<SchoolItem> Due { get; }
    /// <summary>How much is due in the next 7 days, for the simple look.</summary>
    public int Soon { get; }
    public IReadOnlyList<Notice> Notices { get; }
    /// <summary>What's wrong with Home Access, for the grades.</summary>
    public Notice? HomeNotice { get; }
    /// <summary>Home Access was read just now, so an empty list of grades means there are none.</summary>
    public bool GradesKnown { get; }
    public IReadOnlyList<SchoolGrade> Grades { get; }
    public string? GradesAge { get; }
    /// <summary>Everything connected was read a short while ago, so "nothing due" would be true.</summary>
    public bool Certain { get; }
    /// <summary>A source hasn't been looked at since the app started.</summary>
    public bool Checking { get; }
    /// <summary>Nothing has been read or tried yet.</summary>
    public bool Waiting { get; }
    /// <summary>Home Access or Classroom is signed out, the other isn't there or can't be read either, and there's nothing
    /// earlier to show.</summary>
    public bool AllSignedOut { get; }
    /// <summary>The last time anything was read. UTC.</summary>
    public DateTime? ReadAt { get; }
    /// <summary>What was read, when that isn't all there is: "Home Access".</summary>
    public string? Covered { get; }
    public int Days { get; }

    public SchoolBoard(SchoolStatus home, SchoolStatus classroom, SchoolSnapshot data, int days, IReadOnlySet<string> muted, DateTime now, int? back = null, TimeZoneInfo? zone = null)
    {
        Days = days;
        var hidden = data.Hidden.Keys.ToHashSet();
        bool Within(DateTime? read, TimeSpan time) => read is { } r && SchoolDay.Passed(r, now) < time;
        // Old copies stay useful for a while, but not for ever.
        bool Useful(DateTime? read) => now - read < TimeSpan.FromDays(14);
        // Checks run every 10 minutes, so anything older means they've been held up.
        bool Recent(DateTime? read) => Within(read, TimeSpan.FromHours(1));
        var all = SchoolPlan.Merge(home != SchoolStatus.Off && Useful(data.HomeReadAt) ? data.HomeItems : [], classroom != SchoolStatus.Off && Useful(data.ClassroomReadAt) ? data.ClassroomItems : []);
        var since = classroom == SchoolStatus.Ok && Recent(data.ClassroomReadAt) ? data.ClassroomReadAt : null;
        (Missing, Due) = SchoolPlan.List(all, hidden, muted, days, now, back, since, zone);
        Soon = days == 7 ? Due.Count : SchoolPlan.List(all, hidden, muted, 7, now, since: since, zone: zone).Due.Count;
        Grades = [.. data.Grades.Where(g => !muted.Contains(SchoolText.Fingerprint(g.Course)))];

        string? Age(DateTime? read) => read is not { } r ? null : DateText.Short(r, now) is "now" ? "just now" : DateText.Short(r, now) + " ago";
        string? LastAge(SchoolStatus s, DateTime? read) => s is SchoolStatus.Ok or SchoolStatus.Unchecked or SchoolStatus.Partly ? null : Age(read);
        GradesAge = home == SchoolStatus.Ok && Within(data.HomeReadAt, TimeSpan.FromMinutes(30)) ? null : Age(data.HomeReadAt);

        bool homeRead = home == SchoolStatus.Ok && Recent(data.HomeReadAt), classroomRead = classroom == SchoolStatus.Ok && Recent(data.ClassroomReadAt);
        GradesKnown = home is SchoolStatus.Ok or SchoolStatus.Partly && Recent(data.HomeReadAt);
        Certain = (home == SchoolStatus.Off || homeRead) && (classroom == SchoolStatus.Off || classroomRead) && (homeRead || classroomRead);
        Covered = Certain ? null : homeRead ? "Home Access" : classroomRead ? "Classroom" : null;
        Waiting = data.HomeReadAt == null && data.ClassroomReadAt == null && home is SchoolStatus.Off or SchoolStatus.Unchecked && classroom is SchoolStatus.Off or SchoolStatus.Unchecked;
        Checking = home == SchoolStatus.Unchecked || classroom == SchoolStatus.Unchecked;
        AllSignedOut = (home == SchoolStatus.SignedOut || classroom == SchoolStatus.SignedOut) && !homeRead && !classroomRead && !Checking && Missing.Count == 0 && Due.Count == 0;
        ReadAt = new[] { data.HomeReadAt, data.ClassroomReadAt }.Max();

        HomeNotice = NoticeOf(home, home: true, LastAge(home, data.HomeReadAt)) ?? (home == SchoolStatus.Ok && !homeRead ? new("Showing Home Access", Age(data.HomeReadAt), "Check now", Act.Retry) : null);
        var other = NoticeOf(classroom, home: false, LastAge(classroom, data.ClassroomReadAt)) ?? (classroom == SchoolStatus.Ok && !classroomRead ? new("Showing Classroom", Age(data.ClassroomReadAt), "Check now", Act.Retry) : null);
        // What's wrong with the sign-in window is said once.
        Notices = [.. new[] { HomeNotice, other?.Text == HomeNotice?.Text ? null : other }.OfType<Notice>()];
    }

    private static Notice? NoticeOf(SchoolStatus status, bool home, string? age)
    {
        var site = home ? "Home Access" : "Classroom";
        var open = home ? Act.OpenHome : Act.OpenClassroom;
        return status switch
        {
            SchoolStatus.SignedOut => new($"{site} signed out", age, "Sign in", home ? Act.SignInHome : Act.SignInClassroom, SignedOut: true),
            SchoolStatus.Offline => new($"Couldn't reach {site}", age, "Try again", Act.Retry),
            SchoolStatus.SlowDown => new($"{site} asked for a pause", age),
            SchoolStatus.Failed => new($"{site} isn't answering", age, "Try again", Act.Retry),
            SchoolStatus.Partly => new($"Couldn't read all of {site}", age, "Open", open),
            SchoolStatus.Changed => new($"{site} changed its page", age, "Open", open),
            // More likely the wrong account than no school.
            SchoolStatus.Empty => home ? new("Home Access is empty", age, "Open", open) : new("No classes in Classroom", age, "Account", Act.Account),
            SchoolStatus.Choose => new("Home Access asks for a term", age, "Open", Act.OpenHome),
            SchoolStatus.OtherStudent => new("Another student is open", age, "Switch", Act.SwitchStudent),
            SchoolStatus.Unreadable => new("Couldn't use your sign-ins", age, "Try again", Act.Retry),
            _ => null,
        };
    }

    public double? Average => Grades.Select(g => g.Number).OfType<double>().ToList() is { Count: > 0 } n ? n.Average() : null;

    /// <summary>Never "nothing due" unless that's known.</summary>
    public Glance Glance(bool average)
    {
        if (Waiting) return new("", "reading your classes", Art: new Art.Icon("school"));
        if (AllSignedOut) return new("", "signed out", Art: new Art.Icon("signedOut"), Alert: true);
        var signedOut = Notices.FirstOrDefault(n => n.SignedOut);
        // Older numbers say so here too.
        var old = !Certain && Notices.Select(n => n.Age).OfType<string>().FirstOrDefault() is { } age ? $", as of {age}" : "";
        if (Missing.Count > 0) return new(Count(Missing.Count), signedOut == null ? "missing" + old : "missing, signed out", Alert: true);
        if (Soon > 0)
        {
            if (signedOut != null) return new(Count(Soon), signedOut.Text.ToLowerInvariant(), Alert: true);
            if (old.Length > 0) return new(Count(Soon), "due" + old);
            return new(Count(Soon), Certain || Checking || Covered == null ? "due this week" : $"due in {Covered}");
        }
        if (signedOut != null) return new("", signedOut.Text.ToLowerInvariant(), Art: new Art.Icon("signedOut"), Alert: true);
        if (Checking) return new("", "checking", Art: new Art.Icon("school"));
        if (!Certain) return new("", Covered == null ? "couldn't check" : "couldn't check it all", Art: new Art.Icon("question"));
        if (average && Average is { } a) return new(HomeAccess.Number(a), "average, nothing due");
        return new("", "nothing due this week", Art: new Art.Icon("check"));
    }

    private static string Count(int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
