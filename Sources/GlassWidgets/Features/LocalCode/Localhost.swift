import SwiftUI

final class LocalhostStore: FeatureStore {
    static let shared = LocalhostStore(.localhost)
    static let sample = LocalhostStore(.localhost, sample: true)

    struct Server: Identifiable, Equatable {
        var pid: Int32
        var start: UInt64
        var port: Int
        var address: String?
        var folder: String
        /// "Vite", "Django", "Postgres"…
        var what: String
        /// A database or similar: nothing to look at in a browser.
        var isService: Bool
        /// Quitting it would end more than this row says, so there's no Stop.
        var shared = false
        /// The command that stops it for good, when macOS runs it and may start it again by itself.
        var stopCommand: String?

        var id: String { "\(process)-\(port)" }
        var process: String { "\(pid)-\(start)" }
        var project: String? { LocalCodePath.project(folder) }
        var title: String { isService ? what : project ?? what }
        var started: Date { Date(timeIntervalSince1970: Double(start) / 1e6) }
        var url: String { "\(isService ? "" : "http://")\(address ?? "localhost"):\(port)" }
        /// What "hide" remembers: survives a restart of the server.
        var hideKey: String { "\(what) \(folder):\(port)" }
    }

    struct Prefs: Codable, Equatable {
        var hidden: [String] = []
        var services = true
        var temporary = false
    }

    @Published private(set) var servers: [Server] = []
    @Published private(set) var loaded = false
    /// Processes that were asked to quit and haven't yet.
    @Published private(set) var stopping: Set<String> = []
    @Published private(set) var note: String?
    @Published var prefs = Prefs() { didSet { if prefs != oldValue { save(prefs, "prefs") } } }

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        if !sample { prefs = load("prefs") ?? Prefs() }
    }

    override var interval: TimeInterval { 10 }

    var visible: [Server] {
        servers.filter { s in
            !prefs.hidden.contains(s.hideKey) && (prefs.services || !s.isService) && (prefs.temporary || s.port < 49_152)
        }
    }

    // MARK: Reading

    override func refresh() async {
        let me = getpid()
        var found: [Candidate] = []
        for pid in LocalCodeProcs.pids() where pid != me {
            let path = LocalCodeProcs.path(pid)
            if Self.isHelper(path: path) { continue }
            let sockets = LocalCodeProcs.listening(pid)
            guard !sockets.isEmpty, let id = LocalCodeProcs.identity(pid) else { continue }
            found.append(Candidate(pid: pid, ppid: id.ppid, start: id.start, path: path, args: LocalCodeProcs.arguments(pid),
                                   cwd: LocalCodeProcs.cwd(pid), sockets: sockets, sharesConnection: path.hasSuffix("/ssh") && LocalCodeProcs.listensOnFile(pid)))
        }
        var next = Self.servers(from: found)
        await addStopCommands(to: &next)
        publish {
            if next != self.servers { self.servers = next }
            let left = self.stopping.intersection(next.map(\.process))
            if left != self.stopping { self.stopping = left }
            if !self.loaded { self.loaded = true }
        }
    }

    struct Candidate {
        var pid: Int32
        var ppid: Int32
        var start: UInt64
        var path: String
        var args: [String]
        var cwd: String
        var sockets: [LocalCodeProcs.Socket]
        /// An SSH connection that other sessions may be using too.
        var sharesConnection = false
    }

    /// By process, so launchd is only asked about new ones.
    private var stopCommands: [String: String?] = [:]

    private func addStopCommands(to servers: inout [Server]) async {
        stopCommands = stopCommands.filter { key, _ in servers.contains { $0.process == key } }
        if servers.contains(where: { stopCommands[$0.process] == nil }), let out = await Shell.run("/bin/launchctl", ["list"], timeout: 10), out.ok {
            let labels = Self.labels(out.out)
            for s in servers where stopCommands[s.process] == nil {
                // Some run under a small script that launchd started.
                let label = labels[s.pid] ?? LocalCodeProcs.identity(s.pid).flatMap {
                    ["sh", "bash", "zsh"].contains((LocalCodeProcs.path($0.ppid) as NSString).lastPathComponent) ? labels[$0.ppid] : nil
                }
                stopCommands[s.process] = .some(label.map(Self.stopCommand))
            }
        }
        for i in servers.indices { servers[i].stopCommand = stopCommands[servers[i].process] ?? nil }
    }

