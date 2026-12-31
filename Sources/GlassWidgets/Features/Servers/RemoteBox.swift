import CryptoKit
import SwiftUI

/// GPU, memory, disk and load of up to four servers, read over the person's own SSH set-up.
///
/// Nothing connects until they pick a server. Then one fixed command that only reads runs every
/// 30 seconds while the widget is on screen. BatchMode means SSH never asks for anything, so a
/// server that needs a password, passphrase or first-time check shows up as a state, not a prompt. Some key
/// apps and sign-in commands ask by themselves, whatever SSH says, so those servers only connect on a click.
final class RemoteBoxStore: FeatureStore {
    static let shared = RemoteBoxStore(.remoteBox)
    static let sample = RemoteBoxStore(.remoteBox, sample: true)
    static let most = 4

    struct Box: Equatable {
        var reading: RemoteBoxReading?
        var at: Date?
        var trouble: RemoteBoxTrouble?
        var failures = 0
        var nextTry = Date.distantPast
    }

    @Published private(set) var hosts: [String] = []
    @Published private(set) var boxes: [String: Box] = [:]
    /// The server shown in full when there are several.
    @Published var open: String?
    /// Servers the person just asked for, who may be asked something in return.
    private var clicked: Set<String> = []

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        if !sample, let saved: [String] = load("hosts") { hosts = Array(saved.filter(RemoteBoxSSH.isValid).prefix(Self.most)) }
    }

    override var interval: TimeInterval { 30 }

    /// A click always counts: a check that was still running may have put the next try off since.
    static func isDue(_ box: Box?, clicked: Bool, now: Date = Date()) -> Bool {
        clicked || (box?.nextTry ?? .distantPast) <= now.addingTimeInterval(4)
    }

    override func refresh() async {
        // A little early is fine: the timer isn't exact.
        let (due, clicked) = await MainActor.run {
            defer { self.clicked = [] }
            return (self.hosts.filter { Self.isDue(self.boxes[$0], clicked: self.clicked.contains($0)) }, self.clicked)
        }
        await withTaskGroup(of: Void.self) { group in
            for host in due {
                group.addTask {
                    let answer = await RemoteBoxSSH.read(host, clicked: clicked.contains(host))
                    self.publish { self.apply(answer, to: host) }
                }
            }
        }
    }

    private func apply(_ answer: Result<RemoteBoxReading, RemoteBoxTrouble>, to host: String) {
        guard hosts.contains(host) else { return }
        var box = boxes[host] ?? Box()
        switch answer {
        case .success(let reading):
            box = Box(reading: reading, at: Date())
        case .failure(let trouble):
            box.trouble = trouble
            box.failures += 1
            // A server that refuses a key would refuse it again, and many ban an address that keeps trying.
            box.nextTry = trouble.waitsForPerson ? .distantFuture : Date().addingTimeInterval(min(30 * pow(2, Double(box.failures - 1)), 300))
        }
        boxes[host] = box
    }

    // MARK: Actions

    func add(_ host: String) {
        guard !isSample, RemoteBoxSSH.isValid(host), !hosts.contains(host), hosts.count < Self.most else { return }
        hosts.append(host)
        clicked.insert(host)
        save(hosts, "hosts")
        refreshNow()
    }

    func remove(_ host: String) {
        hosts.removeAll { $0 == host }
        boxes[host] = nil
        if open == host { open = nil }
        save(hosts, "hosts")
        Task.detached(priority: .utility) { await RemoteBoxSSH.disconnect(host) }
    }

    func retry(_ host: String) {
        guard !isSample else { return }
        boxes[host]?.nextTry = .distantPast
        boxes[host]?.failures = 0
        clicked.insert(host)
        refreshNow()
    }

    /// Opens a Terminal window signed in to the server, where SSH can ask its questions.
    func openTerminal(_ host: String) {
        guard !isSample, RemoteBoxSSH.isValid(host) else { return }
        OpenIn.terminal(run: ["/usr/bin/ssh"] + RemoteBoxSSH.address(host), at: NSHomeDirectory())
    }

    // MARK: Looks

    override func loadSample() {
        hosts = ["gpu-box"]
        let gpu = { (load: Double, used: Double) in RemoteBoxReading.GPU(name: "NVIDIA GeForce RTX 4090", load: load, used: used, total: 24_564, temperature: 67) }
        boxes = ["gpu-box": Box(reading: RemoteBoxReading(gpus: [gpu(0.92, 21_300), gpu(0.71, 17_050)], load: 6.4, cores: 32,
                                                          memoryUsed: 48_300_000_000, memoryTotal: 134_800_000_000,
                                                          diskUsed: 1_420_000_000_000, diskTotal: 1_967_000_000_000), at: Date())]
    }

    override func glance(at now: Date) -> Glance {
        guard !hosts.isEmpty else { return Glance(value: "", caption: "pick a server", art: .symbol("externaldrive.connected.to.line.below")) }
        // What needs the person comes first, then the busiest server.
        if let host = hosts.first(where: { boxes[$0]?.trouble != nil && boxes[$0]?.trouble != .asksFirst }) {
            return Glance(value: "", caption: "\(RemoteBoxSSH.shortName(host)) \(boxes[host]?.trouble?.short ?? "")", art: .symbol("externaldrive.badge.xmark"), alert: true)
        }
        let read = hosts.compactMap { h in boxes[h]?.trouble == nil ? boxes[h]?.reading.map { (RemoteBoxSSH.shortName(h), $0) } : nil }
        if read.isEmpty, let host = hosts.first(where: { boxes[$0]?.trouble == .asksFirst }) {
            return Glance(value: "", caption: "\(RemoteBoxSSH.shortName(host)) isn't connected", art: .symbol("externaldrive.connected.to.line.below"))
        }
        guard !read.isEmpty else { return Glance(value: "", caption: "connecting", art: .symbol("externaldrive.connected.to.line.below")) }
        if let (name, r) = read.first(where: { ($0.1.disk ?? 0) >= RemoteBoxReading.fullDisk }), let disk = r.disk {
            return Glance(value: "\(Int((disk * 100).rounded()))", unit: "%", caption: "\(name) disk", art: .ring(disk), alert: true)
        }
        if let (name, busy) = read.compactMap({ n, r in r.gpuLoad.map { (n, $0) } }).max(by: { $0.1 < $1.1 }) {
            return Glance(value: "\(Int((busy * 100).rounded()))", unit: "%", caption: "\(name) gpu", art: .ring(busy))
        }
        if let (name, memory) = read.compactMap({ n, r in r.memory.map { (n, $0) } }).max(by: { $0.1 < $1.1 }) {
            return Glance(value: "\(Int((memory * 100).rounded()))", unit: "%", caption: "\(name) memory", art: .ring(memory))
        }
        return Glance(value: "", caption: "\(read[0].0) is up", art: .symbol("checkmark"))
    }
}

