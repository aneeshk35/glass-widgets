import AppKit
import Network
import SwiftUI
import SystemConfiguration

/// Tells a working internet connection from one that only looks connected.
///
/// Every 20 seconds while it's on screen: one TCP handshake with 1.1.1.1, one name lookup, and Apple's
/// own "is this a sign-in page" check at captive.apple.com, which macOS makes too. Nothing about the
/// person is sent. When nothing answers, one more ping tells a dead router from a dead line. It isn't
/// addressed to the router, because that would make macOS ask for local network access.
final class ConnectionStore: FeatureStore {
    static let shared = ConnectionStore(.connection)
    static let sample = ConnectionStore(.connection, sample: true)

    @Published private(set) var state = ConnectionState()
    @Published private(set) var test: SpeedTest = .hidden

    enum SpeedTest: Equatable { case hidden, asking, running, done, failed }
    struct Speed: Codable, Equatable { var down: Double; var up: Double; var bytes: Double; var date: Date }   // bits per second
    @Published private(set) var speed: Speed?

    private var monitor: NWPathMonitor?
    /// What the monitor last said. Its own `currentPath` claims there's no connection until its first report.
    private var path: NWPath?
    private var rounds: [ConnectionRound] = []
    private var lastRound = Date.distantPast
    private var lastRoute = ""
    private var tester: Process?

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        if !sample { speed = load("speed") }
    }

    override var interval: TimeInterval { 20 }

    override func activeChanged(_ active: Bool) {
        monitor?.cancel()
        monitor = nil
        path = nil
        guard active else { return }
        let m = NWPathMonitor()
        m.pathUpdateHandler = { [weak self] path in
            guard let self else { return }
            // The first call only reports how things are, and the refresh that's starting covers it unless it found otherwise.
            let news = self.path.map { $0 != path } ?? ((path.status == .satisfied) == (self.state.word == .offline))
            self.path = path
            if news { self.refreshNow() }
        }
        m.start(queue: .main)
        monitor = m
    }

    override func refresh() async {
        // A speed test fills the line, so a check made now would say it's slow.
        let (testing, path) = await MainActor.run { (self.test == .running, self.path) }
        guard !testing else { return }

        let route = ConnectionProbe.route()
        let now = Date()
        // Old checks say nothing about a new network, or about now if the Mac was asleep in between.
        if route.key != lastRoute || now.timeIntervalSince(lastRound) > 150 { rounds = [] }
        lastRoute = route.key

        guard path?.status == .satisfied || (path == nil && route.interface != nil) else {
            rounds = []
            publish { self.set(ConnectionState(word: .offline)) }
            return
        }
        async let one = ConnectionProbe.background { ConnectionProbe.connect(to: "1.1.1.1", port: "443", timeout: 3) }
        async let apple = ConnectionProbe.apple()
        let (first, second) = await (one, apple)
        let round = ConnectionRound(cloudflare: first.result, apple: second.result, dns: second.dns, signInPage: second.signInPage)
        rounds = Array((rounds + [round]).suffix(20))
        lastRound = now

        let onVPN = ConnectionProbe.isTunnel(first.interface ?? second.interface ?? route.interface)
        // Only matters once nothing else answers.
        var routerUp: Bool?
        if first.result.ms == nil, second.result.ms == nil { routerUp = await ConnectionProbe.background { ConnectionProbe.routerAnswers(on: route.physical) } }
        let next = ConnectionState.judge(rounds, routerUp: routerUp, vpn: onVPN)
        publish { self.set(next) }
    }

    private func set(_ next: ConnectionState) {
        if next != state { state = next }
    }

    // MARK: Speed test

    func askSpeedTest() { test = speed == nil ? .asking : .done }
    func confirmSpeedTest() { test = .asking }
    func closeSpeedTest() { test = .hidden }

    /// Only ever started by the button that says it uses data.
    func runSpeedTest() {
        guard !isSample, tester == nil else { return }
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/networkQuality")
        p.arguments = ["-c"]
        p.standardInput = FileHandle.nullDevice
        p.standardError = FileHandle.nullDevice
        let out = Pipe()
        p.standardOutput = out
        do { try p.run() } catch { test = .failed; return }
        tester = p
        test = .running
        DispatchQueue.global(qos: .utility).async {
            let data = out.fileHandleForReading.readDataToEndOfFile()
            p.waitUntilExit()
            let result = p.terminationStatus == 0 ? Self.speed(from: data, at: Date()) : nil
            DispatchQueue.main.async {
                guard self.tester === p else { return }     // stopped
                self.tester = nil
                if let result { self.speed = result; self.save(result, "speed") }
                self.test = result == nil ? .failed : .done
                self.refreshNow()
            }
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + 60) { if self.tester === p { p.terminate() } }
    }

    func stopSpeedTest() {
        tester?.terminate()
        tester = nil
        test = .hidden
        refreshNow()
    }

    static func speed(from data: Data, at date: Date) -> Speed? {
        guard let o = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let down = o["dl_throughput"] as? Double, let up = o["ul_throughput"] as? Double, down > 0 else { return nil }
        let bytes = (o["dl_bytes_transferred"] as? Double ?? 0) + (o["ul_bytes_transferred"] as? Double ?? 0)
        return Speed(down: down, up: up, bytes: bytes, date: date)
    }

    // MARK: Looks

    override func loadSample() {
        state = ConnectionState(word: .good, latency: 14, dns: 21, loss: 0, vpn: false, checks: 20,
                                history: [15, 14, 17, 15, 13, 14, 22, 18, 15, 14, 14, 16, 31, 19, 15, 14, 13, 15, 16, 14])
    }

    override func glance(at now: Date) -> Glance {
        switch state.word {
        case .checking: return Glance(value: "", caption: "checking", art: .symbol("wifi"))
        case .offline: return Glance(value: "", caption: "offline", art: .symbol("wifi.slash"), alert: true)
        case .routerOnly: return Glance(value: "", caption: "router only", art: .symbol("wifi.router"), alert: true)
        case .signIn: return Glance(value: "", caption: "network sign-in", art: .symbol("person.badge.key"), alert: true)
        case .noDNS: return Glance(value: "", caption: "names don't load", art: .symbol("wifi.exclamationmark"), alert: true)
        default:
            return Glance(value: state.latency.map { "\(Int($0.rounded()))" } ?? "", unit: "ms", caption: state.word.title.lowercased(),
                          art: .line(state.history), alert: state.word != .good)
        }
    }
}

