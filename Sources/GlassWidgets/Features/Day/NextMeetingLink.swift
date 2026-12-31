import Foundation

/// Finds the video call in a calendar event. Invitations can come from anyone, so only https links
/// to a call page on a known service count; help pages, dial-in lists and lookalike hosts don't.
struct MeetingLink: Equatable {
    var url: URL
    var service: String

    static func find(url: URL?, location: String?, notes: String?) -> MeetingLink? {
        if let url, let link = check(url) { return link }
        for text in [location, notes] {
            if let text, let link = first(in: text) { return link }
        }
        return nil
    }

    static func first(in text: String) -> MeetingLink? {
        guard let detector = try? NSDataDetector(types: NSTextCheckingResult.CheckingType.link.rawValue) else { return nil }
        // Some calendars write notes as HTML.
        let text = String(text.prefix(40_000)).replacingOccurrences(of: "&amp;", with: "&")
        var found: MeetingLink?
        detector.enumerateMatches(in: text, range: NSRange(text.startIndex..., in: text)) { match, _, stop in
            guard let url = match?.url, let link = check(url) else { return }
            found = link
            stop.pointee = true
        }
        return found
    }

    static func check(_ url: URL, unwrap: Bool = true) -> MeetingLink? {
        guard var parts = URLComponents(url: url, resolvingAgainstBaseURL: false), let scheme = parts.scheme?.lowercased(),
              scheme == "https" || scheme == "http", parts.user == nil, parts.password == nil,
              parts.port == nil || parts.port == 443, let host = parts.host?.lowercased() else { return nil }

        // Outlook and Google wrap links in a redirect. The address inside is what gets checked and opened.
        if unwrap, let inner = wrapped(parts, host: host) { return check(inner, unwrap: false) }

        let path = parts.path
        func on(_ domains: String...) -> Bool { domains.contains { host == $0 || host.hasSuffix("." + $0) } }
        func under(_ prefixes: String...) -> Bool { prefixes.contains { path.hasPrefix($0) && path.count > $0.count } }

        let service: String
        if on("zoom.us", "zoomgov.com", "zoom.com"), under("/j/", "/my/", "/w/", "/s/", "/wc/", "/ejl/") {
            service = "Zoom"
        } else if host == "meet.google.com",
                  path.range(of: "^/([a-z]{3,4}-[a-z]{4}-[a-z]{3,4}|lookup/[A-Za-z0-9_-]+)/?$", options: .regularExpression) != nil {
            service = "Meet"
        } else if on("teams.microsoft.com", "teams.live.com", "teams.microsoft.us", "teams.cloud.microsoft"), under("/l/meetup-join/", "/meet/") {
            service = "Teams"
        } else if on("webex.com"), host != "help.webex.com", host != "www.webex.com",
                  under("/meet/", "/join/", "/wbxmjs/", "/webappng/") || path.hasSuffix("/j.php") {
            service = "Webex"
        } else if host == "app.slack.com", under("/huddle/") {
            service = "Slack huddle"
        } else if host == "facetime.apple.com", path == "/join" {
            service = "FaceTime"
        } else {
            return nil
        }
        parts.scheme = "https"
        return parts.url.map { MeetingLink(url: $0, service: service) }
    }

    private static func wrapped(_ parts: URLComponents, host: String) -> URL? {
        let names: [String]
        if host.hasSuffix(".safelinks.protection.outlook.com") { names = ["url"] }
        else if host == "www.google.com", parts.path == "/url" { names = ["q", "url"] }
        else { return nil }
        return parts.queryItems?.first { names.contains($0.name) }?.value.flatMap(URL.init(string:))
    }
}
