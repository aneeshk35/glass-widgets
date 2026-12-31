import AppKit
import Security
import SQLite3

/// What the person chose on the Accounts page. No cookies, no names of classes.
struct SchoolConnection: Codable, Equatable {
    /// The browser and the profile folder ("Profile 2") the school account is in.
    var browserID: String
    var profile: String
    var profileName: String
    /// "https://hac.example.org/HomeAccess", or nil when the school has none.
    var home: String?
    var classroom: Classroom
    /// Fingerprint of the school Google account's address, once it's known. A profile can be signed in to several.
    var account: String?

    enum Classroom: String, Codable {
        case off
        /// From the site, with the browser's sign-in.
        case direct
        /// Due dates only, from the class calendars in Calendar.
        case calendars
    }

    /// Whether the browser's saved sign-ins are needed at all.
    var usesSignIns: Bool { home != nil || classroom == .direct }

    var browser: ChromiumBrowser? { ChromiumBrowser.with(bundleID: browserID) }
}

extension SchoolConnection {
    /// `classroom` used to be yes or no, and yes meant the class calendars. Reading the site with the
    /// Google sign-in still has to be chosen.
    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        let way: Classroom
        if let old = try? c.decode(Bool.self, forKey: .classroom) { way = old ? .calendars : .off } else { way = try c.decode(Classroom.self, forKey: .classroom) }
        self.init(browserID: try c.decode(String.self, forKey: .browserID), profile: try c.decode(String.self, forKey: .profile),
                  profileName: try c.decode(String.self, forKey: .profileName), home: try c.decodeIfPresent(String.self, forKey: .home),
                  classroom: way, account: try c.decodeIfPresent(String.self, forKey: .account))
    }
}

/// A browser profile the person can pick.
struct SchoolProfile: Equatable, Identifiable {
    var browser: ChromiumBrowser
    var folder: String
    var name: String
    var email: String
    /// Set for accounts a school or company runs.
    var domain: String?
    var id: String { browser.bundleID + "|" + folder }

    /// "Sam (school.org)"
    var title: String {
        let place = domain ?? email.split(separator: "@").last.map(String.init) ?? ""
        return (name.isEmpty ? folder : name) + (place.isEmpty ? "" : " (\(place))")
    }
}

/// The school's browser profile: which ones there are, and opening pages in one.
enum SchoolChrome {
    private static let personal: Set<String> = ["gmail.com", "googlemail.com", "outlook.com", "hotmail.com", "icloud.com", "yahoo.com", "me.com", "live.com"]

    static func isPersonal(_ email: String) -> Bool {
        email.lowercased().split(separator: "@").last.map { personal.contains(String($0)) } ?? true
    }

    /// Names only, from each browser's own list. Reads no cookies.
    static func profiles() -> [SchoolProfile] {
        ChromiumBrowser.all.filter(\.isInstalled).flatMap { browser -> [SchoolProfile] in
            guard let data = try? Data(contentsOf: browser.dataDirectory.appendingPathComponent("Local State")) else { return [] }
            return profiles(localState: data, browser: browser).filter { exists($0.browser, $0.folder) }
        }
    }

    static func profiles(localState data: Data, browser: ChromiumBrowser) -> [SchoolProfile] {
        let root = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
        let cache = (root?["profile"] as? [String: Any])?["info_cache"] as? [String: Any] ?? [:]
        return ChromeCookies.profiles(localState: data).compactMap { folder in
            guard let info = cache[folder] as? [String: Any] else { return nil }
            let hosted = info["hosted_domain"] as? String ?? ""
            return SchoolProfile(browser: browser, folder: folder, name: info["name"] as? String ?? "", email: info["user_name"] as? String ?? "",
                                 domain: hosted.contains(".") ? hosted : nil)
        }
    }

    /// The likeliest school profile: one a school runs, then one that has used Classroom or Home Access.
    static func suggested(_ profiles: [SchoolProfile], hosts: (SchoolProfile) -> [String]) -> SchoolProfile? {
        func score(_ p: SchoolProfile) -> Int {
            let found = hosts(p), place = (p.domain ?? p.email).lowercased()
            return (p.domain != nil ? 4 : 0) + (!p.email.isEmpty && !isPersonal(p.email) ? 2 : 0)
                + (place.hasSuffix(".edu") || place.contains("k12") || place.contains("isd") || place.contains("school") || place.contains("student") ? 3 : 0)
                + (found.contains("classroom.google.com") ? 3 : 0) + (found.contains { looksLikeHome($0) > 0 } ? 4 : 0)
        }
        return profiles.max { score($0) < score($1) }
    }

