using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GlassWidgets.Features.Ops;

/// <summary>
/// Which cloud accounts a new terminal window would use. Reads the config files the AWS, Google Cloud, Azure and
/// Kubernetes tools keep, and only again when one of them changed, with the environment variables that override them.
/// </summary>
public sealed class CloudContextStore : WidgetStore
{
    public CloudContextStore(bool sample) : base(sample, "cloudContext")
    {
        AwsProfile = Load("awsProfile", "default");
        if (sample)
            Info = new(new("acme-staging", ["default", "acme-staging"], new(CloudSignIn.Until, DateTime.UtcNow.AddHours(5.4))), new("work", "acme-analytics"), null, new("prod-us-east"));
    }

    public CloudInfo? Info { get; private set; }
    /// <summary>The files are there but couldn't be read for a while.</summary>
    public bool Unreadable { get; private set; }
    /// <summary>The AWS profile to show. "default" follows AWS_PROFILE when that's set.</summary>
    public string AwsProfile { get; private set; }
    // Only touched by Refresh.
    private List<string> _stamp = [];
    private int _failures;

    public override TimeSpan Interval => TimeSpan.FromSeconds(30);

    /// <summary>UI thread.</summary>
    public void SetAwsProfile(string name)
    {
        if (IsSample || name == AwsProfile) return;
        AwsProfile = name;
        Save("awsProfile", name);
        RefreshNow();
    }

    public override Task Refresh()
    {
        var profile = AwsProfile;
        var set = CloudVariables.ForNewWindows();
        try
        {
            var now = CloudFiles.Stamp(CloudPlaces.Real, set);
            now.Add(profile);
            now.Add($"{set}");
            if (_stamp.SequenceEqual(now)) return Task.CompletedTask;
            var read = CloudFiles.Read(CloudPlaces.Real, profile, set);
            (_stamp, _failures) = (now, 0);
            Publish(() => (Info, Unreadable) = (read, false));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Another program may be in the middle of writing one. What's shown stays for now, but not for good.
            _stamp = [];
            if (++_failures >= (Info == null ? 1 : 3)) Publish(() => (Info, Unreadable) = (null, true));
        }
        return Task.CompletedTask;
    }

    public override Glance Glance(DateTime now)
    {
        if (Info == null) return Unreadable ? new("", "can't be read", Art: new Art.Icon("warning")) : new("", "looking", Art: new Art.Icon("cloud"));
        var lines = Info.Lines(now);
        if (lines.FirstOrDefault(l => l.Production) is { } hot) return new("", OpsText.Clip(hot.Name, 26), Art: new Art.Icon("cloud"), Alert: true);
        if ((lines.FirstOrDefault(l => l.Id == "kube" && l.IsSet) ?? lines.FirstOrDefault(l => l.IsSet) ?? lines.FirstOrDefault()) is not { } line)
            return new("", "no cloud tools", Art: new Art.Icon("cloud"));
        // Only when AWS is the one shown: many people have an old sign-in they no longer use.
        var signedOut = line.Id == "aws" && line.DetailAlert;
        return new("", signedOut ? "AWS" + line.Detail[3..].ToLowerInvariant() : OpsText.Clip(line.Name, 26), Art: new Art.Icon("cloud"), Alert: signedOut);
    }
}

/// <summary>How an AWS profile is signed in. None: it doesn't use single sign-on. Renewing: the AWS tools fetch a new sign-in by themselves when it's used.</summary>
public enum CloudSignIn { None, SignedOut, Until, Renewing }
public sealed record CloudSession(CloudSignIn Kind, DateTime End = default);
/// <param name="FromVariable">The one AWS_PROFILE chooses.</param>
public sealed record CloudAws(string? Profile, List<string> Profiles, CloudSession Session, string? FromVariable = null);
public sealed record CloudGoogle(string Configuration, string? Project);
public sealed record CloudAzure(string? Subscription);
public sealed record CloudKube(string? Context);

/// <param name="DetailAlert">The detail, not the name, needs the person.</param>
public sealed record CloudLine(string Id, string Tool, string Name, string Detail, string? Full = null, bool IsSet = true, bool Production = false, bool DetailAlert = false)
{
    public string Help => Production ? $"{Full ?? Name} looks like production" : DetailAlert ? $"{Full ?? Name}\n{Detail}" : Full ?? Name;
}

public sealed record CloudInfo(CloudAws? Aws = null, CloudGoogle? Google = null, CloudAzure? Azure = null, CloudKube? Kube = null)
{
    public bool Empty => Aws == null && Google == null && Azure == null && Kube == null;