enum RemoteBoxTrouble: Error, Equatable {
    case unreachable, unknownName, keyNeeded, newServer, changedServer, unreadable
    /// Connecting may make a key app or a web page ask the person something, so it waits for a click.
    case asksFirst

    /// Trying again by itself can't help.
    var waitsForPerson: Bool { [.keyNeeded, .newServer, .changedServer, .unreadable, .asksFirst].contains(self) }

    var short: String {
        switch self {
        case .unreachable: return "can't be reached"
        case .unknownName: return "not found"
        case .keyNeeded: return "needs a key"
        case .newServer: return "is new"
        case .changedServer: return "has changed"
        case .unreadable: return "can't be read"
        case .asksFirst: return "isn't connected"
        }
    }

    func sentence(_ name: String) -> String {
        switch self {
        case .unreachable: return "\(name) can't be reached. It may be off, or on another network."
        case .unknownName: return "There's no server called \(name). Check the name, or your connection."
        case .keyNeeded: return "\(name) didn't accept a key. Sign in once in Terminal, or load the key with ssh-add."
        case .newServer: return "Your Mac hasn't met \(name) yet. Connect once in Terminal to confirm it."
        case .changedServer: return "\(name) isn't the server your Mac remembers. Check why before you connect again."
        case .unreadable: return "\(name) answered, but doesn't let this widget run its check."
        case .asksFirst: return "Signing in to \(name) may ask you to approve it, so it only connects when you click."
        }
    }
}

