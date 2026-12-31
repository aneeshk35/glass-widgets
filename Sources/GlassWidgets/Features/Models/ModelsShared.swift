import CryptoKit
import Foundation
import SwiftUI

// Shared by the widgets in this folder: reading numbers out of replies, saying what went wrong in
// plain words, and one list of model prices.

/// Why a service gave no answer.
enum ModelsProblem: String, Codable, Equatable {
    case rejected, forbidden, needsManagementKey, needsTeam, limited, offline, unexpected, keychain, server

    static func from(_ reply: Net.Reply?) -> ModelsProblem {
        switch reply?.status {
        case nil: return .offline
        case 401: return .rejected
        case 403: return .forbidden
        case 429: return .limited
        default: return .unexpected
        }
    }

    /// Two or three words, for the end of a row.
    var short: String {
        switch self {
        case .rejected: return "key refused"
        case .forbidden: return "no access"
        case .needsManagementKey: return "other key"
        case .needsTeam: return "team ID?"
        case .limited: return "busy"
        case .offline: return "no reply"
        case .unexpected: return "no answer"
        case .keychain: return "key locked"
        case .server: return "check server"
        }
    }

    func sentence(_ service: String) -> String {
        switch self {
        case .rejected: return "\(service) refused the key. Paste a new one under Accounts."
        case .forbidden: return "This \(service) key isn't allowed to see billing."
        case .needsManagementKey: return "\(service) only shows this with a management key."
        case .needsTeam: return "Check the \(service) team ID under Accounts."
        case .limited: return "\(service) asked us to slow down. Trying again later."
        case .offline: return "\(service) didn't reply. Trying again soon."
        case .unexpected: return "\(service) sent an answer this widget can't read."
        case .server: return "Check the \(service) server address under Accounts. Except on this Mac, it has to use https."
        case .keychain: return "Your Mac is keeping the \(service) key locked. Unlock it under Accounts."
        }
    }

    /// Something the person has to fix, rather than wait for.
    var needsYou: Bool {
        switch self {
        case .rejected, .forbidden, .needsManagementKey, .needsTeam, .keychain, .server: return true
        case .limited, .offline, .unexpected: return false
        }
    }
}

enum ModelsJSON {
    /// Services send amounts as numbers or as strings, sometimes both in one reply.
    static func double(_ any: Any?) -> Double? {
        let v: Double?
        if let n = any as? NSNumber { v = n.doubleValue } else if let s = any as? String { v = Double(s) } else { v = nil }
        return v.flatMap { $0.isFinite ? $0 : nil }
    }

    static func url(_ base: String, _ query: [(String, String)] = []) -> URL? {
        guard var c = URLComponents(string: base) else { return nil }
        if !query.isEmpty { c.queryItems = query.map { URLQueryItem(name: $0.0, value: $0.1) } }
        // URLComponents leaves "+" alone, and servers read it as a space.
        c.percentEncodedQuery = c.percentEncodedQuery?.replacingOccurrences(of: "+", with: "%2B")
        return c.url
    }

    static func bearer(_ key: String) -> [String: String] { ["Authorization": "Bearer \(key)"] }
}

/// Bills run on UTC months at every provider here.
enum ModelsCalendar {
    static let utc: Calendar = {
        var c = Calendar(identifier: .gregorian)
        c.timeZone = TimeZone(identifier: "UTC")!
        return c
    }()

    static func monthStart(_ date: Date) -> Date { utc.dateInterval(of: .month, for: date)!.start }

    /// "2026-12-27", in UTC.
    static func day(_ date: Date) -> String {
        let c = utc.dateComponents([.year, .month, .day], from: date)
        return String(format: "%04d-%02d-%02d", c.year!, c.month!, c.day!)
    }

    static func date(_ day: String) -> Date? {
        let p = day.prefix(10).split(separator: "-").compactMap { Int($0) }
        guard p.count == 3, (1...12).contains(p[1]), (1...31).contains(p[2]) else { return nil }
        return utc.date(from: DateComponents(year: p[0], month: p[1], day: p[2]))
    }

