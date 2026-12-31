import SwiftUI

/// Whether the big AI services are up, from their own public status pages.
final class AIStatusStore: FeatureStore {
    static let shared = AIStatusStore(.aiStatus)
    static let sample = AIStatusStore(.aiStatus, sample: true)

    enum Service: String, CaseIterable, Codable, Identifiable {
        case claude, openAI, cursor, grok, gitHub
        var id: String { rawValue }

        var title: String {
            switch self {
            case .claude: return "Claude"
            case .openAI: return "OpenAI"
            case .cursor: return "Cursor"
            case .grok: return "Grok"
            case .gitHub: return "GitHub"
            }
        }

        var feed: URL {
            switch self {
            case .claude: return URL(string: "https://status.claude.com/api/v2/summary.json")!
            case .openAI: return URL(string: "https://status.openai.com/api/v2/summary.json")!
            // Cursor's page now forwards to one kept by xAI, which still lists Cursor on its own.
            case .cursor: return URL(string: "https://status.cursor.com/api/v2/summary.json")!
            case .grok: return URL(string: "https://status.x.ai/feed.xml")!
            case .gitHub: return URL(string: "https://www.githubstatus.com/api/v2/summary.json")!
            }
        }

        var page: URL {
            switch self {
            case .claude: return URL(string: "https://status.claude.com")!
            case .openAI: return URL(string: "https://status.openai.com")!
            case .cursor: return URL(string: "https://status.cursor.com")!
            case .grok: return URL(string: "https://status.x.ai")!
            case .gitHub: return URL(string: "https://www.githubstatus.com")!
            }
        }
    }

    enum Level: Int, Comparable {
        case unknown, fine, maintenance, issues, outage
        static func < (a: Level, b: Level) -> Bool { a.rawValue < b.rawValue }
        var word: String {
            switch self {
            case .unknown: return "no reply"
            case .fine: return ""
            case .maintenance: return "upkeep"
            case .issues: return "issues"
            case .outage: return "outage"
            }
        }
        var bad: Bool { self == .issues || self == .outage }
    }

    struct Health: Equatable {
        var level: Level
        var title: String?
        static let unknown = Health(level: .unknown)
    }

    @Published private(set) var health: [Service: Health] = [:]
    /// When at least one page last answered.
    @Published private(set) var checkedAt: Date?
    @Published private(set) var hidden: Set<Service> = []
    private var loaded = false

    var services: [Service] { Service.allCases.filter { !hidden.contains($0) } }

    override var interval: TimeInterval { 180 }

    override func activeChanged(_ active: Bool) { loadChoice() }

    /// The options can open before the widget was ever on.
    func loadChoice() {
        guard !loaded, !isSample else { return }
        loaded = true
        hidden = load("hidden") ?? []
    }

    /// At least one service always stays on.
    func setShown(_ service: Service, _ on: Bool) {
        loadChoice()
        if on { hidden.remove(service) } else if services.count > 1 { hidden.insert(service) }
        save(hidden, "hidden")
        refreshNow()
    }

    override func refresh() async {
        let wanted = await MainActor.run { () -> [Service] in self.loadChoice(); return self.services }
        let found = await withTaskGroup(of: (Service, Health).self) { group -> [Service: Health] in
            for s in wanted { group.addTask { (s, await Self.check(s)) } }
            var out: [Service: Health] = [:]
            for await (s, h) in group { out[s] = h }
            return out
        }
        publish {
            if self.health != found { self.health = found }
            if found.values.contains(where: { $0.level != .unknown }) { self.checkedAt = Date() }
        }
    }

    private static func check(_ service: Service) async -> Health {
        guard let reply = await Net.send(service.feed), reply.ok else { return .unknown }
        if service == .grok { return feed(reply.data) }
        var health = summary(reply.object)
        // OpenAI's summary gives the state but not what happened.
        if service == .openAI, health.level.bad, let url = URL(string: "https://status.openai.com/api/v2/incidents.json"),
           let more = await Net.send(url), more.ok, let title = openIncident(more.object?["incidents"])?.title { health.title = title }
        return health
    }

    // MARK: Reading the pages

    private static let over: Set<String> = ["resolved", "postmortem", "completed", "scheduled"]

    /// The newest of the most serious incidents that aren't over.
    static func openIncident(_ any: Any?) -> (level: Level, title: String)? {
        let open = (any as? [[String: Any]] ?? []).filter { !over.contains(($0["status"] as? String ?? "").lowercased()) }
        let ranked = open.compactMap { i -> (Level, Date, String)? in
            guard let name = i["name"] as? String else { return nil }
            let impact = level(indicator: i["impact"] as? String) ?? .issues
            return (max(impact, .issues), DateText.parse(i["created_at"]) ?? .distantPast, name)
        }
        return ranked.max { ($0.0, $0.1) < ($1.0, $1.1) }.map { ($0.0, $0.2) }
    }

