#if DEBUG
import Foundation

/// Checks the parsers and sums of this folder against made-up replies in each service's documented
/// shape. No network, no keys, nothing from this Mac.
enum ModelsSelfTest {
    private(set) static var checks = 0
    private static var failures: [String] = []

    static func run() -> [String] {
        checks = 0
        failures = []
        status(); bills(); credits(); catalog(); localModels(); pulse(); tokens()
        return failures
    }

    private static func expect(_ got: String, _ want: String, _ name: String) {
        checks += 1
        if got != want { failures.append("\(name): got \(got), wanted \(want)") }
    }

    private static func near(_ got: Double?, _ want: Double, _ name: String, within: Double = 1e-9) {
        checks += 1
        if got.map({ abs($0 - want) <= within }) != true { failures.append("\(name): got \(got.map { "\($0)" } ?? "nil"), wanted \(want)") }
    }

    private static func json(_ s: String) -> [String: Any]? { try? JSONSerialization.jsonObject(with: Data(s.utf8)) as? [String: Any] }

    private static func status() {
        typealias S = AIStatusStore
        func say(_ h: S.Health) -> String { "\(h.level) \(h.title ?? "-")" }
        func summary(_ s: String) -> String { say(S.summary(json(s))) }
        expect(summary(#"{"status":{"indicator":"none","description":"All Systems Operational"},"components":[{"name":"API","status":"operational"}],"incidents":[]}"#), "fine -", "status fine")
        expect(say(S.summary(nil)), "unknown -", "status no reply")
        expect(summary(#"{"hello":1}"#), "unknown -", "status other shape")
        expect(summary(#"{"status":{"indicator":"purple"}}"#), "unknown -", "status new indicator")
        expect(summary(#"{"status":{"indicator":"none"},"components":[{"name":"Actions","status":"partial_outage"},{"name":"All","status":"major_outage","group":true}]}"#),
               "issues Trouble with Actions", "component trouble under a calm headline")
        expect(summary("""
        {"status":{"indicator":"minor","description":"Partial"},"components":[],"incidents":[
        {"name":"Old","status":"resolved","impact":"critical","created_at":"2026-12-27T10:00:00Z"},
        {"name":"Slow","status":"investigating","impact":"minor","created_at":"2026-12-27T12:00:00Z"},
        {"name":"Down","status":"identified","impact":"major","created_at":"2026-12-27T11:00:00.123Z"}]}
        """), "outage Down", "worst open incident")
        expect(summary(#"{"status":{"indicator":"major","description":"Partial System Outage"}}"#), "outage Partial System Outage", "status without details")
        expect(summary(#"{"status":{"indicator":"maintenance","description":"Maintenance"}}"#), "maintenance Maintenance", "status maintenance")

        func item(_ title: String, _ state: String, _ severity: String) -> String {
            "<item><title>\(title)</title><description><![CDATA[<h3>Status: \(state)</h3>]]></description><category>\(severity)</category><category>\(state.lowercased())</category></item>"
        }
        func feed(_ items: String) -> String { say(S.feed(Data("<?xml version=\"1.0\"?><rss version=\"2.0\"><channel><title>x</title>\(items)</channel></rss>".utf8))) }
        expect(feed(item("[Grok: iOS] Gone", "RESOLVED", "outage")), "fine -", "feed all over")
        expect(feed(item("[Grok API: Chat] Errors", "INVESTIGATING", "disruption") + item("[Grok: Voice] Down", "MONITORING", "outage")), "outage Down", "feed worst open one")
        expect(feed(item("[Grok Build: Cloud Agents] Slow", "INVESTIGATING", "outage")), "fine -", "feed leaves Cursor's parts to Cursor")
        expect(say(S.feed(Data("<html><body>Blocked</body></html>".utf8))), "unknown -", "feed blocked page")
        expect(say(S.feed(Data("<rss><channel><item><title>cut".utf8))), "unknown -", "feed cut short")
    }

    private static func bills() {
        typealias B = ProviderBillsStore
        func cost(_ o: B.Outcome) -> Double? { if case .cost(let v, _) = o { return v }; return nil }
        let odd = "\(B.Outcome.failed(.unexpected))"
        near(cost(B.anthropicCost(json(#"{"data":[{"cost":{"currency":"USD","amount":"41280.000000"}}],"data_refreshed_at":"2026-12-27T10:00:00Z"}"#))), 412.8, "Anthropic cents")
        expect("\(B.anthropicCost(json(#"{"data":[],"data_refreshed_at":null}"#)))", "notYet", "Anthropic nothing counted yet")
        near(cost(B.anthropicCost(json(#"{"data":[],"data_refreshed_at":"2026-12-27T10:00:00Z"}"#))), 0, "Anthropic a real zero")
        expect("\(B.anthropicCost(json(#"{"data":[{"cost":{}}]}"#)))", odd, "Anthropic amount missing isn't zero")
        let first = DateText.parse("2026-12-01T09:00:00Z")!, second = DateText.parse("2026-12-02T09:00:00Z")!
        near(cost(B.anthropicReport(json(#"{"data":[{"results":[{"amount":"123.45"},{"amount":"76.55"}]},{"results":[]}]}"#), now: second)), 2, "Anthropic older report")
        near(cost(B.anthropicReport(json(#"{"data":[{"results":[]}]}"#), now: second)), 0, "Anthropic older report, a real zero")
        expect("\(B.anthropicReport(json(#"{"data":[{"results":[{"amount":"123.45"},{}]}]}"#), now: second))", odd, "Anthropic older report, a missing amount isn't zero")
        expect("\(B.anthropicReport(json(#"{"data":[{"results":[]}]}"#), now: first))", "notYet", "Anthropic older report on the 1st")
        near(B.openAICosts(json(#"{"data":[{"results":[{"amount":{"value":0.054,"currency":"usd"}}]},{"results":[]},{"results":[{"amount":{"value":"1.946","currency":"usd"}}]}]}"#)), 2, "OpenAI dollars")
        expect("\(B.openAICosts(json(#"{"data":[{"results":[{"amount":{"value":5,"currency":"eur"}}]}]}"#)) == nil)", "true", "OpenAI other currency")
        near(cost(B.openRouterKey(json(#"{"usage":25.5,"usage_monthly":7.25,"byok_usage_monthly":17}"#)!)), 7.25, "OpenRouter key month")
        near(cost(B.openRouterActivity(json(#"{"data":[{"date":"2026-11-30","usage":9},{"date":"2026-12-01","usage":0.5},{"date":"2026-12-02","usage":0.25}]}"#), now: second)), 0.75, "OpenRouter account month")
        expect("\(B.openRouterActivity(json(#"{"data":[{"date":"2026-11-30"},{"date":"2026-12-01","usage":0.5},{"date":"2026-12-02"}]}"#), now: second))", odd, "OpenRouter a missing amount isn't zero")
        expect("\(B.openRouterActivity(json(#"{"data":[{"date":"2026-11-30","usage":9}]}"#), now: first))", "notYet", "OpenRouter account on the 1st")
        near(cost(B.xaiUsage(json(#"{"timeSeries":[{"group":[],"dataPoints":[{"values":[0.75]},{"values":[0]},{"values":[1.25]}]}],"limitReached":false}"#))), 2, "xAI dollars")
        expect("\(B.xaiUsage(json(#"{"message":"hm"}"#)))", odd, "xAI other shape isn't zero")
        expect("\(B.xaiTeam("../keys") ?? "nil") \(B.xaiTeam("65c1e471-205f") ?? "nil")", "nil 65c1e471-205f", "xAI team ID")

        let now = DateText.parse("2026-12-05T12:00:00Z")!
        let history = ["a": ["2026-11-29": 90.0, "2026-11-30": 100, "2026-12-01": 4, "2026-12-03": 10, "2026-12-05": 12]]
        expect("\(B.daily(history, now: now))", "[10.0, 4.0, 3.0, 3.0, 1.0, 1.0]", "daily spending across a month and gaps")
        expect("\(B.daily(["a": ["2026-12-05": 12]], now: now))", "[]", "daily spending needs more than one reading")

        // The sample store saves nothing.
        let store = B(.providerBills, sample: true), fine = DateText.parse("2026-12-20T12:00:00Z")!
        let two: [B.Provider: String] = [.anthropic: "a", .openRouter: "o"]
        store.setBudget(.init(amount: 200))
        store.apply([.anthropic: .failed(.rejected), .openRouter: .cost(12, note: nil)], accounts: two, at: fine)
        expect("\(store.glance(at: fine).caption) \(store.pace(at: fine) == nil)", "without Anthropic true", "budget doesn't hide a missing provider")
        store.apply([.anthropic: .cost(40, note: nil), .openRouter: .cost(12, note: nil)], accounts: two, at: fine)
        expect("\(store.glance(at: fine).caption) \(store.pace(at: fine) == nil)", "of $200 this month false", "budget with every provider")
        let later = fine.addingTimeInterval(3 * 86_400)
        store.apply([.anthropic: .failed(.offline), .openRouter: .cost(13, note: nil)], accounts: two, at: later)
        expect("\(store.glance(at: later).caption) \(store.pace(at: later) == nil)", "Anthropic is 3d old true", "budget doesn't hide an old number")
        store.apply([.anthropic: .failed(.offline), .openRouter: .cost(900, note: nil)], accounts: [.anthropic: "a", .openRouter: "other"], at: later)
        expect("\(store.history["openRouter"]?.count ?? 0) \(store.history["anthropic"]?.count ?? 0)", "1 1", "another account starts a new history")
        expect(ModelsCalendar.iso(ModelsCalendar.monthStart(now)), "2026-12-01T00:00:00Z", "month start in UTC")
    }

    private static func credits() {
        typealias C = CreditsLeftStore
        func left(_ o: C.Outcome) -> Double? { if case .balance(let b) = o { return b.dollars }; return nil }
        near(left(C.openRouter(json(#"{"data":{"total_credits":100.5,"total_usage":25.75}}"#))), 74.75, "OpenRouter balance")
        expect("\(C.openRouter(json(#"{"data":{"total_credits":100.5}}"#)))", "\(C.Outcome.failed(.unexpected))", "OpenRouter half an answer")
        let books = json(#"{"changes":[{"changeOrigin":"PURCHASE","amount":{"val":"-5000"}}],"total":{"val":"-5000"}}"#)
        let preview = json(#"{"coreInvoice":{"prepaidCredits":{"val":"-5000"},"prepaidCreditsUsed":{"val":"1200"}},"billingCycle":{"year":2026,"month":12}}"#)
        let booked = json(#"{"changes":[{"changeOrigin":"SPEND","spendBpKeyYear":2026,"spendBpKeyMonth":12,"amount":{"val":"1200"}}],"total":{"val":"-3800"}}"#)
        near(left(C.xai(books, preview: [:])), 50, "xAI cents, credit is negative")
        near(left(C.xai(books, preview: preview ?? [:])), 38, "xAI this month's use taken off")
        near(left(C.xai(booked, preview: preview ?? [:])), 38, "xAI use already booked")
        expect("\(C.runpod(json(#"{"balanceAmount":42.18,"billingMode":"POSTPAID"}"#), limits: json(#"{"spendRate":{"limit":80,"current":0.5}}"#)))",
               "\(C.Outcome.balance(.init(dollars: 42.18, hourly: 0.5, invoiced: true)))", "Runpod")
        near(left(C.huggingFace(json(#"{"balanceUsd":9.5,"billingMode":"prepaid","balances":[]}"#))), 9.5, "Hugging Face")

        let t0 = DateText.parse("2026-12-20T00:00:00Z")!
        func at(_ hours: Double) -> Date { t0.addingTimeInterval(hours * 3600) }
        func r(_ hours: Double, _ dollars: Double, _ spent: Double? = nil) -> C.Reading { .init(at: at(hours), dollars: dollars, spent: spent) }
        near(C.burn([r(0, 50), r(24, 46), r(30, 96), r(48, 90)], now: at(48)), 5, "burn ignores top-ups")
        near(C.burn([r(0, 50, 100), r(48, 90, 110)], now: at(48)), 5, "burn from a running total")
        expect("\(C.burn([r(0, 50), r(3, 40)], now: at(3)) == nil)", "true", "burn needs half a day")
        var list: [C.Reading] = []
        for i in 0..<200 { list = C.adding(r(Double(i) * 0.25, 100 - Double(i) * 0.1), to: list) }
        expect("\(list.count < 25)", "true", "readings are thinned")
        near(list.last?.dollars, 80.1, "newest reading kept")
        near(C.burn(list, now: at(49.75)), 9.6, "burn after thinning", within: 0.01)
        expect("\(C.adding(r(20, 400, 5), to: [r(0, 50, 20), r(15, 48, 22)]).count)", "1", "less spent than before is another account")
        let store = C(.creditsLeft, sample: true)
        store.apply([.openRouter: .balance(.init(dollars: 30, spent: 20))], accounts: [.openRouter: "home"], at: at(0))
        store.apply([.openRouter: .balance(.init(dollars: 26, spent: 24))], accounts: [.openRouter: "home"], at: at(24))
        near(store.rows.first?.perDay, 4, "same account keeps its pace")
        store.apply([.openRouter: .balance(.init(dollars: 400, spent: 1000))], accounts: [.openRouter: "work"], at: at(25))
        expect("\(store.rows.first?.perDay == nil) \(store.rows.first?.low(under: 5) ?? true)", "true false", "another account's spending isn't a burn rate")
        store.apply([.openRouter: .failed(.offline)], accounts: [.openRouter: "third"], at: at(26))
        expect("\(store.rows.first?.dollars == nil)", "true", "another account's balance isn't shown")
        let low = C.Row(provider: .xai, dollars: 20, perDay: 10), idle = C.Row(provider: .xai, dollars: 20, perDay: 0), owed = C.Row(provider: .runpod, dollars: 0, invoiced: true)
        expect("\(low.low(under: 5)) \(idle.low(under: 5)) \(idle.low(under: 25)) \(owed.low(under: 5))", "true false true false", "low balance")
    }

    private static func catalog() {
        let list = ModelsCatalog.parse(json("""
        {"data":[
        {"id":"a/one","name":"Acme: One","created":1798000000,"context_length":1048576,"expiration_date":null,"pricing":{"prompt":"0.0000003","completion":"0.0000012","overrides":[{"min_prompt_tokens":200000,"prompt":"0.0000006","completion":"0.0000024"}]}},
        {"id":"a/one:batch","name":"Acme: One (batch)","created":1798000000,"context_length":1048576,"pricing":{"prompt":"0.00000015","completion":"0.0000006"}},
        {"id":"~a/latest","name":"Acme: Latest","created":1798000001,"context_length":1,"pricing":{"prompt":"1","completion":"1"}},
        {"id":"r/auto","name":"Router","created":1798000002,"context_length":1,"pricing":{"prompt":"-1","completion":"-1"}},
        {"id":"a/two","name":"Two","created":1798000003,"context_length":200000,"expiration_date":"2027-01-08","pricing":{"prompt":"0","completion":"0","request":"0.1"}},
        {"id":"a/night","name":"Acme: Night","created":1690000000,"context_length":8000,"pricing":{"prompt":"0.00000015","completion":"0.0000006","overrides":[{"utc_start":1500,"utc_end":100,"prompt":"0.000000075","completion":"0.0000003"}]}},
        {"id":"a/old","name":"Acme: Old","created":1700000000,"context_length":8000,"expiration_date":"2026-12-20","pricing":{"prompt":"0.00004","completion":"0.0002"}}]}
        """))
        expect(list.map(\.id).joined(separator: " "), "a/two a/one a/old a/night", "model list keeps real models, newest first")
        guard list.count == 4 else { return }
        expect(list[0].maker + " " + list[0].priceText, "Acme $0.10 each", "maker from its other models, price per request")
        expect("\(list[3].varies ?? false) \(list[1].varies ?? false) \(list[3].tiers.count)", "true false 0", "price that changes by the hour")
        expect(list[1].priceText + " " + ModelsPrice.context(list[1].context), "$0.30 / $1.20 1M", "price text")
        near(list[1].inputCost(tokens: 100_000), 0.03, "short prompt")
        near(list[1].inputCost(tokens: 200_000), 0.12, "long prompt costs more")
        let now = DateText.parse("2026-12-27T23:30:00Z")!
        expect(ModelBoardStore.retiring(list, at: now).map { "\($0.id) \($0.daysLeft(at: now) ?? -1)" }.joined(separator: ","), "a/two 12", "retiring list")
        expect([0, 4, 0.3, 0.035, 0.07, 0.0002, 2.5].map(ModelsPrice.text).joined(separator: " "), "$0 $4 $0.30 $0.035 $0.07 $0.0002 $2.50", "prices")
        expect([0, 0.00001, 0.0004, 0.0496, 1.236].map(ModelsPrice.cost).joined(separator: " "), "$0 <$0.0001 $0.0004 $0.050 $1.24", "costs")
    }

    private static func localModels() {
        typealias L = LocalModelsStore
        let soon = ModelsCalendar.iso(Date().addingTimeInterval(240)).replacingOccurrences(of: "Z", with: ".93355123+00:00")
        let ps = L.ollama(json(#"{"models":[{"name":"gemma4:latest","size":6591830464,"size_vram":1,"expires_at":"\#(soon)"},{"name":"q:2b","size":10,"expires_at":"2318-04-08T10:00:00.1-07:00"}]}"#)) ?? []
        expect(ps.map { "\($0.name) \($0.handle) \($0.stays) \(L.remaining($0, at: Date()) ?? "-")" }.joined(separator: ","), "gemma4 gemma4:latest false 4m left,q:2b q:2b true stays", "Ollama")
        expect("\(L.ollama(json(#"{"error":"x"}"#)) == nil)", "true", "Ollama other shape")
        let lm = L.lmStudio(json(#"{"models":[{"key":"g","display_name":"Gemma","size_bytes":5,"loaded_instances":[{"id":"g:1"},{"id":"g:2"}]},{"key":"d","display_name":"D","size_bytes":9,"loaded_instances":[]}]}"#)) ?? []
        expect(lm.map { "\($0.name) \($0.handle)" }.joined(separator: ","), "Gemma g:1,Gemma g:2", "LM Studio")
        expect("\(L.lmStudio(json(#"{"detail":"Not Found"}"#)) == nil) \(L.lmStudio(json(#"{"models":[{"id":"x"}]}"#)) == nil)", "true true", "another program on LM Studio's port")
    }

    private static func pulse() {
        typealias P = LLMPulseStore
        func rows(_ s: String) -> [[String: Any]] { json(s)?["data"] as? [[String: Any]] ?? [] }
        let now = DateText.parse("2026-12-27T12:00:30Z")!
        let hour = P.hour(totals: rows(#"{"data":[{"count_count":"1200","sum_totalCost":3.5,"p50_latency":1240,"p95_latency":"4800"}]}"#),
                          minutes: rows(#"{"data":[{"time_dimension":"2026-12-27T11:01:00.000Z","level":"DEFAULT","count_count":"700"},{"time_dimension":"2026-12-27 11:59:00","level":"ERROR","count_count":12},{"time_dimension":"2026-12-27T11:59:00Z","level":"DEFAULT","count_count":488}]}"#), now: now)
        expect("\(hour?.requests ?? -1) \(hour?.errors ?? -1) \(P.seconds(hour?.p50)) \(P.seconds(hour?.p95)) \(P.rate(hour?.errorRate ?? -1))", "1200 12 1.2s 4.8s 1.0%", "Langfuse hour")
        expect("\(hour?.line ?? [])", "[700.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 500.0]", "Langfuse five minute steps")
        expect("\(P.hour(totals: [], minutes: [], now: now)?.requests ?? -1)", "0", "Langfuse quiet hour")
        expect("\(P.hour(totals: [["count": 3]], minutes: [], now: now) == nil)", "true", "Langfuse other shape")
        func server(_ s: String) -> String { Secrets.server(s, fallback: "cloud.langfuse.com") ?? "nil" }
        expect(["", "us.cloud.langfuse.com", "https://lf.example.com/project/1", "lf.example.com:3000", "http://localhost:3000", "localhost:3000"].map(server).joined(separator: " "),
               "https://cloud.langfuse.com https://us.cloud.langfuse.com https://lf.example.com https://lf.example.com:3000 http://localhost:3000 http://localhost:3000", "Langfuse server")
        expect(["lf.example.com, prod", "lang fuse.example.com", "lf.example.com,prod", "http://lf.example.com", "ftp://lf.example.com", "https://"].map(server).joined(separator: " "),
               "nil nil nil nil nil nil", "keys never fall back to the cloud")
        let q = P.query(now, metrics: [("latency", "p95")], byLevel: true)
        expect("\(JSONSerialization.isValidJSONObject(q)) \(q["fromTimestamp"] ?? "")", "true 2026-12-27T11:00:30Z", "Langfuse question")
        expect([0.32, 1.24, 12.4].map { P.seconds($0) }.joined(separator: " "), "320ms 1.2s 12s", "Langfuse seconds")
    }

    private static func tokens() {
        // Counted with Qwen 3.5's own tokenizer.
        let known: [(String, Int)] = [
            ("The museum opens at nine on weekdays, and visitors who arrive early can walk through the garden before the first tour begins. Tickets are sold at the gate.", 31),
            ("func total(of items: [Item]) -> Double {\n    var sum = 0.0\n    for item in items where item.isVisible {\n        sum += item.price * Double(item.count)\n    }\n    return sum\n}\n", 51),
            (#"{"orders": [{"id": 48213, "total": 19.5, "paid": true}, {"id": 48214, "total": 7.25, "paid": false}]}"#, 52),
        ]
        for (text, real) in known {
            let guess = TokenEstimate(text).tokens(maker: "Qwen")
            expect("\(abs(guess - real) <= max(3, real * 15 / 100))", "true", "token guess \(guess) for \(real)")
        }
        // These were counted many times too low.
        let odd: [(String, String, Int)] = [
            ("Thai", "กาแฟเป็นเครื่องดื่มที่ทำจากเมล็ดซึ่งได้จากต้นกาแฟ นิยมดื่มร้อน ๆ แต่สามารถดื่มแบบเย็นได้ด้วย", 21),
            ("base64", "TWFuIGlzIGRpc3Rpbmd1aXNoZWQsIG5vdCBvbmx5IGJ5IGhpcyByZWFzb24sIGJ1dCBieSB0aGlzIHNpbmd1bGFyIHBhc3Npb24gZnJvbSBvdGhlciBhbmltYWxz", 82),
            ("emoji", String(repeating: "\u{1F600}\u{1F389}\u{1F525}", count: 20), 140),
            ("Tamil", String(repeating: "தமிழ்நாடு இந்தியாவின் தென்கோடியில் அமைந்துள்ள மாநிலம் ஆகும் மக்கள் விவசாயம் செய்கிறார்கள்\n", count: 5), 200),
            ("box drawing", String(repeating: "┌──────────┬──────────┐\n│ name     │ value    │\n└──────────┴──────────┘\n", count: 20), 600),
        ]
        for (name, text, real) in odd {
            let e = TokenEstimate(text), guess = e.tokens(maker: "Qwen")
            expect("\(guess * 3 >= real * 2 && guess * 2 <= real * 3) \(e.margin(maker: "Qwen") == nil)", "true true", "\(name) guess \(guess) for \(real)")
        }
        expect("\(TokenEstimate("let kCGImageSourceThumbnailMaxPixelSize64 = snake_case_name_number_2 // x86_64-unknown-linux-gnu").scrambled)", "0", "names in code aren't codes")
        expect("\(TokenEstimate("The museum opens at nine on weekdays, see you there \u{1F600}. Tickets are sold at the gate, and it closes at six.").margin(maker: "Qwen") ?? 0)", "15", "one emoji keeps the margin")
        expect("\(TokenEstimate("").tokens(maker: "")) \(TokenEstimate("a").tokens(maker: ""))", "0 1", "smallest texts")
        let long = String(repeating: "Order 123456 shipped. ", count: 100), whole = TokenEstimate(long)
        expect("\(whole.tokens(maker: "OpenAI") < whole.tokens(maker: "Qwen")) \(whole.tokens(maker: "Anthropic") > whole.tokens(maker: "Qwen"))", "true true", "makers split differently")
        expect("\(whole + whole == TokenEstimate(long + long))", "true", "adding files")
        expect("\(TokenCounterStore.text(Data([0x89, 0x50, 0x4E, 0x47, 0, 1])) == nil) \(TokenCounterStore.text(Data([0x63, 0x61, 0x66, 0xE9])) ?? "nil") \(TokenCounterStore.text(Data([0xFF, 0xFE, 0x68, 0, 0x69, 0])) ?? "nil")", "true caf\u{E9} hi", "text or not")
        expect([950, 1244, 12_439].map(TokenEstimate.rounded).joined(separator: " "), "950 1,240 12.4k", "rounded counts")
    }
}
#endif