    /// "PID, status, label" lines. Apps opened by hand are listed too, but aren't started again.
    static func labels(_ text: String) -> [Int32: String] {
        var found: [Int32: String] = [:]
        for line in text.split(separator: "\n") {
            let f = line.split(separator: "\t")
            if f.count == 3, let pid = Int32(f[0]), !f[2].hasPrefix("application.") { found[pid] = String(f[2]) }
        }
        return found
    }

    static func stopCommand(_ label: String) -> String {
        let brew = "homebrew.mxcl."
        return label.hasPrefix(brew) ? "brew services stop \(Shell.quote(String(label.dropFirst(brew.count))))"
            : "launchctl bootout \(Shell.quote("gui/\(getuid())/\(label)"))"
    }

    /// Parts of macOS and of apps (AirPlay, Spotify, editors, Docker's own proxy) rather than servers someone started.
    static func isHelper(path: String) -> Bool {
        if path.contains("/Ruby.framework/") || path == "/usr/bin/ssh" { return false }
        // Python on a Mac is itself an app bundle, but one packed inside another app is that app's own.
        if let python = path.range(of: "/Python.app/") {
            let before = path[..<python.lowerBound]
            return before.contains(".app/") && !before.contains("/Contents/Developer/")
        }
        if path.contains(".app/") || path.contains(".xpc/") || path.contains(".appex/") { return true }
        // Claude Code and Codex listen on a port of their own.
        if path.contains("/claude/versions/") || path.contains("/.vscode-server/") { return true }
        let system = ["/System/", "/usr/libexec/", "/usr/sbin/", "/usr/bin/", "/bin/", "/sbin/", "/Library/Application Support/", "/Library/Apple/",
                      "/Library/PrivilegedHelperTools/", "/Library/Developer/CoreSimulator/"]
        if system.contains(where: path.hasPrefix) { return true }
        let tools: Set<String> = ["claude", "codex", "gemini", "copilot", "glasswidgets", "adb", "watchman", "gopls", "rust-analyzer",
                                  "sourcekit-lsp", "clangd", "syncthing", "tailscaled",
                                  // They carry the ports of every container, and may be the Linux machine itself.
                                  "limactl", "colima", "gvproxy", "vfkit", "krunkit"]
        return tools.contains((path as NSString).lastPathComponent.lowercased())
    }

    private static let services = ["postgres": "Postgres", "mysqld": "MySQL", "mariadbd": "MariaDB", "redis-server": "Redis",
                                   "valkey-server": "Valkey", "mongod": "MongoDB", "memcached": "Memcached", "clickhouse": "ClickHouse",
                                   "ollama": "Ollama", "etcd": "etcd", "nats-server": "NATS", "qdrant": "Qdrant"]

    /// Matched against the names of the scripts and modules in a process's arguments, in this order.
    private static let frameworks: [(String, String)] = [
        ("next", "Next.js"), ("next-server", "Next.js"), ("nuxt", "Nuxt"), ("nuxi", "Nuxt"), ("astro", "Astro"), ("storybook", "Storybook"),
        ("remix", "Remix"), ("remix-serve", "Remix"), ("react-router", "React Router"), ("react-router-serve", "React Router"),
        ("vitepress", "VitePress"), ("vite", "Vite"), ("webpack", "webpack"), ("webpack-dev-server", "webpack"), ("ng", "Angular"),
        ("gatsby", "Gatsby"), ("expo", "Expo"), ("metro", "Metro"), ("wrangler", "Wrangler"), ("parcel", "Parcel"), ("eleventy", "Eleventy"),
        ("docusaurus", "Docusaurus"), ("firebase", "Firebase"), ("http-server", "http-server"), ("json-server", "json-server"),
        ("serve", "serve"), ("runserver", "Django"), ("uvicorn", "Uvicorn"), ("gunicorn", "Gunicorn"), ("hypercorn", "Hypercorn"),
        ("fastapi", "FastAPI"), ("flask", "Flask"), ("streamlit", "Streamlit"), ("jupyter-lab", "Jupyter"), ("jupyter-notebook", "Jupyter"),
        ("jupyter", "Jupyter"), ("http.server", "Python"), ("mkdocs", "MkDocs"), ("tensorboard", "TensorBoard"), ("mlflow", "MLflow"),
        ("puma", "Puma"), ("rails", "Rails"), ("jekyll", "Jekyll"),
    ]