/// One set of checks.
struct ConnectionRound: Equatable {
    enum Result: Equatable {
        case ms(Double), lost
        case skipped                // couldn't even be tried, so it isn't a loss
        var ms: Double? { if case .ms(let v) = self { return v }; return nil }
        /// The first packet is sent again after a second, so a slower answer means it went missing.
        var dropped: Bool { self == .lost || (ms ?? 0) >= 1000 }
    }
    var cloudflare: Result
    var apple: Result
    var dns: Result
    var signInPage = false
}

struct ConnectionState: Equatable {
    enum Word: Equatable {
        case checking, good, slow, patchy, slowDNS, noDNS, signIn, routerOnly, offline
        var title: String {
            switch self {
            case .checking: return "Checking"
            case .good: return "Good"
            case .slow: return "Slow"
            case .patchy: return "Patchy"
            case .slowDNS: return "Slow DNS"
            case .noDNS: return "No DNS"
            case .signIn: return "Sign in"
            case .routerOnly: return "Router only"
            case .offline: return "Offline"
            }
        }
    }

    var word: Word = .checking
    var latency: Double?
    var dns: Double?
    var loss: Double?
    /// Only looked up when nothing on the internet answers.
    var routerUp: Bool?
    var vpn = false
    var checks = 0
    var history: [Double] = []

    static func judge(_ rounds: [ConnectionRound], routerUp: Bool?, vpn: Bool) -> ConnectionState {
        guard let last = rounds.last else { return ConnectionState() }
        var s = ConnectionState(routerUp: routerUp, vpn: vpn, checks: rounds.count)
        s.latency = best(last)
        s.history = rounds.compactMap(best)
        s.dns = lookup(rounds)
        s.loss = loss(rounds)

        let recent = median(rounds.suffix(5).compactMap(best)) ?? 0
        if last.signInPage { s.word = .signIn }
        else if s.latency == nil { s.word = routerUp == true ? .routerOnly : .offline }
        else if last.dns == .lost { s.word = .noDNS }
        else if let loss = s.loss, rounds.count >= 5, loss >= 0.1 { s.word = .patchy }
        else if let dns = s.dns, dns >= 200 { s.word = .slowDNS }
        else if recent >= 150 { s.word = .slow }
        else { s.word = .good }
        return s
    }