struct RemoteBoxReading: Equatable {
    static let fullDisk = 0.9

    struct GPU: Equatable {
        var name: String
        var load: Double?           // 0...1
        var used: Double?           // MiB
        var total: Double?
        var temperature: Int?
    }

    /// Empty without an NVIDIA GPU.
    var gpus: [GPU] = []
    /// There is one, but its driver isn't answering.
    var gpuSilent = false
    var load: Double?
    var cores: Int?
    var memoryUsed: Double?         // bytes
    var memoryTotal: Double?
    var diskUsed: Double?
    var diskTotal: Double?

    var gpuLoad: Double? {
        let loads = gpus.compactMap(\.load)
        return loads.isEmpty ? nil : loads.reduce(0, +) / Double(loads.count)
    }
    var gpuMemory: (used: Double, total: Double)? {
        let known = gpus.filter { $0.used != nil && ($0.total ?? 0) > 0 }
        return known.isEmpty ? nil : (known.reduce(0) { $0 + $1.used! }, known.reduce(0) { $0 + $1.total! })
    }
    var memory: Double? { Self.share(memoryUsed, memoryTotal) }
    var disk: Double? { Self.share(diskUsed, diskTotal) }

    private static func share(_ used: Double?, _ total: Double?) -> Double? {
        guard let used, let total, total > 0 else { return nil }
        return used / total
    }

    /// Reads the output of `RemoteBoxSSH.command`. nil when it isn't there, as when a server only allows its own commands.
    init?(output: String) {
        var parts: [String: [String]] = [:], part = ""
        for raw in output.split(whereSeparator: \.isNewline) {
            let line = raw.trimmingCharacters(in: .whitespaces)
            // A server's greeting may come first, so only what follows the first mark counts.
            if line.hasPrefix("@@glass ") { part = String(line.dropFirst(8)); parts[part] = []; continue }
            if !part.isEmpty { parts[part]?.append(line) }
        }
        guard parts["end"] != nil else { return nil }

        for line in parts["gpu"] ?? [] {
            if line == "none" { continue }
            if line == "failed" { gpuSilent = true; continue }
            let f = line.split(separator: ",", omittingEmptySubsequences: false).map { $0.trimmingCharacters(in: .whitespaces) }
            guard f.count >= 5 else { continue }
            // Shared-memory and split GPUs answer "[N/A]" for some of these.
            gpus.append(GPU(name: f[0], load: Double(f[1]).map { min(max($0 / 100, 0), 1) }, used: Double(f[2]), total: Double(f[3]), temperature: Int(f[4])))
        }
        if !gpus.isEmpty { gpuSilent = false }

        // "0.52 0.58 0.59 1/467 1234", or the end of `uptime`, which has commas on some systems.
        if let line = parts["load"]?.first {
            let text = line.range(of: "load average").map { line[$0.upperBound...].drop { !$0.isNumber } } ?? line[...]
            load = text.split { $0 == " " || $0 == "," }.first.flatMap { Double($0) }
        }
        cores = parts["cores"]?.first.flatMap { Int($0) }.flatMap { $0 > 0 ? $0 : nil }

        if let line = parts["memory"]?.first(where: { $0.hasPrefix("Mem:") }) {
            let n = line.split(separator: " ").dropFirst().compactMap { Double($0) }
            // total used free shared buff/cache available. Caches are given back when needed, so they don't count as used.
            if n.count >= 6 { memoryTotal = n[0]; memoryUsed = max(0, n[0] - n[5]) } else if n.count >= 2 { memoryTotal = n[0]; memoryUsed = n[1] }
        }

        // The fuller of the system disk and the one the home folder is on.
        var worst = -1.0
        for line in parts["disk"] ?? [] {
            let words = line.split(separator: " ")
            guard let percent = words.lastIndex(where: { $0.hasSuffix("%") && Double($0.dropLast()) != nil }), percent >= 3,
                  let used = Double(words[percent - 2]), let free = Double(words[percent - 1]), used + free > 0 else { continue }
            // Like df itself, leaves out the slice kept for root.
            if used / (used + free) > worst {
                worst = used / (used + free)
                diskUsed = used * 1024
                diskTotal = (used + free) * 1024
            }
        }
    }

