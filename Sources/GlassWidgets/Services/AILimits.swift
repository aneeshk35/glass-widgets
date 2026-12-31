import Foundation
import SQLite3
import CryptoKit

/// One usage window a service reports, such as Claude's 5-hour session or Grok's query count.
struct UsageWindow: Equatable, Identifiable {
    var id: String              // stable key, e.g. "five_hour"
    var label: String           // short, e.g. "Session", "Weekly", "Grok 4"
    var usedFraction: Double?   // 0...1 when the service reports a percentage
    var remaining: Int?         // when the service reports counts (Grok)
    var total: Int?
    var resetsAt: Date?
}

enum LimitSource: String { case account, codexLogs, browser }

struct AILimitStatus: Equatable {
    var windows: [UsageWindow] = []
    var updated: Date?
    var source: LimitSource?
    /// A "you've hit your limit" notice was seen on screen (by the screen reader or browser extension).
    var noticeLimited = false
    var noticeResetText: String?
    var noticeSeen: Date?
}

/// Usage limits per AI service, from signed-in accounts, Codex logs and on-screen notices.
/// Safe to call from any thread; it publishes on the main thread.
final class AILimitStore: ObservableObject {
    @Published private(set) var status: [AISite: AILimitStatus] = [:]

    /// How long an on-screen limit notice counts after it was last seen.
    static let noticeLifetime: TimeInterval = 15 * 60

    /// Each source's latest numbers. `status` shows the freshest non-empty one.
    private var bySource: [AISite: [LimitSource: (windows: [UsageWindow], at: Date)]] = [:]

    /// Called by the screen reader / extension when a limit notice appears or disappears, and again
    /// while it's still showing. `seen` is when the notice was last actually seen.
    func reportNotice(site: AISite, limited: Bool, resetText: String?, seen: Date = Date()) {
        onMain {
            var s = self.status[site] ?? AILimitStatus()
            s.noticeLimited = limited
            s.noticeResetText = resetText.map { String($0.prefix(40)) }
            s.noticeSeen = seen
            if self.status[site] != s { self.status[site] = s }
        }
    }

    /// Called with fresh usage numbers. `asOf` is when the numbers were true, for sources such as
    /// log files that report them after the fact.
    func update(site: AISite, windows: [UsageWindow], source: LimitSource, asOf: Date = Date()) {
        onMain {
            if let old = self.bySource[site]?[source], old.at > asOf { return }
            self.bySource[site, default: [:]][source] = (windows, asOf)
            self.merge(site)
        }
    }

    /// Forgets one source's numbers, e.g. after signing out.
    func clear(site: AISite, source: LimitSource) {
        onMain {
            guard self.bySource[site]?.removeValue(forKey: source) != nil else { return }
            self.merge(site)
        }
    }

    /// Whether a recent on-screen notice says the limit was hit.
    func noticeActive(_ site: AISite, at now: Date = Date()) -> Bool {
        guard let s = status[site], s.noticeLimited, let seen = s.noticeSeen else { return false }
        return now.timeIntervalSince(seen) < Self.noticeLifetime
    }

    private func merge(_ site: AISite) {
        let entries = bySource[site] ?? [:]
        let pick = entries.filter { !$0.value.windows.isEmpty }.max { $0.value.at < $1.value.at }
            ?? entries.max { $0.value.at < $1.value.at }
        var s = status[site] ?? AILimitStatus()
        s.windows = pick?.value.windows ?? []
        s.updated = pick?.value.at
        s.source = pick?.key
        if status[site] != s { status[site] = s }
    }

    private func onMain(_ work: @escaping () -> Void) {
        if Thread.isMainThread { work() } else { DispatchQueue.main.async(execute: work) }
    }
}

extension UsageWindow {
    /// Share used, 0...1. A window whose reset time has passed counts as unused until the next check.
    func fractionUsed(at now: Date) -> Double? {
        if let r = resetsAt, r <= now { return 0 }
        if let f = usedFraction { return min(max(f, 0), 1) }
        if let rem = remaining, let tot = total, tot > 0 { return min(max(1 - Double(rem) / Double(tot), 0), 1) }
        return nil
    }
}

extension AILimitStatus {
    /// The window closest to its limit.
    func mostConstrained(at now: Date) -> UsageWindow? {
        windows.filter { $0.fractionUsed(at: now) != nil }
            .max { ($0.fractionUsed(at: now) ?? 0) < ($1.fractionUsed(at: now) ?? 0) }
    }
}

/// Short text for a usage window, such as "62% · resets 3:40 PM" or "24 of 25 left".
enum LimitText {
    static func describe(_ w: UsageWindow, at now: Date) -> String {
        let used = w.fractionUsed(at: now) ?? 0
        let reset = w.resetsAt.flatMap { $0 > now ? $0 : nil }
        if used >= 0.999 {
            return reset.map { "Limit hit · until \(time($0, now: now))" } ?? "Limit hit"
        }
        if w.usedFraction == nil, let rem = w.remaining, let tot = w.total, w.resetsAt.map({ $0 > now }) ?? true {
            return "\(rem) of \(tot) left"
        }
        let pct = "\(Int((used * 100).rounded()))%"
        return reset.map { "\(pct) · resets \(time($0, now: now))" } ?? "\(pct) used"
    }

    /// Numbers at least this old say so.
    static let old: TimeInterval = 30 * 60

