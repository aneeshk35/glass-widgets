using System.Text.Json;

namespace GlassWidgets.Features.School;

/// <summary>What the person chose on the Accounts page.</summary>
public sealed record SchoolConnection
{
    /// <summary>"https://hac.example.org/HomeAccess", or null when the school has none.</summary>
    public string? Home { get; init; }
    public bool Classroom { get; init; }
    /// <summary>Fingerprint of the school Google account's address, once it's known. The window can be signed in to several.</summary>
    public string? Account { get; init; }
}

/// <summary>The one file everything about school is kept in, encrypted for this Windows user. Any thread.</summary>
public static class SchoolFile
{
    public sealed record Saved(SchoolConnection Connection, SchoolSnapshot Data);

    private const int Limit = 16 << 20;
    private static readonly Lock Gate = new();
    private static int _turn;
    public static string FilePath => AppPaths.File("school.bin");

    /// <summary>Null when there's nothing, or it can't be unlocked or read.</summary>
    public static Saved? Load(string? path = null)
    {
        path ??= FilePath;
        lock (Gate)
        {
            try
            {
                if (Secrets.Protector is not { } lockbox || !File.Exists(path) || new FileInfo(path).Length > Limit) return null;
                return JsonSerializer.Deserialize<Saved>(lockbox.Unprotect(File.ReadAllBytes(path))) is { Connection: not null, Data: not null } saved ? saved : null;
            }
            catch { return null; }
        }
    }

    /// <summary>Written in the background. A newer save or a delete that comes first wins.</summary>
    public static Task Save(Saved saved, string? path = null)
    {
        path ??= FilePath;
        var turn = Interlocked.Increment(ref _turn);
        return Task.Run(() =>
        {
            lock (Gate)
            {
                // Never written unlocked: without a protector nothing is saved.
                if (turn != Volatile.Read(ref _turn) || Secrets.Protector is not { } lockbox) return;
                try { AppPaths.WriteSafely(path, lockbox.Protect(JsonSerializer.SerializeToUtf8Bytes(saved))); }
                catch (Exception e) { Log.Error("SchoolFile", e); }
            }
        });
    }

    /// <summary>With anything left of a save that was cut off. False when some of it is still there.</summary>
    public static bool Delete(string? path = null)
    {
        path ??= FilePath;
        Interlocked.Increment(ref _turn);
        lock (Gate)
        {
            try
            {
                File.Delete(path);
                foreach (var part in Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".*.tmp")) File.Delete(part);
                return true;
            }
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
    }
}

/// <summary>
/// Schoolwork from Home Access Center and Google Classroom, read with the sign-ins in the app's own window. Holds what's
/// known and decides what a check asks and what its answers change. Everything but Run belongs to the UI thread.
/// </summary>
public sealed class SchoolWork(ISchoolSignIn? signIn, Func<Uri, IReadOnlyDictionary<string, string>, bool, Action<string>, ISchoolSite>? site = null)
{
    private readonly SchoolVault _vault = new();
    /// <summary>The sign-ins that were turned away last, so a new one can be told from them.</summary>
    private IReadOnlyDictionary<string, string> _homeRefused = Nothing, _classroomRefused = Nothing;
    private static readonly IReadOnlyDictionary<string, string> Nothing = new Dictionary<string, string>();
    /// <summary>When Classroom was asked last, and when it asked for a pause. Being covered doesn't sign anyone out there, so
    /// it's asked less then.</summary>
    private DateTime _classroomTried = DateTime.MinValue, _classroomPaused = DateTime.MinValue;
    private bool Pausing(DateTime now) => SchoolDay.Passed(_classroomPaused, now) < TimeSpan.FromHours(1);

    public SchoolConnection? Connection { get; private set; }
    public SchoolStatus Home { get; private set; } = SchoolStatus.Off;
    public SchoolStatus Classroom { get; private set; } = SchoolStatus.Off;
    public SchoolSnapshot Data { get; private set; } = new();
    /// <summary>Other Google accounts are signed in to in the window, but not the school's.</summary>
    public bool AccountMissing { get; private set; }

