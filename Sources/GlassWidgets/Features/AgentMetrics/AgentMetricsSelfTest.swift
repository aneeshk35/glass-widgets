#if DEBUG
import Foundation

/// Checks prices, log counting, context sizes, the cache clock and the alarm on made-up data.
enum AgentMetricsSelfTest {
    static func run() -> [String] {
        var bad: [String] = []
        func check(_ ok: Bool, _ what: String) { if !ok { bad.append(what) } }
        func near(_ a: Double?, _ b: Double) -> Bool { a.map { abs($0 - b) < 1e-9 } ?? false }

        // MARK: Prices
        let million = SpendTokens(input: 1_000_000, read: 1_000_000, write5: 1_000_000, write60: 1_000_000, output: 1_000_000, searches: 1000)
        func cost(_ t: SpendTokens, _ use: SpendUse) -> Double? { SpendPrices.builtIn[SpendPrices.plain(use.model)].map { SpendPrices.cost(t, of: use, at: $0) } }
        check(near(cost(million, SpendUse(model: "claude-opus-5-6", prompt: 1)), 4 + 0.2 + 5 + 8 + 20 + 10), "Opus 5.6")
        check(near(cost(million, SpendUse(model: "claude-opus-5-6", prompt: 1, fast: true)), (4 + 0.2 + 5 + 8 + 20) * 2 + 10), "fast mode")
        check(near(cost(million, SpendUse(model: "claude-opus-5-6", prompt: 1, us: true)), 37.2 * 1.1 + 10), "US only")
        check(near(cost(million, SpendUse(model: "claude-opus-5-6", prompt: 900_000)), 47.2), "no long price on Opus 5.6")
        let out = SpendTokens(output: 1_000_000)
        check(near(cost(out, SpendUse(model: "claude-haiku-5-5", prompt: 100_000)), 0.5) && near(cost(out, SpendUse(model: "claude-haiku-5-5", prompt: 100_001)), 2.5), "Haiku 5.5 over 100k")
        check(near(cost(out, SpendUse(model: "gpt-6.2-sol", prompt: 272_000)), 10) && near(cost(out, SpendUse(model: "gpt-6.2-sol", prompt: 272_001)), 15), "GPT over 272k")
        check(cost(out, SpendUse(model: "mystery-1", prompt: 1)) == nil, "no made-up price")
        for (from, to) in [("claude-opus-4-5-20251101", "claude-opus-4-5"), ("us.anthropic.claude-opus-4-5-20251101-v1:0", "claude-opus-4-5"), ("anthropic/claude-opus-5-6[1m]", "claude-opus-5-6"),
                           ("claude-sonnet-4-5@20250929", "claude-sonnet-4-5"), ("gpt-6.2-sol", "gpt-6.2-sol"), ("gpt-5.4-2026-03-05", "gpt-5.4")] {
            check(SpendPrices.plain(from) == to, "same model: \(from)")
        }
        check(SpendUse.title("claude-opus-5-6") == "Opus 5.6" && SpendUse.title("claude-opus-5") == "Opus 5" && SpendUse.title("gpt-6.2-sol") == "GPT-6.2 Sol" && SpendUse.title("gpt-5.3-codex") == "GPT-5.3 Codex", "names")
        let use = SpendUse(model: "claude-opus-5-6", prompt: 250_000, fast: true)
        check(SpendUse(key: use.key) == use, "kinds of request survive saving")
        let web: [String: Any] = ["anthropic": ["models": [
            "claude-new-9": ["cost": ["input": 3, "output": 15, "cache_read": 0.3, "cache_write": 3.75]],
            "claude-tier-9": ["cost": ["input": 1, "output": 2, "cache_read": 0.1, "cache_write": 1.25, "tiers": [["input": 5, "output": 10, "cache_read": 0.5, "cache_write": 6.25, "tier": ["type": "context", "size": 100_000]]]]],
            "claude-free": ["name": "no cost"], "claude-odd": ["cost": ["input": -1, "output": 2]]] as [String: [String: Any]]],
            "openai": ["models": ["gpt-9": ["cost": ["input": 2, "output": 8, "cache_read": 0.5]]] as [String: [String: Any]]]]
        let rates = SpendPrices.parse(web)
        check(rates?.count == 3 && rates?["claude-new-9"]?.base == SpendPrice(3, 15, read: 0.3, write5: 3.75, write60: 6), "price list")
        check(rates?["claude-tier-9"]?.above == 100_000 && rates?["claude-tier-9"]?.long?.output == 10 && rates?["gpt-9"]?.base.write5 == 2, "price list tiers")
        check(SpendPrices.parse(["x": 1]) == nil, "a strange reply is ignored")
        // Several, since a dictionary's order changes with every launch.
        let dated = Dictionary(uniqueKeysWithValues: (1...9).flatMap { [("gpt-\($0)", ["cost": ["input": 2, "output": 8]]), ("gpt-\($0)-2026-01-02", ["cost": ["input": 5, "output": 15]])] }
                               + [("gpt-old-2026-01-02", ["cost": ["input": 1, "output": 3]])]) as [String: [String: Any]]
        let plain = SpendPrices.parse(["anthropic": ["models": [String: [String: Any]]()], "openai": ["models": dated]])
        check((1...9).allSatisfy { plain?["gpt-\($0)"]?.base.output == 8 } && plain?["gpt-old"]?.base.output == 3, "a dated version doesn't set the price of the plain name")
        let spent = AISpendStore.Summary(days: [.init(id: 1, letter: "T", cost: 4)])
        check(AISpendStore.glance(spent, .none).caption == "today at API prices" && AISpendStore.glance(spent, .unreadable).caption == "couldn't read the logs"
              && AISpendStore.glance(spent, .unreadable).value.isEmpty, "an old sum isn't today's")

        // MARK: Claude Code's log
        func claude(_ s: String) -> [SpendEvent] { Data(s.utf8).withUnsafeBytes { SpendFile.claude($0) } }
        func reply(_ id: String, _ output: Int, at: String = "2026-12-27T12:00:00.000Z", extra: String = "") -> String {
            "{\"type\":\"assistant\",\"timestamp\":\"\(at)\",\"requestId\":\"r\",\"message\":{\"id\":\"\(id)\",\"model\":\"claude-opus-5-6\",\"usage\":{\"input_tokens\":2,\"cache_read_input_tokens\":100,\"cache_creation_input_tokens\":30,\"cache_creation\":{\"ephemeral_5m_input_tokens\":10,\"ephemeral_1h_input_tokens\":20},\"output_tokens\":\(output),\"speed\":\"standard\"\(extra)}}}"
        }
        let one = claude(reply("m1", 5))
        check(one.count == 1 && one[0].tokens == SpendTokens(input: 2, read: 100, write5: 10, write60: 20, output: 5), "reads a reply")
        check(claude(reply("m1", 5, extra: ",\"x\":\"cut \\ud83d\"")) == one, "counts a reply with half an emoji")
        let two = claude(reply("m2", 5, extra: ",\"iterations\":[{\"type\":\"message\",\"input_tokens\":1},{\"type\":\"advisor_message\",\"model\":\"claude-fable-5-2\",\"input_tokens\":7,\"output_tokens\":3}]"))
        check(two.count == 2 && two[1].use.model == "claude-fable-5-2" && two[1].tokens == SpendTokens(input: 7, output: 3) && two[0].key != two[1].key, "an advisor is counted by itself")
        check(claude(reply("m3", 5).replacingOccurrences(of: "claude-opus-5-6", with: "<synthetic>")).isEmpty, "made-up replies cost nothing")
        check(claude("{\"type\":\"user\",\"toolUseResult\":{\"usage\":{},\"type\":\"assistant\"}}").isEmpty, "only replies count")

        let noon = DateText.parse("2026-12-27T12:00:00.000Z")!, today = SpendLedger.day(noon)
        var ledger = SpendLedger()
        check(ledger.add(one[0], today: today) && !ledger.add(one[0], today: today), "a reply counts once")
        check(ledger.add(claude(reply("m1", 9))[0], today: today), "a longer copy adds the rest")
        check(ledger.used[today]?[one[0].use.key] == SpendTokens(input: 2, read: 100, write5: 10, write60: 20, output: 9), "totals")
        check(!ledger.add(claude(reply("old", 9, at: "2026-12-10T12:00:00.000Z"))[0], today: today), "older than the chart")
        if let data = try? JSONEncoder().encode(ledger), var back = try? JSONDecoder().decode(SpendLedger.self, from: data) {
            check(back.used == ledger.used && !back.add(one[0], today: today), "remembers after a restart")
            back.trim(today: today + 10)
            check(back.used.isEmpty, "old days go")
        } else { bad.append("saving totals") }
        check(SpendLedger.day(Date(timeIntervalSince1970: 86_400 - 3600), TimeZone(secondsFromGMT: 7200)!) == 1, "days follow the local clock")

        // MARK: Codex's log
        var model: String?, total: SpendTokens?, blanks = 0
        func codex(_ s: String) -> SpendEvent? { Data(s.utf8).withUnsafeBytes { SpendFile.codex($0, model: &model, total: &total) { _ in blanks += 1 } } }
        func count(_ sum: (Int, Int, Int), _ last: (Int, Int, Int), all: Int = 1) -> String {
            func u(_ t: (Int, Int, Int)) -> String { "{\"input_tokens\":\(t.0),\"cached_input_tokens\":\(t.1),\"output_tokens\":\(t.2),\"total_tokens\":\(all)}" }
            return "{\"timestamp\":\"2026-12-27T12:00:00.000Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"total_token_usage\":\(u(sum)),\"last_token_usage\":\(u(last))}}}"
        }
        check(codex("{\"type\":\"turn_context\",\"payload\":{\"model\":\"gpt-6.2-sol\",\"x\":\"turn_context\"}}") == nil && model == "gpt-6.2-sol", "Codex model")
        let a = codex(count((100, 40, 10), (100, 40, 10)))
        check(a?.tokens == SpendTokens(input: 60, read: 40, output: 10) && a?.use.model == "gpt-6.2-sol", "cached tokens aren't counted twice")
        check(codex(count((100, 40, 10), (100, 40, 10))) == nil, "a repeat adds nothing")
        check(codex(count((300, 200, 25), (200, 160, 15)))?.tokens == SpendTokens(input: 40, read: 160, output: 15), "the difference is counted")
        check(codex(count((0, 0, 0), (0, 0, 0), all: 5000)) == nil && blanks == 1, "missing counts are noticed")

        let s = AISpendStore.summary(ledger, today: today) { t, u in cost(t, u) }
        check(s.days.count == 7 && s.days.last?.letter == Calendar.current.veryShortStandaloneWeekdaySymbols[0] && s.models.map(\.id) == ["Opus 5.6"] && s.today > 0, "a Sunday's summary")
        check(AISpendStore.summary(ledger, today: today) { _, _ in nil }.gaps == "Without Opus 5.6, no price", "says what's left out")

        // MARK: Context
        for (m, size) in [("claude-opus-5-6", 1_000_000), ("claude-opus-4-8", 1_000_000), ("claude-opus-4-6", 200_000), ("claude-opus-4-6[1m]", 1_000_000), ("claude-opus-4-20250514", 200_000),
                          ("claude-sonnet-5", 1_000_000), ("claude-sonnet-4-6", 200_000), ("claude-haiku-4-5-20251001", 200_000), ("claude-haiku-5-5", 1_000_000), ("claude-fable-5-2", 1_000_000),
                          ("claude-mythos-5", 1_000_000), ("claude-3-5-sonnet-20241022", 200_000), ("claude-opus-7", 1_000_000), ("", 200_000)] {
            check(AgentWindow.claude(m) == size, "window of \(m)")
        }

        // MARK: Cache clock
        func session(_ state: CodeSession.State = .working) -> CodeSession {
            CodeSession(id: "s", site: .claude, project: "p", state: state, helpers: 0, inApp: false, lastActivity: Date())
        }
        typealias Cache = CacheCountdownStore
        check(Cache.clock(3000).0 == "50" && Cache.clock(3000).1 == "min" && Cache.clock(601).0 == "11" && Cache.clock(59.4).0 == "1:00" && Cache.clock(600).0 == "10:00", "clock text")
        check(Cache.ticks(.warm(name: "", left: 3000, life: 3600)) == 15 && Cache.ticks(.warm(name: "", left: 605, life: 3600)) == 5 && Cache.ticks(.warm(name: "", left: 20, life: 300)) == 1, "ticks only as often as it shows")
        check(Cache.ticks(.cold(name: "", since: 1)) == nil && Cache.ticks(.none) == nil, "a cold cache doesn't tick")

        var squeezed = AgentDetail(session: session(.idle), contextTokens: 21_000)
        check(Cache.compacted(squeezed) && !Cache.compacted(AgentDetail(session: session())), "compacting leaves a size and no cache")
        squeezed.lastRequest = Date()
        check(!Cache.compacted(squeezed), "the next reply starts a new cache")

        // MARK: Alarm
        typealias Alarm = RunawayAlarmStore
        let now = Date()
        var clock = AgentTurnClock()
        var d = AgentDetail(session: session(), turnStarted: now.addingTimeInterval(-120), repeatedFailures: 4)
        func flags(_ rates: [String: Double] = [:], usual: Double? = nil, rules: Alarm.Rules = .init(), fine: [String: Date] = [:]) -> [Alarm.Flag.Why] {
            clock.update([d], now: now)
            return Alarm.flags([d], clock: clock, rates: rates, usual: usual, rules: rules, fine: fine, now: now).map(\.why)
        }
        check(flags() == [.failing(4)], "four failures in a row")
        check(flags(fine: ["s": d.turnStarted!]).isEmpty, "the person said it's fine")
        check(flags(fine: ["s": now.addingTimeInterval(-9999)]) == [.failing(4)], "only for that turn")
        d.repeatedFailures = 3
        check(flags().isEmpty, "three is not enough")
        check(flags(["s": 2], usual: 0.4) == [.burning(5)] && flags(["s": 2], usual: nil).isEmpty && flags(["s": 0.05], usual: 0.001).isEmpty, "burning tokens")
        d.turnStarted = now.addingTimeInterval(-3700)
        check(flags() == [.long(3660)], "a long turn")
        check(flags(rules: .init(longOn: false)).isEmpty, "a rule can be off")
        d.session.state = .idle
        check(flags().isEmpty, "idle agents aren't flagged")
        check(Alarm.typical(Array(repeating: 1, count: 11)) == nil && Alarm.typical((1...16).map(Double.init)) == 13, "what's usual")
        let turn = now.addingTimeInterval(-900)
        check(Alarm.rate([(now, 5)], since: now.addingTimeInterval(-30), now: now) == nil, "a turn that just began has no rate")
        check(near(Alarm.rate([(now.addingTimeInterval(-60), 2), (now.addingTimeInterval(-700), 8), (now.addingTimeInterval(-1000), 9)], since: turn, now: now), 0.2), "the last ten minutes of this turn")
        check(near(Alarm.rate([(now.addingTimeInterval(-60), 2), (now.addingTimeInterval(-590), 8)], since: now.addingTimeInterval(-600), now: now), 1), "all of a ten-minute turn")
        let rewrite = SpendEvent(key: 1, at: now, use: SpendUse(model: "claude-opus-5-6", prompt: 900_000), tokens: SpendTokens(write60: 900_000))
        check(Alarm.cost(rewrite) == 0, "filling a cold cache isn't burning")
        func flag(_ id: String, _ n: Int = 4) -> Alarm.Flag { .init(id: id, name: id, why: .failing(n), session: d.session) }
        check(Alarm.steady([flag("b"), flag("c"), flag("a", 5)], after: [flag("a"), flag("x"), flag("b")]) == [flag("a", 5), flag("b"), flag("c")], "flags keep their place")
        let list = Alarm.parse([["kind": "background", "id": "7c5dcf5d", "sessionId": "s1", "startedAt": 5], ["kind": "interactive", "sessionId": "s2", "startedAt": 5], ["kind": "background", "id": "--all", "sessionId": "s3", "startedAt": 5]])
        check(Alarm.parse(nil) == nil && Alarm.parse(["error": "x"]) == nil && Alarm.parse([[String: Any]]()) == [:], "no reply isn't an empty list")
        check(list == ["s1": .init(id: "7c5dcf5d", session: "s1", started: 5)], "only background sessions can be stopped")
        return bad
    }
}
#endif
