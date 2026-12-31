namespace GlassWidgets.Features.School;

/// <summary>How Home Access or Google Classroom is doing.</summary>
public enum SchoolStatus
{
    /// <summary>The person doesn't use it.</summary>
    Off,
    /// <summary>Not asked since the app started or the choice changed.</summary>
    Unchecked,
    Ok, SignedOut, Offline, Failed,
    /// <summary>Read, apart from some of it.</summary>
    Partly,
    /// <summary>It loaded, and nothing in it could be read.</summary>
    Changed,
    /// <summary>It loaded without any classes: summer, or a message in their place.</summary>
    Empty,
    /// <summary>The site asked for fewer requests.</summary>
    SlowDown,
    /// <summary>Home Access wants a marking period picked first.</summary>
    Choose,
    /// <summary>Someone picked another student there.</summary>
    OtherStudent,
    /// <summary>The app's own sign-in window couldn't be asked for its cookies.</summary>
    Unreadable,
}

/// <summary>One check of Home Access or Google Classroom. Holds nothing between checks.</summary>
public static class SchoolReader
{
    public delegate Task<SchoolReply> Get(Uri url, string label);
    public delegate Task<SchoolReply> Ask(ClassroomCall call, Uri url, byte[] form);

    // ---- Home Access

    /// <summary>Student: whose classes these are, when the site says. AskedStudent: whether the page that says it could be opened.</summary>
    public sealed record Home(SchoolStatus Status)
    {
        public IReadOnlyList<HomeAccess.Course> Courses { get; init; } = [];
        public SchoolStudent? Student { get; init; }
        public bool AskedStudent { get; init; }
        /// <summary>Whether Courses can take the place of the ones from before.</summary>
        public bool IsRead => Status is SchoolStatus.Ok or SchoolStatus.Partly;
    }

    /// <summary>`known` is the student whose work is shown now.</summary>
    public static async Task<Home> ReadHome(string root, SchoolStudent? known, Get get)
    {
        Uri assignments = HomeAccess.Assignments(root), classwork = HomeAccess.Classwork(root);
        var loaded = false;
        switch (await get(assignments, "home access assignments"))
        {
            case SchoolReply.Offline: return new(SchoolStatus.Offline);
            case SchoolReply.Page p:
                if (HomeAccess.IsSignIn(p.Path)) return new(SchoolStatus.SignedOut);
                loaded = p.Status == 200 && !p.Path.Contains("/error/", StringComparison.OrdinalIgnoreCase);
                if (!loaded) break;
                var page = HomeAccess.Parse(p.Body);
                switch (page.Kind)
                {
                    case HomeAccess.PageKind.Classes: return Check(await Whose(new Home(page.Complete ? SchoolStatus.Ok : SchoolStatus.Partly) { Courses = page.Courses }, root, classwork, known, get), known);
                    case HomeAccess.PageKind.Empty: return new(SchoolStatus.Empty);
                    case HomeAccess.PageKind.SignedOut: return new(SchoolStatus.SignedOut);
                    case HomeAccess.PageKind.Choose: return new(SchoolStatus.Choose);
                }
                break;
            default: return new(SchoolStatus.SignedOut);
        }
        // With no session, this page answers with a plain error. The one people open sends them to sign in, so it tells the two apart.
        switch (await get(classwork, "home access classwork"))
        {
            case SchoolReply.Offline: return new(SchoolStatus.Offline);
            case SchoolReply.Page p:
                if (HomeAccess.IsSignIn(p.Path) || HomeAccess.Parse(p.Body).Kind == HomeAccess.PageKind.SignedOut) return new(SchoolStatus.SignedOut);
                return new(loaded && p.Status == 200 ? SchoolStatus.Changed : SchoolStatus.Failed);
            default: return new(SchoolStatus.SignedOut);
        }
    }

    /// <summary>One sign-in can hold several children, and the choice is made on the site. The assignments page doesn't say
    /// whose it is; the page around it does.</summary>
    private static async Task<Home> Whose(Home read, string root, Uri classwork, SchoolStudent? known, Get get)
    {
        if (await get(classwork, "home access student") is not SchoolReply.Page { Status: 200 } page || HomeAccess.IsSignIn(page.Path)) return read;
        read = read with { AskedStudent = true };
        if (HomeAccess.StudentMark(page.Body) is not { } mark) return read;
        if (known?.Mark == mark) return read with { Student = known };
        // Asked once per student: this page has more on it than a name.
        var name = known == null && await get(HomeAccess.Registration(root), "home access name") is SchoolReply.Page { Status: 200 } about ? HomeAccess.StudentName(about.Body) : "";
        return read with { Student = new SchoolStudent(mark, name) };
    }

    /// <summary>Another student's work never takes the place of the one shown.</summary>
    private static Home Check(Home read, SchoolStudent? known) =>
        known == null ? read : !read.AskedStudent ? new(SchoolStatus.Failed) : read.Student is { } now && now.Mark != known.Mark ? new(SchoolStatus.OtherStudent) : read;