    private static func level(indicator: String?) -> Level? {
        switch indicator {
        case "none": return .fine
        case "maintenance": return .maintenance
        case "minor": return .issues
        case "major", "critical": return .outage
        default: return nil
        }
    }

    /// The common status page format. Anything that doesn't look like it counts as "couldn't check".
    static func summary(_ json: [String: Any]?) -> Health {
        guard let status = json?["status"] as? [String: Any], var worst = level(indicator: status["indicator"] as? String) else { return .unknown }
        var title: String?
        let troubled = (json?["components"] as? [[String: Any]] ?? []).filter {
            ["degraded_performance", "partial_outage", "major_outage"].contains($0["status"] as? String ?? "") && $0["group"] as? Bool != true
        }
        if let first = troubled.first?["name"] as? String {
            worst = max(worst, .issues)
            title = troubled.count == 1 ? "Trouble with \(first)" : "Trouble with \(first) and \(troubled.count - 1) more"
        }
        if let incident = openIncident(json?["incidents"]) {
            worst = max(worst, incident.level)
            title = incident.title
        }
        if worst != .fine, title == nil { title = status["description"] as? String }
        return Health(level: worst, title: worst == .fine ? nil : title)
    }

    /// xAI only publishes a feed of incidents, past and present.
    static func feed(_ data: Data) -> Health {
        let reader = StatusFeedReader()
        let parser = XMLParser(data: data)
        parser.shouldResolveExternalEntities = false
        parser.delegate = reader
        guard parser.parse(), reader.sawChannel else { return .unknown }
        // These belong to Cursor's own page.
        let elsewhere = ["grok build", "grok bot", "ide", "origin", "third-party model providers"]
        var found = Health(level: .fine)
        for item in reader.items {
            let categories = Set(item.categories.map { $0.lowercased() })
            guard categories.isDisjoint(with: over), !item.description.uppercased().contains("STATUS: RESOLVED") else { continue }
            var title = item.title
            if title.hasPrefix("["), let end = title.firstIndex(of: "]") {
                let part = title[title.index(after: title.startIndex)..<end].lowercased()
                if elsewhere.contains(where: { part == $0 || part.hasPrefix($0 + ":") || part.hasPrefix($0 + " ") }) { continue }
                title = title[title.index(after: end)...].trimmingCharacters(in: .whitespaces)
            }
            let level: Level = categories.contains("outage") ? .outage
                : categories.contains("maintenance") ? .maintenance : categories.contains("info") ? .fine : .issues
            if level > found.level { found = Health(level: level, title: title) }
        }
        return found
    }

    // MARK: Simple look

    /// The service that needs mentioning first.
    var worst: (service: Service, health: Health)? {
        services.compactMap { s in health[s].map { (s, $0) } }.filter { $0.1.level.bad }.max { $0.1.level < $1.1.level }
    }

    /// A service that's down on purpose.
    var resting: Service? { services.first { health[$0]?.level == .maintenance } }

    var unknownCount: Int { services.filter { (health[$0] ?? .unknown).level == .unknown }.count }

    override func glance(at now: Date) -> Glance {
        let levels = services.map { health[$0]?.level ?? .unknown }
        let art = Glance.Art.view(AnyView(StatusDotRing(levels: levels, waiting: health.isEmpty)))
        let bad = levels.filter(\.bad).count
        if health.isEmpty { return Glance(value: "", caption: "checking", art: art) }
        if let worst { return Glance(value: "", caption: bad > 1 ? "\(bad) have trouble" : "\(worst.service.title) \(worst.health.level.word)", art: art, alert: true) }
        if unknownCount == services.count { return Glance(value: "", caption: "couldn't check", art: art) }
        if unknownCount > 0 { return Glance(value: "", caption: "\(unknownCount) didn't reply", art: art) }
        if let s = resting { return Glance(value: "", caption: "\(s.title) upkeep", art: art) }
        return Glance(value: "", caption: "all working", art: art)
    }

    override func loadSample() {
        health = [.claude: Health(level: .fine), .openAI: Health(level: .issues, title: "Slow replies on several APIs"),
                  .cursor: Health(level: .fine), .grok: Health(level: .fine), .gitHub: Health(level: .fine)]
        checkedAt = Date()
    }
}

private final class StatusFeedReader: NSObject, XMLParserDelegate {
    struct Item { var title = "", description = "", categories: [String] = [] }
    var items: [Item] = []
    var sawChannel = false
    private var item: Item?
    private var text = ""

    func parser(_ parser: XMLParser, didStartElement name: String, namespaceURI: String?, qualifiedName: String?, attributes: [String: String]) {
        if name == "channel" { sawChannel = true }
        if name == "item" { item = Item() }
        text = ""
    }

    func parser(_ parser: XMLParser, foundCharacters string: String) { text += string }
    func parser(_ parser: XMLParser, foundCDATA block: Data) { text += String(decoding: block, as: UTF8.self) }

