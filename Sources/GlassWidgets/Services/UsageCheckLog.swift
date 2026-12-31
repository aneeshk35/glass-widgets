import Foundation

/// A plain record of what the last usage checks did, so a check that comes back empty can be
/// explained: which step stopped, the HTTP status, cookie names found. Never cookie values,
/// tokens, account ids or reply contents. Kept small, in the app's own folder.
enum UsageCheckLog {
    static let url = AppEnv.supportDirectory.appendingPathComponent("limits-check.log")
    private static let lock = NSLock()
    private static let maxLines = 400

    static func note(_ line: String) {
        let stamp = ISO8601DateFormatter.string(from: Date(), timeZone: .current, formatOptions: [.withInternetDateTime])
        lock.lock()
        defer { lock.unlock() }
        var lines = ((try? String(contentsOf: url, encoding: .utf8)) ?? "").split(separator: "\n", omittingEmptySubsequences: true).map(String.init)
        lines.append("\(stamp) \(line)")
        if lines.count > maxLines { lines.removeFirst(lines.count - maxLines) }
        try? FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try? (lines.joined(separator: "\n") + "\n").write(to: url, atomically: true, encoding: .utf8)
        try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
    }

    /// Top-level key names of a JSON reply (names only), to see what shape a site answered with.
    static func shape(_ data: Data) -> String {
        guard let obj = try? JSONSerialization.jsonObject(with: data) else { return "not-json" }
        if let dict = obj as? [String: Any] { return "{" + dict.keys.sorted().prefix(40).joined(separator: ",") + "}" }
        if let arr = obj as? [Any] {
            let first = (arr.first as? [String: Any]).map { "{" + $0.keys.sorted().prefix(16).joined(separator: ",") + "}" } ?? ""
            return "[\(arr.count)]\(first)"
        }
        return "scalar"
    }
}