    static func iso(_ date: Date) -> String { ISO8601DateFormatter().string(from: date) }
}

/// Which keys are saved, read safely from a background refresh.
enum ModelsKeys {
    static func saved() async -> Set<ServiceKey> { await MainActor.run { Secrets.shared.saved } }

    /// Tells one account from another in what's saved on disk, without giving away the key.
    static func account(_ values: [String: String]?) -> String? {
        guard let id = values?["team"] ?? values?["key"], !id.isEmpty else { return nil }
        return SHA256.hash(data: Data(id.utf8)).prefix(8).map { String(format: "%02x", $0) }.joined()
    }

    static func openAccounts() { MainWindowController.shared.show(.accounts) }
}

// MARK: - Prices

/// One model on OpenRouter's public list. Prices are dollars per million tokens.
struct ModelsEntry: Codable, Equatable, Identifiable {
    struct Tier: Codable, Equatable { var from: Int; var input: Double; var output: Double }

    var id: String
    var name: String
    var maker: String
    var created: Date
    var input: Double
    var output: Double
    /// Some models cost more per token once the prompt is long.
    var tiers: [Tier] = []
    var perRequest: Double?
    var context: Int
    /// The day it may be removed, "2027-01-08".
    var expires: String?
    /// The price changes with the hour or the day. What's shown is the listed one.
    var varies: Bool?

    var page: URL? { URL(string: "https://openrouter.ai/\(id)") }

    func inputCost(tokens: Int) -> Double {
        let rate = tiers.filter { tokens >= $0.from }.max { $0.from < $1.from }?.input ?? input
        return Double(tokens) / 1_000_000 * rate
    }

    var priceText: String {
        if input == 0, output == 0 { return perRequest.map { "\(ModelsPrice.text($0)) each" } ?? "free" }
        return "\(ModelsPrice.text(input)) / \(ModelsPrice.text(output))"
    }

    /// Whole days until it may be removed, counted from today in UTC. Negative once it's past.
    func daysLeft(at now: Date) -> Int? {
        guard let expires, let end = ModelsCalendar.date(expires) else { return nil }
        return ModelsCalendar.utc.dateComponents([.day], from: ModelsCalendar.utc.startOfDay(for: now), to: end).day
    }
}

enum ModelsPrice {
    /// "$4", "$0.30", "$0.035"
    static func text(_ v: Double) -> String {
        if v == 0 { return "$0" }
        if v == v.rounded() { return String(format: "$%.0f", v) }
        if v >= 0.0995 || v < 0.0005 { return String(format: v < 0.0005 ? "$%.4f" : "$%.2f", v) }
        var s = String(format: "$%.3f", v)
        if s.hasSuffix("0") { s.removeLast() }
        return s
    }

    /// What one prompt costs: "$1.24", "$0.050", "$0.0004"
    static func cost(_ v: Double) -> String {
        if v == 0 { return "$0" }
        if v < 0.0001 { return "<$0.0001" }
        if v >= 100 { return Format.money(v) }
        return String(format: v >= 1 ? "$%.2f" : v >= 0.01 ? "$%.3f" : "$%.4f", v)
    }

    /// 200k, 1M, 1.05M
    static func context(_ n: Int) -> String {
        if n >= 1_000_000 {
            let m = (Double(n) / 1_000_000 * 10).rounded(.down) / 10
            return m == m.rounded() ? "\(Int(m))M" : String(format: "%.1fM", m)
        }
        return n >= 1000 ? "\(n / 1000)k" : "\(n)"
    }
}

