import AppKit
import SwiftUI

final class ContainersStore: FeatureStore {
    static let shared = ContainersStore(.containers)
    static let sample = ContainersStore(.containers, sample: true)

    /// A published port: `host` on the machine Docker runs on leads to `inside` in the container.
    struct Port: Equatable {
        var host: Int
        var inside: Int
        /// Databases and queues have nothing to show in a browser.
        var isWeb: Bool { ![1433, 1521, 2181, 3306, 4222, 5432, 5672, 6379, 9042, 9092, 11211, 26257, 27017].contains(inside) }
    }

    struct Container: Identifiable, Equatable {
        var id: String
        var name: String
        var image: String
        /// "running", "exited", "paused", "restarting", "created", "dead"
        var state: String
        /// "healthy", "unhealthy", "starting" or ""
        var health: String
        /// Docker's own words: "Up 3 hours (healthy)", "Exited (1) 2 hours ago".
        var status: String
        var ports: [Port]
        /// The Compose project it belongs to.
        var project: String?
        var cpu: String?
        var memory: String?
        /// Started with --rm, so Docker deletes it and its data when it stops. nil until its page is opened.
        var deletesItself: Bool?

        var running: Bool { state == "running" || state == "paused" || state == "restarting" }
        var troubled: Bool { health == "unhealthy" || state == "restarting" || state == "dead" }
        var exitCode: Int? {
            guard status.hasPrefix("Exited ("), let end = status.firstIndex(of: ")") else { return nil }
            return Int(status[status.index(status.startIndex, offsetBy: 8)..<end])
        }

        /// A few words for the row.
        var summary: String {
            if health == "unhealthy" { return "unhealthy" }
            switch state {
            case "running": return health == "starting" ? "starting" : "up \(Self.age(status) ?? "")".trimmingCharacters(in: .whitespaces)
            case "exited":
                // 0 is done; 137 and 143 are how "stop" ends a container.
                let ago = Self.age(status).map { " \($0) ago" } ?? ""
                if let code = exitCode, ![0, 137, 143].contains(code) { return "failed (\(code))\(ago)" }
                return "stopped\(ago)"
            default: return state
            }
        }

        /// "3h" out of "Up 3 hours (healthy)" or "Exited (0) 3 hours ago".
        static func age(_ status: String) -> String? {
            var words = status.split(separator: " ").map { $0.lowercased() }
            words.removeAll { $0.hasPrefix("(") || $0.hasSuffix(")") }
            let units = ["second": "s", "minute": "m", "hour": "h", "day": "d", "week": "w", "month": "mo", "year": "y"]
            for (i, word) in words.enumerated() {
                guard let unit = units.first(where: { word.hasPrefix($0.key) })?.value, i > 0 else { continue }
                // "About a minute", "About an hour", "Less than a second"
                let n = Int(words[i - 1]) ?? 1
                return "\(n)\(unit)"
            }
            return nil
        }
    }

    enum State: Equatable {
        case loading, missing, notRunning, ready
        case failed(String)
    }

    @Published private(set) var containers: [Container] = []
    @Published private(set) var state = State.loading
    @Published private(set) var updated: Date?
    /// Where Docker runs, when that isn't this Mac.
    @Published private(set) var remoteHost: String?
    @Published private(set) var contextName: String?
    @Published private(set) var busy: [String: String] = [:]
    @Published private(set) var note: String?
    /// The container whose page is showing. Only that one is measured.
    @Published var open: String? { didSet { if open != nil, open != oldValue { refreshNow() } } }

    override var interval: TimeInterval {
        switch state {
        case .missing: return 300
        case .notRunning: return 30
        default: return 15
        }
    }

    // MARK: Reading

    static func docker() async -> String? {
        if let path = await Shell.which("docker") { return path }
        let bundled = ["\(LocalCodePath.home)/.orbstack/bin/docker", "\(LocalCodePath.home)/.docker/bin/docker",
                       "/Applications/OrbStack.app/Contents/MacOS/xbin/docker", "/Applications/Docker.app/Contents/Resources/bin/docker"]
        return bundled.first(where: FileManager.default.isExecutableFile)
    }

