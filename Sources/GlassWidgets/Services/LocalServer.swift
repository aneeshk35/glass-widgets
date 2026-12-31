import AppKit
import Network
import Security

/// Tiny HTTP server on 127.0.0.1 only. The browser extension and the terminal hook report to it.
///
/// It takes the first free port in `AppEnv.localAPIPorts`, so two people logged in to one Mac can
/// both run the app, and writes the port, its process id and a fresh random token to `api.json`
/// (readable by this user only). The zsh hook only posts while that process is alive, so a file
/// left behind by a crash never sends commands to whatever listens on that port later. Every
/// request must carry one of:
/// - `x-glass-token: <token>`, from local tools that can read that file (the zsh hook). Only these
///   requests are `trusted`, and only they can report terminal commands.
/// - `x-glass-widgets: 1`, from the browser extension, which can't read files. Web pages can't
///   send a custom header to localhost without a CORS preflight, which this server refuses.
/// The Host header must name this server too: a page that rebinds its own domain to 127.0.0.1
/// is same-origin and skips the preflight, but its requests still carry its own host name.
/// Requests that come from a web page origin (http, https, file, null) are refused outright.
final class LocalServer {
    struct Request {
        var method: String
        var path: String
        var headers: [String: String]
        var body: Data
        /// Carried this launch's token, so it came from a process running as this user.
        var trusted = false
        var json: [String: Any]? { try? JSONSerialization.jsonObject(with: body) as? [String: Any] }
    }

    struct Response {
        var status: Int
        var body: [String: Any]
        static func ok(_ body: [String: Any] = ["ok": true]) -> Response { Response(status: 200, body: body) }
        static let forbidden = Response(status: 403, body: ["error": "forbidden"])
        static let notFound = Response(status: 404, body: ["error": "not found"])
        static let badRequest = Response(status: 400, body: ["error": "bad request"])
    }

    /// Called on the main thread.
    var handler: ((Request) -> Response)?
    /// Called on the main thread before `handler`, for requests a person answers. Return true to take
    /// one, then call `reply` once, whenever the answer comes. `gone` runs if the caller gave up first.
    /// Only ever called for trusted requests.
    var slowHandler: ((Request, _ reply: @escaping (Response) -> Void, _ gone: @escaping (@escaping () -> Void) -> Void) -> Bool)?

    /// Where the port and token are published for local tools.
    static let infoFile = AppEnv.supportDirectory.appendingPathComponent("api.json")

    private let queue = DispatchQueue(label: "local-server")
    private let token = LocalServer.randomToken()
    // Everything below is only touched on `queue`.
    private var listener: NWListener?
    private var port: UInt16?
    private var allowedHosts: Set<String> = []
    private var openConnections = 0
    /// Connections waiting for a person, which the request timeout leaves alone.
    private var waiting: Set<ObjectIdentifier> = []
    private var goneHandlers: [ObjectIdentifier: () -> Void] = [:]
    /// Bumped by every start and stop, so a retry scheduled before a stop does nothing.
    private var generation = 0
    private var observingQuit = false

    private static let maxRequest = 64 * 1024
    private static let maxConnections = 32
    /// A client that hasn't sent a whole request by then is dropped, so idle sockets can't pile up.
    private static let requestTimeout: TimeInterval = 5

    func start() {
        // Removing the file on quit lets the zsh hook skip all work while the app isn't running. After
        // a crash or force quit the hook sees the process is gone, and the next launch removes the file.
        if !observingQuit {
            observingQuit = true
            NotificationCenter.default.addObserver(forName: NSApplication.willTerminateNotification, object: nil, queue: nil) { [weak self] _ in
                self?.removeInfoFile()
            }
        }
        queue.async {
            self.generation += 1
            self.listen(at: 0, generation: self.generation)
        }
    }

    /// Stops listening and removes `api.json`, so the terminal hook goes quiet. `start` again later.
    func stop() {
        queue.async {
            self.generation += 1
            self.listener?.cancel()
            self.listener = nil
            self.port = nil
            self.allowedHosts = []
            self.removeInfoFile()
        }
    }

    // MARK: Listening