/// OpenRouter's public model list, kept on disk so prices are there at launch. Needs no key and
/// sends nothing about you.
actor ModelsCatalog {
    static let shared = ModelsCatalog()

    struct Snapshot: Codable, Equatable { var at: Date; var models: [ModelsEntry] }

    private var snapshot: Snapshot?
    private var loading: Task<Snapshot?, Never>?
    private var file: URL { AppEnv.supportDirectory.appendingPathComponent("model-prices.json") }

    /// What was saved last time, without going online.
    func saved() -> Snapshot? {
        if snapshot == nil, let data = try? Data(contentsOf: file) { snapshot = try? JSONDecoder().decode(Snapshot.self, from: data) }
        return snapshot
    }

    /// The list, refreshed when it's older than `maxAge`. An old list beats none when offline.
    func latest(maxAge: TimeInterval) async -> Snapshot? {
        if let s = saved(), Date().timeIntervalSince(s.at) < maxAge, Date() >= s.at { return s }
        if let loading { return await loading.value ?? snapshot }
        let task = Task<Snapshot?, Never> {
            guard let url = URL(string: "https://openrouter.ai/api/v1/models"), let reply = await Net.send(url, timeout: 40), reply.ok else { return nil }
            let models = Self.parse(reply.json)
            return models.isEmpty ? nil : Snapshot(at: Date(), models: models)
        }
        loading = task
        let fresh = await task.value
        loading = nil
        if let fresh {
            snapshot = fresh
            if let data = try? JSONEncoder().encode(fresh) { try? data.write(to: file, options: .atomic) }
        }
        return fresh ?? snapshot
    }

    /// Newest first. Leaves out routers, "latest" aliases, and the batch, free and private-hardware
    /// variants of a model, which would list the same model several times.
    static func parse(_ json: Any?) -> [ModelsEntry] {
        guard let rows = (json as? [String: Any])?["data"] as? [[String: Any]] else { return [] }
        var makers: [String: String] = [:]
        for row in rows {
            if let id = row["id"] as? String, let slug = id.split(separator: "/").first, let name = row["name"] as? String,
               let r = name.range(of: ": ") { makers[String(slug)] = makers[String(slug)] ?? String(name[..<r.lowerBound]) }
        }
        return rows.compactMap { row -> ModelsEntry? in
            guard let id = row["id"] as? String, !id.hasPrefix("~"), !id.hasPrefix("openrouter/"), !id.contains(":"),
                  let slug = id.split(separator: "/").first.map(String.init), let full = row["name"] as? String,
                  let pricing = row["pricing"] as? [String: Any], let created = ModelsJSON.double(row["created"]),
                  let input = ModelsJSON.double(pricing["prompt"]), let output = ModelsJSON.double(pricing["completion"]),
                  input >= 0, output >= 0 else { return nil }
            let split = full.range(of: ": ")
            let overrides = pricing["overrides"] as? [[String: Any]] ?? []
            func timed(_ o: [String: Any]) -> Bool { o["utc_start"] != nil || o["utc_days"] != nil }
            let tiers = overrides.filter { !timed($0) }.compactMap { o -> ModelsEntry.Tier? in
                guard let from = ModelsJSON.double(o["min_prompt_tokens"]), let i = ModelsJSON.double(o["prompt"]),
                      let out = ModelsJSON.double(o["completion"]) else { return nil }
                return .init(from: Int(from), input: i * 1e6, output: out * 1e6)
            }
            return ModelsEntry(id: id, name: split.map { String(full[$0.upperBound...]) } ?? full,
                               maker: split.map { String(full[..<$0.lowerBound]) } ?? makers[slug] ?? slug.capitalized,
                               created: Date(timeIntervalSince1970: created), input: clean(input * 1e6), output: clean(output * 1e6),
                               tiers: tiers, perRequest: ModelsJSON.double(pricing["request"]).flatMap { $0 > 0 ? $0 : nil },
                               context: Int(ModelsJSON.double(row["context_length"]) ?? 0), expires: row["expiration_date"] as? String,
                               varies: overrides.contains(where: timed) ? true : nil)
        }
        .sorted { ($0.created, $1.id) > ($1.created, $0.id) }
    }

    /// 0.0000003 times a million isn't quite 0.3.
    private static func clean(_ v: Double) -> Double { (v * 1e6).rounded() / 1e6 }
}