    /// Names the context, so what's shown and what a button does are always the same Docker, even right after `docker context use`.
    static func on(_ context: String?) -> [String] { context.map { ["--context", $0] } ?? [] }

    override func refresh() async {
        guard let docker = await Self.docker() else { set(.missing); return }
        // Reads a small file, so asking first each time costs little.
        guard let c = await Shell.run(docker, ["context", "inspect"], timeout: 10) else { set(.missing); return }
        if c.timedOut { set(.failed("Docker isn't answering")); return }
        let context = c.ok ? Self.parseContext(c.out) : nil, on = Self.on(context?.name)
        guard let out = await Shell.run(docker, on + ["ps", "-a", "--no-trunc", "--format", "{{json .}}"], timeout: 15) else { set(.missing); return }
        guard out.ok else {
            // Another Docker's containers under this one's name would be a lie.
            publish {
                guard context?.name != self.contextName else { return }
                self.containers = []
                self.contextName = context?.name
                self.remoteHost = context?.host
            }
            set(Self.problem(out))
            return
        }
        var list = Self.sorted(Self.parse(out.out))
        let (id, before) = await MainActor.run { (self.open, self.containers.first { $0.id == self.open }) }
        let i = list.firstIndex { $0.id == id }
        if let i {
            list[i].deletesItself = before?.deletesItself
            if list[i].state == "running" { list[i].cpu = before?.cpu; list[i].memory = before?.memory }
        }
        let first = list
        publish {
            if first != self.containers { self.containers = first }
            if context?.name != self.contextName { self.contextName = context?.name }
            if context?.host != self.remoteHost { self.remoteHost = context?.host }
            self.updated = Date()
        }
        set(.ready)

        guard let i, let id, list[i].running else { return }
        if list[i].deletesItself == nil { list[i].deletesItself = await Self.deletesItself(id, docker: docker, on: on) }
        if list[i].state == "running", let stats = await Shell.run(docker, on + ["stats", "--no-stream", "--no-trunc", "--format", "{{json .}}", id], timeout: 15), stats.ok {
            Self.add(stats: stats.out, to: &list)
        }
        let done = list
        publish { if done != self.containers { self.containers = done } }
    }

    /// nil when Docker can't say.
    private static func deletesItself(_ id: String, docker: String, on: [String]) async -> Bool? {
        guard let out = await Shell.run(docker, on + ["inspect", "--format", "{{.HostConfig.AutoRemove}}", id], timeout: 10), out.ok else { return nil }
        return Bool(out.out.trimmingCharacters(in: .whitespacesAndNewlines))
    }

    private func set(_ next: State) {
        publish {
            guard next != self.state else { return }
            self.state = next
            self.updateActive()     // the interval depends on it
        }
    }

    /// The CLI's words when nothing answers differ between versions.
    static func problem(_ out: Shell.Output) -> State {
        if out.timedOut { return .failed("Docker isn't answering") }
        let text = out.err.lowercased()
        if text.contains("daemon running") || text.contains("daemon is running") || text.contains("cannot connect to the docker") || text.contains("docker api at") {
            return .notRunning
        }
        if text.contains("permission denied") { return .failed("Docker won't let you in: permission denied") }
        return .failed(out.err.split(whereSeparator: \.isNewline).last.map(String.init) ?? "Docker reported a problem")
    }

    static func parse(_ text: String) -> [Container] {
        text.split(separator: "\n").compactMap { line in
            guard let o = (try? JSONSerialization.jsonObject(with: Data(line.utf8))) as? [String: Any],
                  let id = o["ID"] as? String, let names = o["Names"] as? String else { return nil }
            let status = o["Status"] as? String ?? ""
            let labels = (o["Labels"] as? String ?? "").split(separator: ",")
            let project = labels.first { $0.hasPrefix("com.docker.compose.project=") }.map { String($0.dropFirst(27)) }
            return Container(id: id, name: names.split(separator: ",").first.map(String.init) ?? names, image: o["Image"] as? String ?? "",
                             state: (o["State"] as? String ?? (status.hasPrefix("Up") ? "running" : "exited")).lowercased(),
                             health: health(o["HealthStatus"] as? String, status), status: status,
                             ports: ports(o["Ports"] as? String ?? ""), project: project.flatMap { $0.isEmpty ? nil : $0 })
        }
    }