    static func exists(_ browser: ChromiumBrowser, _ folder: String) -> Bool {
        guard !folder.isEmpty, !folder.contains("/"), !folder.contains("..") else { return false }
        var isFolder: ObjCBool = false
        return FileManager.default.fileExists(atPath: browser.dataDirectory.appendingPathComponent(folder).path, isDirectory: &isFolder) && isFolder.boolValue
    }

    /// Opens a page in one particular profile. macOS can only hand a link to an app, not to a
    /// profile, so this starts the browser with the profile named. When it's already running, that
    /// second copy passes the request to the first and quits at once. Main thread.
    static func open(_ url: URL, in connection: SchoolConnection) {
        guard url.scheme == "https" else { return }
        guard let browser = connection.browser, let app = NSWorkspace.shared.urlForApplication(withBundleIdentifier: browser.bundleID),
              // A folder that's gone would make the browser create a new, empty profile.
              exists(browser, connection.profile) else { OpenIn.url(url); return }
        let running = NSRunningApplication.runningApplications(withBundleIdentifier: browser.bundleID).first { !$0.isTerminated }
        let c = NSWorkspace.OpenConfiguration()
        c.createsNewApplicationInstance = true
        c.arguments = ["--profile-directory=\(connection.profile)", url.absoluteString]
        NSWorkspace.shared.openApplication(at: app, configuration: c) { _, error in
            DispatchQueue.main.async {
                if error != nil { OpenIn.url(url); return }
                // The helper copy took the focus with it when it quit.
                DispatchQueue.main.asyncAfter(deadline: .now() + 0.6) { _ = running?.activate() }
            }
        }
    }

    // MARK: Finding the school's address

    /// Which school sites a profile has cookies for. Only names that could be one are asked for, and
    /// their values stay encrypted and unread.
    static func hosts(_ browser: ChromiumBrowser, profile: String) -> [String] {
        ChromeCookies.cookieFile(browser, profile: profile).map(hosts(in:)) ?? []
    }

    private static let hostQuery = """
        SELECT DISTINCT host_key FROM cookies WHERE host_key IN ('classroom.google.com', '.classroom.google.com')
        OR host_key LIKE '%hac%' OR host_key LIKE '%homeaccess%' OR host_key LIKE '%home-access%' OR host_key LIKE '%eschool%'
        """