    private static func best(_ r: ConnectionRound) -> Double? {
        [r.cloudflare.ms, r.apple.ms].compactMap { $0 }.min()
    }

    /// Real packet loss hits both hosts alike. Some networks block one of them, so the better one counts.
    private static func loss(_ rounds: [ConnectionRound]) -> Double? {
        [rounds.map(\.cloudflare), rounds.map(\.apple)].compactMap { results -> Double? in
            let tried = results.filter { $0 != .skipped }
            return tried.isEmpty ? nil : Double(tried.filter(\.dropped).count) / Double(tried.count)
        }.min()
    }

    /// The typical lookup of the last few checks. One the Mac still remembered takes no time and says nothing.
    private static func lookup(_ rounds: [ConnectionRound]) -> Double? {
        let times = rounds.suffix(5).compactMap(\.dns.ms)
        let asked = times.filter { $0 >= 4 }
        return median(asked.isEmpty ? times : asked)
    }

    private static func median(_ values: [Double]) -> Double? {
        values.isEmpty ? nil : values.sorted()[(values.count - 1) / 2]
    }
}

/// The checks themselves. All of them block, so they run on a queue of their own.
enum ConnectionProbe {
    private static let queue = DispatchQueue(label: "connection-check", qos: .utility, attributes: .concurrent)

    static func background<T>(_ work: @escaping () -> T) async -> T {
        await withCheckedContinuation { done in queue.async { done.resume(returning: work()) } }
    }

    struct Attempt {
        var result: ConnectionRound.Result
        var interface: String?
        var reply = ""
    }

    /// Times a TCP handshake. With `send`, also returns the start of the answer.
    static func connect(to host: String, port: String, timeout: Double, send: String? = nil) -> Attempt {
        // Looking the address up, even a numeric one, gives a usable one on IPv6-only networks too.
        guard let addresses = lookUp(host, port) else { return Attempt(result: .lost) }
        defer { freeaddrinfo(addresses) }
        return connect(addresses, timeout: timeout, send: send)
    }

    private static func connect(_ addresses: UnsafeMutablePointer<addrinfo>, timeout: Double, send: String?) -> Attempt {
        let deadline = Date().addingTimeInterval(timeout)
        var next: UnsafeMutablePointer<addrinfo>? = addresses
        while let a = next, deadline.timeIntervalSinceNow > 0 {
            next = a.pointee.ai_next
            let fd = socket(a.pointee.ai_family, SOCK_STREAM, 0)
            guard fd >= 0 else { continue }
            defer { close(fd) }
            _ = fcntl(fd, F_SETFL, fcntl(fd, F_GETFL) | O_NONBLOCK)
            _ = fcntl(fd, F_SETNOSIGPIPE, 1)
            let start = DispatchTime.now().uptimeNanoseconds
            if Darwin.connect(fd, a.pointee.ai_addr, a.pointee.ai_addrlen) != 0 {
                guard errno == EINPROGRESS, wait(fd, POLLOUT, until: deadline) else { continue }
                var problem: Int32 = 0
                var size = socklen_t(MemoryLayout<Int32>.size)
                guard getsockopt(fd, SOL_SOCKET, SO_ERROR, &problem, &size) == 0, problem == 0 else { continue }
            }
            let ms = Double(DispatchTime.now().uptimeNanoseconds - start) / 1_000_000
            var attempt = Attempt(result: .ms(ms), interface: interface(of: fd))
            if let send { attempt.reply = ask(fd, send, until: Date().addingTimeInterval(timeout)) }
            return attempt
        }
        return Attempt(result: .lost)
    }

    private static func ask(_ fd: Int32, _ text: String, until deadline: Date) -> String {
        let bytes = Array(text.utf8)
        guard Darwin.write(fd, bytes, bytes.count) == bytes.count else { return "" }
        var data = Data(), buffer = [UInt8](repeating: 0, count: 2048)
        while data.count < 8192, wait(fd, POLLIN, until: deadline) {
            let n = read(fd, &buffer, buffer.count)
            guard n > 0 else { break }
            data.append(contentsOf: buffer[0..<n])
        }
        return String(decoding: data, as: UTF8.self)
    }