    private static let programs = ["node": "Node", "bun": "Bun", "deno": "Deno", "python": "Python", "ruby": "Ruby", "php": "PHP", "java": "Java",
                                   "dotnet": ".NET", "hugo": "Hugo", "caddy": "Caddy", "nginx": "nginx", "httpd": "Apache", "beam.smp": "Elixir",
                                   "workerd": "Wrangler", "go": "Go", "perl": "Perl"]

    /// nil for tools that only listen for themselves.
    static func describe(path: String, args: [String]) -> (what: String, service: Bool)? {
        let file = (path as NSString).lastPathComponent
        let name = file.lowercased()
        if name == "ssh" {
            // The connection Lima and Colima keep to their Linux machine.
            if args.contains(where: { word in ["/.lima/", "/.colima/", "/_lima/"].contains { word.contains($0) } }) { return nil }
            return (tunnel(args).host.map { "SSH to \($0)" } ?? "SSH", true)
        }
        if let service = services[name] { return (service, true) }
        let words = args.prefix(10).map { word -> String in
            // "next-server (v15.1.0)" and "puma 6.4 (tcp://…) [shop]" are titles the server gave itself.
            let first = word.split(separator: " ").first.map(String.init) ?? word
            var base = (first as NSString).lastPathComponent.lowercased()
            for ending in [".js", ".mjs", ".cjs", ".ts", ".py"] where base.hasSuffix(ending) { base = String(base.dropLast(ending.count)) }
            return base
        }
        let whole = args.prefix(10).joined(separator: "\n")
        for tool in ["/claude-code/", "@openai/codex", "language-server", "/tsserver", "language_server"] where whole.contains(tool) { return nil }
        if whole.contains("/react-scripts/") { return ("React", false) }
        for (word, title) in frameworks where words.contains(word) { return (title, false) }
        let plain = name.hasPrefix("python") ? "python" : name.hasPrefix("ruby") ? "ruby" : name.hasPrefix("php") ? "php" : name
        if let program = programs[plain] { return (program, false) }
        if path.contains("/go-build") { return ("Go", false) }
        if path.contains("/target/debug/") || path.contains("/target/release/") { return ("Rust", false) }
        return (file.isEmpty ? "Server" : file, false)
    }

    /// The server an `ssh` command names, and whether it does nothing but pass ports on. Without a clear yes it may be someone's session.
    static func tunnel(_ args: [String]) -> (host: String?, only: Bool) {
        var host: String?, only = false, rest = args.dropFirst()
        while let word = rest.popFirst() {
            guard word.hasPrefix("-"), word.count > 1 else {
                if word.isEmpty { continue }
                if host != nil { return (host, false) }      // a command to run there
                host = word.split(separator: "@").last.map(String.init)
                continue
            }
            if word == "--" { continue }
            var letters = word.dropFirst()
            while let letter = letters.popFirst() {
                if letter == "N" { only = true }
                if "BbcDEeFIiJLlmOoPpQRSWw".contains(letter) {
                    let value = letters.isEmpty ? rest.popFirst() ?? "" : String(letters)
                    if letter == "o", value.lowercased().replacingOccurrences(of: " ", with: "=") == "sessiontype=none" { only = true }
                    break
                }
            }
        }
        return (host, only && host != nil)
    }