    public SchoolFile.Saved? ToSave => Connection == null ? null : new(Connection, Data);

    /// <summary>As it was when the app closed.</summary>
    public void Restore(SchoolFile.Saved saved) { (Connection, Data) = (saved.Connection, saved.Data); Begin(saved.Connection); }

    /// <summary>What was saved, unless Disconnect couldn't delete it then: that's `leftBehind`, and is tried again now. A school
    /// that was disconnected never comes back by itself.</summary>
    public void Start(bool leftBehind, string? path = null)
    {
        if (leftBehind) SchoolFile.Delete(path);
        else if (SchoolFile.Load(path) is { } saved) Restore(saved);
    }

    private void Begin(SchoolConnection c)
    {
        Home = c.Home == null ? SchoolStatus.Off : SchoolStatus.Unchecked;
        Classroom = c.Classroom ? SchoolStatus.Unchecked : SchoolStatus.Off;
    }

    // ---- Choices

    public void Connect(SchoolConnection chosen)
    {
        var old = Connection;
        Outdate();
        if (old?.Home != chosen.Home) { _vault.Restart(); _homeRefused = Nothing; Data = Data.WithoutHome(); }
        if (!chosen.Classroom || old?.Classroom != true) Data = Data.WithoutClassroom();
        // The account that was found or picked before stays.
        Connection = chosen with { Account = chosen.Classroom ? old?.Account : null };
        AccountMissing = false;
        Begin(Connection);
    }

    /// <summary>Forgets the choice, the sign-in and every assignment and grade.</summary>
    public void Disconnect()
    {
        _vault.Restart();
        Connection = null;
        Home = Classroom = SchoolStatus.Off;
        Data = new();
        AccountMissing = false;
        _homeRefused = _classroomRefused = Nothing;
        AskSoon();
    }

    /// <summary>A check that's still under way is for something else by now, so its answers are dropped and all of it is asked again.</summary>
    private void Outdate() { _vault.Outdate(); AskSoon(); }

    /// <summary>The next check asks Classroom again, unless it asked for a pause.</summary>
    public void AskSoon() => _classroomTried = DateTime.MinValue;

    /// <summary>Whether enough time has passed to look at Classroom again now that the widget can be seen.</summary>
    public bool ClassroomIsDue(DateTime now) => Connection?.Classroom == true && !Pausing(now) && SchoolDay.Passed(_classroomTried, now) >= TimeSpan.FromMinutes(9);

    /// <summary>Reads Classroom from another of the window's Google accounts. False when that changes nothing.</summary>
    public bool UseAccount(string email)
    {
        if (Connection is not { Classroom: true } c || email == Data.ClassroomEmail) return false;
        Outdate();
        Data = Data.WithoutClassroom() with { ClassroomAccounts = Data.ClassroomAccounts };
        Connection = c with { Account = GoogleClassroom.Mark(email) };
        Classroom = SchoolStatus.Unchecked;
        return true;
    }

    /// <summary>Shows the student who is open in Home Access now, instead of the one from before.</summary>
    public bool SwitchStudent()
    {
        if (Connection?.Home == null) return false;
        Outdate();
        Data = Data.WithoutHome();
        Home = SchoolStatus.Unchecked;
        return true;
    }

    public void Hide(SchoolItem item, DateTime now)
    {
        var hidden = new Dictionary<string, DateTime>(Data.Hidden);
        foreach (var t in item.Ticks) hidden[t] = now;
        Data = Data with { Hidden = hidden };
    }

    public void UnhideAll() => Data = Data with { Hidden = new Dictionary<string, DateTime>() };

    // ---- The sign-in window

    private const string Look = "Close this window when you're done. Schoolwork checks again then.";

