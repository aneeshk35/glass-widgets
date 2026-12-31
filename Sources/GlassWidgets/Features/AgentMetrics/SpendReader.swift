import Foundation

/// One request to a model, as found in a log. Only counts, the model's name and the time are read.
struct SpendEvent: Equatable {
    /// Stands for the message and request, so a copy in another log isn't counted again.
    var key: UInt64
    var at: Date
    var use: SpendUse
    var tokens: SpendTokens
}

/// Follows one Claude Code or Codex log, reading only what was added since last time.
struct SpendFile: Codable {
    var cursor = AgentLogCursor()
    /// Codex names the model once per turn, and logs running totals.
    var model: String?
    var total: SpendTokens?
    var touched = Date()

    /// Returns false if the file can't be read. `unlogged` runs for Codex turns that say nothing about their tokens.
    @discardableResult
    mutating func read(_ path: String, codex: Bool, tail: UInt64? = nil, unlogged: (Date) -> Void = { _ in }, _ each: (SpendEvent) -> Void) -> Bool {
        touched = Date()
        var model = model, total = total
        let ok = cursor.read(path, tail: tail) { line in
            if codex { Self.codex(line, model: &model, total: &total, unlogged: unlogged).map(each) }
            else { Self.claude(line).forEach(each) }
        }
        self.model = model
        self.total = total
        return ok
    }

    static func claude(_ line: UnsafeRawBufferPointer) -> [SpendEvent] {
        // Most of a log is tool output; only replies carry a usage count.
        guard AgentLogCursor.contains(line, "\"assistant\""), AgentLogCursor.contains(line, "\"usage\""),
              let e = AgentLogCursor.object(line), e["type"] as? String == "assistant", e["isApiErrorMessage"] as? Bool != true,
              let m = e["message"] as? [String: Any], let model = m["model"] as? String, !model.hasPrefix("<"),
              let u = m["usage"] as? [String: Any], let at = DateText.parse(e["timestamp"]) else { return [] }
        let id = (m["id"] as? String ?? e["uuid"] as? String ?? "") + "|" + (e["requestId"] as? String ?? "")
        let fast = u["speed"] as? String == "fast", us = u["inference_geo"] as? String == "us"
        let steps = u["iterations"] as? [[String: Any]] ?? []
        let tokens = Self.tokens(u)
        // Several steps can be summed into one reply; the price goes by each step's own prompt.
        let prompt = steps.filter { $0["type"] as? String == "message" }.map { Self.tokens($0).prompt }.max() ?? tokens.prompt
        var out = [SpendEvent(key: hash(id), at: at, use: SpendUse(model: model, prompt: prompt, fast: fast, us: us), tokens: tokens)]
        // Advice from a second model and server-side compaction are billed, but not part of the reply's own totals.
        for (i, s) in steps.enumerated() where ["advisor_message", "compaction"].contains(s["type"] as? String ?? "") {
            let t = Self.tokens(s)
            out.append(SpendEvent(key: hash("\(id)|\(i)"), at: at, use: SpendUse(model: s["model"] as? String ?? model, prompt: t.prompt, us: us), tokens: t))
        }
        return out.filter { !$0.tokens.isEmpty }
    }

    private static func tokens(_ u: [String: Any]) -> SpendTokens {
        func n(_ d: [String: Any]?, _ k: String) -> Int { max((d?[k] as? NSNumber)?.intValue ?? 0, 0) }
        var t = SpendTokens(input: n(u, "input_tokens"), read: n(u, "cache_read_input_tokens"), output: n(u, "output_tokens"))
        let made = u["cache_creation"] as? [String: Any]
        t.write60 = n(made, "ephemeral_1h_input_tokens")
        // Older logs only have the total, which was always the five-minute kind.
        t.write5 = max(n(made, "ephemeral_5m_input_tokens"), n(u, "cache_creation_input_tokens") - t.write60)
        t.searches = n(u["server_tool_use"] as? [String: Any], "web_search_requests")
        return t
    }

    static func codex(_ line: UnsafeRawBufferPointer, model: inout String?, total: inout SpendTokens?, unlogged: (Date) -> Void) -> SpendEvent? {
        guard AgentLogCursor.contains(line, "\"token_count\"") || AgentLogCursor.contains(line, "\"turn_context\""),
              let e = AgentLogCursor.object(line), let p = e["payload"] as? [String: Any] else { return nil }
        if e["type"] as? String == "turn_context" {
            if let m = p["model"] as? String { model = m }
            return nil
        }
        guard e["type"] as? String == "event_msg", p["type"] as? String == "token_count", let info = p["info"] as? [String: Any],
              let at = DateText.parse(e["timestamp"]) else { return nil }
        func usage(_ key: String) -> (SpendTokens, all: Int)? {
            guard let u = info[key] as? [String: Any] else { return nil }
            func n(_ k: String) -> Int { max((u[k] as? NSNumber)?.intValue ?? 0, 0) }
            // Codex counts cached tokens as part of the input; reasoning is part of the output.
            let read = min(n("cached_input_tokens"), n("input_tokens"))
            let write = min(n("cache_write_input_tokens"), n("input_tokens") - read)
            return (SpendTokens(input: n("input_tokens") - read - write, read: read, write5: write, output: n("output_tokens")), n("total_tokens"))
        }
        let last = usage("last_token_usage"), sum = usage("total_token_usage")
        guard let now = sum ?? last else { return nil }
        if now.0.isEmpty {
            // The ChatGPT app logs a grand total only, which can't be priced.
            if now.all > 0 { unlogged(at) }
            return nil
        }
        let before = total
        if sum != nil { total = now.0 }
        // The same numbers are logged again whenever only the rate limits changed.
        if sum != nil, before == now.0 { return nil }
        var spent = last?.0 ?? now.0
        if sum != nil, let b = before, now.0.prompt >= b.prompt, now.0.output >= b.output {
            spent = SpendTokens(input: max(now.0.input - b.input, 0), read: max(now.0.read - b.read, 0), write5: max(now.0.write5 - b.write5, 0),
                                output: max(now.0.output - b.output, 0))
        }
        // A forked session starts with a copy of its parent's counts, which are the same to the token.
        let t = now.0, l = last?.0 ?? SpendTokens()
        let key = hash("codex|\(t.input)|\(t.read)|\(t.write5)|\(t.output)|\(l.input)|\(l.read)|\(l.write5)|\(l.output)")
        return SpendEvent(key: key, at: at, use: SpendUse(model: model ?? "codex", prompt: last?.0.prompt ?? spent.prompt), tokens: spent)
    }