    static func isOld(_ updated: Date?, at now: Date) -> Bool { updated.map { now.timeIntervalSince($0) >= old } ?? false }

    /// Like `describe`, with the age of old numbers: "62% · 2h ago". A limit that's hit until a known
    /// time still is, and one that has reset since doesn't depend on them.
    static func describe(_ w: UsageWindow, updated: Date?, at now: Date) -> String {
        let text = describe(w, at: now), used = w.fractionUsed(at: now) ?? 0
        guard let updated, isOld(updated, at: now), used < 0.999 || w.resetsAt == nil, w.resetsAt.map({ $0 > now }) ?? true else { return text }
        let short = used >= 0.999 || w.usedFraction == nil ? text : "\(Int((used * 100).rounded()))%"
        return "\(short) · \(DateText.short(updated, from: now)) ago"
    }

    /// "3:40 PM" today or tomorrow morning, "Thu" this week, "Dec 3" after that.
    static func time(_ date: Date, now: Date) -> String {
        let ahead = date.timeIntervalSince(now)
        if ahead < 20 * 3600 {
            let minute = Calendar.current.component(.minute, from: date)
            return minute == 0 ? date.formatted(.dateTime.hour()) : date.formatted(date: .omitted, time: .shortened)
        }
        if ahead < 6 * 86400 { return date.formatted(.dateTime.weekday(.abbreviated)) }
        return date.formatted(.dateTime.month(.abbreviated).day())
    }
}

// MARK: Parsers

/// Turns each service's usage JSON into windows. These endpoints are unofficial and change without
/// notice, so every parser checks types, ignores unknown fields, and returns nil for a shape it
/// doesn't recognise (shown as "Couldn't read usage") rather than guessing.
enum UsageParsers {
    struct ClaudeOrg: Equatable {
        var uuid: String
        var plan: String?
        var chat: Bool
    }

    /// `GET claude.ai/api/organizations`. Chat orgs come first, since they carry the usage meter.
    static func claudeOrganizations(_ data: Data) -> [ClaudeOrg]? {
        guard let list = json(data) as? [Any] else { return nil }
        let orgs: [ClaudeOrg] = list.compactMap { item in
            guard let o = item as? [String: Any], let uuid = o["uuid"] as? String, isSafeID(uuid) else { return nil }
            let caps = (o["capabilities"] as? [Any])?.compactMap { $0 as? String } ?? []
            let tier = (o["rate_limit_tier"] as? String) ?? ""
            var plan: String?
            if caps.contains("claude_max") || tier.contains("claude_max") { plan = "Max plan" }
            else if caps.contains("claude_pro") || tier.contains("claude_pro") { plan = "Pro plan" }
            else if caps.contains("raven") { plan = "Team plan" }
            return ClaudeOrg(uuid: uuid, plan: plan, chat: caps.contains("chat"))
        }
        return orgs.filter(\.chat) + orgs.filter { !$0.chat }
    }

    /// `GET claude.ai/api/organizations/{uuid}/usage`: `{five_hour: {utilization 0–100, resets_at}, seven_day: …}`.
    static func claudeUsage(_ data: Data) -> [UsageWindow]? {
        guard let root = json(data) as? [String: Any],
              root.keys.contains("five_hour") || root.keys.contains("seven_day") else { return nil }
        let known: [(key: String, label: String)] = [
            ("five_hour", "Session"), ("seven_day", "Weekly"),
            ("seven_day_opus", "Weekly Opus"), ("seven_day_sonnet", "Weekly Sonnet"),
        ]
        let named = known.compactMap { k -> UsageWindow? in
            guard let w = root[k.key] as? [String: Any], let pct = number(w["utilization"]) else { return nil }
            return UsageWindow(id: k.key, label: k.label, usedFraction: min(max(pct / 100, 0), 1),
                               remaining: nil, total: nil, resetsAt: date(w["resets_at"]))
        }
        return named + claudeLimits(root["limits"], besides: named)
    }

    /// The newer `limits` list: `[{kind: "weekly_all", group: "weekly", percent, resets_at, scope: {model: {id, display_name}}}]`.
    /// Only adds windows the named fields didn't already give.
    private static func claudeLimits(_ any: Any?, besides named: [UsageWindow]) -> [UsageWindow] {
        guard let list = any as? [[String: Any]] else { return [] }
        var ids = Set(named.map(\.id)), labels = Set(named.map(\.label))
        return list.prefix(12).compactMap { item in
            guard let kind = item["kind"] as? String, let pct = number(item["percent"]) else { return nil }
            let id: String, label: String
            switch kind {
            case "session", "five_hour": (id, label) = ("five_hour", "Session")
            case "weekly_all": (id, label) = ("seven_day", "Weekly")
            case "weekly_scoped":
                let model = (item["scope"] as? [String: Any])?["model"] as? [String: Any]
                guard let name = (model?["display_name"] as? String)?.trimmingCharacters(in: .whitespaces),
                      (1...20).contains(name.count), name.lowercased() != "all models" else { return nil }
                (id, label) = ("weekly_\(name.lowercased())", "Weekly \(name)")
            default: return nil
            }
            guard ids.insert(id).inserted, labels.insert(label).inserted else { return nil }
            return UsageWindow(id: id, label: label, usedFraction: min(max(pct / 100, 0), 1),
                               remaining: nil, total: nil, resetsAt: date(item["resets_at"]))
        }
    }