    /// Older versions only say it inside Status: "Up 2 hours (unhealthy)", "Up 3 seconds (health: starting)".
    private static func health(_ field: String?, _ status: String) -> String {
        if let field, ["healthy", "unhealthy", "starting"].contains(field) { return field }
        if status.contains("(unhealthy)") { return "unhealthy" }
        if status.contains("(healthy)") { return "healthy" }
        return status.contains("(health: starting)") ? "starting" : ""
    }

    /// Published TCP ports from "0.0.0.0:8080->80/tcp, [::]:8080->80/tcp, 0.0.0.0:9000-9001->9000-9001/tcp, 443/tcp".
    static func ports(_ text: String) -> [Port] {
        var found: [Port] = []
        for part in text.components(separatedBy: ", ") where part.hasSuffix("/tcp") {
            guard let arrow = part.range(of: "->"), let colon = part[..<arrow.lowerBound].lastIndex(of: ":") else { continue }
            let outside = part[part.index(after: colon)..<arrow.lowerBound].split(separator: "-").compactMap { Int($0) }
            let inside = part[arrow.upperBound...].dropLast(4).split(separator: "-").compactMap { Int($0) }
            guard let first = outside.first, let into = inside.first else { continue }
            for i in 0...max(0, min((outside.last ?? first) - first, 15)) where !found.contains(where: { $0.host == first + i }) {
                found.append(Port(host: first + i, inside: into + i))
            }
        }
        // Pages first, so the button opens something.
        return found.sorted { ($0.isWeb ? 0 : 1, $0.host) < ($1.isWeb ? 0 : 1, $1.host) }
    }

    static func add(stats: String, to list: inout [Container]) {
        for line in stats.split(separator: "\n") {
            guard let o = (try? JSONSerialization.jsonObject(with: Data(line.utf8))) as? [String: Any], let id = o["ID"] as? String, !id.isEmpty,
                  let i = list.firstIndex(where: { $0.id.hasPrefix(id) }) else { continue }
            list[i].cpu = o["CPUPerc"] as? String
            list[i].memory = (o["MemUsage"] as? String)?.components(separatedBy: " / ").first
        }
    }

    /// The context's name, and its host when that's another computer.
    static func parseContext(_ text: String) -> (name: String, host: String?)? {
        guard let list = (try? JSONSerialization.jsonObject(with: Data(text.utf8))) as? [[String: Any]], let c = list.first,
              let name = c["Name"] as? String else { return nil }
        let endpoint = ((c["Endpoints"] as? [String: Any])?["docker"] as? [String: Any])?["Host"] as? String ?? ""
        guard let url = URL(string: endpoint), let scheme = url.scheme, ["tcp", "ssh", "http", "https"].contains(scheme),
              let host = url.host, !["localhost", "127.0.0.1", "::1"].contains(host) else { return (name, nil) }
        return (name, host)
    }

    static func sorted(_ list: [Container]) -> [Container] {
        func rank(_ c: Container) -> Int { c.troubled ? 0 : c.running ? 1 : 2 }
        // Docker lists the newest first; keep that within each group.
        return list.enumerated().sorted { (rank($0.element), $0.offset) < (rank($1.element), $1.offset) }.map(\.element)
    }

    // MARK: Doing

    enum Action: String { case start, stop, restart
        var doing: String { switch self { case .start: return "Starting"; case .stop: return "Stopping"; case .restart: return "Restarting" } }
    }

    func perform(_ action: Action, _ c: Container) {
        guard !isSample, busy[c.id] == nil else { return }
        busy[c.id] = action.doing
        let on = Self.on(contextName)
        Task.detached(priority: .userInitiated) {
            let problem = await Self.run(action, id: c.id, name: c.name, docker: await Self.docker(), on: on, mayDelete: c.deletesItself == true)
            self.publish {
                self.busy[c.id] = nil
                self.say(problem)
                self.refreshNow()
            }
        }
    }