    private func listen(at index: Int, generation: Int) {
        guard generation == self.generation else { return }
        let ports = AppEnv.localAPIPorts
        guard index < ports.count else {
            NSLog("GlassWidgets: local server found no free port in \(ports.first ?? 0)…\(ports.last ?? 0), trying again soon")
            queue.asyncAfter(deadline: .now() + 30) { self.listen(at: 0, generation: generation) }
            return
        }
        let candidate = ports[index]
        let params = NWParameters.tcp
        // Lets a relaunch reuse a port whose old connections are still closing. It doesn't let
        // two live listeners share a port (checked), so a second copy moves on to the next one.
        params.allowLocalEndpointReuse = true
        params.requiredLocalEndpoint = .hostPort(host: "127.0.0.1", port: NWEndpoint.Port(rawValue: candidate)!)
        guard let listener = try? NWListener(using: params) else {
            listen(at: index + 1, generation: generation)
            return
        }
        listener.newConnectionHandler = { [weak self] conn in self?.accept(conn) }
        listener.stateUpdateHandler = { [weak self, weak listener] state in
            guard let self, let listener, listener === self.listener else { return }
            switch state {
            case .ready:
                self.didBind(candidate)
            case .failed(let error):
                listener.cancel()
                self.listener = nil
                if self.port == nil {
                    self.listen(at: index + 1, generation: generation)
                } else {
                    NSLog("GlassWidgets: local server stopped: \(error)")
                    self.port = nil
                    self.queue.asyncAfter(deadline: .now() + 2) { self.listen(at: 0, generation: generation) }
                }
            default:
                break
            }
        }
        self.listener = listener
        listener.start(queue: queue)
    }

    private func didBind(_ port: UInt16) {
        self.port = port
        allowedHosts = ["127.0.0.1:\(port)", "localhost:\(port)"]
        if port != AppEnv.localAPIPorts.first {
            NSLog("GlassWidgets: port \(AppEnv.localAPIPorts.first ?? 0) is taken, local server is on \(port)")
        }
        writeInfoFile(port: port)
    }

    /// `{"port":47811,"pid":123,"token":"…"}` with no spaces, which the zsh hook parses without a JSON tool.
    /// Written to a 0600 temp file and renamed into place, so readers never see half a file and
    /// nobody else can read the token even for a moment.
    private func writeInfoFile(port: UInt16) {
        let data = Data("{\"port\":\(port),\"pid\":\(getpid()),\"token\":\"\(token)\"}\n".utf8)
        let target = Self.infoFile
        let temp = target.deletingLastPathComponent().appendingPathComponent(".api.json.\(getpid()).tmp")
        unlink(temp.path)
        let fd = open(temp.path, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW, 0o600)
        guard fd >= 0 else {
            NSLog("GlassWidgets: couldn't write api.json (\(errno))")
            return
        }
        let written = data.withUnsafeBytes { write(fd, $0.baseAddress, $0.count) }
        fchmod(fd, 0o600)
        close(fd)
        guard written == data.count, rename(temp.path, target.path) == 0 else {
            unlink(temp.path)
            NSLog("GlassWidgets: couldn't write api.json")
            return
        }
    }