    /// `GET chatgpt.com/backend-api/wham/usage` (Codex): primary and secondary windows with
    /// `used_percent`, the window length, and a reset time. Also reads the shape Codex itself uses.
    static func codexUsage(_ data: Data, now: Date = Date()) -> (windows: [UsageWindow], plan: String?)? {
        guard let root = json(data) as? [String: Any] else { return nil }
        let containerKeys = ["rate_limit", "rate_limits"]
        guard containerKeys.contains(where: root.keys.contains) || root.keys.contains("plan_type") else { return nil }
        let containers = containerKeys.compactMap { root[$0] as? [String: Any] } + [root]
        var windows: [UsageWindow] = []
        for (keys, fallback) in [(["primary_window", "primary"], "Codex"), (["secondary_window", "secondary"], "Codex weekly")] {
            let raw = containers.lazy.compactMap { c in keys.lazy.compactMap { c[$0] as? [String: Any] }.first }.first
            guard let w = raw, let pct = number(w["used_percent"]) ?? number(w["usedPercent"]) else { continue }
            let seconds = number(w["limit_window_seconds"]) ?? number(w["window_seconds"])
                ?? number(w["window_minutes"]).map { $0 * 60 }
            let reset = date(w["reset_at"]) ?? date(w["resets_at"])
                ?? (number(w["reset_after_seconds"]) ?? number(w["resets_in_seconds"])).map { now.addingTimeInterval($0) }
            windows.append(UsageWindow(id: "codex_\(keys[1])",
                                       label: seconds.map { "Codex \(windowName($0))" } ?? fallback,
                                       usedFraction: min(max(pct / 100, 0), 1),
                                       remaining: nil, total: nil, resetsAt: reset))
        }
        return (windows, planName(root["plan_type"]))
    }

    /// `POST grok.com/rest/rate-limits` for one model: `{windowSizeSeconds, remainingQueries, totalQueries, waitTimeSeconds?}`.
    static func grokRateLimit(_ data: Data, model: String, now: Date = Date()) -> UsageWindow? {
        guard let root = json(data) as? [String: Any],
              let remaining = number(root["remainingQueries"]), let total = number(root["totalQueries"]),
              total > 0, remaining >= 0, remaining <= total * 10 else { return nil }
        let wait = number(root["waitTimeSeconds"]) ?? 0
        return UsageWindow(id: "grok_\(model)", label: grokModelName(model), usedFraction: nil,
                           remaining: Int(min(remaining, total)), total: Int(total),
                           resetsAt: wait > 0 ? now.addingTimeInterval(wait) : nil)
    }

    /// Grok Bot's usage status: `{usagePercent, nextResetTimestampUtc, sandTrialCredits, grokPlanLabel, cursorPlanName}`.
    /// No percentage means the account has no weekly allowance of its own (an enterprise pool, or no plan).
    static func grokBotUsage(_ data: Data, now: Date = Date()) -> (windows: [UsageWindow], plan: String?)? {
        guard let root = json(data) as? [String: Any] else { return nil }
        let known = ["usagePercent", "nextResetTimestampUtc", "hasAvailableUsage", "hasNonZeroIncludedLimit",
                     "includedLimitZero", "cursorPlanName", "billingBrand", "sandTrialCredits", "currentPeriodStart"]
        guard root.isEmpty || known.contains(where: { root[$0] != nil }) else { return nil }
        var windows: [UsageWindow] = []
        let pooled = root["usesPooledEnterpriseAllowance"] as? Bool ?? false
        // Without a plan the percentage only means something during the free trial.
        let hasLimit = (root["includedLimitZero"] as? Bool).map { !$0 } ?? (root["hasNonZeroIncludedLimit"] as? Bool ?? true)
        let onTrial = !hasLimit && (date(root["sandTrialExpiresAt"]).map { $0 > now } ?? false)
        if !pooled, hasLimit || onTrial, let percent = number(root["usagePercent"]), percent >= 0 {
            windows.append(UsageWindow(id: "grokbot_weekly", label: onTrial ? "Trial" : "Weekly", usedFraction: min(percent / 100, 1),
                                       remaining: nil, total: nil, resetsAt: date(root["nextResetTimestampUtc"])))
        }
        if let trial = root["sandTrialCredits"] as? [String: Any],
           let total = wholeNumber(trial["totalCents"]), total > 0 {
            let left = min(max(wholeNumber(trial["remainingCents"]) ?? 0, 0), total)
            windows.append(UsageWindow(id: "grokbot_trial", label: "Trial credit", usedFraction: 1 - left / total,
                                       remaining: nil, total: nil, resetsAt: nil))
        }
        return (windows, spacedPlanName(root["grokPlanLabel"]) ?? spacedPlanName(root["cursorPlanName"]))
    }

    /// 64-bit numbers arrive as text in this kind of reply ("500").
    private static func wholeNumber(_ any: Any?) -> Double? {
        number(any) ?? (any as? String).flatMap(Int64.init).map(Double.init)
    }