    init(gpus: [GPU] = [], load: Double? = nil, cores: Int? = nil, memoryUsed: Double? = nil, memoryTotal: Double? = nil,
         diskUsed: Double? = nil, diskTotal: Double? = nil) {
        self.gpus = gpus; self.load = load; self.cores = cores
        self.memoryUsed = memoryUsed; self.memoryTotal = memoryTotal; self.diskUsed = diskUsed; self.diskTotal = diskTotal
    }
}

/// Everything that touches SSH.
enum RemoteBoxSSH {
    /// Runs on the server. Fixed text, only reads, and nothing from this Mac is ever put into it.
    static let command = """
    sh -c 'export LC_ALL=C; t=; command -v timeout >/dev/null 2>&1 && t="timeout 8"; \
    echo "@@glass gpu"; if command -v nvidia-smi >/dev/null 2>&1; then \
    $t nvidia-smi --query-gpu=name,utilization.gpu,memory.used,memory.total,temperature.gpu --format=csv,noheader,nounits 2>/dev/null || echo failed; \
    else echo none; fi; \
    echo "@@glass load"; cat /proc/loadavg 2>/dev/null || uptime; \
    echo "@@glass cores"; getconf _NPROCESSORS_ONLN 2>/dev/null; \
    echo "@@glass memory"; free -b 2>/dev/null; \
    echo "@@glass disk"; $t df -Pk / "$HOME" 2>/dev/null; \
    echo "@@glass end"'
    """

    /// `name`, `user@name`, either with `:port`, or an IPv6 address. Never something SSH would read as an option.
    static func isValid(_ host: String) -> Bool {
        guard !host.isEmpty, host.utf8.count <= 255 else { return false }
        let parts = host.split(separator: "@", omittingEmptySubsequences: false)
        guard parts.count <= 2, parts.allSatisfy({ !$0.isEmpty && !$0.hasPrefix("-") }) else { return false }
        func only(_ s: Substring, _ extra: String) -> Bool { s.allSatisfy { ($0.isASCII && ($0.isLetter || $0.isNumber)) || extra.contains($0) } }
        if parts.count == 2, !only(parts[0], "._-+") { return false }
        guard let name = parts.last, only(name, "._-:"), name.contains(where: { $0.isLetter || $0.isNumber }) else { return false }
        if name.filter({ $0 == ":" }).count == 1 {
            guard let port = name.split(separator: ":", omittingEmptySubsequences: false).last.flatMap({ Int($0) }), (1...65535).contains(port),
                  !name.hasPrefix(":") else { return false }
        }
        return true
    }

    /// The arguments that name the server. `--` ends the options.
    static func address(_ host: String) -> [String] {
        if host.filter({ $0 == ":" }).count == 1, let colon = host.lastIndex(of: ":") {
            return ["-p", String(host[host.index(after: colon)...]), "--", String(host[..<colon])]
        }
        return ["--", host]
    }

    static func shortName(_ host: String) -> String {
        let name = host.split(separator: "@").last.map(String.init) ?? host
        // Addresses stay whole; "gpu1.lab.example.edu" becomes "gpu1".
        guard name.contains(where: \.isLetter), !name.contains(":") || name.filter({ $0 == ":" }).count == 1 else { return name }
        return name.split(whereSeparator: { $0 == "." || $0 == ":" }).first.map(String.init) ?? name
    }

    static func options(_ host: String) -> [String] {
        var o = ["BatchMode=yes", "ConnectTimeout=5", "ServerAliveInterval=5", "ServerAliveCountMax=2", "LogLevel=ERROR",
                 // Things the person's config may switch on for a real session, none of which belong here.
                 "RemoteCommand=none", "RequestTTY=no", "PermitLocalCommand=no", "ForwardAgent=no", "ForwardX11=no", "ClearAllForwardings=yes"]
        if let socket = socket(host) {
            // One sign-in stays open between checks, and closes soon after the last one.
            o += ["ControlMaster=auto", "ControlPersist=75", "ControlPath=\"\(socket.replacingOccurrences(of: "%", with: "%%"))\""]
        } else {
            o += ["ControlMaster=no", "ControlPath=none"]
        }
        return ["-T"] + o.flatMap { ["-o", $0] }
    }

