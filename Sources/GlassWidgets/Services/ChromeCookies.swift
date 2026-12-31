import AppKit
import CommonCrypto
import Foundation
import CryptoKit
import Security
import SQLite3

/// A Chromium browser whose sign-ins Glass Widgets can use.
struct ChromiumBrowser: Equatable {
    var name: String
    var bundleID: String
    /// Under ~/Library/Application Support.
    var dataPath: String
    /// The Keychain item the browser keeps its cookie key in.
    var keychainService: String
    var keychainAccount: String

    static let all: [ChromiumBrowser] = [
        .init(name: "Chrome", bundleID: "com.google.Chrome", dataPath: "Google/Chrome",
              keychainService: "Chrome Safe Storage", keychainAccount: "Chrome"),
        .init(name: "Comet", bundleID: "ai.perplexity.comet", dataPath: "Comet",
              keychainService: "Comet Safe Storage", keychainAccount: "Comet"),
        .init(name: "Brave", bundleID: "com.brave.Browser", dataPath: "BraveSoftware/Brave-Browser",
              keychainService: "Brave Safe Storage", keychainAccount: "Brave"),
        .init(name: "Arc", bundleID: "company.thebrowser.Browser", dataPath: "Arc/User Data",
              keychainService: "Arc Safe Storage", keychainAccount: "Arc"),
        .init(name: "Edge", bundleID: "com.microsoft.edgemac", dataPath: "Microsoft Edge",
              keychainService: "Microsoft Edge Safe Storage", keychainAccount: "Microsoft Edge"),
    ]

    var dataDirectory: URL {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent(dataPath, isDirectory: true)
    }

    var isInstalled: Bool {
        FileManager.default.fileExists(atPath: dataDirectory.appendingPathComponent("Local State").path)
    }

    static func with(bundleID: String?) -> ChromiumBrowser? { all.first { $0.bundleID == bundleID } }

    /// The default browser when it's one of these, else the first one that's installed.
    static func preferred() -> ChromiumBrowser? {
        let defaultID = NSWorkspace.shared.urlForApplication(toOpen: URL(string: "https://example.com")!)
            .flatMap { Bundle(url: $0)?.bundleIdentifier }
        if let b = with(bundleID: defaultID), b.isInstalled { return b }
        return all.first(where: \.isInstalled)
    }

    /// "Mozilla/5.0 … Chrome/131.0.0.0 Safari/537.36", with the installed version, so requests
    /// look like the browser whose cookies they carry.
    var userAgent: String {
        let app = NSWorkspace.shared.urlForApplication(withBundleIdentifier: bundleID)
        let version = app.flatMap { Bundle(url: $0)?.infoDictionary?["CFBundleShortVersionString"] as? String }
        let major = version?.split(separator: ".").first.map(String.init) ?? "131"
        return "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/\(major).0.0.0 Safari/537.36"
    }
}

/// Reads the browser's own cookies for claude.ai, chatgpt.com, grok.com and cursor.com, so usage can be read
/// with the sign-ins already in the browser.
///
/// Chromium on macOS encrypts cookie values with AES-128-CBC; the key is derived from a password in
/// the login Keychain ("Chrome Safe Storage"). Reading that item shows macOS's own prompt, so the
/// person decides. Only cookies for the hosts asked for are ever decrypted. The key and the cookie
/// values live in memory only and are never logged or saved.
enum ChromeCookies {
    enum Failure: Error, Equatable {
        case notInstalled
        /// The person clicked Deny (or cancelled).
        case denied
        /// The browser hasn't stored its key yet (it has never been opened).
        case missing
        /// The Keychain is locked, e.g. the screen is locked. Worth trying again later.
        case locked
        case unreadable
    }