    /// Makes sure the id still belongs to the container that was clicked, then asks Docker. Returns what went wrong.
    /// `mayDelete` is whether the button said that stopping deletes it.
    static func run(_ action: Action, id: String, name: String, docker: String?, on: [String], mayDelete: Bool) async -> String? {
        guard let docker, let now = await Shell.run(docker, on + ["ps", "-a", "--no-trunc", "--filter", "id=\(id)", "--format", "{{json .}}"], timeout: 15) else {
            return "Docker isn't there any more"
        }
        guard now.ok else { return problem(now) == .notRunning ? "Docker isn't running" : "Docker couldn't answer" }
        guard let current = parse(now.out).first(where: { $0.id == id }) else { return "\(name) is gone" }
        guard current.name == name else { return "\(name) has changed since" }
        if action == .stop {
            if !current.running { return nil }
            if !mayDelete {
                guard let deletes = await deletesItself(id, docker: docker, on: on) else { return "Docker couldn't answer" }
                if deletes { return "Stopping \(name) would delete it" }
            }
        }
        // Docker asks the container to quit and waits ten seconds (or what the container set) before forcing it.
        guard let out = await Shell.run(docker, on + [action.rawValue, id], timeout: 90) else { return "Docker isn't there any more" }
        if out.timedOut { return "\(name) is taking long to \(action.rawValue)" }
        return out.ok ? nil : (out.err.split(whereSeparator: \.isNewline).last.map(String.init) ?? "Docker couldn't \(action.rawValue) \(name)")
    }

    func address(_ port: Port) -> String { "\(remoteHost ?? "localhost"):\(port.host)" }

    func open(_ port: Port) {
        guard !isSample else { return }
        OpenIn.url(URL(string: "http://\(address(port))"))
    }

    /// Copies the last 200 lines a container printed.
    func copyLogs(_ c: Container) {
        guard !isSample, busy[c.id] == nil else { return }
        busy[c.id] = "Reading logs"
        let on = Self.on(contextName)
        Task.detached(priority: .userInitiated) {
            let docker = await Self.docker()
            var out: Shell.Output?
            // The newest lines matter most, so those are kept when it's a lot.
            if let docker { out = await Shell.run(docker, on + ["logs", "--tail", "200", c.id], timeout: 20, limit: 1 << 20, keepEnd: true) }
            self.publish {
                self.busy[c.id] = nil
                guard let out, out.ok else { self.say("Couldn't read the logs of \(c.name)"); return }
                // Programs print to both; most servers use the second for everything.
                let text = [out.out, out.err].filter { !$0.isEmpty }.joined(separator: "\n")
                if text.isEmpty { self.say("\(c.name) hasn't printed anything"); return }
                Clip.copy(text)
                self.say("Copied the last lines of \(c.name)")
            }
        }
    }

    private static let apps = ["dev.kdrag0n.MacVirt", "com.docker.docker", "io.rancherdesktop.app", "io.podmandesktop.PodmanDesktop"]
    /// OrbStack, Docker Desktop or another app that runs Docker here.
    static var dockerApp: URL? { apps.lazy.compactMap { NSWorkspace.shared.urlForApplication(withBundleIdentifier: $0) }.first }

    func openDocker() {
        guard !isSample, let app = Self.dockerApp else { return }
        let how = NSWorkspace.OpenConfiguration()
        how.activates = false
        NSWorkspace.shared.openApplication(at: app, configuration: how)
        for wait in [5.0, 15.0] { DispatchQueue.main.asyncAfter(deadline: .now() + wait) { self.refreshNow() } }
    }

    private var noteTurn = 0
    private func say(_ text: String?) {
        note = text
        noteTurn += 1
        let turn = noteTurn
        guard text != nil else { return }
        DispatchQueue.main.asyncAfter(deadline: .now() + 8) { if self.noteTurn == turn { self.note = nil } }
    }

    // MARK: Looks