    func parser(_ parser: XMLParser, didEndElement name: String, namespaceURI: String?, qualifiedName: String?) {
        let value = text.trimmingCharacters(in: .whitespacesAndNewlines)
        switch name {
        case "title": item?.title = value
        case "description": item?.description = value
        case "category": item?.categories.append(value)
        case "item": if let i = item { items.append(i) }; item = nil
        default: break
        }
        text = ""
    }
}

/// Filled is working, amber is trouble, hollow is "couldn't check".
private struct StatusDot: View {
    let level: AIStatusStore.Level
    var size: CGFloat = 7

    var body: some View {
        Group {
            switch level {
            case .unknown: Circle().strokeBorder(G.secondary, lineWidth: 1)
            case .fine: Circle().fill(Color.white.opacity(0.9))
            case .maintenance: Circle().fill(G.tertiary)
            case .issues, .outage: Circle().fill(G.alert)
            }
        }
        .frame(width: size, height: size)
    }
}

private struct StatusDotRing: View {
    let levels: [AIStatusStore.Level]
    let waiting: Bool

    var body: some View {
        ZStack {
            ForEach(Array(levels.enumerated()), id: \.offset) { i, level in
                let angle = Double(i) / Double(max(levels.count, 1)) * 2 * .pi - .pi / 2
                StatusDot(level: level, size: level.bad ? 17 : 12)
                    .offset(x: levels.count > 1 ? cos(angle) * 31 : 0, y: levels.count > 1 ? sin(angle) * 31 : 0)
            }
            if levels.count > 1 {
                Image(systemName: symbol).font(.system(size: 17, weight: .light)).foregroundStyle(levels.contains(where: \.bad) ? G.alert : G.secondary)
            }
        }
    }

    private var symbol: String {
        if waiting { return "ellipsis" }
        if levels.contains(where: \.bad) { return "exclamationmark" }
        return levels.contains(.unknown) ? "questionmark" : "checkmark"
    }
}

struct AIStatusWidget: FeatureWidget {
    static let shared = AIStatusStore.shared
    static let sample = AIStatusStore.sample
    static var options: AnyView? { AnyView(AIStatusOptions(store: shared)) }
    @ObservedObject var store: AIStatusStore

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("AI Status", "checkmark.icloud")
            Spacer(minLength: 4)
            VStack(spacing: 0) {
                ForEach(store.services) { row($0) }
            }
            Spacer(minLength: 4)
            footer.frame(height: 27, alignment: .bottomLeading)
        }
    }

    private func row(_ service: AIStatusStore.Service) -> some View {
        let health = store.health[service]
        return Button { OpenIn.url(service.page) } label: {
            HStack(spacing: 7) {
                StatusDot(level: health?.level ?? .unknown)
                Text(service.title).font(.system(size: 11.5, weight: .medium))
                    .foregroundStyle(health?.level == .unknown ? G.secondary : G.primary)
                Spacer(minLength: 4)
                Text(health?.level.word ?? "").font(G.caption).foregroundStyle(health?.level.bad == true ? G.alert : G.secondary)
            }
            .lineLimit(1)
            .frame(height: 15.5)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(health?.title ?? "Open \(service.title)'s status page")
        .accessibilityLabel("\(service.title), \(health.map { $0.level == .fine ? "working" : $0.level.word } ?? "checking")")
    }

    private var footer: some View {
        TimelineView(.periodic(from: .now, by: 60)) { context in
            Text(line(at: context.date)).font(G.caption).foregroundStyle(store.worst == nil ? G.secondary : G.primary)
                .lineLimit(2).fixedSize(horizontal: false, vertical: true).frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    private func line(at now: Date) -> String {
        if store.health.isEmpty { return "Checking" }
        if let worst = store.worst { return worst.health.title ?? "\(worst.service.title) reports trouble" }
        if store.unknownCount == store.services.count {
            guard let at = store.checkedAt else { return "Couldn't check. No reply yet." }
            return "Couldn't check. Last reply \(DateText.short(at, from: now)) ago."
        }
        // One in planned upkeep isn't working either.
        if store.unknownCount > 0 { return store.resting == nil ? "The others are working" : "\(store.unknownCount) didn't reply" }
        if let s = store.resting { return "\(s.title) has planned upkeep" }
        return "All working"
    }
}

private struct AIStatusOptions: View {
    @ObservedObject var store: AIStatusStore

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            ForEach(AIStatusStore.Service.allCases) { service in
                Toggle(service.title, isOn: Binding(get: { !store.hidden.contains(service) }, set: { store.setShown(service, $0) }))
                    .disabled(store.services == [service])
            }
            Text("Checked every 3 minutes while you can see the widget. A hollow dot means the page didn't reply.")
                .font(.system(size: 11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        }
        .toggleStyle(.checkbox)
        .frame(maxWidth: .infinity, alignment: .leading)
        .onAppear { store.loadChoice() }
    }
}