    /// <summary>Shows Home Access. With `closes`, the window closes by itself once the person is signed in.</summary>
    public async Task OpenHome(bool closes)
    {
        if (signIn == null || Connection?.Home is not { } root) return;
        // A regular check can land while the window is open, so what counts is how it was before.
        var (era, refused, seen, signedOut) = (_vault.Era, _homeRefused, Nothing, Home == SchoolStatus.SignedOut);
        bool Done(IReadOnlyDictionary<string, string> now)
        {
            if (now.Count > 0) seen = now;
            return closes && SchoolSignedIn.Home(now, refused);
        }
        var page = HomeAccess.Classwork(root).AbsoluteUri;
        var done = await signIn.SignIn(page, page, "Home Access Center", closes ? "Sign in the way you always do. If this window doesn't close by itself, close it when you see your classes." : Look, Done);
        // A window that was only looked at must not replace a sign-in that works with a session nobody signed in to.
        if (seen.Count > 0) _vault.Hold(seen, era, sure: done || signedOut || Home == SchoolStatus.SignedOut || SchoolSignedIn.Home(seen, refused));
        Outdate();
    }

    /// <summary>Shows Google Classroom, or Google's list of accounts when the school's isn't among those signed in to.</summary>
    public async Task OpenClassroom(bool closes)
    {
        if (signIn == null || Connection?.Classroom != true) return;
        var refused = _classroomRefused;
        var start = closes && AccountMissing ? "https://accounts.google.com/AccountChooser?continue=https%3A%2F%2Fclassroom.google.com%2Fh"
            : Data.ClassroomAccount is { } n ? GoogleClassroom.PageOf(n).AbsoluteUri : GoogleClassroom.Home + "h";
        // Google's own pages have other cookies, so it's always Classroom's that count.
        await signIn.SignIn(start, GoogleClassroom.Home, "Google Classroom", closes ? "Sign in with your school account. If this window doesn't close by itself, close it when you see your classes. If Google doesn't allow it here, Schoolwork can't read Classroom on this PC." : Look, now => closes && SchoolSignedIn.Classroom(now, refused));
        Outdate();
    }

    // ---- Checking

    /// <summary>One check: what to ask, and then what came back.</summary>
    public sealed class Job
    {
        internal int Round { get; init; }
        internal int Era { get; init; }
        internal SchoolConnection Connection { get; init; } = new();
        internal SchoolStudent? Student { get; init; }
        internal int? Hint { get; init; }
        internal bool AsksClassroom { get; init; }
        internal SchoolReader.Home? Home { get; set; }
        internal SchoolReader.Classroom? Classroom { get; set; }
        internal IReadOnlyDictionary<string, string>? HomeRefused { get; set; }
        internal IReadOnlyDictionary<string, string>? ClassroomRefused { get; set; }
    }

    /// <summary>What to check now, or null when nothing is connected. UI thread.</summary>
    public Job? Plan(DateTime now, bool visible)
    {
        if (Connection is not { } c || signIn == null) return null;
        var asks = c.Classroom && !Pausing(now) && SchoolDay.Passed(_classroomTried, now) >= TimeSpan.FromSeconds(visible ? 540 : 3_500);
        if (asks) _classroomTried = now;
        if (c.Classroom && Pausing(now) && Classroom == SchoolStatus.Unchecked) Classroom = SchoolStatus.SlowDown;
        return new Job
        {
            Round = _vault.Round, Era = _vault.Era, Connection = c, Student = Data.Student, AsksClassroom = asks,
            // Every account is looked at after a launch, a change, and while this one has no classes.
            Hint = Classroom is SchoolStatus.Unchecked or SchoolStatus.Empty ? null : Data.ClassroomAccount,
        };
    }