    override func loadSample() {
        containers = [
            Container(id: "a", name: "orders-worker-1", image: "orders-worker", state: "running", health: "unhealthy", status: "Up 12 minutes (unhealthy)",
                      ports: [], project: "orders", cpu: "41.20%", memory: "312MiB"),
            Container(id: "b", name: "orders-api-1", image: "orders-api", state: "running", health: "healthy", status: "Up 3 hours (healthy)",
                      ports: [Port(host: 8080, inside: 8080)], project: "orders", cpu: "2.31%", memory: "148MiB"),
            Container(id: "c", name: "orders-db-1", image: "postgres:17", state: "running", health: "", status: "Up 3 hours", ports: [Port(host: 5432, inside: 5432)],
                      project: "orders", cpu: "0.42%", memory: "61MiB"),
            Container(id: "d", name: "mailpit", image: "axllent/mailpit", state: "exited", health: "", status: "Exited (0) 2 days ago", ports: []),
            Container(id: "e", name: "old-import", image: "python:3.14", state: "exited", health: "", status: "Exited (1) 3 weeks ago", ports: []),
        ]
        state = .ready
        updated = Date()
    }

    override func glance(at now: Date) -> Glance {
        switch state {
        case .loading: return Glance(value: "", caption: "Looking…", art: .symbol("cube.box"))
        case .missing: return Glance(value: "", caption: "Docker isn't installed", art: .symbol("cube.box"))
        case .notRunning: return Glance(value: "", caption: "Docker isn't running", art: .symbol("moon.zzz"))
        case .failed: return Glance(value: "", caption: "Couldn't check Docker", art: .symbol("exclamationmark.triangle"))
        case .ready: break
        }
        let up = containers.filter { $0.state == "running" }.count
        if let bad = containers.first(where: \.troubled) {
            return Glance(value: "\(up)", caption: "\(bad.name) \(bad.health == "unhealthy" ? "is unhealthy" : bad.state)", art: .dots(on: up, of: containers.count), alert: true)
        }
        if containers.isEmpty { return Glance(value: "", caption: "No containers", art: .symbol("cube.box")) }
        if up == 0 { return Glance(value: "", caption: "All stopped", art: .symbol("moon.zzz")) }
        return Glance(value: "\(up)", caption: up == 1 ? "container running" : "containers running", art: .dots(on: up, of: containers.count))
    }
}

struct ContainersWidget: FeatureWidget {
    static let shared = ContainersStore.shared
    static let sample = ContainersStore.sample
    @ObservedObject var store: ContainersStore

    var body: some View {
        VStack(alignment: .leading, spacing: 7) {
            if let c = store.containers.first(where: { $0.id == store.open }), hasList {
                detail(c)
            } else {
                WidgetHeader("Containers", "cube.box") {
                    if hasList, !store.containers.isEmpty {
                        Text(headline).font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
                    }
                }
                content
            }
        }
    }

    /// Docker answered, or stopped answering a while after it did.
    private var hasList: Bool {
        if case .failed = store.state { return !store.containers.isEmpty }
        return store.state == .ready
    }

    private var headline: String {
        let up = store.containers.filter { $0.state == "running" }.count
        return "\(up) of \(store.containers.count) running\(place.map { " \($0)" } ?? "")"
    }

    /// "on prod" when Docker runs on another computer.
    private var place: String? { store.remoteHost != nil ? store.contextName.map { "on \($0)" } : nil }

    @ViewBuilder private var content: some View {
        switch store.state {
        case .loading:
            LocalCodeCalm(text: "Asking Docker…")
        case .missing:
            SetupHint("Docker isn't installed. OrbStack and Docker Desktop both work with this widget.", button: "Get OrbStack") {
                OpenIn.url(CommandTool.docker.website)
            }
        case .notRunning:
            SetupHint("Docker isn't running. Your containers show up here once it is.", button: ContainersStore.dockerApp == nil ? nil : "Start Docker") { store.openDocker() }
        case .failed(let why) where store.containers.isEmpty:
            SetupHint(why, button: "Try again") { store.refreshNow() }
        default:
            if store.containers.isEmpty {
                LocalCodeCalm(symbol: "cube.box", text: "No containers", detail: "They show up here when you run one.")
            } else {
                LocalCodeRows(items: store.containers, note: footer, noteAlert: store.state != .ready) { row($0) }
            }
        }
    }