    public List<CloudLine> Lines(DateTime now)
    {
        var result = new List<CloudLine>();
        if (Kube != null)
            result.Add(new("kube", "K8s", Kube.Context is { } c ? ShortContext(c) : "No context", "Kubernetes", Kube.Context, Kube.Context != null, Kube.Context is { } k && IsProduction(k)));
        if (Aws != null)
        {
            var left = Aws.Session.End - now;
            var (detail, alert) = Aws.Session.Kind switch
            {
                CloudSignIn.SignedOut => ("AWS, signed out", true),
                CloudSignIn.Until when left <= TimeSpan.Zero => ("AWS, signed out", true),
                CloudSignIn.Until => (left.TotalSeconds < 60 ? "AWS, ends soon" : $"AWS, {DateText.Short(Aws.Session.End, now)} left", left.TotalMinutes < 10),
                CloudSignIn.Renewing => (left > TimeSpan.Zero ? "AWS, signed in" : "AWS, renews on use", false),
                _ => ("AWS", false),
            };
            result.Add(new("aws", "AWS", Aws.Profile ?? "No default profile", detail, null, Aws.Profile != null, Aws.Profile is { } p && IsProduction(p), alert));
        }
        if (Google != null)
            result.Add(new("gcloud", "Google", Google.Project ?? "No project", Google.Configuration == "default" ? "Google Cloud" : $"Google, {Google.Configuration}", null, Google.Project != null,
                (Google.Project is { } g && IsProduction(g)) || IsProduction(Google.Configuration)));
        if (Azure != null)
            result.Add(new("azure", "Azure", Azure.Subscription ?? "No subscription", "Azure", null, Azure.Subscription != null, Azure.Subscription is { } a && IsProduction(a)));
        return result;
    }

    /// <summary>The cluster's own name from the long ones Amazon and Google make up, which start with account numbers.</summary>
    internal static string ShortContext(string context)
    {
        if (context.StartsWith("arn:", StringComparison.Ordinal) && context.Contains('/')) return context[(context.LastIndexOf('/') + 1)..];
        var parts = context.Split('_', 4);
        return parts.Length == 4 && parts[0] == "gke" ? parts[3] : context;
    }

    /// <summary>"prod-eu" and "acme_production" are; "nonprod", "preprod" and "products-dev" aren't.</summary>
    internal static bool IsProduction(string name)
    {
        var s = Regex.Replace(name.ToLowerInvariant(), "(non|not|pre)[-_ ]?prod(uction)?", " ").Replace("production", "prod").Replace("product", " ");
        return s.Contains("prod") || Regex.IsMatch(s, @"(?<!\p{L})prd(?!\p{L})");
    }
}

/// <summary>The environment variables that decide which account a new terminal window uses.</summary>
public sealed record CloudVariables(string? AwsProfile = null, string? KubeConfig = null, string? GcloudConfiguration = null)
{
    /// <summary>What Windows gives new windows, not what this app was started with.</summary>
    public static CloudVariables ForNewWindows()
    {
        static string? Get(string name) =>
            (Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User) ?? Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine))?.Trim() is { Length: > 0 } v ? v : null;
        return new(Get("AWS_PROFILE"), Get("KUBECONFIG"), Get("CLOUDSDK_ACTIVE_CONFIG_NAME"));
    }

    /// <summary>The files KUBECONFIG names, or the usual one.</summary>
    internal List<string> KubeFiles(CloudPlaces places) => KubeConfig == null ? [Path.Combine(places.Kube, "config")]
        : [.. KubeConfig.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(f => f.Trim('"')).Where(Path.IsPathFullyQualified)];
}

/// <summary>The folders where each tool keeps its settings.</summary>
public sealed record CloudPlaces(string Aws, string Gcloud, string Azure, string Kube)
{
    public static CloudPlaces Real => In(AppPaths.Home, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
    public static CloudPlaces In(string home, string appData) =>
        new(Path.Combine(home, ".aws"), Path.Combine(appData, "gcloud"), Path.Combine(home, ".azure"), Path.Combine(home, ".kube"));
}

/// <summary>
/// Reads names out of the tools' files. Those files can hold keys and tokens too, so nothing but the fields below ever
/// leaves these functions, and .aws\credentials is never opened. Throws when a file is there but can't be read.
/// </summary>
internal static class CloudFiles
{
    private const int Small = 1 << 20;