    static func servers(from candidates: [Candidate]) -> [Server] {
        var byPort: [Int: [(Candidate, LocalCodeProcs.Socket)]] = [:]
        for c in candidates {
            let ports = Set(c.sockets.map(\.port))
            for s in c.sockets {
                // Node's debugger sits next to the real port.
                if (9229...9240).contains(s.port), ports.count > 1 { continue }
                byPort[s.port, default: []].append((c, s))
            }
        }
        var result: [Server] = []
        for (port, group) in byPort {
            // Workers share their parent's socket: show the parent, since stopping it stops them all.
            let pids = Set(group.map(\.0.pid))
            let top = group.filter { !pids.contains($0.0.ppid) }
            // Two servers can have the same port on different addresses, such as 127.0.0.1 and ::1.
            var owners: [(c: Candidate, sockets: [LocalCodeProcs.Socket])] = []
            for (c, _) in (top.isEmpty ? group : top).sorted(by: { ($0.0.start, $0.0.pid) < ($1.0.start, $1.0.pid) }) {
                let mine = group.filter { $0.0.pid == c.pid }.map(\.1)
                if owners.contains(where: { o in o.c.pid == c.pid || o.sockets.contains { a in mine.contains { $0.bound == a.bound } } }) { continue }
                owners.append((c, mine))
            }
            for (i, (c, mine)) in owners.enumerated() {
                guard let (what, service) = describe(path: c.path, args: c.args) else { continue }
                var address = mine.contains { $0.address == nil } ? nil : mine.first?.address
                if address == nil, owners.count > 1 {
                    let others = owners.enumerated().filter { $0.offset != i }.flatMap(\.element.sockets).map(\.bound)
                    address = loopback(mine.map(\.bound), besides: others)
                }
                let ssh = (c.path as NSString).lastPathComponent == "ssh"
                result.append(Server(pid: c.pid, start: c.start, port: port, address: address, folder: c.cwd, what: what, isService: service,
                                     shared: ssh && (c.sharesConnection || !tunnel(c.args).only || Set(c.sockets.map(\.port)).count > 1)))
            }
        }
        return result.sorted { a, b in
            if a.isService != b.isService { return !a.isService }
            if (a.project == nil) != (b.project == nil) { return a.project != nil }
            return a.start != b.start ? a.start > b.start : a.port < b.port
        }
    }

    /// The address on this Mac that leads to one of several servers with the same port. nil when only "localhost" is left.
    private static func loopback(_ bound: [String], besides others: [String]) -> String? {
        if bound.contains("127.0.0.1") { return "127.0.0.1" }
        if bound.contains("::1") { return "[::1]" }
        if bound.contains("::"), !others.contains("::1") { return "[::1]" }
        return (bound.contains("0.0.0.0") || bound.contains("::")) && !others.contains("127.0.0.1") ? "127.0.0.1" : nil
    }

    // MARK: Doing

    func open(_ s: Server) {
        guard !isSample, !s.isService else { return }
        OpenIn.url(URL(string: s.url))
    }

    func stop(_ s: Server) {
        guard !isSample, !s.shared, s.stopCommand == nil, !stopping.contains(s.process) else { return }
        stopping.insert(s.process)
        Task.detached(priority: .userInitiated) {
            let result = await Self.stop(pid: s.pid, start: s.start, port: s.port, signal: s.what == "Postgres" ? SIGINT : SIGTERM)
            self.publish {
                // One that takes its time keeps saying so until it's gone; `refresh` lets go of it then.
                if result != .stillRunning { self.stopping.remove(s.process) }
                self.say(result == .stopped ? nil : "\(s.title) \(result.words)")
                self.refreshNow()
            }
        }
    }

    enum StopResult { case stopped, changed, refused, stillRunning
        var words: String {
            switch self {
            case .stopped: return ""
            case .changed: return "had already stopped"
            case .refused: return "couldn't be stopped"
            case .stillRunning: return "is still shutting down"
            }
        }
    }

    /// Asks the process to quit, once it's certain the pid still means the same server. Postgres gets SIGINT, its clean
    /// "fast shutdown": after SIGTERM it refuses new connections but waits, maybe forever, for every program using it.
    static func stop(pid: Int32, start: UInt64, port: Int, signal: Int32) async -> StopResult {
        guard pid > 1, pid != getpid(), LocalCodeProcs.identity(pid)?.start == start,
              LocalCodeProcs.listening(pid).contains(where: { $0.port == port }) else { return .changed }
        guard kill(pid, signal) == 0 else { return .refused }
        for _ in 0..<20 {
            try? await Task.sleep(nanoseconds: 250_000_000)
            guard LocalCodeProcs.identity(pid)?.start == start else { return .stopped }
        }
        return .stillRunning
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
        func ago(_ minutes: Double) -> UInt64 { UInt64((Date().timeIntervalSince1970 - minutes * 60) * 1e6) }
        servers = [
            Server(pid: 1, start: ago(22), port: 3000, folder: "/Users/me/code/storefront", what: "Next.js", isService: false),
            Server(pid: 2, start: ago(131), port: 5173, folder: "/Users/me/code/dashboard", what: "Vite", isService: false),
            Server(pid: 3, start: ago(1500), port: 8000, folder: "/Users/me/code/orders/api", what: "Uvicorn", isService: false),
            Server(pid: 4, start: ago(9000), port: 5432, folder: "/opt/homebrew/var/postgres", what: "Postgres", isService: true),
        ]
        loaded = true
    }

