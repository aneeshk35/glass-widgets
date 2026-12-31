using System.Text.RegularExpressions;

namespace GlassWidgets.Features.Day;

/// <summary>
/// The video call in a calendar event. Invitations can come from anyone, so only https links to a call page on a known
/// service count; help pages, dial-in lists and lookalike hosts don't.
/// </summary>
public sealed partial record MeetingLink(string Url, string Service)
{
    /// <summary>From an event's own link fields, then its location, then its notes.</summary>
    public static MeetingLink? Find(IEnumerable<string> links, string? location, string? notes) =>
        links.Select(l => Check(l)).FirstOrDefault(l => l != null) ?? First(location) ?? First(notes);

    public static MeetingLink? First(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        // Some calendars write notes as HTML.
        text = (text.Length > 40_000 ? text[..40_000] : text).Replace("&amp;", "&");
        try
        {
            foreach (Match m in Address().Matches(text))
            {
                var url = m.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '}', '*', '_', '\'');
                if (Check(url.Contains("://") ? url : "https://" + url) is { } link) return link;
            }
        }
        catch (RegexMatchTimeoutException) { }
        return null;
    }

    [GeneratedRegex(@"(?<![\p{L}\p{N}.\-@])(?:https?://)?(?:[a-z0-9-]+\.)+[a-z]{2,20}(?::[0-9]+)?/[^\s<>""\\^`{|}]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Address();

    [GeneratedRegex("^/([a-z]{3,4}-[a-z]{4}-[a-z]{3,4}|lookup/[A-Za-z0-9_-]+)/?$")]
    private static partial Regex MeetPath();

    public static MeetingLink? Check(string? url, bool unwrap = true)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http") || u.UserInfo.Length > 0 || !(u.IsDefaultPort || u.Port == 443)) return null;
        var host = u.IdnHost.ToLowerInvariant();

        // Outlook and Google wrap links in a redirect. The address inside is what gets checked and opened.
        if (unwrap && Wrapped(u, host) is { } inner) return Check(inner, false);

        var path = u.AbsolutePath;
        bool On(params ReadOnlySpan<string> domains) { foreach (var d in domains) if (host == d || host.EndsWith("." + d, StringComparison.Ordinal)) return true; return false; }
        bool Under(params ReadOnlySpan<string> starts) { foreach (var s in starts) if (path.StartsWith(s, StringComparison.Ordinal) && path.Length > s.Length) return true; return false; }

        string? service = null;
        if (On("zoom.us", "zoomgov.com", "zoom.com")) service = Under("/j/", "/my/", "/w/", "/s/", "/wc/", "/ejl/") ? "Zoom" : null;
        else if (host == "meet.google.com") service = MeetPath().IsMatch(path) ? "Meet" : null;
        else if (On("teams.microsoft.com", "teams.live.com", "teams.microsoft.us", "teams.cloud.microsoft")) service = Under("/l/meetup-join/", "/meet/") ? "Teams" : null;
        else if (On("webex.com") && host is not ("help.webex.com" or "www.webex.com")) service = Under("/meet/", "/join/", "/wbxmjs/", "/webappng/") || path.EndsWith("/j.php", StringComparison.Ordinal) ? "Webex" : null;
        else if (host == "app.slack.com") service = Under("/huddle/") ? "Slack huddle" : null;
        else if (host == "facetime.apple.com") service = path == "/join" ? "FaceTime" : null;
        return service == null ? null : new(u.Scheme == "https" ? u.AbsoluteUri : new UriBuilder(u) { Scheme = "https", Port = -1 }.Uri.AbsoluteUri, service);
    }

    private static string? Wrapped(Uri u, string host)
    {
        string[] names;
        if (host.EndsWith(".safelinks.protection.outlook.com", StringComparison.Ordinal)) names = ["url"];
        else if (host == "www.google.com" && u.AbsolutePath == "/url") names = ["q", "url"];
        else return null;
        foreach (var part in u.Query.TrimStart('?').Split('&'))
            if (part.IndexOf('=') is var i and > 0 && names.Contains(part[..i])) return Uri.UnescapeDataString(part[(i + 1)..].Replace('+', ' '));
        return "";      // a redirect to nowhere we can read isn't a call
    }
}
