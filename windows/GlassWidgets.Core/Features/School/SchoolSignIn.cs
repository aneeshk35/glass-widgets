namespace GlassWidgets.Features.School;

/// <summary>
/// The app's own sign-in window for school sites. It has one lasting browser profile of its own, so the school's sign-ins
/// stay apart from the person's browser. The Windows app has the real one. Any thread.
/// </summary>
public interface ISchoolSignIn
{
    /// <summary>False when the PC lacks what the window needs.</summary>
    bool Available { get; }
    /// <summary>What the window's browser calls itself, so requests say the same as the one that signed in.</summary>
    string Agent { get; }
    /// <summary>Shows `startUrl`, from a click. `done` gets the cookies for `site` now and then, and closes the window by answering
    /// true. False when the person closed it. `note` is a sentence about what the window is for.</summary>
    Task<bool> SignIn(string startUrl, string site, string title, string note, Func<IReadOnlyDictionary<string, string>, bool> done);
    /// <summary>The cookies the window's profile would send to an address, name to value. Shows nothing.</summary>
    Task<Dictionary<string, string>> Cookies(string url);
    /// <summary>Clears everything stored in the window's profile. False when that didn't work.</summary>
    Task<bool> SignOut();
}

/// <summary>What has to be remembered between checks about the Home Access sign-in. In memory only. Any thread.</summary>
public sealed class SchoolVault
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (string From, string To)> _renewed = [];
    private Dictionary<string, string>? _held;
    private int _round, _era;

    public int Round { get { lock (_gate) return _round; } }
    /// <summary>Changes when the sign-in is forgotten, so a window that was open then can't bring it back.</summary>
    public int Era { get { lock (_gate) return _era; } }

    /// <summary>Anything started before this can no longer send anything or bring results back.</summary>
    public void Outdate() { lock (_gate) _round++; }

    /// <summary>The same, and the sign-in is forgotten too.</summary>
    public void Restart() { lock (_gate) { _round++; _era++; _held = null; _renewed.Clear(); } }

    /// <summary>The cookies of a sign-in that just worked. Home Access gives cookies that last until the browser closes, and the
    /// window's browser closes with the window, so its profile may not have them afterwards. Unless it's `sure` that they're a
    /// new sign-in, they don't take the place of one that's held already.</summary>
    public void Hold(IReadOnlyDictionary<string, string> jar, int era, bool sure = true) { lock (_gate) if (era == _era && (sure || _held == null)) _held = new(jar); }

    /// <summary>The profile's cookies when it still has all of the sign-in, and otherwise those held from the window. Never a mix:
    /// half of one session and half of another is no sign-in at all.</summary>
    public Dictionary<string, string> Choose(IReadOnlyDictionary<string, string> profile)
    {
        lock (_gate) return new(_held == null || _held.Keys.All(profile.ContainsKey) ? profile : _held);
    }

    /// <summary>With the ones Home Access renewed for us, unless there's a newer sign-in.</summary>
    public Dictionary<string, string> Freshen(IReadOnlyDictionary<string, string> jar)
    {
        lock (_gate)
        {
            var fresh = new Dictionary<string, string>(jar);
            foreach (var (name, r) in _renewed.ToList()) if (jar.GetValueOrDefault(name) == r.From) fresh[name] = r.To; else _renewed.Remove(name);
            return fresh;
        }
    }

    /// <summary>`jar` is what the cookies were before Freshen.</summary>
    public void Remember(IReadOnlyDictionary<string, string> renewed, IReadOnlyDictionary<string, string> jar, int era)
    {
        lock (_gate) if (era == _era) foreach (var (name, value) in renewed) if (jar.TryGetValue(name, out var from)) _renewed[name] = (from, value);
    }
}

/// <summary>When the sign-in window can close by itself. `refused` is the sign-in that stopped working, whose cookies may still
/// be there when the window opens. When these can't tell, the window stays and the person closes it.</summary>
public static class SchoolSignedIn
{
    private static bool Differ(IReadOnlyDictionary<string, string> now, IReadOnlyDictionary<string, string> refused, IEnumerable<string> names) =>
        names.Any(n => now.GetValueOrDefault(n) is { Length: > 0 } v && v != refused.GetValueOrDefault(n));

    /// <summary>Home Access names its sign-in ticket ".AuthCookie"; other names for one have "auth" in them too.</summary>
    public static bool Home(IReadOnlyDictionary<string, string> now, IReadOnlyDictionary<string, string> refused) => Differ(now, refused, now.Keys.Where(IsTicket));

    /// <summary>Districts with a sign-in page of their own set cookies like "Correlation.OAuth" on the way there, which aren't one yet.</summary>
    private static bool IsTicket(string name) => name.Contains("auth", StringComparison.OrdinalIgnoreCase) && !NotTickets.Any(n => name.Contains(n, StringComparison.OrdinalIgnoreCase));
    private static readonly string[] NotTickets = ["author", "oauth", "correlation", "nonce", "state"];

    /// <summary>Signed in to Google, and Classroom has seen it: it makes a cookie of its own on the way in.</summary>
    public static bool Classroom(IReadOnlyDictionary<string, string> now, IReadOnlyDictionary<string, string> refused)
    {
        string[] google = ["SID", "__Secure-1PSID"], own = ["OSID", "__Secure-OSID"];
        return GoogleClassroom.IsSignedIn(now) && own.Any(now.ContainsKey) && Differ(now, refused, own.Concat(google));
    }
}