    /// Removes an `api.json` whose app is no longer running (it crashed or was force quit), so it
    /// doesn't linger when this launch never starts the server. Call once at launch.
    static func removeStaleInfoFile() {
        guard let text = try? String(contentsOf: infoFile, encoding: .utf8) else { return }
        let pid = text.range(of: #""pid":(\d+)"#, options: .regularExpression)
            .flatMap { Int32(text[$0].dropFirst(6)) }
        // A file from before the pid was written, or whose process is gone.
        if pid.map({ kill($0, 0) != 0 && errno == ESRCH }) ?? true { unlink(infoFile.path) }
    }

    /// Only if it's still ours: another copy of the app may have replaced it since.
    private func removeInfoFile() {
        guard let text = try? String(contentsOf: Self.infoFile, encoding: .utf8), text.contains(token) else { return }
        unlink(Self.infoFile.path)
    }

    private static func randomToken() -> String {
        var bytes = [UInt8](repeating: 0, count: 32)
        if SecRandomCopyBytes(kSecRandomDefault, bytes.count, &bytes) != errSecSuccess {
            // Never expected. SystemRandomNumberGenerator is also a CSPRNG on macOS.
            var rng = SystemRandomNumberGenerator()
            for i in bytes.indices { bytes[i] = rng.next() }
        }
        return bytes.map { String(format: "%02x", $0) }.joined()
    }

    // MARK: Connections

    private func accept(_ conn: NWConnection) {
        guard openConnections < Self.maxConnections else {
            conn.cancel()
            return
        }
        openConnections += 1
        conn.stateUpdateHandler = { [weak self, weak conn] state in
            switch state {
            case .failed: conn?.cancel()
            case .cancelled:
                self?.openConnections -= 1
                if let self, let conn {
                    self.waiting.remove(ObjectIdentifier(conn))
                    if let gone = self.goneHandlers.removeValue(forKey: ObjectIdentifier(conn)) { DispatchQueue.main.async(execute: gone) }
                }
            default: break
            }
        }
        conn.start(queue: queue)
        queue.asyncAfter(deadline: .now() + Self.requestTimeout) { [weak self = self, weak conn] in
            guard let conn, conn.state != .cancelled, self?.waiting.contains(ObjectIdentifier(conn)) != true else { return }
            conn.cancel()
        }
        receive(conn, buffer: Data())
    }

    private func receive(_ conn: NWConnection, buffer: Data) {
        conn.receive(minimumIncompleteLength: 1, maximumLength: 16 * 1024) { [weak self] data, _, done, error in
            guard let self else { return }
            var buffer = buffer
            if let data { buffer.append(data) }
            if buffer.count > Self.maxRequest || error != nil {
                conn.cancel()
                return
            }
            switch Self.parse(buffer) {
            case .request(let request):
                self.respond(conn, to: request)
            case .invalid:
                self.send(conn, .badRequest)
            case .incomplete where done:
                conn.cancel()
            case .incomplete:
                self.receive(conn, buffer: buffer)
            }
        }
    }

    private enum Parsed { case incomplete, invalid, request(Request) }

    /// Returns a request once the headers and the full body have arrived.
    private static func parse(_ data: Data) -> Parsed {
        guard let headerEnd = data.range(of: Data("\r\n\r\n".utf8)) else { return .incomplete }
        guard let head = String(data: data[..<headerEnd.lowerBound], encoding: .utf8) else { return .invalid }
        var lines = head.components(separatedBy: "\r\n")
        let first = lines.removeFirst().split(separator: " ")
        guard first.count == 3, first[2].hasPrefix("HTTP/1.") else { return .invalid }
        var headers: [String: String] = [:]
        for line in lines {
            guard let colon = line.firstIndex(of: ":") else { return .invalid }
            let name = line[..<colon].lowercased()
            // Two different Host or Content-Length values would make the checks below ambiguous.
            let value = line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
            if let existing = headers[name], existing != value { return .invalid }
            headers[name] = value
        }
        // Chunked bodies aren't supported; refusing them keeps the body length unambiguous.
        if headers["transfer-encoding"] != nil { return .invalid }
        // A negative length would trap in prefix(_:).
        guard let length = Int(headers["content-length"] ?? "0"), length >= 0, length <= maxRequest else { return .invalid }
        let body = data[headerEnd.upperBound...]
        guard body.count >= length else { return .incomplete }
        return .request(Request(method: String(first[0]), path: String(first[1]), headers: headers, body: Data(body.prefix(length))))
    }

    private func respond(_ conn: NWConnection, to request: Request) {
        var request = request
        request.trusted = request.headers["x-glass-token"].map { Self.constantTimeEqual($0, token) } ?? false
        guard isAllowed(request) else {
            send(conn, .forbidden)
            return
        }
        // Handlers touch UI state, so they run on main. Hop back to send, without ever blocking
        // this queue on the main thread.
        let id = ObjectIdentifier(conn)
        // Marked before hopping, so the timeout can't cut off a request somebody is about to answer.
        if request.trusted { waiting.insert(id) }
        DispatchQueue.main.async { [weak self] in
            if request.trusted, let slow = self?.slowHandler {
                var answered = false
                let taken = slow(request, { response in
                    guard !answered else { return }
                    answered = true
                    self?.queue.async {
                        self?.goneHandlers[id] = nil
                        self?.send(conn, response)
                    }
                }, { gone in
                    self?.queue.async {
                        guard self?.waiting.contains(id) == true else { DispatchQueue.main.async(execute: gone); return }
                        self?.goneHandlers[id] = gone
                        // Nothing more is expected from the caller, so any end of its side means it left.
                        conn.receive(minimumIncompleteLength: 1, maximumLength: 1) { _, _, done, error in
                            if done || error != nil { conn.cancel() }
                        }
                    }
                })
                if taken { return }
            }
            let response = self?.handler?(request) ?? .notFound
            self?.queue.async { self?.send(conn, response) }
        }
    }

    private func isAllowed(_ request: Request) -> Bool {
        guard allowedHosts.contains(request.headers["host"]?.lowercased() ?? "") else { return false }
        // Preflights are always refused, which is what stops pages from adding our headers.
        if request.method == "OPTIONS" { return false }
        if let origin = request.headers["origin"]?.lowercased(), !Self.isExtensionOrigin(origin) { return false }
        return request.trusted || request.headers["x-glass-widgets"] == "1"
    }

    private static func isExtensionOrigin(_ origin: String) -> Bool {
        ["chrome-extension://", "moz-extension://", "safari-web-extension://"].contains { origin.hasPrefix($0) }
    }

    private static func constantTimeEqual(_ a: String, _ b: String) -> Bool {
        let x = Array(a.utf8), y = Array(b.utf8)
        guard x.count == y.count else { return false }
        var diff: UInt8 = 0
        for i in x.indices { diff |= x[i] ^ y[i] }
        return diff == 0
    }

    private func send(_ conn: NWConnection, _ response: Response) {
        let body = (try? JSONSerialization.data(withJSONObject: response.body)) ?? Data("{}".utf8)
        let reason = [200: "OK", 400: "Bad Request", 403: "Forbidden", 404: "Not Found"][response.status] ?? "OK"
        var out = Data("HTTP/1.1 \(response.status) \(reason)\r\nContent-Type: application/json\r\nContent-Length: \(body.count)\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n".utf8)
        out.append(body)
        conn.send(content: out, completion: .contentProcessed { _ in conn.cancel() })
    }
}