    /// Reads the browser's Keychain password and derives the cookie key. macOS may ask the person only with
    /// `ask`, after a click; without it, needing to ask counts as denied.
    static func key(for browser: ChromiumBrowser, ask: Bool) -> Result<Data, Failure> {
        guard browser.isInstalled else { return .failure(.notInstalled) }
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: browser.keychainService,
            kSecAttrAccount as String: browser.keychainAccount,
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne,
        ]
        var item: CFTypeRef?
        let status: OSStatus
        if ask {
            Keychain.gate.lock()
            status = SecItemCopyMatching(query as CFDictionary, &item)
            Keychain.gate.unlock()
        } else {
            guard let quiet = Keychain.quietly({ SecItemCopyMatching(query as CFDictionary, &item) }) else { return .failure(.locked) }
            status = quiet == errSecInteractionNotAllowed ? errSecAuthFailed : quiet
        }
        switch status {
        case errSecSuccess: break
        case errSecAuthFailed, errSecUserCanceled: return .failure(.denied)
        case errSecItemNotFound: return .failure(.missing)
        case errSecInteractionNotAllowed: return .failure(.locked)
        default: return .failure(.unreadable)
        }
        guard let password = item as? Data, !password.isEmpty, let key = deriveKey(password) else {
            return .failure(.unreadable)
        }
        return .success(key)
    }

    static func deriveKey(_ password: Data) -> Data? {
        let salt = Array("saltysalt".utf8)
        var key = [UInt8](repeating: 0, count: kCCKeySizeAES128)
        let status = password.withUnsafeBytes { pw in
            CCKeyDerivationPBKDF(CCPBKDFAlgorithm(kCCPBKDF2),
                                 pw.baseAddress?.assumingMemoryBound(to: Int8.self), password.count,
                                 salt, salt.count, CCPseudoRandomAlgorithm(kCCPRFHmacAlgSHA1), 1003,
                                 &key, key.count)
        }
        return status == kCCSuccess ? Data(key) : nil
    }

    enum Jar: Equatable {
        /// Signed in: the cookies to send, name → value.
        case signedIn([String: String])
        /// Every profile was read and none is signed in.
        case noSession
        /// A profile couldn't be read (the browser was writing it, say), so it's unknown.
        case readFailed
        /// The sign-in is there but wouldn't decrypt: the key is wrong or out of date.
        case undecryptable
    }

    /// For each domain, the cookies of the first profile (last used first) that's signed in to it.
    /// Each profile's cookie file is read once for all domains.
    static func jars(domains: [String], isSession: [String: (String) -> Bool],
                     browser: ChromiumBrowser, key: Data) -> [String: Jar] {
        var result: [String: Jar] = [:]
        var failed = false
        var locked: Set<String> = []
        let found = profiles(browser)
        UsageCheckLog.note("cookies: \(browser.name) profiles \(found)")
        for profile in found {
            let pending = domains.filter { result[$0] == nil }
            if pending.isEmpty { break }
            guard let db = cookieFile(browser, profile: profile) else {
                let base = browser.dataDirectory.appendingPathComponent(profile)
                let why = ["Cookies", "Network/Cookies"].map { rel -> String in
                    let path = base.appendingPathComponent(rel).path
                    var st = stat()
                    return stat(path, &st) == 0 ? "\(rel) exists" : "\(rel) errno \(errno)"
                }
                UsageCheckLog.note("cookies: \(profile): no cookie file (\(why.joined(separator: ", ")))")
                continue
            }
            var stats = ReadStats()
            guard let byDomain = read(db, domains: pending, key: key, stats: &stats) else {
                UsageCheckLog.note("cookies: \(profile): couldn't read (\(stats.error ?? "unknown"))")
                failed = true
                continue
            }
            UsageCheckLog.note("cookies: \(profile) (\(db.lastPathComponent == "Cookies" && db.deletingLastPathComponent().lastPathComponent == "Network" ? "Network/" : "")Cookies, v\(stats.version)): rows \(stats.rows), expired \(stats.expired), undecryptable \(stats.undecryptable) \(stats.prefixes.sorted()), unsafe \(stats.unsafe)")
            for domain in pending {
                let jar = byDomain[domain] ?? [:]
                let signedIn = isSession[domain].map { test in jar.keys.contains(where: test) } ?? false
                UsageCheckLog.note("cookies: \(profile) \(domain): \(jar.count) cookies, session \(signedIn ? "yes" : "no"), names \(jar.keys.sorted())")
                if signedIn {
                    result[domain] = .signedIn(jar)
                } else if let test = isSession[domain], stats.dropped[domain]?.contains(where: test) == true {
                    UsageCheckLog.note("cookies: \(profile) \(domain): sign-in present but couldn't be decrypted")
                    locked.insert(domain)
                }
            }
        }
        for domain in domains where result[domain] == nil {
            result[domain] = locked.contains(domain) ? .undecryptable : failed ? .readFailed : .noSession
        }
        return result
    }

    /// Newer Chromium keeps cookies in "<profile>/Network/Cookies"; older ones in "<profile>/Cookies".
    static func cookieFile(_ browser: ChromiumBrowser, profile: String) -> URL? {
        let base = browser.dataDirectory.appendingPathComponent(profile, isDirectory: true)
        let candidates = [base.appendingPathComponent("Network/Cookies"), base.appendingPathComponent("Cookies")]
        let fm = FileManager.default
        let existing = candidates.filter { fm.fileExists(atPath: $0.path) }
        // Both can exist after a migration; the one written to last is the live one.
        return existing.max { a, b in
            let da = (try? fm.attributesOfItem(atPath: a.path)[.modificationDate] as? Date) ?? .distantPast
            let db = (try? fm.attributesOfItem(atPath: b.path)[.modificationDate] as? Date) ?? .distantPast
            return da < db
        }
    }

    /// What a read saw, for the check log. Counts and short labels only.
    struct ReadStats {
        var version = 0
        var rows = 0
        var expired = 0
        var undecryptable = 0
        var unsafe = 0
        var prefixes: Set<String> = []
        var error: String?
        /// Names (never values) of rows that wouldn't decrypt or weren't header-safe, per domain.
        var dropped: [String: Set<String>] = [:]
    }

    /// Profile folders, the last used first ("Default", "Profile 1", …).
    static func profiles(_ browser: ChromiumBrowser) -> [String] {
        let fm = FileManager.default
        let dir = browser.dataDirectory
        var names: [String] = []
        do {
            names = profiles(localState: try Data(contentsOf: dir.appendingPathComponent("Local State")))
        } catch {
            UsageCheckLog.note("cookies: Local State unreadable (\(Self.describe(error)))")
        }
        // Also any profile folder on disk with a cookie file, in case Local State is out of date.
        do {
            let folders = try fm.contentsOfDirectory(atPath: dir.path).sorted()
            let withCookies = folders.filter { name in
                !name.hasPrefix(".") && !name.contains("/") && cookieFile(browser, profile: name) != nil
            }
            UsageCheckLog.note("cookies: \(folders.count) items in \(browser.name)'s folder, cookie files in \(withCookies)")
            for name in withCookies where !names.contains(name) { names.append(name) }
        } catch {
            UsageCheckLog.note("cookies: \(browser.name)'s folder unreadable (\(Self.describe(error)))")
        }
        return names.isEmpty ? ["Default"] : names
    }

    /// True when the browser's folder is there but macOS won't let this app look inside.
    static func folderBlocked(_ browser: ChromiumBrowser) -> Bool {
        let path = browser.dataDirectory.path
        guard let dir = opendir(path) else { return errno == EPERM || errno == EACCES }
        closedir(dir)
        return false
    }

    /// "NSCocoaErrorDomain 257 / POSIX 1": enough to tell missing from not allowed.
    static func describe(_ error: Error) -> String {
        let e = error as NSError
        var text = "\(e.domain) \(e.code)"
        if let under = e.userInfo[NSUnderlyingErrorKey] as? NSError { text += " / \(under.domain) \(under.code)" }
        return text
    }

    static func profiles(localState data: Data) -> [String] {
        let root = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
        let profile = root?["profile"] as? [String: Any]
        var names: [String] = []
        if let last = profile?["last_used"] as? String { names.append(last) }
        if let cache = profile?["info_cache"] as? [String: Any] { names += cache.keys.sorted() }
        names.append("Default")
        var seen = Set<String>()
        // Folder names only: nothing that could leave the browser's folder.
        return names.filter { !$0.isEmpty && !$0.contains("/") && !$0.contains("..") && seen.insert($0).inserted }
    }

    /// The browser keeps its cookie database locked while it runs, so a private copy is read and
    /// deleted straight away. Only rows for exactly these domains (host-only or ".domain") are read,
    /// since every request goes to the bare domain. nil when the file couldn't be read.
    static func read(_ db: URL, domains: [String], key: Data) -> [String: [String: String]]? {
        var stats = ReadStats()
        return read(db, domains: domains, key: key, stats: &stats)
    }

    /// `only` names the cookies wanted from a site. Its other ones aren't even unlocked.
    static func read(_ db: URL, domains: [String], key: Data, only: [String: Set<String>] = [:], stats: inout ReadStats) -> [String: [String: String]]? {
        let fm = FileManager.default
        let dir = fm.temporaryDirectory.appendingPathComponent("gw-\(UUID().uuidString)", isDirectory: true)
        guard (try? fm.createDirectory(at: dir, withIntermediateDirectories: false,
                                       attributes: [.posixPermissions: 0o700])) != nil else { stats.error = "temp folder"; return nil }
        defer { try? fm.removeItem(at: dir) }
        let copy = dir.appendingPathComponent("Cookies")
        do { try fm.copyItem(at: db, to: copy) } catch {
            stats.error = "copy: \((error as NSError).domain) \((error as NSError).code)"
            return nil
        }
        for suffix in ["-journal", "-wal"] {
            let side = URL(fileURLWithPath: db.path + suffix)
            if fm.fileExists(atPath: side.path) { try? fm.copyItem(at: side, to: URL(fileURLWithPath: copy.path + suffix)) }
        }

        // Read-write, on the private copy only, so SQLite can roll back a journal the browser was
        // halfway through writing.
        var handle: OpaquePointer?
        guard sqlite3_open_v2(copy.path, &handle, SQLITE_OPEN_READWRITE, nil) == SQLITE_OK, let handle else {
            stats.error = "open"
            sqlite3_close(handle)
            return nil
        }
        defer { sqlite3_close(handle) }

        var version = 0
        var stmt: OpaquePointer?
        if sqlite3_prepare_v2(handle, "SELECT value FROM meta WHERE key = 'version'", -1, &stmt, nil) == SQLITE_OK,
           sqlite3_step(stmt) == SQLITE_ROW, let text = sqlite3_column_text(stmt, 0) {
            version = Int(String(cString: text)) ?? 0
        }
        sqlite3_finalize(stmt)
        stats.version = version

        let hosts = domains.flatMap { [$0, "." + $0] }
        let marks = hosts.indices.map { "?\($0 + 1)" }.joined(separator: ", ")
        // expires_utc is microseconds since 1601; 0 means a session cookie.
        let sql = "SELECT host_key, name, value, encrypted_value, expires_utc FROM cookies WHERE host_key IN (\(marks))"
        guard sqlite3_prepare_v2(handle, sql, -1, &stmt, nil) == SQLITE_OK, let stmt else {
            stats.error = "query: " + String(cString: sqlite3_errmsg(handle))
            return nil
        }
        defer { sqlite3_finalize(stmt) }
        let transient = unsafeBitCast(-1, to: sqlite3_destructor_type.self)
        for (i, host) in hosts.enumerated() { sqlite3_bind_text(stmt, Int32(i + 1), host, -1, transient) }

        let now = (Date().timeIntervalSince1970 + 11_644_473_600) * 1_000_000
        var out: [String: [String: String]] = [:]
        var step = sqlite3_step(stmt)
        while step == SQLITE_ROW {
            defer { step = sqlite3_step(stmt) }
            guard let hostC = sqlite3_column_text(stmt, 0), let nameC = sqlite3_column_text(stmt, 1) else { continue }
            let host = String(cString: hostC)
            let name = String(cString: nameC)
            let domain = host.hasPrefix(".") ? String(host.dropFirst()) : host
            let expires = sqlite3_column_int64(stmt, 4)
            stats.rows += 1
            if let names = only[domain], !names.contains(name) { continue }
            if expires != 0, Double(expires) < now { stats.expired += 1; continue }

            var value = sqlite3_column_text(stmt, 2).map { String(cString: $0) } ?? ""
            if value.isEmpty, let blob = sqlite3_column_blob(stmt, 3) {
                let encrypted = Data(bytes: blob, count: Int(sqlite3_column_bytes(stmt, 3)))
                value = decrypt(encrypted, key: key, host: version >= 24 ? host : nil) ?? ""
                if value.isEmpty {
                    stats.dropped[domain, default: []].insert(name)
                    stats.undecryptable += 1
                    if let p = String(data: encrypted.prefix(3), encoding: .ascii), p.allSatisfy({ $0.isLetter || $0.isNumber }) {
                        stats.prefixes.insert(p)
                    }
                }
            }
            // Header-safe values only, so nothing can add to the request.
            guard !value.isEmpty, !name.isEmpty,
                  value.unicodeScalars.allSatisfy({ $0.value >= 0x20 && $0.value < 0x7F && $0 != ";" }),
                  name.unicodeScalars.allSatisfy({ $0.value > 0x20 && $0.value < 0x7F && $0 != ";" && $0 != "=" })
            else {
                if !value.isEmpty { stats.unsafe += 1; stats.dropped[domain, default: []].insert(name) }
                continue
            }
            // The host-only cookie wins over the ".domain" one of the same name.
            if out[domain]?[name] == nil || !host.hasPrefix(".") { out[domain, default: [:]][name] = value }
        }
        if step != SQLITE_DONE { stats.error = "step: " + String(cString: sqlite3_errmsg(handle)) }
        return step == SQLITE_DONE ? out : nil
    }

    /// `v10`/`v11` + AES-128-CBC (IV of 16 spaces, PKCS#7). From database version 24 the plain text
    /// starts with SHA-256 of the cookie's host, which is checked and dropped.
    static func decrypt(_ data: Data, key: Data, host: String?) -> String? {
        guard data.count > 3, let prefix = String(data: data.prefix(3), encoding: .utf8),
              prefix == "v10" || prefix == "v11" else { return nil }
        let body = data.dropFirst(3)
        guard body.count % kCCBlockSizeAES128 == 0, !body.isEmpty else { return nil }
        let iv = [UInt8](repeating: 0x20, count: kCCBlockSizeAES128)
        var out = [UInt8](repeating: 0, count: body.count + kCCBlockSizeAES128)
        var written = 0
        let status = key.withUnsafeBytes { k in
            body.withUnsafeBytes { b in
                CCCrypt(CCOperation(kCCDecrypt), CCAlgorithm(kCCAlgorithmAES), CCOptions(kCCOptionPKCS7Padding),
                        k.baseAddress, key.count, iv, b.baseAddress, body.count, &out, out.count, &written)
            }
        }
        guard status == kCCSuccess else { return nil }
        var plain = Data(out.prefix(written))
        if let host, plain.count >= 32, plain.prefix(32) == Data(SHA256.hash(data: Data(host.utf8))) {
            plain = plain.dropFirst(32)
        }
        return String(data: plain, encoding: .utf8)
    }

    #if DEBUG
    /// For the self-test: encrypts the way Chromium does.
    static func encryptForTest(_ text: String, key: Data, hostPrefix: Data?) -> Data {
        let plain = (hostPrefix ?? Data()) + Data(text.utf8)
        let iv = [UInt8](repeating: 0x20, count: kCCBlockSizeAES128)
        var out = [UInt8](repeating: 0, count: plain.count + kCCBlockSizeAES128)
        var written = 0
        _ = key.withUnsafeBytes { k in
            plain.withUnsafeBytes { p in
                CCCrypt(CCOperation(kCCEncrypt), CCAlgorithm(kCCAlgorithmAES), CCOptions(kCCOptionPKCS7Padding),
                        k.baseAddress, key.count, iv, p.baseAddress, plain.count, &out, out.count, &written)
            }
        }
        return Data("v10".utf8) + Data(out.prefix(written))
    }
    #endif
}