    /// Like `planName`, for names that come ready to show ("SuperGrok Heavy", "Pro+").
    private static func spacedPlanName(_ any: Any?) -> String? {
        guard let raw = (any as? String)?.trimmingCharacters(in: .whitespaces), (1...24).contains(raw.count),
              raw.allSatisfy({ $0.isASCII && ($0.isLetter || $0 == " " || $0 == "+") }) else { return nil }
        let name = raw.prefix(1).uppercased() + raw.dropFirst()
        return name.lowercased().hasSuffix(" plan") ? name : name + " plan"
    }

    static func grokModelName(_ model: String) -> String {
        let modes = ["auto": "Auto", "fast": "Fast", "expert": "Expert", "heavy": "Heavy", "grok-420-computer-use-sa": "Grok 4.3"]
        if let name = modes[model] { return name }
        return model.split(separator: "-").map { $0.prefix(1).uppercased() + $0.dropFirst() }.joined(separator: " ")
    }

    /// "5-hour", "Weekly", "3-day".
    static func windowName(_ seconds: Double) -> String {
        let hours = (seconds / 3600).rounded()
        if hours < 36 { return "\(Int(max(hours, 1)))-hour" }
        let days = (seconds / 86400).rounded()
        return days == 7 ? "weekly" : "\(Int(days))-day"
    }

    // MARK: Helpers

    static func json(_ data: Data) -> Any? {
        guard !data.isEmpty else { return nil }
        return try? JSONSerialization.jsonObject(with: data, options: [.fragmentsAllowed])
    }

    /// A finite number, but not a JSON boolean.
    static func number(_ any: Any?) -> Double? {
        guard let n = any as? NSNumber, CFGetTypeID(n) != CFBooleanGetTypeID() else { return nil }
        let v = n.doubleValue
        return v.isFinite ? v : nil
    }

    /// ISO 8601 (with or without fractional seconds) or Unix time in seconds or milliseconds.
    static func date(_ any: Any?) -> Date? {
        if let v = number(any) {
            let seconds = v > 1e12 ? v / 1000 : v
            return seconds > 1e9 ? Date(timeIntervalSince1970: seconds) : nil
        }
        guard let s = any as? String, !s.isEmpty else { return nil }
        if let d = isoFractional.date(from: s) ?? isoPlain.date(from: s) { return d }
        if let v = Double(s) { return date(NSNumber(value: v)) }
        return nil
    }

    private static let isoFractional: ISO8601DateFormatter = {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return f
    }()
    private static let isoPlain = ISO8601DateFormatter()

    /// IDs go into URL paths, so only plain UUID characters are accepted.
    static func isSafeID(_ s: String) -> Bool {
        (8...64).contains(s.count) && s.allSatisfy { $0.isASCII && ($0.isHexDigit || $0 == "-") }
    }

    /// "plus" → "Plus plan". Only short plain words, so nothing odd from the server reaches the UI.
    static func planName(_ any: Any?) -> String? {
        guard let raw = any as? String, (1...20).contains(raw.count),
              raw.allSatisfy({ $0.isASCII && ($0.isLetter || $0 == "_") }) else { return nil }
        let word = raw.replacingOccurrences(of: "_", with: " ").lowercased()
        return word.prefix(1).uppercased() + word.dropFirst() + " plan"
    }
}

// MARK: Self-test

#if DEBUG
/// `GlassWidgets --limits-selftest` runs the parsers on sample responses, prints PASS/FAIL, and exits.
enum AILimitsSelfTest {
    static func runIfRequested() {
        guard CommandLine.arguments.contains("--limits-selftest") else { return }
        exit(run() ? 0 : 1)
    }