    // ---- Google Classroom

    public sealed record Classroom(SchoolStatus Status)
    {
        /// <summary>The account it was read from, and its number in the sign-in window.</summary>
        public string? Email { get; init; }
        public int Account { get; init; }
        /// <summary>Every account found, when all of them were looked at.</summary>
        public IReadOnlyList<string>? Accounts { get; init; }
        public int Classes { get; init; }
        public IReadOnlyList<SchoolItem> Items { get; init; } = [];
        /// <summary>Whether Items can take the place of the ones from before.</summary>
        public bool IsRead => Status is SchoolStatus.Ok or SchoolStatus.Partly;
    }

    /// <summary>Ends a check early, with what to say about it.</summary>
    private sealed class Stop(SchoolStatus status) : Exception { public SchoolStatus Status { get; } = status; }

    /// <summary>`wanted` is the fingerprint of the school account's address, when it's known, and `hint` the number it had last time.</summary>
    public static async Task<Classroom> ReadClassroom(string? wanted, int? hint, DateTime now, Get get, Ask ask)
    {
        var read = new Classroom(SchoolStatus.Unchecked);
        try
        {
            var found = await FindAccount(wanted, hint, get);
            read = read with { Accounts = found.Accounts, Email = found.Page?.Email, Account = found.Number };
            if (found.Page is not { } page) throw new Stop(found.Trouble);

            async Task<System.Text.Json.JsonElement> Answer(ClassroomCall call, string arguments)
            {
                var url = GoogleClassroom.Service(call, read.Account, page, Random.Shared.Next(100_000, 1_000_000)) ?? throw new Stop(SchoolStatus.Changed);
                var answer = GoogleClassroom.Payload(call, Open(await ask(call, url, GoogleClassroom.Form(call, arguments, page.Token))).Body);
                return answer.Said switch
                {
                    GoogleClassroom.Said.Value => answer.Value, GoogleClassroom.Said.SignedOut => throw new Stop(SchoolStatus.SignedOut),
                    GoogleClassroom.Said.Refused => throw new Stop(SchoolStatus.Failed), _ => throw new Stop(SchoolStatus.Changed),
                };
            }

            var classes = new List<GoogleClassroom.Class>();
            var whole = true;
            string? token = null;
            for (var turn = 0; turn < 5; turn++)
            {
                var r = GoogleClassroom.Classes(await Answer(ClassroomCall.Classes, GoogleClassroom.ClassArguments(token))) ?? throw new Stop(SchoolStatus.Changed);
                if (r.Unread > 0) whole = false;
                if (turn == 0 && r.Rows.Count == 0 && r.Unread > 0) throw new Stop(SchoolStatus.Changed);
                classes.AddRange(r.Rows);
                token = r.Next;
                if (token == null) break;
            }
            if (token != null) whole = false;
            read = read with { Classes = classes.Count };
            if (classes.Count == 0) throw new Stop(whole ? SchoolStatus.Empty : SchoolStatus.Changed);

            async Task<(List<GoogleClassroom.Work> Work, bool Whole)> Listing(ClassroomStage stage, int pages)
            {
                var work = new List<GoogleClassroom.Work>();
                var seen = new HashSet<string>();
                var unread = 0;
                string? next = null;
                for (var turn = 0; turn < pages; turn++)
                {
                    var r = GoogleClassroom.WorkIn(await Answer(ClassroomCall.Work, GoogleClassroom.WorkArguments(classes.Select(c => c.Id), stage, next))) ?? throw new Stop(SchoolStatus.Changed);
                    work.AddRange(r.Rows.Where(w => seen.Add(w.Key)));
                    unread += r.Unread;
                    // The same page over and over.
                    if (r.Next != null && r.Next == next) throw new Stop(SchoolStatus.Changed);
                    next = r.Next;
                    if (next == null) break;
                }
                if (work.Count == 0 && unread > 0) throw new Stop(SchoolStatus.Changed);
                return (work, unread == 0 && next == null);
            }
            var todo = await Listing(ClassroomStage.Todo, 10);
            var missing = await Listing(ClassroomStage.Missing, 10);
            // Only so that finished work can clear its copy from Home Access, so the first page will do.
            var done = await Listing(ClassroomStage.Done, 1);
            if (Sort(todo.Work, missing.Work, done.Work, now) is not { } sorted) throw new Stop(SchoolStatus.Changed);

            var names = classes.DistinctBy(c => c.Id).ToDictionary(c => c.Id, c => c.Name);
            return read with
            {
                Items = [.. sorted.Items.Select(i => SchoolItem.Of(i.Work.Title, names.GetValueOrDefault(i.Work.ClassId, "Classroom"), i.Work.Due, SchoolSource.Classroom, i.State, i.Work.HasTime,
                    GoogleClassroom.Link(i.Work, read.Account)))],
                Status = whole && todo.Whole && missing.Whole && sorted.Sure ? SchoolStatus.Ok : SchoolStatus.Partly,
            };
        }
        catch (Stop stop) { return read with { Status = stop.Status }; }
        // Text that isn't any, like half an emoji.
        catch (InvalidOperationException) { return read with { Status = SchoolStatus.Changed }; }
    }