    /// <summary>Asks the sites. Off the UI thread. Once the person disconnects or changes something, nothing more is asked for and
    /// nothing written down.</summary>
    public async Task Run(Job job)
    {
        bool Current() => _vault.Round == job.Round;
        void Note(string line) { if (Current()) SchoolLog.Note(line); }
        async Task<SchoolReply> While(Func<Task<SchoolReply>> ask) => Current() ? await ask() : new SchoolReply.Offline();
        var c = job.Connection;
        Note($"check: home access {(c.Home == null ? "off" : "on")}, classroom {(!c.Classroom ? "off" : job.AsksClassroom ? "on" : "on, not yet")}");

        if (c.Home is { } root)
        {
            var origin = new Uri(root);
            if (await Cookies(HomeAccess.Classwork(root).AbsoluteUri, Current) is not { } profile) job.Home = new(SchoolStatus.Unreadable);
            else
            {
                var own = _vault.Choose(profile);
                if (own.Count == 0) job.Home = new(SchoolStatus.SignedOut);
                else
                {
                    Note($"home access: {own.Count} cookies");
                    var s = Site(origin, _vault.Freshen(own), true, Note);
                    // A check always ends with a status: without one, the last answer would stand as if it were still good.
                    try { job.Home = await SchoolReader.ReadHome(root, job.Student, (url, label) => While(() => s.Get(url, label))); }
                    catch (Exception e) { Log.Error("Home Access", e); job.Home = new(SchoolStatus.Failed); }
                    _vault.Remember(s.Renewed, own, job.Era);
                }
                if (job.Home.Status == SchoolStatus.SignedOut) job.HomeRefused = own;
            }
            Note($"home access: {job.Home.Status}, classes {job.Home.Courses.Count}, rows {job.Home.Courses.Sum(x => x.Items.Count)}");
        }

        if (!job.AsksClassroom || !Current()) return;
        // Google's cookies are for all of its sites, so what every site gets is read first and only the sign-in kept of it.
        if (await Cookies("https://google.com/", Current) is not { } google || await Cookies(GoogleClassroom.Home, Current) is not { } all) job.Classroom = new(SchoolStatus.Unreadable);
        else
        {
            var own = GoogleClassroom.Cookies(google, all);
            if (!GoogleClassroom.IsSignedIn(own)) job.Classroom = new(SchoolStatus.SignedOut);
            else
            {
                Note($"classroom: {own.Count} cookies");
                var s = Site(new Uri(GoogleClassroom.Home), own, false, Note);
                try { job.Classroom = await SchoolReader.ReadClassroom(c.Account, job.Hint, DateTime.UtcNow, (url, label) => While(() => s.Get(url, label)), (call, url, form) => While(() => s.Ask(call, url, form))); }
                catch (Exception e) { Log.Error("Classroom", e); job.Classroom = new(SchoolStatus.Failed); }
            }
            if (job.Classroom.Status == SchoolStatus.SignedOut) job.ClassroomRefused = own;
        }
        var r = job.Classroom;
        int Of(SchoolState state) => r.Items.Count(i => i.State == state);
        Note($"classroom: {r.Status}, classes {r.Classes}, to do {Of(SchoolState.Open)}, missing {Of(SchoolState.Missing)}, done {Of(SchoolState.Done)}{(r.Accounts is { } a ? $", accounts {a.Count}" : "")}");
    }

    private ISchoolSite Site(Uri origin, IReadOnlyDictionary<string, string> jar, bool keeps, Action<string> note) =>
        site != null ? site(origin, jar, keeps, note) : new SchoolSite(origin, jar, signIn?.Agent ?? "", keeps, note);

    /// <summary>Null when the window can't be asked. It never keeps a check waiting. An outdated check doesn't ask: that opens a
    /// hidden page, just when Disconnect is clearing the sign-in.</summary>
    private async Task<Dictionary<string, string>?> Cookies(string url, Func<bool> current)
    {
        if (!current() || signIn is not { Available: true }) return null;
        try { return await signIn.Cookies(url).WaitAsync(TimeSpan.FromSeconds(40)); }
        catch (Exception e) { Log.Error("School cookies", e); return null; }
    }