    private static func wait(_ fd: Int32, _ event: Int32, until deadline: Date) -> Bool {
        var p = pollfd(fd: fd, events: Int16(event), revents: 0)
        return poll(&p, 1, Int32(max(0, deadline.timeIntervalSinceNow) * 1000)) > 0
    }

    private static func lookUp(_ host: String, _ port: String) -> UnsafeMutablePointer<addrinfo>? {
        var hints = addrinfo()
        hints.ai_socktype = SOCK_STREAM
        hints.ai_flags = AI_DEFAULT
        var result: UnsafeMutablePointer<addrinfo>?
        return getaddrinfo(host, port, &hints, &result) == 0 ? result : nil
    }

    // MARK: Apple's check

    struct Apple { var result: ConnectionRound.Result; var dns: ConnectionRound.Result; var signInPage = false; var interface: String? }

    private final class Addresses: @unchecked Sendable {
        let list: UnsafeMutablePointer<addrinfo>?
        let ms: Double
        init(_ list: UnsafeMutablePointer<addrinfo>?, ms: Double) { self.list = list; self.ms = ms }
        deinit { if let list { freeaddrinfo(list) } }
    }

    private static let host = "captive.apple.com"
    private static let lookupLock = NSLock()
    private static var lookupRunning = false

    /// Looks the name up (timed), connects, and reads the page that says "Success" unless a network's
    /// sign-in page is in the way.
    static func apple() async -> Apple {
        guard let found = await lookUpInTime(4), found.list != nil else { return Apple(result: .skipped, dns: .lost) }
        return await background {
            let a = connect(found.list!, timeout: 3, send: "GET /hotspot-detect.html HTTP/1.0\r\nHost: \(host)\r\nConnection: close\r\n\r\n")
            return Apple(result: a.result, dns: .ms(found.ms), signInPage: isSignInPage(a.reply), interface: a.interface)
        }
    }

    /// A system lookup can't be stopped and can take half a minute, so a late one is left to finish
    /// and no other starts until it has.
    private static func lookUpInTime(_ seconds: Double) async -> Addresses? {
        let free = lookupLock.withLock { () -> Bool in
            defer { lookupRunning = true }
            return !lookupRunning
        }
        guard free else { return nil }
        return await withCheckedContinuation { done in
            let lock = NSLock()
            var answered = false
            func finish(_ value: Addresses?) {
                let first = lock.withLock { () -> Bool in defer { answered = true }; return !answered }
                if first { done.resume(returning: value) }
            }
            queue.async {
                let start = DispatchTime.now().uptimeNanoseconds
                let list = lookUp(host, "80")
                let ms = Double(DispatchTime.now().uptimeNanoseconds - start) / 1_000_000
                lookupLock.withLock { lookupRunning = false }
                finish(Addresses(list, ms: ms))
            }
            queue.asyncAfter(deadline: .now() + seconds) { finish(nil) }
        }
    }

    /// Whether something other than Apple answered. No answer, or a server error, proves nothing.
    static func isSignInPage(_ reply: String) -> Bool {
        let parts = reply.prefix(32).split(separator: " ")
        guard parts.count > 1, parts[0].hasPrefix("HTTP/"), let status = Int(parts[1].prefix(3)) else { return false }
        if status == 511 || (300..<400).contains(status) { return true }
        return status == 200 && !reply.contains("Success")
    }

    // MARK: Route and router

    struct Route { var interface: String?; var physical: String?; var key: String }

    static func isTunnel(_ interface: String?) -> Bool {
        guard let interface else { return false }
        return ["utun", "ipsec", "ppp", "tun", "tap"].contains { interface.hasPrefix($0) }
    }

    /// The Mac's main connection, and the real one under a VPN.
    static func route() -> Route {
        guard let store = SCDynamicStoreCreate(nil, "GlassWidgets" as CFString, nil, nil) else { return Route(key: "") }
        func value(_ key: String) -> [String: Any]? { SCDynamicStoreCopyValue(store, key as CFString) as? [String: Any] }
        let main = value("State:/Network/Global/IPv4") ?? value("State:/Network/Global/IPv6")
        let interface = main?["PrimaryInterface"] as? String
        var router = main?["Router"] as? String, physical = interface
        if isTunnel(interface) {
            router = nil
            physical = nil
            let services = SCDynamicStoreCopyKeyList(store, "State:/Network/Service/[^/]+/IPv4" as CFString) as? [String] ?? []
            for key in services.sorted() {
                guard let v = value(key), let name = v["InterfaceName"] as? String, name.hasPrefix("en") else { continue }
                if let r = v["Router"] as? String { router = r; physical = name; break }
            }
        }
        return Route(interface: interface, physical: physical, key: "\(interface ?? "-") \(router ?? "-")")
    }