    /// <summary>Changes whenever a file worth reading does.</summary>
    public static List<string> Stamp(CloudPlaces at, CloudVariables set)
    {
        List<string> paths = [Path.Combine(at.Aws, "config"), Path.Combine(at.Aws, "credentials"), Path.Combine(at.Gcloud, "active_config"), Path.Combine(at.Azure, "azureProfile.json"),
            .. set.KubeFiles(at), .. FilesIn(Path.Combine(at.Aws, "sso", "cache"), "*.json"), .. FilesIn(Path.Combine(at.Gcloud, "configurations"), "config_*")];
        return [.. paths.Select(p => new FileInfo(p)).Select(f => f.Exists ? $"{f.FullName} {f.Length} {f.LastWriteTimeUtc.Ticks}" : $"{f.FullName} -")];
    }

    private static IEnumerable<string> FilesIn(string dir, string pattern) =>
        Directory.Exists(dir) ? Directory.EnumerateFiles(dir, pattern).Order(StringComparer.Ordinal).Take(200) : [];

    public static CloudInfo Read(CloudPlaces at, string awsProfile, CloudVariables set) =>
        new(Aws(at.Aws, awsProfile, set.AwsProfile), Google(at.Gcloud, set.GcloudConfiguration), Azure(at.Azure), Kube(set.KubeFiles(at), set.KubeConfig != null));

    // ---- AWS

    private static CloudAws? Aws(string dir, string wanted, string? variable)
    {
        var text = Contents(Path.Combine(dir, "config"), Small);
        var hasKeys = File.Exists(Path.Combine(dir, "credentials"));
        if (text == null && !hasKeys) return null;
        var sections = Ini(text ?? "");

        var profiles = sections.Keys.Where(k => k == "default" || k.StartsWith("profile ", StringComparison.Ordinal)).Select(k => k == "default" ? k : k[8..]).ToHashSet();
        if (hasKeys) profiles.Add("default");
        // It may only be in the credentials file, which is never opened.
        if (variable != null) profiles.Add(variable);
        if (profiles.Count == 0) return null;
        List<string> sorted = [.. profiles.OrderBy(p => p == "default" ? 0 : 1).ThenBy(p => p, StringComparer.Ordinal)];
        if (wanted == "default") wanted = variable ?? wanted;
        if ((profiles.Contains(wanted) ? wanted : profiles.Contains("default") ? "default" : null) is not { } name) return new(null, sorted, new(CloudSignIn.None), variable);

        var section = sections.GetValueOrDefault(name == "default" ? name : "profile " + name) ?? [];
        var start = section.GetValueOrDefault("sso_start_url");
        if (section.GetValueOrDefault("sso_session") is { } session) start = sections.GetValueOrDefault("sso-session " + session)?.GetValueOrDefault("sso_start_url") ?? start;
        return new(name, sorted, start == null ? new(CloudSignIn.None) : SignIn(Path.Combine(dir, "sso", "cache"), start), variable);
    }