    /// <summary>Takes in what a check found. False when it's no longer wanted: disconnected or changed meanwhile. UI thread.</summary>
    public bool Apply(Job job, DateTime now)
    {
        if (_vault.Round != job.Round || Connection is not { } c) return false;
        var next = Data with { Hidden = Data.Hidden.Where(h => now - h.Value < TimeSpan.FromDays(180)).ToDictionary(h => h.Key, h => h.Value) };
        if (job.Home is { } home)
        {
            if (home.IsRead)
            {
                next = next with { Grades = [.. home.Courses.Select(x => new SchoolGrade(x.Name, x.Average))], HomeItems = [.. home.Courses.SelectMany(x => x.Items)], HomeReadAt = now };
                if (home.AskedStudent) next = next with { Student = home.Student };
            }
            Home = home.Status;
            _homeRefused = job.HomeRefused ?? _homeRefused;
        }
        if (job.Classroom is { } r)
        {
            if (r.IsRead) next = next with { ClassroomItems = r.Items, ClassroomReadAt = now };
            if (r.Email is { } email)
            {
                next = next with { ClassroomEmail = email, ClassroomAccount = r.Account };
                // From here on it's this one, however Google numbers them. A personal one only if it's picked.
                if (c.Account == null && r.IsRead && !GoogleClassroom.IsPersonal(email)) Connection = c with { Account = GoogleClassroom.Mark(email) };
            }
            if (r.Accounts is { Count: > 0 } all) next = next with { ClassroomAccounts = all };
            AccountMissing = r.Status == SchoolStatus.SignedOut && r.Email == null && r.Accounts is { Count: > 0 };
            if (r.Status == SchoolStatus.SlowDown) _classroomPaused = now;
            Classroom = r.Status;
            _classroomRefused = job.ClassroomRefused ?? _classroomRefused;
        }
        Data = next;
        return true;
    }

    /// <summary>Every class there is something from.</summary>
    public IReadOnlyList<string> Courses =>
        [.. Data.Grades.Select(g => g.Course).Concat(Data.HomeItems.Concat(Data.ClassroomItems).Select(i => i.Course)).Where(c => c.Length > 0).Distinct().Order(StringComparer.CurrentCultureIgnoreCase)];

    // ---- Made-up data

    public void LoadSample(DateTime now)
    {
        DateTime Day(int n, int hour = 0, int minute = 0) => SchoolDay.Start(SchoolDay.Of(now).AddDays(n)).AddHours(hour).AddMinutes(minute);
        Connection = new() { Home = "https://hac.example.org/HomeAccess", Classroom = true };
        Home = Classroom = SchoolStatus.Ok;
        Data = new()
        {
            HomeItems =
            [
                SchoolItem.Of("Cell respiration lab", "AP Biology", Day(-3), SchoolSource.HomeAccess, SchoolState.Missing),
                SchoolItem.Of("Unit 4 test", "Algebra II", Day(3), SchoolSource.HomeAccess),
            ],
            ClassroomItems =
            [
                SchoolItem.Of("Gatsby chapters 5 and 6", "English III", Day(0, 23, 59), SchoolSource.Classroom, hasTime: true),
                SchoolItem.Of("Causes of World War I", "World History", Day(1, 15), SchoolSource.Classroom, hasTime: true),
                SchoolItem.Of("Vocabulario 3", "Spanish III", Day(4), SchoolSource.Classroom),
            ],
            Grades = [new("AP Biology", "91"), new("Algebra II", "88.5"), new("English III", "94"), new("World History", "90"), new("Spanish III", "97"), new("Chemistry", "86")],
            HomeReadAt = now.AddMinutes(-3), ClassroomReadAt = now.AddMinutes(-3), ClassroomEmail = "pat@students.example.org",
        };
    }
}
