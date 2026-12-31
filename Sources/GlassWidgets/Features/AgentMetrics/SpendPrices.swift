import Foundation

/// Tokens of one kind of request, as Claude Code and Codex log them.
struct SpendTokens: Codable, Equatable {
    var input = 0          // sent fresh, not from the cache
    var read = 0           // read from the cache
    var write5 = 0         // written to the five-minute cache (Codex: its only cache)
    var write60 = 0        // written to the one-hour cache
    var output = 0
    var searches = 0

    static func += (a: inout SpendTokens, b: SpendTokens) {
        a.input += b.input; a.read += b.read; a.write5 += b.write5; a.write60 += b.write60; a.output += b.output; a.searches += b.searches
    }

    var isEmpty: Bool { self == SpendTokens() }
    var prompt: Int { input + read + write5 + write60 }
}

/// Dollars per million tokens.
struct SpendPrice: Codable, Equatable {
    var input: Double, output: Double, read: Double, write5: Double, write60: Double

    /// Claude's caching: writing costs 1.25x the input price for five minutes and 2x for an hour.
    init(_ input: Double, _ output: Double, read: Double, write5: Double? = nil, write60: Double? = nil) {
        self.input = input; self.output = output; self.read = read
        self.write5 = write5 ?? input * 1.25
        self.write60 = write60 ?? input * 2
    }

    func cost(_ t: SpendTokens) -> Double {
        (Double(t.input) * input + Double(t.read) * read + Double(t.write5) * write5 + Double(t.write60) * write60 + Double(t.output) * output) / 1_000_000
    }

    var sane: Bool { [input, output, read, write5, write60].allSatisfy { $0.isFinite && $0 >= 0 && $0 < 2000 } && output > 0 }
}

/// A model's price, and another for requests whose prompt is longer than `above` tokens.
struct SpendRate: Codable, Equatable {
    var base: SpendPrice
    var above: Int?
    var long: SpendPrice?
}

/// What each model costs over the API. Built in from the official pricing pages on 27 December 2026
/// (platform.claude.com/docs/en/about-claude/pricing, developers.openai.com/api/docs/pricing), and
/// refreshed at most once a day from models.dev, which gets a plain request with nothing about you.
final class SpendPrices: @unchecked Sendable {
    static let shared = SpendPrices()
    static let list = URL(string: "https://models.dev/api.json")!
    /// Web searches Claude runs itself: $10 per 1,000.
    static let search = 0.01

    private struct Saved: Codable { var checked: Date; var tag: String?; var rates: [String: SpendRate] }

    private let lock = NSLock()
    private var fetched: Saved?
    private var saved: Saved? {
        get { lock.withLock { fetched } }
        set { lock.withLock { fetched = newValue } }
    }
    private let file = AppEnv.supportDirectory.appendingPathComponent("ai-prices.json")

    private init() {
        if let d = try? Data(contentsOf: file), let s = try? JSONDecoder().decode(Saved.self, from: d) { fetched = s }
    }

    func rate(_ model: String) -> SpendRate? {
        let id = Self.plain(model)
        return saved?.rates[id] ?? Self.builtIn[id]
    }

    /// nil when there's no price for the model.
    func cost(_ tokens: SpendTokens, of use: SpendUse) -> Double? {
        rate(use.model).map { Self.cost(tokens, of: use, at: $0) }
    }

    static func cost(_ t: SpendTokens, of use: SpendUse, at rate: SpendRate) -> Double {
        let price = rate.above.flatMap { use.band.isOver($0) ? rate.long : nil } ?? rate.base
        // Fast mode doubles every price, and keeping requests in the US adds a tenth.
        return price.cost(t) * (use.fast ? 2 : 1) * (use.us ? 1.1 : 1) + Double(t.searches) * search
    }

    /// "us.anthropic.claude-opus-4-5-20251101-v1:0" and "claude-opus-4-5[1m]" are the same model.
    static func plain(_ model: String) -> String {
        var m = model.lowercased()
        if let slash = m.lastIndex(of: "/") { m = String(m[m.index(after: slash)...]) }
        if let r = m.range(of: "claude-"), m[..<r.lowerBound].hasSuffix("anthropic.") { m = String(m[r.lowerBound...]) }
        for pattern in [#"\[1m\]$"#, #"-v\d+(:\d+)?$"#, #"[-@]20\d{6}$"#, #"-20\d\d-\d\d-\d\d$"#] {
            m = m.replacingOccurrences(of: pattern, with: "", options: .regularExpression)
        }
        return m
    }