    #if DEBUG
    /// For a test server on this Mac with its own config file.
    static var extraOptions: [String] = []
    #else
    private static let extraOptions: [String] = []
    #endif

    static func read(_ host: String, clicked: Bool) async -> Result<RemoteBoxReading, RemoteBoxTrouble> {
        guard isValid(host) else { return .failure(.unknownName) }
        // A sign-in that's still open is used again without asking anyone.
        var asks = false
        if await !isConnected(host) {
            asks = await mayAsk(host)
            if asks, !clicked { return .failure(.asksFirst) }
        }
        guard let r = await Shell.run("/usr/bin/ssh", extraOptions + options(host) + address(host) + [command], timeout: 25, limit: 256 << 10)
        else { return .failure(.unreachable) }
        if let reading = RemoteBoxReading(output: r.out) { return .success(reading) }
        if r.timedOut { return .failure(asks ? .asksFirst : .unreachable) }
        // 255 is SSH's own failure; anything else came from the server.
        return .failure(r.status == 255 ? trouble(r.err) : .unreadable)
    }

    private static func isConnected(_ host: String) async -> Bool {
        guard let socket = socket(host), FileManager.default.fileExists(atPath: socket) else { return false }
        return await Shell.run("/usr/bin/ssh", extraOptions + ["-O", "check"] + options(host) + address(host), timeout: 5)?.ok ?? false
    }

    /// Whether signing in could make something other than SSH ask the person: a key app, a security key, or a command that opens a web page.
    private static func mayAsk(_ host: String, depth: Int = 0) async -> Bool {
        guard isValid(host), depth < 4,
              let r = await Shell.run("/usr/bin/ssh", extraOptions + ["-G"] + address(host), timeout: 10), r.ok else { return true }
        let (asks, jumps) = asking(settings: r.out, agent: ProcessInfo.processInfo.environment["SSH_AUTH_SOCK"], home: NSHomeDirectory())
        if asks { return true }
        for jump in jumps where await mayAsk(jump, depth: depth + 1) { return true }
        return false
    }

    /// Reads what `ssh -G` prints. The servers it goes through on the way have settings of their own.
    static func asking(settings: String, agent: String?, home: String) -> (asks: Bool, jumps: [String]) {
        var jumps: [String] = [], agent = agent
        for line in settings.split(separator: "\n") {
            let words = line.split(separator: " ", maxSplits: 1).map(String.init)
            guard words.count == 2 else { continue }
            let value = words[1]
            switch words[0].lowercased() {
            case "proxycommand" where value != "none": return (true, [])
            case "proxyjump" where value != "none": jumps = value.split(separator: ",").map(String.init)
            case "identityagent" where value != "SSH_AUTH_SOCK": agent = value == "none" ? nil : value
            // The usual names are listed whether or not there is such a key.
            case "identityfile" where value.hasSuffix("_sk"):
                if FileManager.default.fileExists(atPath: value.hasPrefix("~/") ? home + value.dropFirst() : value) { return (true, []) }
            default: break
            }
        }
        // Apple's own agent hands out keys without asking. Others, such as Secretive and 1Password, may want a fingerprint.
        return (agent.map { !$0.contains("com.apple.launchd") } ?? false, jumps)
    }

    static func disconnect(_ host: String) async {
        guard isValid(host), let socket = socket(host), FileManager.default.fileExists(atPath: socket) else { return }
        _ = await Shell.run("/usr/bin/ssh", extraOptions + ["-O", "exit"] + options(host) + address(host), timeout: 5)
    }

    static func trouble(_ message: String) -> RemoteBoxTrouble {
        let m = message.lowercased()
        if m.contains("identification has changed") { return .changedServer }
        if m.contains("host key verification failed") || m.contains("host key is known for") { return .newServer }
        if m.contains("permission denied") || m.contains("too many authentication failures") || m.contains("no supported authentication methods") { return .keyNeeded }
        if m.contains("could not resolve hostname") { return .unknownName }
        return .unreachable
    }