    /// Whether the router is alive. Sends 1.1.1.1 one ping that may only travel a single step, so the
    /// router has to hand it back. nil when it couldn't be sent, false when nothing came back.
    static func routerAnswers(on interface: String?) -> Bool? {
        let fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_ICMP)
        guard fd >= 0 else { return nil }
        defer { close(fd) }
        var steps: Int32 = 1
        guard setsockopt(fd, IPPROTO_IP, IP_TTL, &steps, socklen_t(MemoryLayout<Int32>.size)) == 0 else { return nil }
        // Stays out of a VPN's tunnel, whose own first step isn't the router.
        if let interface, var index = Optional(if_nametoindex(interface)), index != 0 {
            _ = setsockopt(fd, IPPROTO_IP, IP_BOUND_IF, &index, socklen_t(MemoryLayout<UInt32>.size))
        }
        var to = sockaddr_in()
        to.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        to.sin_family = sa_family_t(AF_INET)
        inet_pton(AF_INET, "1.1.1.1", &to.sin_addr)
        let id = UInt16.random(in: 1...UInt16.max), packet = ping(id: id)
        let sent = withUnsafePointer(to: &to) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { sendto(fd, packet, packet.count, 0, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) }
        }
        guard sent == packet.count else { return nil }
        let deadline = Date().addingTimeInterval(1.5)
        var buffer = [UInt8](repeating: 0, count: 1024)
        while wait(fd, POLLIN, until: deadline) {
            let n = recv(fd, &buffer, buffer.count, 0)
            guard n > 0 else { return false }
            if isReturned(Array(buffer[0..<n]), id: id) { return true }
        }
        return false
    }

    static func ping(id: UInt16) -> [UInt8] {
        let sum = UInt32(0x0800) + UInt32(id) + 1
        let check = ~UInt16((sum >> 16) + (sum & 0xffff))
        return [8, 0, UInt8(check >> 8), UInt8(check & 0xff), UInt8(id >> 8), UInt8(id & 0xff), 0, 1]
    }

    /// Whether a reply is "that packet ran out of steps here" about our ping.
    static func isReturned(_ reply: [UInt8], id: UInt16) -> Bool {
        guard let first = reply.first else { return false }
        let outer = Int(first & 0x0f) * 4
        guard reply.count > outer + 8, reply[outer] == 11 else { return false }
        let original = outer + 8, inner = original + Int(reply[original] & 0x0f) * 4
        return reply.count >= inner + 6 && reply[inner] == 8 && UInt16(reply[inner + 4]) << 8 | UInt16(reply[inner + 5]) == id
    }

    /// The interface a connected socket goes out through, which is the only sure sign of a VPN.
    private static func interface(of fd: Int32) -> String? {
        var storage = sockaddr_storage()
        var size = socklen_t(MemoryLayout<sockaddr_storage>.size)
        let mine = withUnsafeMutablePointer(to: &storage) { p in
            p.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(fd, $0, &size) == 0 ? numeric($0) : nil }
        }
        guard let mine else { return nil }
        var list: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&list) == 0 else { return nil }
        defer { freeifaddrs(list) }
        var next = list
        while let i = next {
            if let address = i.pointee.ifa_addr, numeric(address) == mine { return String(cString: i.pointee.ifa_name) }
            next = i.pointee.ifa_next
        }
        return nil
    }

    private static func numeric(_ address: UnsafePointer<sockaddr>) -> String? {
        let family = Int32(address.pointee.sa_family)
        guard family == AF_INET || family == AF_INET6 else { return nil }
        var out = [CChar](repeating: 0, count: Int(NI_MAXHOST))
        guard getnameinfo(address, socklen_t(address.pointee.sa_len), &out, socklen_t(out.count), nil, 0, NI_NUMERICHOST) == 0 else { return nil }
        return String(cString: out)
    }
}