    func refreshIfNeeded() async {
        let old = saved
        guard FeatureStore.isDue(old?.checked ?? .distantPast, every: 86_400), FeatureStore.isDue(lastTry, every: 3600) else { return }
        lastTry = Date()
        guard let reply = await Net.send(Self.list, headers: old?.tag.map { ["If-None-Match": $0] } ?? [:], timeout: 60) else { return }
        var next: Saved
        if reply.status == 304, let old { next = old } else {
            guard reply.ok, let rates = Self.parse(reply.object), !rates.isEmpty else { return }
            next = Saved(checked: Date(), tag: reply.headers["etag"], rates: rates)
        }
        next.checked = Date()
        saved = next
        if let d = try? JSONEncoder().encode(next) { try? d.write(to: file, options: .atomic) }
    }
    /// Only touched from `refreshIfNeeded`, which one store calls.
    private var lastTry = Date.distantPast

    static func parse(_ all: [String: Any]?) -> [String: SpendRate]? {
        guard let all else { return nil }
        var out: [String: SpendRate] = [:]
        for provider in ["anthropic", "openai"] {
            guard let models = (all[provider] as? [String: Any])?["models"] as? [String: [String: Any]] else { return nil }
            // Dated versions first, so an old one's price never replaces what the plain name costs now.
            for (id, model) in models.sorted(by: { (plain($0.key) == $0.key ? 1 : 0, $0.key) < (plain($1.key) == $1.key ? 1 : 0, $1.key) }) {
                guard let cost = model["cost"] as? [String: Any], let base = price(cost, provider), base.sane else { continue }
                var rate = SpendRate(base: base)
                if let tier = (cost["tiers"] as? [[String: Any]])?.first, let t = tier["tier"] as? [String: Any],
                   t["type"] as? String == "context", let size = (t["size"] as? NSNumber)?.intValue, size > 0 {
                    // A long price that can't be read would undercount, so the model is skipped instead.
                    guard let long = price(tier, provider), long.sane else { continue }
                    rate.above = size
                    rate.long = long
                }
                out[plain(id)] = rate
            }
        }
        return out
    }

    private static func price(_ c: [String: Any], _ provider: String) -> SpendPrice? {
        func n(_ k: String) -> Double? { (c[k] as? NSNumber)?.doubleValue }
        guard let input = n("input"), let output = n("output") else { return nil }
        // OpenAI models before 5.6 don't charge extra for cache writes.
        let write = n("cache_write") ?? (provider == "anthropic" ? input * 1.25 : input)
        return SpendPrice(input, output, read: n("cache_read") ?? input, write5: write, write60: provider == "anthropic" ? input * 2 : write)
    }