    /// A private socket per server. The path has to be short, so it can't use SSH's own %C name.
    private static func socket(_ host: String) -> String? {
        let dir = AppEnv.supportDirectory.appendingPathComponent("ssh", isDirectory: true)
        let id = SHA256.hash(data: Data(host.utf8)).prefix(5).map { String(format: "%02x", $0) }.joined()
        let path = dir.appendingPathComponent(id).path
        // 104 bytes at most, and SSH adds 17 while it sets the socket up.
        guard path.utf8.count + 18 <= 104, !path.contains("\"") else { return nil }
        do {
            try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
            try FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: dir.path)
        } catch { return nil }
        return path
    }

    // MARK: ~/.ssh/config

    /// The names on `Host` lines, without patterns. Follows `Include`.
    static func configHosts(home: String = NSHomeDirectory()) -> [String] {
        var seen = Set<String>(), result: [String] = []
        func read(_ path: String, depth: Int) {
            guard depth < 4, let handle = FileHandle(forReadingAtPath: path) else { return }
            defer { try? handle.close() }
            guard let data = try? handle.read(upToCount: 1 << 20) else { return }
            for (key, words) in lines(String(decoding: data, as: UTF8.self)) {
                if key == "host" {
                    for w in words where !w.contains(where: { "*?!".contains($0) }) && isValid(w) && seen.insert(w).inserted { result.append(w) }
                } else if key == "include" {
                    for w in words {
                        let full = w.hasPrefix("~/") ? home + w.dropFirst() : w.hasPrefix("/") ? w : "\(home)/.ssh/\(w)"
                        for file in expand(full) { read(file, depth: depth + 1) }
                    }
                }
            }
        }
        read("\(home)/.ssh/config", depth: 0)
        return result
    }

    static func lines(_ text: String) -> [(key: String, words: [String])] {
        text.split(whereSeparator: \.isNewline).compactMap { raw in
            let line = raw.trimmingCharacters(in: .whitespaces)
            guard !line.isEmpty, !line.hasPrefix("#"), let end = line.firstIndex(where: { $0 == " " || $0 == "\t" || $0 == "=" }) else { return nil }
            var words: [String] = [], word = "", quoted = false
            for c in line[end...].drop(while: { " \t=".contains($0) }) {
                if c == "\"" { quoted.toggle(); continue }
                if !quoted, c == "#", word.isEmpty { break }
                if !quoted, c == " " || c == "\t" { if !word.isEmpty { words.append(word); word = "" }; continue }
                word.append(c)
            }
            if !word.isEmpty { words.append(word) }
            return (line[..<end].lowercased(), words)
        }
    }

    private static func expand(_ pattern: String) -> [String] {
        var g = glob_t()
        defer { globfree(&g) }
        guard glob(pattern, 0, nil, &g) == 0 else { return [] }
        return (0..<Int(g.gl_pathc)).compactMap { g.gl_pathv[$0].map { String(cString: $0) } }
    }
}

// MARK: - Views