    private var footer: String? {
        if let note = store.note { return note }
        if case .failed(let why) = store.state { let age = store.updated.map { DateText.short($0) } ?? "now"
            return age == "now" ? why : "\(why). This is from \(age) ago" }
        return nil
    }

    private func row(_ c: ContainersStore.Container) -> some View {
        WidgetRow(c.name, detail: store.busy[c.id] ?? c.summary, mark: .dot(dot(c)), strong: c.running, action: { store.open = c.id }) {
            if store.busy[c.id] == nil {
                if let port = c.ports.first, c.running {
                    if port.isWeb {
                        ActionChip(":\(String(port.host))") { store.open(port) }.help("Open http://\(store.address(port))")
                    } else {
                        CopyChip(":\(String(port.host))", text: store.address(port)).help("Copy \(store.address(port))")
                    }
                } else if !c.running {
                    ActionChip("Start") { store.perform(.start, c) }
                }
            }
            Image(systemName: "chevron.right").font(.system(size: 8, weight: .bold)).foregroundStyle(G.tertiary)
        }
        .help("\(c.name)\n\(c.image)\n\(c.status)")
    }

    private func dot(_ c: ContainersStore.Container) -> Color {
        c.troubled ? G.alert : c.state == "running" ? .white : G.tertiary
    }

    private func detail(_ c: ContainersStore.Container) -> some View {
        VStack(alignment: .leading, spacing: 7) {
            HStack(spacing: 4) {
                Button { store.open = nil } label: {
                    WidgetLabel("Containers", "chevron.left").contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                Spacer(minLength: 0)
                if let text = store.busy[c.id] ?? place { Text(text).font(G.caption).foregroundStyle(G.secondary).lineLimit(1) }
            }
            .frame(height: 16)
            HStack(spacing: 7) {
                Circle().fill(dot(c)).frame(width: 6, height: 6)
                Text(c.name).font(.system(size: 14, weight: .semibold)).lineLimit(1).truncationMode(.middle)
            }
            Text(facts(c)).font(G.caption).foregroundStyle(G.secondary).lineLimit(1).truncationMode(.middle)
            Spacer(minLength: 0)
            HStack(spacing: 6) {
                if let port = c.ports.first, c.running {
                    if port.isWeb {
                        ActionChip("Open :\(String(port.host))", prominent: true) { store.open(port) }
                    } else {
                        CopyChip("Copy \(store.address(port))", text: store.address(port))
                    }
                }
                if c.running {
                    ConfirmChip("Restart") { store.perform(.restart, c) }
                    if c.deletesItself == true {
                        ConfirmChip("Stop and delete", confirm: "Delete it?") { store.perform(.stop, c) }
                            .help("Started with --rm, so Docker deletes it and its data when it stops")
                    } else {
                        ConfirmChip("Stop") { store.perform(.stop, c) }
                    }
                } else {
                    ActionChip("Start", prominent: true) { store.perform(.start, c) }
                }
            }
            HStack(spacing: 6) {
                ActionChip("Copy logs") { store.copyLogs(c) }.help("Copies the last 200 lines")
                CopyChip("Copy logs command", text: (["docker"] + (place == nil ? [] : ContainersStore.on(store.contextName)) + ["logs", "-f", "--tail", "200", c.name]).map(Shell.quote).joined(separator: " "))
                if let note = store.note { Text(note).font(G.caption).foregroundStyle(G.secondary).lineLimit(1) }
            }
        }
    }

    private func facts(_ c: ContainersStore.Container) -> String {
        var parts = [c.summary]
        if c.state == "running", let cpu = c.cpu { parts.append("\(cpu) cpu") }
        if c.state == "running", let memory = c.memory { parts.append(memory) }
        parts.append(c.image)
        return parts.joined(separator: " · ")
    }
}