    @discardableResult
    static func run() -> Bool {
        var failures = 0
        func check(_ name: String, _ ok: Bool) {
            print(ok ? "PASS" : "FAIL", name)
            if !ok { failures += 1 }
        }
        func d(_ s: String) -> Data { Data(s.utf8) }
        let now = Date(timeIntervalSince1970: 1_795_000_000)

        // Claude
        let claude = UsageParsers.claudeUsage(d("""
        {"five_hour":{"utilization":37.5,"resets_at":"2026-11-26T20:00:00.123456+00:00"},
         "seven_day":{"utilization":12,"resets_at":"2026-11-30T09:00:00Z"},
         "seven_day_oauth_apps":null,"seven_day_opus":null,
         "seven_day_sonnet":{"utilization":3,"resets_at":null},
         "extra_usage":{"is_enabled":false,"monthly_limit":null,"used_credits":null,"utilization":null},
         "some_new_field":{"x":1}}
        """))
        check("claude: three windows", claude?.map(\.id) == ["five_hour", "seven_day", "seven_day_sonnet"])
        check("claude: session 37.5%", claude?.first?.usedFraction == 0.375)
        check("claude: microsecond reset time",
              abs((claude?.first?.resetsAt?.timeIntervalSince1970 ?? 0)
                  - (UsageParsers.date("2026-11-26T20:00:00Z")?.timeIntervalSince1970 ?? 1) - 0.123) < 0.01)
        check("claude: plain reset time", claude?[1].resetsAt == UsageParsers.date("2026-11-30T09:00:00Z"))
        check("claude: missing reset is nil", claude?[2].resetsAt == nil)
        check("claude: all null is empty", UsageParsers.claudeUsage(d(#"{"five_hour":null,"seven_day":null}"#)) == [])
        check("claude: string utilization skipped",
              UsageParsers.claudeUsage(d(#"{"five_hour":{"utilization":"40"},"seven_day":{"utilization":250}}"#))?
                .map(\.usedFraction) == [1])
        check("claude: error body unrecognised",
              UsageParsers.claudeUsage(d(#"{"type":"error","error":{"type":"permission_error"}}"#)) == nil)
        check("claude: array unrecognised", UsageParsers.claudeUsage(d("[]")) == nil)
        check("claude: html unrecognised", UsageParsers.claudeUsage(d("<html>Just a moment...</html>")) == nil)

        let orgs = UsageParsers.claudeOrganizations(d("""
        [{"uuid":"11111111-2222-3333-4444-555555555555","name":"API org","capabilities":["api"]},
         {"uuid":"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee","name":"Personal","capabilities":["chat","claude_max"],
          "rate_limit_tier":"default_claude_max_20x","extra":null},
         {"uuid":"../../evil","capabilities":["chat"]},
         {"name":"no uuid"}, 5, null]
        """))
        check("claude orgs: chat first, bad ids dropped",
              orgs?.map(\.uuid) == ["aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", "11111111-2222-3333-4444-555555555555"])
        check("claude orgs: plan", orgs?.first?.plan == "Max plan")
        check("claude orgs: object unrecognised", UsageParsers.claudeOrganizations(d(#"{"error":"x"}"#)) == nil)

        // ChatGPT / Codex
        let codex = UsageParsers.codexUsage(d("""
        {"plan_type":"plus","rate_limit":{"allowed":true,"limit_reached":false,
          "primary_window":{"used_percent":42,"limit_window_seconds":18000,"reset_after_seconds":3600,"reset_at":1795003600},
          "secondary_window":{"used_percent":7.5,"limit_window_seconds":604800,"reset_after_seconds":86400}},
         "credits":{"has_credits":false,"unlimited":false,"balance":null},"new_thing":[1,2]}
        """), now: now)
        check("codex: two windows", codex?.windows.count == 2)
        check("codex: labels", codex?.windows.map(\.label) == ["Codex 5-hour", "Codex weekly"])
        check("codex: used", codex?.windows.map(\.usedFraction) == [0.42, 0.075])
        check("codex: reset_at preferred", codex?.windows.first?.resetsAt == Date(timeIntervalSince1970: 1_795_003_600))
        check("codex: reset_after fallback", codex?.windows.last?.resetsAt == now.addingTimeInterval(86400))
        check("codex: plan", codex?.plan == "Plus plan")
        let cli = UsageParsers.codexUsage(d("""
        {"rate_limits":{"primary":{"used_percent":100.0,"window_minutes":300,"resets_in_seconds":120},"secondary":null}}
        """), now: now)
        check("codex: cli shape", cli?.windows.count == 1 && cli?.windows.first?.usedFraction == 1
              && cli?.windows.first?.resetsAt == now.addingTimeInterval(120))
        let free = UsageParsers.codexUsage(d(#"{"plan_type":"free","rate_limit":null}"#))
        check("codex: no meter is empty", free?.windows == [] && free?.plan == "Free plan")
        check("codex: odd plan ignored", UsageParsers.codexUsage(d(#"{"plan_type":"<b>x</b>","rate_limit":{}}"#))?.plan == nil)
        check("codex: error unrecognised", UsageParsers.codexUsage(d(#"{"detail":"Unauthorized"}"#)) == nil)
        check("codex: bool percent ignored",
              UsageParsers.codexUsage(d(#"{"rate_limit":{"primary_window":{"used_percent":true}}}"#))?.windows == [])

        // Grok
        let grok = UsageParsers.grokRateLimit(d(#"{"windowSizeSeconds":7200,"remainingQueries":24,"totalQueries":25,"remainingTokens":80000}"#),
                                              model: "grok-4", now: now)
        check("grok: counts", grok?.remaining == 24 && grok?.total == 25 && grok?.resetsAt == nil)
        check("grok: label", grok?.label == "Grok 4" && UsageParsers.grokModelName("grok-4-heavy") == "Grok 4 Heavy"
              && UsageParsers.grokModelName("expert") == "Expert")
        let waiting = UsageParsers.grokRateLimit(d(#"{"windowSizeSeconds":7200,"remainingQueries":0,"totalQueries":25,"waitTimeSeconds":600}"#),
                                                 model: "grok-3", now: now)
        check("grok: wait time", waiting?.resetsAt == now.addingTimeInterval(600))
        check("grok: zero total skipped", UsageParsers.grokRateLimit(d(#"{"remainingQueries":0,"totalQueries":0}"#), model: "x") == nil)
        check("grok: missing fields", UsageParsers.grokRateLimit(d(#"{"error":"unknown model"}"#), model: "x") == nil)
        check("grok: empty body", UsageParsers.grokRateLimit(Data(), model: "x") == nil)

        let listed = UsageParsers.claudeUsage(d(#"{"five_hour":null,"seven_day":{"utilization":10},"limits":[{"kind":"session","percent":25},{"kind":"weekly_all","percent":99},{"kind":"weekly_scoped","percent":60,"scope":{"model":{"id":"x","display_name":"Opus"}}},{"kind":"other","percent":5}]}"#))
        check("claude: limits list fills gaps only", listed?.map(\.label) == ["Weekly", "Session", "Weekly Opus"])
        check("claude: named weekly wins", listed?.first?.usedFraction == 0.1)

        // Grok Bot
        check("grokbot: plan word not doubled", UsageParsers.grokBotUsage(d(#"{"usagePercent":1,"grokPlanLabel":"Grok Bot Plan"}"#))?.plan == "Grok Bot Plan")
        let bot = UsageParsers.grokBotUsage(d(#"{"usagePercent":37.5,"nextResetTimestampUtc":"2026-12-30T08:00:00Z","hasNonZeroIncludedLimit":true,"grokPlanLabel":"SuperGrok Heavy"}"#))
        check("grokbot: weekly percent", bot?.windows.count == 1 && bot?.windows.first?.usedFraction == 0.375)
        check("grokbot: reset time", bot?.windows.first?.resetsAt == ISO8601DateFormatter().date(from: "2026-12-30T08:00:00Z"))
        check("grokbot: plan with a space", bot?.plan == "SuperGrok Heavy plan")
        let trial = UsageParsers.grokBotUsage(d(#"{"cursorPlanName":"free","sandTrialCredits":{"remainingCents":"250","totalCents":"1000"}}"#))
        check("grokbot: trial credit sent as text", trial?.windows.first?.usedFraction == 0.75 && trial?.plan == "Free plan")
        check("grokbot: enterprise pool has no meter", UsageParsers.grokBotUsage(d(#"{"usagePercent":10,"usesPooledEnterpriseAllowance":true}"#))?.windows == [])
        check("grokbot: over the limit is full", UsageParsers.grokBotUsage(d(#"{"usagePercent":140}"#))?.windows.first?.usedFraction == 1)
        check("grokbot: no plan, no meter", UsageParsers.grokBotUsage(d(#"{"usagePercent":0,"includedLimitZero":true}"#))?.windows == [])
        check("grokbot: free trial", UsageParsers.grokBotUsage(d(#"{"usagePercent":20,"includedLimitZero":true,"sandTrialExpiresAt":"2999-01-01T00:00:00Z"}"#))?.windows.first?.label == "Trial")
        check("grokbot: error unrecognised", UsageParsers.grokBotUsage(d(#"{"error":"nope"}"#)) == nil)
        check("grokbot: session cookie", BrowserUsage.isSessionCookie(.grokBot)("WorkosCursorSessionToken"))

        // Dates and ids
        check("date: unix seconds", UsageParsers.date(1_795_000_000) == now)
        check("date: unix ms", UsageParsers.date(1_795_000_000_000) == now)
        check("date: small number rejected", UsageParsers.date(3600) == nil)
        check("date: offset", UsageParsers.date("2026-11-26T22:00:00+02:00") == UsageParsers.date("2026-11-26T20:00:00Z"))
        check("date: junk", UsageParsers.date("soon") == nil)
        check("id: path chars rejected", !UsageParsers.isSafeID("abc/def-0000") && UsageParsers.isSafeID("abcdef12-3456"))

        // Text
        let session = UsageWindow(id: "a", label: "Session", usedFraction: 0.62, remaining: nil, total: nil,
                                  resetsAt: now.addingTimeInterval(3600))
        check("text: percent", LimitText.describe(session, at: now).hasPrefix("62% · resets "))
        check("text: counts", LimitText.describe(grok!, at: now) == "24 of 25 left")
        check("text: hit", LimitText.describe(waiting!, at: now).hasPrefix("Limit hit · until "))
        let known = now.addingTimeInterval(-45 * 60)
        check("text: new numbers have no age", LimitText.describe(session, updated: now, at: now) == LimitText.describe(session, at: now))
        check("text: old numbers say so", LimitText.describe(session, updated: known, at: now) == "62% · 45m ago" && LimitText.describe(grok!, updated: known, at: now) == "24 of 25 left · 45m ago")
        check("text: an old limit with a time is still hit", LimitText.describe(waiting!, updated: known, at: now) == LimitText.describe(waiting!, at: now))
        var full = session
        full.usedFraction = 1; full.resetsAt = nil
        check("text: an old limit without a time says its age", LimitText.describe(full, updated: known, at: now) == "Limit hit · 45m ago")
        check("text: past reset counts as unused", LimitText.describe(session, at: now.addingTimeInterval(7200)) == "0% used")
        let status = AILimitStatus(windows: [session, grok!])
        check("most constrained", status.mostConstrained(at: now)?.id == "a")

        // Store merging
        let store = AILimitStore()
        store.update(site: .chatgpt, windows: [session], source: .codexLogs, asOf: now)
        store.update(site: .chatgpt, windows: codex!.windows, source: .account, asOf: now.addingTimeInterval(-60))
        check("merge: fresher logs win", store.status[.chatgpt]?.source == .codexLogs)
        store.update(site: .chatgpt, windows: [], source: .account, asOf: now.addingTimeInterval(60))
        check("merge: empty account doesn't hide logs", store.status[.chatgpt]?.source == .codexLogs)
        store.update(site: .chatgpt, windows: codex!.windows, source: .account, asOf: now.addingTimeInterval(120))
        check("merge: fresher account wins", store.status[.chatgpt]?.source == .account)
        store.update(site: .chatgpt, windows: [session], source: .account, asOf: now)
        check("merge: older report ignored", store.status[.chatgpt]?.windows.count == 2)
        store.clear(site: .chatgpt, source: .account)
        check("merge: clear falls back", store.status[.chatgpt]?.source == .codexLogs)
        store.reportNotice(site: .chatgpt, limited: true, resetText: "5 PM")
        check("notice kept with windows", store.noticeActive(.chatgpt) && store.status[.chatgpt]?.windows.count == 1)
        store.reportNotice(site: .chatgpt, limited: true, resetText: "5 PM", seen: Date().addingTimeInterval(-AILimitStore.noticeLifetime - 1))
        check("notice expires from when it was last seen", !store.noticeActive(.chatgpt))
        store.reportNotice(site: .chatgpt, limited: true, resetText: "5 PM", seen: Date().addingTimeInterval(-60))
        check("notice refreshed while showing", store.noticeActive(.chatgpt))

        // Codex logs use the same ids and labels as the account check, so switching source doesn't relabel.
        let logged = AISessionLogs.usageWindows([
            "primary": ["used_percent": 42, "window_minutes": 300, "resets_at": 1_795_003_600],
            "secondary": ["used_percent": 7.5, "window_minutes": 10080, "resets_in_seconds": 86400],
        ], recordedAt: now)
        check("codex logs: ids match account", logged.map(\.id) == codex?.windows.map(\.id))
        check("codex logs: labels match account", logged.map(\.label) == codex?.windows.map(\.label))
        check("codex logs: resets", logged.map(\.resetsAt) == codex?.windows.map(\.resetsAt))

        // On-screen limit notices: only a time-like reset is ever kept.
        check("notice: claude code", LimitNotice.match("You've hit your limit · resets 3pm (Europe/London)") == "3pm (Europe/London)")
        check("notice: try again in", LimitNotice.match("Usage limit reached. Try again in 5 minutes.") == "5 minutes")
        check("notice: until time", LimitNotice.match("You've reached your message limit until 4:15 PM.") == "4:15 PM")
        check("notice: tomorrow", LimitNotice.match("You hit the rate limit. Available again at tomorrow at 9 AM") == "tomorrow at 9 AM")
        check("notice: duration", LimitNotice.match("Rate limit reached, resets in 2 hours 13 min") == "2 hours 13 min")
        check("notice: other text dropped", LimitNotice.match("why do I hit the rate limit until my boss approves 3 things") == "")
        check("notice: no limit", LimitNotice.match("We'll wait until 5pm") == nil)

        // Claude Code session logs (types only, made-up entries).
        func lines(_ entries: String...) -> [Data] { entries.map { Data($0.utf8) } }
        let endTurn = #"{"type":"assistant","timestamp":"2026-11-26T10:00:00Z","message":{"stop_reason":"end_turn","content":[{"type":"text"}]}}"#
        let bash = #"{"type":"assistant","timestamp":"2026-11-26T10:00:00Z","message":{"stop_reason":"tool_use","content":[{"type":"tool_use","name":"Bash"}]}}"#
        let thinking = #"{"type":"assistant","timestamp":"2026-11-26T10:00:00Z","message":{"stop_reason":"tool_use","content":[{"type":"thinking"}]}}"#
        let compact = #"{"type":"user","isCompactSummary":true,"isVisibleInTranscriptOnly":true,"message":{"content":"summary"}}"#
        let command = #"{"type":"user","message":{"content":"<local-command-stdout>x</local-command-stdout>"}}"#
        let boundary = #"{"type":"system","subtype":"compact_boundary"}"#
        check("logs: manual /compact stays idle",
              AISessionLogs.parseClaude(lines(endTurn, boundary, compact, command, command))?.state == .idle)
        check("logs: tool call is pending", AISessionLogs.parseClaude(lines(bash))?.pendingTools == ["Bash"])
        check("logs: thinking before a call isn't a call", AISessionLogs.parseClaude(lines(thinking))?.pendingTools == [])
        let side = endTurn.replacingOccurrences(of: #""type":"assistant""#, with: #""type":"assistant","isSidechain":true"#)
        check("logs: side chain skipped in a session", AISessionLogs.parseClaude(lines(side)) == nil)
        check("logs: side chain read in a subagent", AISessionLogs.parseClaude(lines(side), includeSidechain: true)?.state == .idle)

        // Browser sign-ins: cookie decryption the way Chromium does it, and profile order.
        if let key = ChromeCookies.deriveKey(Data("peanuts".utf8)) {
            check("chrome: key is 16 bytes", key.count == 16)
            let host = Data(SHA256.hash(data: Data(".claude.ai".utf8)))
            let modern = ChromeCookies.encryptForTest("sk-ant-test-value", key: key, hostPrefix: host)
            check("chrome: decrypts v24 cookie", ChromeCookies.decrypt(modern, key: key, host: ".claude.ai") == "sk-ant-test-value")
            check("chrome: other host's prefix kept", ChromeCookies.decrypt(modern, key: key, host: "claude.ai") != "sk-ant-test-value")
            let old = ChromeCookies.encryptForTest("plain-old", key: key, hostPrefix: nil)
            check("chrome: decrypts older cookie", ChromeCookies.decrypt(old, key: key, host: nil) == "plain-old")
            check("chrome: v24 file with an unprefixed value", ChromeCookies.decrypt(old, key: key, host: ".claude.ai") == "plain-old")
            let wrong = ChromeCookies.deriveKey(Data("not it".utf8))!
            check("chrome: wrong key gives nothing", ChromeCookies.decrypt(modern, key: wrong, host: ".claude.ai") == nil)
            check("chrome: unknown prefix ignored", ChromeCookies.decrypt(Data("v99abc".utf8), key: key, host: nil) == nil)
        } else {
            check("chrome: key derivation", false)
        }
        // A fake browser cookie file run through the real reader: host filtering, expiry,
        // plain and encrypted values, header-unsafe values, and a missing file.
        if let key = ChromeCookies.deriveKey(Data("peanuts".utf8)) {
            let dir = FileManager.default.temporaryDirectory.appendingPathComponent("gw-selftest-\(UUID().uuidString)")
            try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
            defer { try? FileManager.default.removeItem(at: dir) }
            let path = dir.appendingPathComponent("Cookies").path
            var db: OpaquePointer?
            sqlite3_open(path, &db)
            sqlite3_exec(db, "CREATE TABLE meta(key TEXT, value TEXT); INSERT INTO meta VALUES('version','24'); CREATE TABLE cookies(host_key TEXT, name TEXT, value TEXT, encrypted_value BLOB, expires_utc INTEGER);", nil, nil, nil)
            let future: Int64 = Int64((Date().timeIntervalSince1970 + 11_644_473_600 + 86400) * 1_000_000)
            let past: Int64 = 13_000_000_000_000_000
            func insert(_ host: String, _ name: String, plain: String = "", secret: String? = nil, expires: Int64) {
                var stmt: OpaquePointer?
                sqlite3_prepare_v2(db, "INSERT INTO cookies VALUES(?1, ?2, ?3, ?4, ?5)", -1, &stmt, nil)
                let t = unsafeBitCast(-1, to: sqlite3_destructor_type.self)
                sqlite3_bind_text(stmt, 1, host, -1, t)
                sqlite3_bind_text(stmt, 2, name, -1, t)
                sqlite3_bind_text(stmt, 3, plain, -1, t)
                let blob = secret.map { ChromeCookies.encryptForTest($0, key: key, hostPrefix: Data(SHA256.hash(data: Data(host.utf8)))) } ?? Data()
                _ = blob.withUnsafeBytes { sqlite3_bind_blob(stmt, 4, $0.baseAddress, Int32(blob.count), t) }
                sqlite3_bind_int64(stmt, 5, expires)
                sqlite3_step(stmt)
                sqlite3_finalize(stmt)
            }
            insert(".claude.ai", "sessionKey", secret: "dot-value", expires: future)
            insert("claude.ai", "sessionKey", secret: "host-value", expires: future)
            insert("claude.ai", "plain", plain: "p1", expires: 0)
            insert("claude.ai", "old", secret: "gone", expires: past)
            insert("evil.claude.ai", "sub", secret: "nope", expires: future)
            insert("notclaude.ai", "x", secret: "nope", expires: future)
            insert("claude.ai", "bad", plain: "a\r\nX-Evil: 1", expires: future)
            sqlite3_close(db)
            let read = ChromeCookies.read(URL(fileURLWithPath: path), domains: ["claude.ai", "grok.com"], key: key)
            let jar = read?["claude.ai"] ?? [:]
            check("cookies: file read", read != nil)
            check("cookies: host-only wins over .domain", jar["sessionKey"] == "host-value")
            check("cookies: plain and session cookies kept", jar["plain"] == "p1")
            check("cookies: expired dropped", jar["old"] == nil)
            check("cookies: subdomain and look-alike hosts dropped", jar["sub"] == nil && jar["x"] == nil && jar.count == 2)
            check("cookies: header-unsafe value dropped", jar["bad"] == nil)
            check("cookies: other domain empty", (read?["grok.com"] ?? [:]).isEmpty)
            let wrongKey = ChromeCookies.deriveKey(Data("not it".utf8))!
            var stats = ChromeCookies.ReadStats()
            let locked = ChromeCookies.read(URL(fileURLWithPath: path), domains: ["claude.ai"], key: wrongKey, stats: &stats)
            check("cookies: wrong key keeps the sign-in's name, not its value",
                  locked?["claude.ai"]?["sessionKey"] == nil && stats.dropped["claude.ai"]?.contains("sessionKey") == true && stats.undecryptable > 0)
            check("cookies: missing file is a failure", ChromeCookies.read(dir.appendingPathComponent("nope"), domains: ["claude.ai"], key: key) == nil)
            check("cookies: temp copies cleaned up", (try? FileManager.default.contentsOfDirectory(atPath: FileManager.default.temporaryDirectory.path))?.contains { $0.hasPrefix("gw-") && !$0.hasPrefix("gw-selftest") } == false)
        }
        let state = Data(#"{"profile":{"last_used":"Profile 1","info_cache":{"Default":{},"Profile 1":{},"../evil":{}}}}"#.utf8)
        check("chrome: last used profile first, odd names dropped", ChromeCookies.profiles(localState: state) == ["Profile 1", "Default"])
        check("chrome: claude session cookie", BrowserUsage.isSessionCookie(.claude)("sessionKey"))
        check("chrome: chatgpt split session cookie", BrowserUsage.isSessionCookie(.chatgpt)("__Secure-next-auth.session-token.0"))

        print(failures == 0 ? "limits selftest: all passed" : "limits selftest: \(failures) failed")
        return failures == 0
    }
}
#endif