    static func hosts(in db: URL) -> [String] {
        let fm = FileManager.default
        let dir = fm.temporaryDirectory.appendingPathComponent("gw-\(UUID().uuidString)", isDirectory: true)
        guard (try? fm.createDirectory(at: dir, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])) != nil else { return [] }
        defer { try? fm.removeItem(at: dir) }
        let copy = dir.appendingPathComponent("Cookies")
        guard (try? fm.copyItem(at: db, to: copy)) != nil else { return [] }
        for suffix in ["-journal", "-wal"] where fm.fileExists(atPath: db.path + suffix) {
            try? fm.copyItem(atPath: db.path + suffix, toPath: copy.path + suffix)
        }
        var handle: OpaquePointer?, stmt: OpaquePointer?
        defer { sqlite3_finalize(stmt); sqlite3_close(handle) }
        guard sqlite3_open_v2(copy.path, &handle, SQLITE_OPEN_READWRITE, nil) == SQLITE_OK,
              sqlite3_prepare_v2(handle, Self.hostQuery, -1, &stmt, nil) == SQLITE_OK else { return [] }
        var out = Set<String>()
        while sqlite3_step(stmt) == SQLITE_ROW {
            guard let c = sqlite3_column_text(stmt, 0) else { continue }
            let host = String(cString: c)
            out.insert(host.hasPrefix(".") ? String(host.dropFirst()) : host)
        }
        return out.sorted()
    }

    /// How much a host name looks like a Home Access Center site; 0 is not at all.
    static func looksLikeHome(_ host: String) -> Int {
        let labels = host.lowercased().split(separator: ".").map(String.init)
        guard labels.count >= 3 else { return 0 }
        let own = labels.dropLast(2).joined(separator: ".")
        if own.contains("homeaccess") || own.contains("home-access") { return 5 }
        if labels.dropLast(2).contains(where: { $0 == "hac" || $0.hasPrefix("hac-") || $0.hasSuffix("-hac") || $0.range(of: #"^hac[0-9]*$"#, options: .regularExpression) != nil }) { return 4 }
        // eSchoolPLUS sites hosted by PowerSchool itself.
        if host.hasSuffix(".eschoolplus.powerschool.com") || own.contains("eschool") { return 3 }
        return 0
    }

    /// The likeliest first: sites that end like the school account's own address, then by name.
    static func homeSuggestions(_ hosts: [String], domain: String? = nil) -> [String] {
        let own = (domain ?? "").lowercased().split(separator: ".").reversed()
        func score(_ host: String) -> (Int, Int) {
            let near = zip(host.lowercased().split(separator: ".").reversed(), own).prefix { $0 == $1 }.count
            return (near > 1 ? near : 0, looksLikeHome(host))
        }
        return hosts.filter { looksLikeHome($0) > 0 }.sorted { score($0) == score($1) ? $0 < $1 : score($0) > score($1) }.prefix(3).map { $0 }
    }
}

extension SchoolChrome {
    enum QuietKey: Equatable { case key(Data), needsAllow, busy, missing }

    /// The browser's cookie key without ever showing macOS's question, for the regular checks.
    static func quietKey(_ browser: ChromiumBrowser) -> QuietKey {
        let query: [CFString: Any] = [kSecClass: kSecClassGenericPassword, kSecAttrService: browser.keychainService,
                                      kSecAttrAccount: browser.keychainAccount, kSecReturnData: true, kSecMatchLimit: kSecMatchLimitOne]
        var item: CFTypeRef?
        guard let status = Keychain.quietly({ SecItemCopyMatching(query as CFDictionary, &item) }) else { return .busy }
        switch status {
        case errSecSuccess: return (item as? Data).flatMap { $0.isEmpty ? nil : ChromeCookies.deriveKey($0) }.map(QuietKey.key) ?? .missing
        case errSecItemNotFound: return .missing
        default: return .needsAllow
        }
    }
}

/// Read-only requests to one site with that site's own cookies. Always https, and a redirect to any
/// other host stops there. Pages are fetched with GET; the one thing that can be posted is a
/// `ClassroomCall`, and those only read.
final class SchoolSite: NSObject, URLSessionTaskDelegate {
    enum Reply {
        case page(status: Int, path: String, body: Data)
        /// The site sent us somewhere else, which for these sites means signing in.
        case elsewhere
        case offline
    }

    let host: String
    private let agent: String
    private let note: (String) -> Void
    private let lock = NSLock()
    private var jar: [String: String]
    /// Cookies the site renewed during these requests, for the next check. In memory only.
    private(set) var renewed: [String: String] = [:]

    private static let limit = 12 << 20
    private static let session: URLSession = {
        let c = URLSessionConfiguration.ephemeral
        c.httpCookieStorage = nil
        c.httpShouldSetCookies = false
        c.urlCache = nil
        c.timeoutIntervalForRequest = 25
        c.timeoutIntervalForResource = 60
        return URLSession(configuration: c)
    }()

    init(host: String, cookies: [String: String], agent: String, note: @escaping (String) -> Void) {
        self.host = host; jar = cookies; self.agent = agent; self.note = note
    }

    func get(_ url: URL, label: String) async -> Reply { await send(signed(URLRequest(url: url)), label) }

    /// Asks Classroom's data service one of its two questions.
    func ask(_ call: ClassroomCall, _ url: URL, _ body: Data) async -> Reply {
        guard host == GoogleClassroom.host, url.path.hasSuffix("/data/batchexecute"),
              URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems?.first(where: { $0.name == "rpcids" })?.value == call.rawValue else { return .elsewhere }
        var r = signed(URLRequest(url: url))
        r.httpMethod = "POST"
        r.httpBody = body
        r.setValue("*/*", forHTTPHeaderField: "Accept")
        r.setValue("application/x-www-form-urlencoded;charset=UTF-8", forHTTPHeaderField: "Content-Type")
        r.setValue("https://\(host)", forHTTPHeaderField: "Origin")
        r.setValue("https://\(host)/", forHTTPHeaderField: "Referer")
        r.setValue("1", forHTTPHeaderField: "X-Same-Domain")
        return await send(r, "classroom \(call)")
    }

    private func send(_ request: URLRequest, _ label: String) async -> Reply {
        guard let url = request.url, url.scheme == "https", url.host?.lowercased() == host else { return .elsewhere }
        do {
            let (data, response) = try await Self.session.data(for: request, delegate: self)
            guard let http = response as? HTTPURLResponse, data.count <= Self.limit else { return .offline }
            keep(http)
            if (300..<400).contains(http.statusCode) {
                note("\(label): \(http.statusCode) to another site")
                return .elsewhere
            }
            note("\(label): \(http.statusCode), \(data.count) bytes\(http.url?.path == url.path ? "" : ", redirected")")
            return .page(status: http.statusCode, path: http.url?.path ?? url.path, body: data)
        } catch {
            note("\(label): no reply (\((error as NSError).domain) \((error as NSError).code))")
            return .offline
        }
    }

    private func signed(_ request: URLRequest) -> URLRequest {
        var r = request
        r.httpMethod = "GET"
        r.httpBody = nil
        r.httpShouldHandleCookies = false
        lock.lock()
        let cookies = jar.sorted { $0.key < $1.key }.map { "\($0.key)=\($0.value)" }.joined(separator: "; ")
        lock.unlock()
        r.setValue(cookies, forHTTPHeaderField: "Cookie")
        r.setValue(agent, forHTTPHeaderField: "User-Agent")
        r.setValue("text/html,application/xhtml+xml;q=0.9,*/*;q=0.8", forHTTPHeaderField: "Accept")
        r.setValue("en-US,en;q=0.9", forHTTPHeaderField: "Accept-Language")
        return r
    }

    /// Where a redirect may go: the same host and port over https, or nowhere.
    static func allowed(_ target: URL?, from origin: URL?) -> URL? {
        guard let target, let origin, var c = URLComponents(url: target, resolvingAgainstBaseURL: true),
              c.host?.lowercased() == origin.host?.lowercased(), c.user == nil, c.password == nil else { return nil }
        // Sites behind a proxy sometimes name themselves with http. Ask over https all the same.
        if c.scheme == "http", c.port == nil || c.port == 80 { c.scheme = "https"; c.port = origin.port }
        guard c.scheme == "https", (c.port ?? 443) == (origin.port ?? 443) else { return nil }
        return c.url
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
        keep(response)
        // A question that's sent elsewhere isn't asked again there.
        guard task.originalRequest?.httpMethod == "GET" else { completionHandler(nil); return }
        guard let url = Self.allowed(request.url, from: task.originalRequest?.url) else { completionHandler(nil); return }
        completionHandler(signed(URLRequest(url: url)))
    }

    /// Home Access hands out a fresh sign-in ticket halfway through its life. Chrome's copy doesn't
    /// see the one sent here, so it has to be used here or the sign-in would run out anyway.
    private func keep(_ response: HTTPURLResponse) {
        guard let url = response.url, let fields = response.allHeaderFields as? [String: String] else { return }
        let fresh = HTTPCookie.cookies(withResponseHeaderFields: fields, for: url)
        lock.lock()
        defer { lock.unlock() }
        for c in fresh where jar[c.name] != nil && !c.value.isEmpty && (c.expiresDate ?? .distantFuture) > Date()
            && c.value.unicodeScalars.allSatisfy({ $0.value >= 0x20 && $0.value < 0x7F && $0 != ";" }) {
            jar[c.name] = c.value
            renewed[c.name] = c.value
        }
    }
}

/// A plain record of the last checks, so one that comes back empty can be explained: status codes,
/// sizes and counts. Never titles, class names, grades, addresses or cookies.
enum SchoolLog {
    static let url = AppEnv.supportDirectory.appendingPathComponent("school-check.log")
    private static let lock = NSLock()
    /// The self-test's made-up checks don't belong in it.
    static var paused = false

    static func note(_ line: String) {
        guard !paused else { return }
        lock.lock()
        defer { lock.unlock() }
        let stamp = Date().formatted(.iso8601)
        var lines = ((try? String(contentsOf: url, encoding: .utf8)) ?? "").split(separator: "\n").map(String.init)
        lines.append("\(stamp) \(line)")
        SchoolFile.write(Data((lines.suffix(300).joined(separator: "\n") + "\n").utf8), to: url)
    }
}

/// Files only this Mac account can read, from the moment they exist.
enum SchoolFile {
    static let cache = AppEnv.supportDirectory.appendingPathComponent("school-cache.json")

    @discardableResult
    static func write(_ data: Data, to url: URL) -> Bool {
        let temp = url.deletingLastPathComponent().appendingPathComponent(".\(url.lastPathComponent).\(UUID().uuidString.prefix(8))")
        guard FileManager.default.createFile(atPath: temp.path, contents: data, attributes: [.posixPermissions: 0o600]) else { return false }
        if rename(temp.path, url.path) == 0 { return true }
        try? FileManager.default.removeItem(at: temp)
        return false
    }

    static func load(_ url: URL) -> SchoolSnapshot? {
        (try? Data(contentsOf: url)).flatMap { try? JSONDecoder().decode(SchoolSnapshot.self, from: $0) }
    }
}
