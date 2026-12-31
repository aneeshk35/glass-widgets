import SwiftUI

final class CacheCountdownStore: AgentFeedStore {
    static let shared = CacheCountdownStore(.cacheCountdown)
    static let sample = CacheCountdownStore(.cacheCountdown, sample: true)

    /// Moves while a clock is running, so the simple look counts too.
    @Published private var beat = 0
    private var timer: Timer?

    enum Phase: Equatable {
        case none
        /// The session hasn't used a cache, or its log doesn't say.
        case unknown(String)
        /// Compacting throws the cache away, and nothing was sent since.
        case compacted(String)
        case warm(name: String, left: TimeInterval, life: TimeInterval)
        case cold(name: String, since: TimeInterval)
    }

    /// The Claude session used last. Codex doesn't log how long its cache lives.
    var session: AgentDetail? {
        details.filter { $0.session.site == .claude }.max { Self.used($0) < Self.used($1) }
    }

    /// A size with no request behind it is what compacting left.
    static func compacted(_ d: AgentDetail) -> Bool { d.lastRequest == nil && d.contextTokens != nil }

    private static func used(_ d: AgentDetail) -> Date { compacted(d) ? d.session.lastActivity : d.lastRequest ?? .distantPast }

    func phase(at now: Date) -> Phase {
        guard let d = session else { return .none }
        if Self.compacted(d) { return .compacted(d.name) }
        guard let last = d.lastRequest, let life = d.cacheLife, life > 0 else { return .unknown(d.name) }
        let left = life - now.timeIntervalSince(last)
        return left > 0 ? .warm(name: d.name, left: min(left, life), life: life) : .cold(name: d.name, since: -left)
    }

    /// Minutes are enough until the end is near.
    static func ticks(_ phase: Phase) -> TimeInterval? {
        guard case .warm(_, let left, _) = phase else { return nil }
        return left > 600 ? min(left - 600, 15) : 1
    }

    static func clock(_ left: TimeInterval) -> (String, String?) {
        left > 600 ? ("\(Int((left / 60).rounded(.up)))", "min") : (Format.clock(left.rounded(.up)), nil)
    }

    override func activeChanged(_ active: Bool) {
        super.activeChanged(active)
        schedule()
    }

    override func changed(from old: [AgentDetail]?, to new: [AgentDetail]) { schedule() }

    private func schedule() {
        timer?.invalidate()
        timer = nil
        guard active, let wait = Self.ticks(phase(at: Date())) else { return }
        let t = Timer(timeInterval: wait, repeats: false) { [weak self] _ in
            self?.beat &+= 1
            self?.schedule()
        }
        t.tolerance = wait * 0.1
        RunLoop.main.add(t, forMode: .common)
        timer = t
    }

    override func loadSample() {
        super.loadSample()
        details[0].lastRequest = Date().addingTimeInterval(-1100)
    }

    override func glance(at now: Date) -> Glance {
        // The timeline's own date can be older than the beat that asked for this.
        let phase = phase(at: max(now, Date()))
        switch phase {
        case .none: return Glance(value: "", caption: loaded ? "no Claude session" : "looking for agents", art: .symbol("timer"))
        case .unknown: return Glance(value: "", caption: "no cache yet", art: .symbol("timer"))
        case .compacted: return Glance(value: "", caption: "compacted", art: .symbol("timer"))
        case .cold: return Glance(value: "", caption: "cache is cold", art: .symbol("snowflake"))
        case .warm(let name, let left, let life):
            let (value, unit) = Self.clock(left)
            return Glance(value: value, unit: unit.map { _ in "m" }, caption: name, art: .ring(left / life), alert: left < life * 0.1)
        }
    }
}

struct CacheCountdownWidget: FeatureWidget {
    static let shared = CacheCountdownStore.shared
    static let sample = CacheCountdownStore.sample
    @ObservedObject var store: CacheCountdownStore

    var body: some View {
        // The store's own beat redraws this.
        let phase = store.phase(at: Date())
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Cache Countdown", "timer")
            Button { if let s = store.session?.session { AgentOpen.focus(s) } } label: {
                content(phase).frame(maxWidth: .infinity, maxHeight: .infinity).contentShape(Rectangle())
            }
            .buttonStyle(.plain)
        }
    }

    @ViewBuilder private func content(_ phase: CacheCountdownStore.Phase) -> some View {
        switch phase {
        case .none: message("timer", store.loaded ? "No Claude session" : "Looking for agents", store.loaded ? "Open one to see its cache" : nil)
        case .unknown(let name): message("timer", "No cache yet", name)
        case .compacted(let name):
            message("timer", "Compacted", "New cache with your next message").help("Compacting \(name) ended its old cache.")
        case .cold(let name, let since):
            message("snowflake", "Cache is cold", since < 86_400 ? "\(name), \(AgentWords.elapsed(Date().addingTimeInterval(-since), Date())) ago" : name)
                .help("The next message reads the whole conversation again, so it's slower and uses more.")
        case .warm(let name, let left, let life):
            let low = left < life * 0.1, (value, unit) = CacheCountdownStore.clock(left)
            VStack(spacing: 6) {
                ZStack {
                    RingGauge(value: left / life, lineWidth: 5, color: low ? G.alert : .white)
                    VStack(spacing: -2) {
                        Text(value).font(G.number(20)).foregroundStyle(low ? G.alert : G.primary)
                        if let unit { Text(unit).font(G.caption).foregroundStyle(G.secondary) }
                    }
                }
                .frame(width: 76, height: 76)
                Text(name).font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
            }
            .padding(.top, 8)
            .help("Send a message before this runs out and the conversation is read from the \(life > 600 ? "one-hour" : "five-minute") cache.")
        }
    }

    private func message(_ symbol: String, _ title: String, _ detail: String?) -> some View {
        VStack(spacing: 6) {
            Image(systemName: symbol).font(.system(size: 30, weight: .light)).frame(height: 38)
            Text(title).font(G.bodyStrong)
            if let detail { Text(detail).font(G.caption).foregroundStyle(G.secondary).multilineTextAlignment(.center).lineLimit(2) }
        }
    }
}