    private static CloudSession SignIn(string cache, string startUrl)
    {
        (DateTime End, bool Renews)? best = null;
        foreach (var file in FilesIn(cache, "*.json"))
        {
            if (Bytes(file, Small) is not { } data) continue;
            var entry = CachedSignIn(data);
            Array.Clear(data);
            // Files that register the app with AWS have no start address.
            if (entry.Start == null || !Same(entry.Start, startUrl) || AwsDate(entry.Expires) is not { } end) continue;
            if (best == null || end > best.Value.End) best = (end, entry.Renews);
        }
        return best is { } b ? new(b.Renews ? CloudSignIn.Renewing : CloudSignIn.Until, b.End) : new(CloudSignIn.SignedOut);

        static bool Same(string a, string b) => a.Trim('#', '/', ' ').Equals(b.Trim('#', '/', ' '), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The only parts of a cached sign-in this app decodes. The tokens beside them are skipped over.</summary>
    private static (string? Start, string? Expires, bool Renews) CachedSignIn(byte[] data)
    {
        string? start = null, expires = null;
        var renews = false;
        try
        {
            var r = new Utf8JsonReader(data);
            if (!r.Read() || r.TokenType != JsonTokenType.StartObject) return default;
            while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
            {
                bool isStart = r.ValueTextEquals("startUrl"), isEnd = r.ValueTextEquals("expiresAt");
                renews |= r.ValueTextEquals("refreshToken");      // whether it's there, never what it is
                r.Read();
                if (r.TokenType == JsonTokenType.String && isStart) start = r.GetString();
                else if (r.TokenType == JsonTokenType.String && isEnd) expires = r.GetString();
                else r.Skip();
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return default; }
        return (start, expires, renews);
    }

    /// <summary>Older AWS tools write "2026-01-31T10:00:00UTC".</summary>
    internal static DateTime? AwsDate(string? text) => DateText.Parse(text?.EndsWith("UTC", StringComparison.Ordinal) == true ? text[..^3] + "Z" : text);

    // ---- Google Cloud

    private static CloudGoogle? Google(string dir, string? variable)
    {
        var name = variable ?? Contents(Path.Combine(dir, "active_config"), 4096)?.Trim();
        // The name becomes part of a path.
        if (string.IsNullOrEmpty(name) || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return null;
        var project = Ini(Contents(Path.Combine(dir, "configurations", "config_" + name), Small) ?? "").GetValueOrDefault("core")?.GetValueOrDefault("project");
        return new(name, string.IsNullOrEmpty(project) ? null : project);
    }

    // ---- Azure

    /// <summary>The name of the chosen subscription. The accounts and tenants beside it stay in the file.</summary>
    private static CloudAzure? Azure(string dir)
    {
        if (Contents(Path.Combine(dir, "azureProfile.json"), Small) is not { } text) return null;
        var root = J.Parse(text);
        if (!root.IsObject) throw new IOException("half a file");
        return new(OpsText.Filled(root.Get("subscriptions").Items.FirstOrDefault(s => s.Get("isDefault").Bool == true).Get("name")));
    }

    // ---- Kubernetes

    /// <summary>The first file that names a current context decides, as in kubectl. `chosen` when a variable picked the files.</summary>
    private static CloudKube? Kube(List<string> files, bool chosen)
    {
        List<CloudKube> found = [.. files.Select(Kube).OfType<CloudKube>()];
        return found.FirstOrDefault(k => k.Context != null) ?? found.FirstOrDefault() ?? (chosen ? new CloudKube(null) : null);
    }

    /// <summary>Reads line by line and stops at the current context: kubectl writes it before the users' keys.</summary>
    private static CloudKube? Kube(string path)
    {
        if (!File.Exists(path)) return null;
        using var reader = new StreamReader(Open(path));
        for (long read = 0; read < 16 << 20 && reader.ReadLine() is { } line; read += line.Length + 1)
            if (ContextIn(line) is { } context) return new(context.Length == 0 ? null : context);
        return new(null);
    }

    /// <summary>The value of a top-level `current-context:` line, or null for any other line.</summary>
    internal static string? ContextIn(string line)
    {
        const string key = "current-context:";
        if (!line.StartsWith(key, StringComparison.Ordinal)) return null;
        var value = line[key.Length..].Trim();
        if (value.StartsWith('"') || value.StartsWith('\''))
        {
            var end = value.IndexOf(value[0], 1);
            return end < 0 ? value[1..] : value[1..end];
        }
        var comment = value.IndexOf(" #", StringComparison.Ordinal);
        if (comment >= 0) value = value[..comment].Trim();
        return value.StartsWith('#') ? "" : value;
    }

    // ---- Files

    /// <summary>Only the settings named here are kept, so an access key someone put in a config file isn't.</summary>
    private static readonly HashSet<string> Wanted = ["sso_start_url", "sso_session", "project"];

    internal static Dictionary<string, Dictionary<string, string>> Ini(string text)
    {
        var result = new Dictionary<string, Dictionary<string, string>>();
        var section = "";
        foreach (var raw in text.Split('\n', '\r'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (line[0] == '[' && line.IndexOf(']') is > 0 and var end)
            {
                section = string.Join(' ', line[1..end].Split(' ', StringSplitOptions.RemoveEmptyEntries)).Replace("\"", "");
                result.TryAdd(section, []);
            }
            // Indented lines belong to a setting this app doesn't read.
            else if (line.IndexOf('=') is > 0 and var eq && !char.IsWhiteSpace(raw[0]) && line[..eq].Trim() is var key && Wanted.Contains(key))
            {
                result.TryAdd(section, []);
                result[section][key] = line[(eq + 1)..].Trim();
            }
        }
        return result;
    }

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>At most `limit` bytes of a file, or null without one.</summary>
    private static byte[]? Bytes(string path, int limit)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var s = Open(path);
            var data = new byte[(int)Math.Min(limit, s.Length)];
            var n = s.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
            return n == data.Length ? data : data[..n];
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static string? Contents(string path, int limit)
    {
        if (Bytes(path, limit) is not { } data) return null;
        // Notepad and PowerShell may have started the file with a mark for its encoding.
        using var reader = new StreamReader(new MemoryStream(data), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
