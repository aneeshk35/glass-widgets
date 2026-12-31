import Foundation

/// Plain web requests for widgets. Never logs addresses, headers or replies, keeps no cookies, and
/// doesn't carry keys along when a reply redirects to another site.
enum Net {
    struct Reply {
        var status: Int
        var data: Data
        var headers: [String: String]      // lowercased names
        var ok: Bool { (200..<300).contains(status) }
        var json: Any? { try? JSONSerialization.jsonObject(with: data) }
        var object: [String: Any]? { json as? [String: Any] }
        var text: String { String(decoding: data, as: UTF8.self) }
        func decode<T: Decodable>(_ type: T.Type) -> T? { try? JSONDecoder().decode(T.self, from: data) }
    }

    private static let session: URLSession = {
        let c = URLSessionConfiguration.ephemeral
        c.httpCookieStorage = nil
        c.httpShouldSetCookies = false
        c.requestCachePolicy = .reloadIgnoringLocalCacheData
        c.timeoutIntervalForRequest = 20
        // The one above restarts with every byte, so a reply that trickles in needs an end too.
        c.timeoutIntervalForResource = 120
        return URLSession(configuration: c)
    }()

    private final class SameHost: NSObject, URLSessionTaskDelegate {
        let keepsKeys: Bool
        init(keepsKeys: Bool) { self.keepsKeys = keepsKeys }
        func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
            completionHandler(Net.mayFollow(from: task.originalRequest?.url, to: request.url, keys: keepsKeys) ? request : nil)
        }
    }

    /// A redirect may only leave its server for https, only without keys, and not for this Mac. Otherwise a web address
    /// could make this call a program on this Mac.
    static func mayFollow(from: URL?, to: URL?, keys: Bool) -> Bool {
        guard let from, let to else { return false }
        func local(_ u: URL) -> Bool { ["localhost", "127.0.0.1", "::1", "[::1]"].contains(u.host?.lowercased() ?? "") }
        if to.scheme == "https" { return to.host == from.host || (!keys && (local(from) || !local(to))) }
        return !keys && to.scheme == from.scheme && to.host == from.host && to.port == from.port
    }

    /// nil when there's no connection. `body` is sent as JSON. Local tools (Ollama, Docker proxies) may use http.
    static func send(_ url: URL, method: String = "GET", headers: [String: String] = [:], body: Any? = nil,
                     timeout: TimeInterval = 20, limit: Int = 32 << 20) async -> Reply? {
        let local = ["127.0.0.1", "localhost", "::1"].contains(url.host ?? "")
        guard url.scheme == "https" || (url.scheme == "http" && local) else { return nil }
        var request = URLRequest(url: url, timeoutInterval: timeout)
        request.httpMethod = method
        request.setValue("application/json", forHTTPHeaderField: "Accept")
        request.setValue("GlassWidgets", forHTTPHeaderField: "User-Agent")
        if let body {
            guard JSONSerialization.isValidJSONObject(body), let data = try? JSONSerialization.data(withJSONObject: body) else { return nil }
            request.httpBody = data
            request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        }
        for (k, v) in headers { request.setValue(v, forHTTPHeaderField: k) }
        guard let (data, response) = try? await session.data(for: request, delegate: SameHost(keepsKeys: !headers.isEmpty)),
              let http = response as? HTTPURLResponse, data.count <= limit else { return nil }
        var fields: [String: String] = [:]
        for (k, v) in http.allHeaderFields { if let k = k as? String, let v = v as? String { fields[k.lowercased()] = v } }
        return Reply(status: http.statusCode, data: data, headers: fields)
    }
}

enum DateText {
    private static let fractional: ISO8601DateFormatter = {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return f
    }()
    private static let plain = ISO8601DateFormatter()

    static func parse(_ any: Any?) -> Date? {
        if let n = any as? NSNumber { let v = n.doubleValue; return Date(timeIntervalSince1970: v > 1e11 ? v / 1000 : v) }
        guard let s = any as? String else { return nil }
        return fractional.date(from: s) ?? plain.date(from: s)
    }

    /// "now", "4m", "3h", "2d": how long ago, or how long until, for narrow columns.
    static func short(_ date: Date, from now: Date = Date()) -> String {
        let s = Int(abs(now.timeIntervalSince(date)))
        if s < 60 { return "now" }
        if s < 3600 { return "\(s / 60)m" }
        if s < 86_400 { return "\(s / 3600)h" }
        return "\(s / 86_400)d"
    }
}