    /// <summary>Puts the three lists together, or gives up when they can't all be true. Google picks what goes in each list, so if
    /// it ever stopped listening to that part of the request, finished work would come back as due. Then the lists would be
    /// the same, which is what this looks for.</summary>
    public static (List<(GoogleClassroom.Work Work, SchoolState State)> Items, bool Sure)? Sort(IReadOnlyList<GoogleClassroom.Work> todo, IReadOnlyList<GoogleClassroom.Work> missing,
        IReadOnlyList<GoogleClassroom.Work> done, DateTime now)
    {
        HashSet<string> late = [.. missing.Select(w => w.Key)], finished = [.. done.Select(w => w.Key)], open = [.. todo.Select(w => w.Key)];
        // Missing means its time has passed. A teacher can mark something missing early, but not everything there is, unless
        // that's just one thing.
        if (late.SetEquals(open) && late.Count > 1 && missing.Any(w => (w.Due ?? now) > now.AddDays(1))) return null;
        // Something handed in, or falling due, between two of the requests can be in both. More than that can't.
        HashSet<string> both = [.. open.Union(late).Intersect(finished)], stray = [.. late.Except(open)];
        if (both.Count > 1 || (stray.Count > 1 && stray.Count >= late.Count)) return null;
        var all = todo.Concat(missing.Where(w => stray.Contains(w.Key))).Where(w => !both.Contains(w.Key)).Select(w => (w, late.Contains(w.Key) ? SchoolState.Missing : SchoolState.Open));
        return ([.. all, .. done.Select(w => (w, SchoolState.Done))], both.Count == 0 && stray.Count == 0);
    }

    private sealed record FoundAccount(GoogleClassroom.Page? Page, int Number = 0, IReadOnlyList<string>? Accounts = null, SchoolStatus Trouble = SchoolStatus.SignedOut);

    /// <summary>Finds the school account among the ones signed in to in the app's window.</summary>
    private static async Task<FoundAccount> FindAccount(string? wanted, int? hint, Get get)
    {
        // One account that's signed out or can't be read doesn't keep the school's from being found.
        SchoolStatus? trouble = null;
        var signedOut = false;
        // Exists is false when there is no account with this number: Google shows the first one instead.
        async Task<(bool Exists, GoogleClassroom.Page? Page)> Look(int n)
        {
            try
            {
                var reply = await get(GoogleClassroom.PageOf(n), "classroom page");
                if (reply is SchoolReply.Elsewhere) { signedOut = true; return (true, null); }
                var (path, body) = Open(reply);
                if (!GoogleClassroom.IsPage(path, n)) return (false, null);
                var page = GoogleClassroom.ReadPage(body);
                if (page.Said == GoogleClassroom.Said.Value) return (true, page.Value);
                if (page.Said != GoogleClassroom.Said.SignedOut) throw new Stop(SchoolStatus.Changed);
                signedOut = true;
                return (true, null);
            }
            catch (Stop s) when (s.Status is SchoolStatus.Failed or SchoolStatus.Changed) { trouble ??= s.Status; return (true, null); }
        }
        if (wanted != null && hint is { } at && (await Look(at)).Page is { } same && GoogleClassroom.Mark(same.Email) == wanted) return new(same, at);
        var hinted = trouble;
        // Google numbers them from 0, and a signed-out one keeps its number.
        var found = new List<(int Number, GoogleClassroom.Page Page)>();
        var skipped = 0;
        for (var n = 0; n < 8; n++)
        {
            var (exists, page) = await Look(n);
            if (!exists) break;
            if (page != null) found.Add((n, page)); else skipped++;
        }
        var accounts = found.Select(f => f.Page.Email).ToList();
        // A personal account only when it's the only kind there is: one that couldn't be read may be the school's.
        var pick = wanted != null ? found.FirstOrDefault(f => GoogleClassroom.Mark(f.Page.Email) == wanted)
            : found.FirstOrDefault(f => !GoogleClassroom.IsPersonal(f.Page.Email)) is { Page: not null } school ? school : skipped == 0 ? found.FirstOrDefault() : default;
        return pick.Page != null ? new(pick.Page, pick.Number, accounts) : new(null, 0, accounts, hinted ?? (signedOut ? null : trouble) ?? SchoolStatus.SignedOut);
    }

    private static (string Path, byte[] Body) Open(SchoolReply reply) => reply switch
    {
        SchoolReply.Offline => throw new Stop(SchoolStatus.Offline),
        SchoolReply.Page { Status: 200 } p => (p.Path, p.Body),
        SchoolReply.Page { Status: 429 } => throw new Stop(SchoolStatus.SlowDown),
        SchoolReply.Page { Status: not 401 } => throw new Stop(SchoolStatus.Failed),
        _ => throw new Stop(SchoolStatus.SignedOut),
    };
}