    static let builtIn: [String: SpendRate] = {
        func claude(_ i: Double, _ o: Double, _ read: Double) -> SpendRate { SpendRate(base: SpendPrice(i, o, read: read)) }
        func gpt(_ i: Double, _ o: Double, _ read: Double, write: Bool = true, long: Bool = true) -> SpendRate {
            let w = write ? i * 1.25 : i
            // Over 272k tokens a request costs twice the input price and 1.5 times the output price.
            return SpendRate(base: SpendPrice(i, o, read: read, write5: w, write60: w), above: long ? 272_000 : nil,
                             long: long ? SpendPrice(i * 2, o * 1.5, read: read * 2, write5: w * 2, write60: w * 2) : nil)
        }
        return [
            "claude-fable-5-2": claude(8, 40, 0.20), "claude-mythos-5-2": claude(8, 40, 0.20),
            "claude-fable-5-1": claude(10, 50, 0.25), "claude-mythos-5-1": claude(10, 50, 0.25),
            "claude-fable-5": claude(10, 50, 1), "claude-mythos-5": claude(10, 50, 1),
            "claude-opus-5-6": claude(4, 20, 0.20), "claude-opus-5-5": claude(4, 20, 0.20),
            "claude-opus-5": claude(5, 25, 0.50), "claude-opus-4-8": claude(5, 25, 0.50), "claude-opus-4-7": claude(5, 25, 0.50),
            "claude-opus-4-6": claude(5, 25, 0.50), "claude-opus-4-5": claude(5, 25, 0.50),
            "claude-opus-4-1": claude(15, 75, 1.50), "claude-opus-4": claude(15, 75, 1.50),
            "claude-sonnet-5-6": claude(2, 10, 0.10), "claude-sonnet-5-5": claude(2, 10, 0.10), "claude-sonnet-5": claude(2, 10, 0.20),
            "claude-sonnet-4-6": claude(3, 15, 0.30), "claude-sonnet-4-5": claude(3, 15, 0.30), "claude-sonnet-4": claude(3, 15, 0.30),
            "claude-haiku-5-5": SpendRate(base: SpendPrice(0.10, 0.50, read: 0.01), above: 100_000, long: SpendPrice(0.50, 2.50, read: 0.05)),
            "claude-haiku-4-5": claude(1, 5, 0.10),
            "gpt-6.3-astra": gpt(8, 40, 0.40), "gpt-6.2-astra": gpt(8, 40, 0.40), "gpt-6-astra": gpt(10, 50, 1),
            "gpt-6.2-sol": gpt(2, 10, 0.10), "gpt-6.1-sol": gpt(2, 10, 0.10), "gpt-6-sol": gpt(2, 10, 0.20),
            "gpt-6.1-terra": gpt(1, 5, 0.05), "gpt-6-luna": gpt(0.10, 0.50, 0.01),
            "gpt-5.6-sol": gpt(5, 30, 0.50), "gpt-5.6-terra": gpt(2, 12, 0.20), "gpt-5.6-luna": gpt(0.20, 1.20, 0.02),
            "gpt-5.5": gpt(5, 30, 0.50, write: false), "gpt-5.4": gpt(2.5, 15, 0.25, write: false),
            "gpt-5.4-mini": gpt(0.75, 4.5, 0.075, write: false, long: false), "gpt-5.4-nano": gpt(0.20, 1.25, 0.02, write: false, long: false),
            "gpt-5.3-codex": gpt(1.75, 14, 0.175, write: false, long: false), "gpt-5.2": gpt(1.75, 14, 0.175, write: false, long: false),
            "gpt-5.1": gpt(1.25, 10, 0.125, write: false, long: false),
        ]
    }()
}

/// Everything about a request that decides its price, apart from the token counts.
struct SpendUse: Hashable {
    /// How long the prompt was, in steps that match the places where prices change.
    enum Band: Int { case to100k = 0, to200k, to272k, more
        init(_ prompt: Int) { self = prompt > 272_000 ? .more : prompt > 200_000 ? .to272k : prompt > 100_000 ? .to200k : .to100k }
        /// More than `limit` tokens. For a limit between two steps this errs on the cheaper side.
        func isOver(_ limit: Int) -> Bool { [0, 100_000, 200_000, 272_000][rawValue] >= limit }
    }
    var model: String
    var band = Band.to100k
    var fast = false
    var us = false

    var key: String { "\(model)|\(band.rawValue)|\(fast ? "f" : "")\(us ? "u" : "")" }

    init(model: String, prompt: Int, fast: Bool = false, us: Bool = false) {
        self.model = model; band = Band(prompt); self.fast = fast; self.us = us
    }

    init?(key: String) {
        let p = key.components(separatedBy: "|")
        guard p.count == 3, let n = Int(p[1]), let b = Band(rawValue: n) else { return nil }
        model = p[0]; band = b; fast = p[2].contains("f"); us = p[2].contains("u")
    }

    /// "claude-opus-5-6" is "Opus 5.6", "gpt-6.2-sol" is "GPT-6.2 Sol".
    static func title(_ model: String) -> String {
        let m = SpendPrices.plain(model)
        if m.hasPrefix("claude-") {
            let parts = m.dropFirst(7).split(separator: "-")
            let words = parts.filter { Int($0) == nil }.map(\.capitalized), numbers = parts.filter { Int($0) != nil }
            return (words + [numbers.joined(separator: ".")]).filter { !$0.isEmpty }.joined(separator: " ")
        }
        if m.hasPrefix("gpt-") {
            let parts = m.dropFirst(4).split(separator: "-")
            return "GPT-" + parts.enumerated().map { $0 == 0 ? String($1) : $1.capitalized }.joined(separator: " ")
        }
        return model
    }
}