struct ConnectionWidget: FeatureWidget {
    static let shared = ConnectionStore.shared
    static let sample = ConnectionStore.sample
    @ObservedObject var store: ConnectionStore

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Connection", "wifi.exclamationmark") {
                switch store.test {
                case .hidden: IconButton("speedometer", "Speed test") { store.askSpeedTest() }
                case .running: IconButton("stop.fill", "Stop the speed test", size: 9) { store.stopSpeedTest() }
                default: IconButton("xmark", "Close the speed test", size: 9) { store.closeSpeedTest() }
                }
            }
            switch store.test {
            case .hidden: status
            case .asking: ask("Uses data: over 1 GB on a fast line.", "Start test")
            case .running: running
            case .done: result
            case .failed: ask("The speed test couldn't finish.", "Try again")
            }
        }
    }

    private var status: some View {
        let s = store.state
        return VStack(alignment: .leading, spacing: 0) {
            Text(s.word.title).font(G.number(23)).foregroundStyle(s.word == .good ? G.primary : s.word == .checking ? G.secondary : G.alert)
                .lineLimit(1).minimumScaleFactor(0.7)
                .padding(.top, 7)
            Text(detail(s)).font(G.caption).foregroundStyle(G.secondary).lineLimit(2).fixedSize(horizontal: false, vertical: true)
                .padding(.top, 2)
            Spacer(minLength: 5)
            if s.word == .signIn {
                ActionChip("Open sign-in page", prominent: true) { OpenIn.url(URL(string: "http://captive.apple.com/hotspot-detect.html")) }
            } else if s.latency != nil, s.word != .noDNS {
                SparkLine(values: s.history).frame(maxHeight: 34)
                HStack(spacing: 0) {
                    Text(s.loss.map { "\(Int(($0 * 100).rounded()))% lost" } ?? "")
                        .foregroundStyle((s.loss ?? 0) >= 0.1 ? G.alert : G.secondary)
                        .help("Of the last \(s.checks) checks")
                    Spacer(minLength: 4)
                    if s.vpn { Text("VPN on") }
                }
                .font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
                .padding(.top, 5)
            }
        }
    }

    private func detail(_ s: ConnectionState) -> String {
        let ms = s.latency.map { "\(Int($0.rounded())) ms" }, dns = s.dns.map { "DNS \(Int($0.rounded())) ms" }
        switch s.word {
        case .checking: return "One moment"
        case .offline: return "Not connected to the internet"
        case .routerOnly: return s.vpn ? "Your VPN isn't getting through" : "Your router answers, the internet doesn't"
        case .signIn: return "This network wants you to sign in"
        case .noDNS: return "Connected, but website names can't be looked up"
        default: return [ms, dns].compactMap { $0 }.joined(separator: ", ")
        }
    }

    private func ask(_ text: String, _ button: String) -> some View {
        VStack(alignment: .leading, spacing: 9) {
            Text(text).font(G.body).foregroundStyle(G.secondary).lineLimit(3).fixedSize(horizontal: false, vertical: true)
            ActionChip(button, prominent: true) { store.runSpeedTest() }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
    }

    private var running: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 7) {
                PulsingDot(active: true)
                Text("Testing").font(G.bodyStrong)
            }
            Text("About 20 seconds").font(G.caption).foregroundStyle(G.secondary)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
    }

    @ViewBuilder private var result: some View {
        if let speed = store.speed {
            VStack(alignment: .leading, spacing: 0) {
                Spacer(minLength: 6)
                rate("arrow.down", speed.down, size: 22)
                rate("arrow.up", speed.up, size: 15).padding(.top, 2)
                Spacer(minLength: 6)
                HStack(spacing: 0) {
                    ActionChip("Test again") { store.confirmSpeedTest() }
                    Spacer(minLength: 4)
                    TimelineView(.periodic(from: .now, by: 60)) { context in
                        Text(DateText.short(speed.date, from: context.date)).font(G.caption).foregroundStyle(G.secondary)
                    }
                }
                .help("The last test used \(Format.size(Int64(speed.bytes)))")
            }
        }
    }

    private func rate(_ symbol: String, _ bits: Double, size: CGFloat) -> some View {
        let (value, unit) = Format.bits(perSecond: bits / 8)
        return HStack(alignment: .firstTextBaseline, spacing: 4) {
            Image(systemName: symbol).font(.system(size: size * 0.5, weight: .bold))
            Text(value).font(G.number(size))
            Text(unit).font(G.caption).foregroundStyle(G.secondary)
        }
        .foregroundStyle(size > 20 ? G.primary : G.secondary)
        .lineLimit(1)
    }
}