    /// FNV-1a: the same on every launch, unlike Swift's own hashes.
    static func hash(_ s: String) -> UInt64 {
        s.utf8.reduce(0xcbf2_9ce4_8422_2325) { ($0 ^ UInt64($1)) &* 0x100_0000_01b3 }
    }
}

/// What was used on each of the last seven days, and how far each log has been read.
struct SpendLedger: Codable {
    static let days = 7

    struct Seen { var day: Int32; var output: Int32 }

    var version = 1
    private(set) var files: [String: SpendFile] = [:]
    /// Day number -> kind of request -> tokens.
    private(set) var used: [Int: [String: SpendTokens]] = [:]
    /// Days with Codex work whose log had no token counts.
    private(set) var unlogged: Set<Int> = []
    private var seen: [UInt64: Seen] = [:]

    enum CodingKeys: String, CodingKey { case version, files, used, unlogged, seen }

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        version = try c.decode(Int.self, forKey: .version)
        files = try c.decode([String: SpendFile].self, forKey: .files)
        used = try c.decode([Int: [String: SpendTokens]].self, forKey: .used)
        unlogged = try c.decode(Set<Int>.self, forKey: .unlogged)
        let packed = try c.decode(Data.self, forKey: .seen)
        packed.withUnsafeBytes { raw in
            for i in stride(from: 0, to: raw.count - 15, by: 16) {
                seen[raw.loadUnaligned(fromByteOffset: i, as: UInt64.self)] =
                    Seen(day: raw.loadUnaligned(fromByteOffset: i + 8, as: Int32.self), output: raw.loadUnaligned(fromByteOffset: i + 12, as: Int32.self))
            }
        }
    }

    func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(version, forKey: .version)
        try c.encode(files, forKey: .files)
        try c.encode(used, forKey: .used)
        try c.encode(unlogged, forKey: .unlogged)
        var packed = Data(capacity: seen.count * 16)
        for (k, v) in seen {
            withUnsafeBytes(of: k) { packed.append(contentsOf: $0) }
            withUnsafeBytes(of: v.day) { packed.append(contentsOf: $0) }
            withUnsafeBytes(of: v.output) { packed.append(contentsOf: $0) }
        }
        try c.encode(packed, forKey: .seen)
    }

    /// Days since 1970 by the wall clock here.
    static func day(_ date: Date, _ zone: TimeZone = .current) -> Int {
        Int(((date.timeIntervalSince1970 + Double(zone.secondsFromGMT(for: date))) / 86_400).rounded(.down))
    }

    /// Lets go of days that are off the chart.
    mutating func trim(today: Int) {
        let first = today - Self.days + 1
        guard used.keys.contains(where: { $0 < first }) || seen.values.contains(where: { $0.day < first }) || unlogged.contains(where: { $0 < first }) else { return }
        used = used.filter { $0.key >= first }
        unlogged = unlogged.filter { $0 >= first }
        seen = seen.filter { $0.value.day >= first }
        // A log that's been quiet that long is read again from the start if it ever comes back;
        // its old entries are off the chart by then.
        let old = Date().addingTimeInterval(-Double(Self.days + 1) * 86_400)
        files = files.filter { $0.value.touched > old }
    }

    /// Reads what's new in one log. Returns whether anything was counted.
    @discardableResult
    mutating func read(_ path: String, codex: Bool, today: Int) -> Bool {
        let id = String(SpendFile.hash(path), radix: 36)
        var file = files[id] ?? SpendFile()
        var events: [SpendEvent] = [], blank: Set<Int> = []
        file.read(path, codex: codex, unlogged: { blank.insert(Self.day($0)) }) { events.append($0) }
        files[id] = file
        blank = blank.filter { $0 > today - Self.days && !unlogged.contains($0) }
        unlogged.formUnion(blank)
        return events.reduce(!blank.isEmpty) { add($1, today: today) || $0 }
    }

    /// Counts a request once. Its lines repeat the same usage; if a later one says more was written, the rest is added.
    @discardableResult
    mutating func add(_ e: SpendEvent, today: Int) -> Bool {
        let day = Self.day(e.at)
        guard day > today - Self.days, day <= today + 1 else { return false }
        var tokens = e.tokens, at = day
        if let s = seen[e.key] {
            guard e.tokens.output > Int(s.output) else { return false }
            tokens = SpendTokens(output: e.tokens.output - Int(s.output))
            at = Int(s.day)
        }
        seen[e.key] = Seen(day: Int32(at), output: Int32(clamping: e.tokens.output))
        used[at, default: [:]][e.use.key, default: SpendTokens()] += tokens
        return true
    }
}