struct RemoteBoxWidget: FeatureWidget {
    static let shared = RemoteBoxStore.shared
    static let sample = RemoteBoxStore.sample
    static var options: AnyView? { AnyView(RemoteBoxOptions(store: .shared)) }
    @ObservedObject var store: RemoteBoxStore

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            if store.hosts.isEmpty {
                WidgetHeader("Remote Box", "externaldrive.connected.to.line.below")
                SetupHint("See how busy your servers are: GPU, memory and disk, over your own SSH keys.", button: "Pick a server") {
                    WidgetOptions.show(.remoteBox)
                }
            } else if let host = store.hosts.count == 1 ? store.hosts[0] : store.open {
                detail(host)
            } else {
                list
            }
        }
    }

    // MARK: One server

    @ViewBuilder private func detail(_ host: String) -> some View {
        let box = store.boxes[host] ?? .init(), name = RemoteBoxSSH.shortName(host)
        HStack(spacing: 4) {
            if store.hosts.count > 1 {
                IconButton("chevron.left", "All servers", size: 10) { store.open = nil }.padding(.leading, -5)
            }
            WidgetHeader(name, "externaldrive.connected.to.line.below") { note(box) }
        }
        if let reading = box.reading {
            meters(reading, spacing: box.trouble == nil ? 11 : 7)
                .opacity(box.trouble == nil ? 1 : 0.55)
                .frame(maxHeight: .infinity)
            if box.trouble != nil {
                HStack(spacing: 6) { repairs(box, host) }
            }
        } else if let trouble = box.trouble {
            VStack(alignment: .leading, spacing: 9) {
                Text(trouble.sentence(name)).font(G.body).foregroundStyle(G.secondary).lineLimit(3).fixedSize(horizontal: false, vertical: true)
                HStack(spacing: 6) { repairs(box, host) }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
        } else {
            HStack(spacing: 7) {
                PulsingDot(active: true)
                Text("Connecting").font(G.body).foregroundStyle(G.secondary)
            }
            .frame(maxHeight: .infinity)
        }
    }

    @ViewBuilder private func repairs(_ box: RemoteBoxStore.Box, _ host: String) -> some View {
        if let trouble = box.trouble, trouble.waitsForPerson, trouble != .changedServer, trouble != .asksFirst {
            ActionChip("Open in Terminal", prominent: box.reading == nil) { store.openTerminal(host) }
        }
        ActionChip(box.trouble == .asksFirst ? "Connect" : "Try again", prominent: box.trouble == .asksFirst || box.reading == nil && box.trouble?.waitsForPerson != true) { store.retry(host) }
    }

    @ViewBuilder private func note(_ box: RemoteBoxStore.Box) -> some View {
        Group {
            if let trouble = box.trouble, let at = box.at {
                TimelineView(.periodic(from: .now, by: 30)) { context in
                    Text(context.date.timeIntervalSince(at) < 60 ? trouble.short : "\(trouble.short), \(DateText.short(at, from: context.date)) old")
                        .foregroundStyle(trouble == .asksFirst ? G.secondary : G.alert)
                }
            } else if let r = box.reading {
                if r.gpuSilent { Text("GPU isn't answering").foregroundStyle(G.alert) }
                else if r.gpus.isEmpty { Text("No NVIDIA GPU") }
                else if let load = r.load { Text("Load \(RemoteBoxWidget.short(load))\(r.cores.map { " of \($0)" } ?? "")") }
            }
        }
        .font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
    }

    @ViewBuilder private func meters(_ r: RemoteBoxReading, spacing: CGFloat) -> some View {
        VStack(spacing: spacing) {
            if !r.gpus.isEmpty {
                row(r.gpus.count > 1 ? "\(r.gpus.count) GPUs" : "GPU", r.gpus.count > 1 ? r.gpus.prefix(8).map { $0.load ?? 0 } : [r.gpuLoad ?? 0],
                    [r.gpuLoad.map(Format.percent) ?? "–", r.gpus.compactMap(\.temperature).max().map { "\($0)°" }].compactMap { $0 }.joined(separator: "  "))
                    .help(r.gpus.first?.name ?? "")
                let m = r.gpuMemory
                row("VRAM", [m.map { $0.used / $0.total } ?? 0], m.map { "\(Self.short($0.used / 1024)) of \(Self.short($0.total / 1024)) GB" } ?? "–")
            } else {
                row("CPU", [r.load.map { $0 / Double(r.cores ?? 1) } ?? 0], r.load.map { "Load \(Self.short($0))\(r.cores.map { " of \($0)" } ?? "")" } ?? "–")
            }
            row("RAM", [r.memory ?? 0], Self.amount(r.memoryUsed, r.memoryTotal, unit: 1_073_741_824))
            row("Disk", [r.disk ?? 0], Self.amount(r.diskUsed, r.diskTotal, unit: 1_000_000_000), alert: (r.disk ?? 0) >= RemoteBoxReading.fullDisk)
        }
    }

    private func row(_ name: String, _ values: [Double], _ text: String, alert: Bool = false) -> some View {
        HStack(spacing: 8) {
            Text(name).font(G.caption).foregroundStyle(G.secondary).frame(width: 42, alignment: .leading)
            HStack(spacing: 3) {
                ForEach(Array(values.enumerated()), id: \.offset) { _, v in MeterBar(value: v) }
            }
            Text(text).font(G.number(11, weight: .medium)).foregroundStyle(alert ? G.alert : G.primary).lineLimit(1)
                .frame(width: 104, alignment: .trailing)
        }
        .frame(height: 13)
    }

    // MARK: Several

    private var list: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 0) {
                WidgetHeader("Remote Box", "externaldrive.connected.to.line.below")
                ForEach(["GPU", "RAM", "Disk"], id: \.self) { Text($0).font(G.caption).foregroundStyle(G.tertiary).frame(width: 46, alignment: .trailing) }
            }
            Spacer(minLength: 4)
            VStack(spacing: 4) {
                ForEach(store.hosts, id: \.self) { host in
                    let box = store.boxes[host] ?? .init(), name = RemoteBoxSSH.shortName(host)
                    WidgetRow(name, detail: box.trouble?.short, mark: box.reading == nil && box.trouble == nil ? .pulse : .dot(box.trouble == nil ? .white : box.trouble == .asksFirst ? G.tertiary : G.alert),
                              action: { store.open = host }) {
                        if let r = box.reading, box.trouble == nil {
                            HStack(spacing: 0) {
                                cell(r.gpuLoad)
                                cell(r.memory)
                                cell(r.disk, alert: (r.disk ?? 0) >= RemoteBoxReading.fullDisk)
                            }
                        }
                    }
                }
            }
            Spacer(minLength: 0)
        }
    }

    private func cell(_ value: Double?, alert: Bool = false) -> some View {
        Text(value.map(Format.percent) ?? "–").font(G.number(11, weight: .medium))
            .foregroundStyle(alert ? G.alert : value == nil ? G.tertiary : G.primary)
            .frame(width: 46, alignment: .trailing)
    }

    // MARK: Numbers

    fileprivate static func short(_ v: Double) -> String { String(format: v < 9.95 ? "%.1f" : "%.0f", v) }

    private static func amount(_ used: Double?, _ total: Double?, unit: Double) -> String {
        guard let used, let total else { return "–" }
        let u = used / unit, t = total / unit
        return t >= 1000 ? "\(short(u / 1000)) of \(short(t / 1000)) TB" : "\(short(u)) of \(short(t)) GB"
    }
}