    override func glance(at now: Date) -> Glance {
        guard loaded else { return Glance(value: "", caption: "Looking…", art: .symbol("server.rack")) }
        let web = visible.filter { !$0.isService }
        if web.count == 1 { return Glance(value: ":\(web[0].port)", caption: web[0].title) }
        if web.isEmpty { return Glance(value: "", caption: "No dev servers", art: .symbol("moon.zzz")) }
        return Glance(value: "\(web.count)", caption: "servers running", art: .dots(on: web.count, of: web.count))
    }
}

struct LocalhostWidget: FeatureWidget {
    static let shared = LocalhostStore.shared
    static let sample = LocalhostStore.sample
    static var options: AnyView? { AnyView(LocalhostOptions(store: .shared)) }
    @ObservedObject var store: LocalhostStore

    var body: some View {
        let servers = store.visible
        VStack(alignment: .leading, spacing: 7) {
            WidgetHeader("Localhost", "server.rack") {
                if store.loaded, !servers.isEmpty {
                    Text("\(servers.count) running").font(G.caption).foregroundStyle(G.secondary)
                }
            }
            if !store.loaded {
                LocalCodeCalm(text: "Looking for servers…")
            } else if servers.isEmpty {
                LocalCodeCalm(symbol: "moon.zzz", text: "No servers running",
                              detail: store.note ?? "Start one and it shows up here within ten seconds.")
            } else {
                LocalCodeRows(items: servers, note: store.note, noteAlert: true) { row($0) }
            }
        }
    }

    private func row(_ s: LocalhostStore.Server) -> some View {
        HStack(spacing: 8) {
            Button { store.open(s) } label: {
                HStack(spacing: 8) {
                    Text(":\(String(s.port))").font(G.number(12)).frame(width: 46, alignment: .leading)
                        .foregroundStyle(s.isService ? G.secondary : G.primary)
                    Text(s.title).font(G.bodyStrong).lineLimit(1).truncationMode(.middle).layoutPriority(1)
                    TimelineView(.periodic(from: .now, by: 60)) { context in
                        Text(detail(s, context.date)).font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
                    }
                    Spacer(minLength: 0)
                }
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .help(s.isService ? "\(s.what) on port \(s.port)\(s.shared ? ". Other things may use this connection, so it can't be stopped here" : "")" : "Open \(s.url)")
            LocalCodeCopyIcon("Copy \(s.url)", text: s.url)
            if store.stopping.contains(s.process) {
                Text("Stopping").font(G.caption).foregroundStyle(G.secondary)
            } else if let command = s.stopCommand {
                CopyChip("Copy stop", text: command).help("macOS runs this in the background and may start it again. Run \u{201C}\(command)\u{201D} in Terminal to stop it for good.")
            } else if !s.shared {
                ConfirmChip("Stop") { store.stop(s) }
            }
        }
        .frame(height: 20)
    }

    private func detail(_ s: LocalhostStore.Server, _ now: Date) -> String {
        let age = DateText.short(s.started, from: now)
        return s.title == s.what ? age : "\(s.what) · \(age)"
    }
}

private struct LocalhostOptions: View {
    @ObservedObject var store: LocalhostStore

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Toggle("Show databases and other services", isOn: $store.prefs.services)
            Toggle("Show temporary ports (49152 and up)", isOn: $store.prefs.temporary)
            Text("Apps and parts of macOS that listen on a port, such as AirPlay, are always left out.")
                .font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            let rows = store.servers.prefix(10)
            if !rows.isEmpty {
                Divider()
                Text("Running now").font(.caption).foregroundStyle(.secondary)
                ForEach(rows) { s in
                    Toggle(":\(String(s.port))  \(s.title)", isOn: Binding(
                        get: { !store.prefs.hidden.contains(s.hideKey) },
                        set: { on in
                            store.prefs.hidden.removeAll { $0 == s.hideKey }
                            if !on { store.prefs.hidden.append(s.hideKey) }
                        }))
                        .lineLimit(1)
                }
            }
            if !store.prefs.hidden.isEmpty { Button("Show everything again") { store.prefs.hidden = [] } }
        }
        .toggleStyle(.checkbox)
        .font(.system(size: 12.5))
    }
}