private struct RemoteBoxOptions: View {
    @ObservedObject var store: RemoteBoxStore
    @State private var known: [String] = []
    @State private var typed = ""
    @FocusState private var typing: Bool

    var body: some View {
        let full = store.hosts.count >= RemoteBoxStore.most
        VStack(alignment: .leading, spacing: 10) {
            let rows = known + store.hosts.filter { !known.contains($0) }
            if rows.isEmpty {
                Text("There are no servers in your SSH config, so type one below.").font(.system(size: 12)).foregroundStyle(.secondary)
            } else {
                ScrollView {
                    VStack(alignment: .leading, spacing: 7) {
                        ForEach(rows, id: \.self) { host in
                            Toggle(host, isOn: Binding(get: { store.hosts.contains(host) },
                                                       set: { $0 ? store.add(host) : store.remove(host) }))
                                .disabled(full && !store.hosts.contains(host))
                        }
                    }
                    .frame(maxWidth: .infinity, alignment: .leading)
                }
                .frame(height: min(CGFloat(rows.count) * 24, 190))
            }
            HStack {
                TextField("user@server or user@server:2222", text: $typed).textFieldStyle(.roundedBorder).focused($typing).onSubmit(add)
                Button("Add", action: add).disabled(full || !RemoteBoxSSH.isValid(trimmed))
            }
            if full { Text("That's the most this widget fits.").font(.system(size: 11)).foregroundStyle(.secondary) }
            Text("Signs in with your own SSH keys. While the widget is visible it runs one check every 30 seconds that only reads: GPU, memory, disk and load. If signing in may ask you to approve it, with a security key, a key app or a web page, it connects only when you click. For a server on your own network, macOS may ask to allow local network access.")
                .font(.system(size: 11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        }
        .task {
            known = await Task.detached { RemoteBoxSSH.configHosts() }.value
        }
    }

    private var trimmed: String { typed.trimmingCharacters(in: .whitespacesAndNewlines) }

    private func add() {
        guard RemoteBoxSSH.isValid(trimmed) else { return }
        store.add(trimmed)
        typed = ""
    }
}
