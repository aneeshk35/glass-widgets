import AppKit
import CryptoKit
import CSystem
import Foundation
import Network

struct PairedDevice: Codable, Identifiable, Equatable {
    var id: String
    var name: String
    var os: String
    var key: String
    var host: String?
    var port: UInt16?
    var pairedAt: Date
    var lastSeen: Date?
}

struct NearbyDevice: Identifiable, Equatable {
    var id: String
    var name: String
    var os: String
    var host: String
    var port: UInt16
    var seen: Date
}

struct PeerStatus: Equatable {
    var cpu: Double
    var memUsed: Double
    var memTotal: Double
    var battery: Double?
    var charging: Bool
    var fan: Double?
    var temp: Double?
    var gpu: Double?
    var down: Double
    var up: Double
    var at: Date
}

struct ClipItem: Identifiable, Equatable {
    var id: String
    var incoming: Bool
    var device: String
    var text: String?
    var png: Data?
    var at: Date
}

struct Transfer: Identifiable, Equatable {
    enum State: Equatable { case waiting, active, done(URL?), failed(String) }
    var id: UUID
    var name: String
    var size: Int64
    var done: Int64
    var incoming: Bool
    var device: String
    var state: State
    var fraction: Double { size > 0 ? min(1, Double(done) / Double(size)) : (state == .active ? 0 : 1) }
}

enum PairingState: Equatable {
    case idle
    case connecting(String)
    case confirm(code: String, device: String, incoming: Bool)
    case waiting(code: String, device: String)
    case done(String)
    case failed(String)
}

/// Finds other computers running Glass Widgets, pairs with them, keeps paired ones connected,
/// and moves clipboard items, files and system status between them. Protocol: docs/PROTOCOL.md.
final class LinkService: NSObject, ObservableObject {
    static var anyPeerOnline = false

    @Published private(set) var devices: [PairedDevice] = []
    @Published private(set) var online: Set<String> = []
    @Published private(set) var nearby: [NearbyDevice] = []
    @Published private(set) var statuses: [String: PeerStatus] = [:]
    @Published private(set) var clips: [ClipItem] = []
    @Published private(set) var transfers: [Transfer] = []
    @Published private(set) var pairing: PairingState = .idle
    @Published private(set) var listening = false

    /// Called when another device asks to pair, so the app can bring up the Devices window.
    var onPairingRequest: (() -> Void)?

    let identity = DeviceIdentity.loadOrCreate()
    private var started = false
    private var listener: NWListener?
    private var beaconFD: Int32 = -1
    private var beaconSource: DispatchSourceRead?
    private var timers: [Timer] = []
    private var connections: [ObjectIdentifier: LinkConnection] = [:]
    // Everything per device is keyed by the paired record's id, never by the id a hello claims.
    private var active: [String: LinkConnection] = [:]
    private var dialing: [String: LinkConnection] = [:]
    private var nextDial: [String: (at: Date, delay: TimeInterval)] = [:]
    private var dialAttempts: [String: Int] = [:]
    private var pairingConnection: LinkConnection?
    /// Source IPs whose incoming pairing was declined, cancelled or timed out recently.
    private var pairBackoff: [String: (until: Date, delay: TimeInterval)] = [:]
    private var lastPairingPopup = Date.distantPast
    /// Nearby devices by id. Kept off the published list, which changes at most about once a second.
    private var nearbyTable: [String: NearbyDevice] = [:]
    private var nearbyPublishPending = false
    private var lastNearbyPublish = Date.distantPast
    private let storeURL = AppEnv.supportDirectory.appendingPathComponent("paired-devices.json")

    // File transfer state
    private struct Outgoing {
        var id: UUID
        var file: URL
        var name: String
        var size: Int64
        var deviceId: String
        var cleanup: URL?
        var handle: FileHandle?
        /// The connection it is being sent on. A transfer never moves to another connection.
        var conn: ObjectIdentifier?
        var hasher = SHA256()
        var sent: Int64 = 0
    }
    private struct Incoming {
        var id: UUID
        var deviceId: String
        var conn: ObjectIdentifier
        var name: String
        var size: Int64
        var received: Int64 = 0
        var temp: URL
        var handle: FileHandle
        var hasher = SHA256()
    }
    private var outgoingQueue: [Outgoing] = []
    private var sending: Outgoing?
    private var incoming: [UUID: Incoming] = [:]

    // MARK: Lifecycle

    func start() {
        guard !started else { return }
        started = true
        loadDevices()
        startListener()
        startBeacon()
        timers.append(Timer.scheduledTimer(withTimeInterval: 3, repeats: true) { [weak self] _ in self?.broadcastStatus() })
        timers.append(Timer.scheduledTimer(withTimeInterval: 2, repeats: true) { [weak self] _ in self?.maintainConnections() })
        if let target = AppEnv.pairOnLaunch {
            DispatchQueue.main.asyncAfter(deadline: .now() + 1) { self.pair(address: target) }
        }
    }

    // MARK: Pairing (public)

    func pair(with device: NearbyDevice) {
        startPairing(endpoint: .hostPort(host: NWEndpoint.Host(device.host), port: NWEndpoint.Port(rawValue: device.port)!), label: device.name)
    }

    /// Accepts "192.168.1.20", "my-pc.local" or "host:port".
    func pair(address: String) {
        let trimmed = address.trimmingCharacters(in: .whitespaces)
        guard !trimmed.isEmpty else { return }
        var host = trimmed
        var port: UInt16 = 47812
        if let colon = trimmed.lastIndex(of: ":"), !trimmed.contains("]"), trimmed.filter({ $0 == ":" }).count == 1,
           let p = UInt16(trimmed[trimmed.index(after: colon)...]) {
            host = String(trimmed[..<colon])
            port = p
        }
        startPairing(endpoint: .hostPort(host: NWEndpoint.Host(host), port: NWEndpoint.Port(rawValue: port)!), label: host)
    }

    func confirmPairing() {
        guard let conn = pairingConnection, case .confirm(let code, let device, _) = pairing else { return }
        pairing = .waiting(code: code, device: device)
        conn.confirmPairing()
    }

    func cancelPairing() {
        if let conn = pairingConnection {
            pairingConnection = nil
            if conn.role == .responder { backOffPairing(from: conn.remoteHost) }
            conn.declinePairing()
        }
        pairing = .idle
    }

    func dismissPairingResult() {
        if case .done = pairing { pairing = .idle }
        if case .failed = pairing { pairing = .idle }
    }

    func unpair(_ deviceId: String) {
        if let conn = active[deviceId] {
            active[deviceId] = nil
            refreshOnline()
            if !conn.send(["t": "unpair"], completion: { conn.close(reason: "Unpaired") }) { conn.close(reason: "Unpaired") }
        }
        forget(deviceId)
    }

    private func forget(_ deviceId: String) {
        devices.removeAll { $0.id == deviceId }
        statuses[deviceId] = nil
        nextDial[deviceId] = nil
        dialAttempts[deviceId] = nil
        saveDevices()
    }

    private func startPairing(endpoint: NWEndpoint, label: String) {
        if let current = pairingConnection {
            // The user's own Pair click wins over an incoming request they haven't confirmed;
            // anything else in progress keeps the slot.
            guard current.role == .responder, case .confirm(_, _, true) = pairing else { return }
            cancelPairing()
        }
        pairing = .connecting(label)
        let conn = LinkConnection(to: endpoint, identity: identity, wantsPairing: true)
        conn.delegate = self
        pairingConnection = conn
        connections[ObjectIdentifier(conn)] = conn
        conn.start()
    }

    // MARK: Clipboard (public)

    enum ClipError: Error { case nothing, concealed, tooLarge, noDevice }
    static let maxClipText = 4 * 1024 * 1024
    static let maxClipImage = 8 * 1024 * 1024

    /// Sends whatever is on this Mac's clipboard to every connected device.
    @discardableResult
    func sendClipboard() -> Result<Void, ClipError> {
        let pb = NSPasteboard.general
        // Password managers mark copied passwords as concealed; never send those.
        if pb.types?.contains(NSPasteboard.PasteboardType("org.nspasteboard.ConcealedType")) == true { return .failure(.concealed) }
        if let png = Self.pngFromPasteboard(pb) {
            return sendClip(text: nil, png: png)
        }
        if let text = pb.string(forType: .string), !text.isEmpty {
            return sendClip(text: text, png: nil)
        }
        return .failure(.nothing)
    }

    @discardableResult
    func sendClip(text: String?, png: Data?) -> Result<Void, ClipError> {
        guard png != nil || text?.isEmpty == false else { return .failure(.nothing) }
        guard !active.isEmpty else { return .failure(.noDevice) }
        if let png, png.count > Self.maxClipImage { return .failure(.tooLarge) }
        if let text, text.utf8.count > Self.maxClipText { return .failure(.tooLarge) }
        let id = UUID().uuidString.lowercased()
        var msg: [String: Any] = ["t": "clip", "id": id]
        if let png { msg["kind"] = "image"; msg["png"] = png.base64EncodedString() } else { msg["kind"] = "text"; msg["text"] = text ?? "" }
        // JSON escaping can grow text past the frame limit; find out before sending anything.
        guard let payload = LinkConnection.encode(msg), LinkConnection.fitsReadyFrame(payload) else { return .failure(.tooLarge) }
        for conn in active.values { conn.send(encoded: payload) }
        let names = active.keys.compactMap { id in devices.first { $0.id == id }?.name }.joined(separator: ", ")
        addClip(ClipItem(id: id, incoming: false, device: names, text: text, png: png, at: Date()))
        return .success(())
    }

    func copyToClipboard(_ item: ClipItem) {
        let pb = NSPasteboard.general
        pb.clearContents()
        if let png = item.png { pb.setData(png, forType: .png) } else if let text = item.text { pb.setString(text, forType: .string) }
    }

    private static func pngFromPasteboard(_ pb: NSPasteboard) -> Data? {
        guard let types = pb.types, types.contains(.png) || types.contains(.tiff) else { return nil }
        // A copied file shows up with an icon image; only treat it as an image when there's no text.
        if types.contains(.string) || types.contains(.fileURL) { return nil }
        if let png = pb.data(forType: .png) { return png }
        guard let tiff = pb.data(forType: .tiff), let rep = NSBitmapImageRep(data: tiff) else { return nil }
        return rep.representation(using: .png, properties: [:])
    }

    private func addClip(_ item: ClipItem) {
        clips.insert(item, at: 0)
        if clips.count > 12 { clips.removeLast(clips.count - 12) }
    }

    // MARK: Files (public)

    /// Sends files (folders are zipped first) to a paired device.
    func send(files: [URL], to deviceId: String) {
        let deviceName = devices.first { $0.id == deviceId }?.name ?? "device"
        for url in files {
            let id = UUID()
            transfers.insert(Transfer(id: id, name: url.lastPathComponent, size: 0, done: 0, incoming: false, device: deviceName, state: .waiting), at: 0)
            DispatchQueue.global(qos: .userInitiated).async {
                let prepared = Self.prepare(url)
                DispatchQueue.main.async {
                    guard let (file, name, cleanup) = prepared,
                          let size = (try? FileManager.default.attributesOfItem(atPath: file.path)[.size] as? NSNumber)?.int64Value else {
                        self.updateTransfer(id) { $0.state = .failed("Couldn't read the file") }
                        return
                    }
                    self.updateTransfer(id) { $0.size = size; $0.name = name }
                    self.outgoingQueue.append(Outgoing(id: id, file: file, name: name, size: size, deviceId: deviceId, cleanup: cleanup))
                    self.pumpOutgoing()
                }
            }
        }
        trimTransfers()
    }

    /// Folders become a zip in a temp folder. Returns (file to send, name, temp file to delete afterwards).
    private static func prepare(_ url: URL) -> (URL, String, URL?)? {
        var isDir: ObjCBool = false
        guard FileManager.default.fileExists(atPath: url.path, isDirectory: &isDir) else { return nil }
        guard isDir.boolValue else { return (url, url.lastPathComponent, nil) }
        let zip = FileManager.default.temporaryDirectory.appendingPathComponent("\(UUID().uuidString)-\(url.lastPathComponent).zip")
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/ditto")
        p.arguments = ["-c", "-k", "--sequesterRsrc", "--keepParent", url.path, zip.path]
        do { try p.run(); p.waitUntilExit() } catch { return nil }
        guard p.terminationStatus == 0 else { return nil }
        return (zip, url.lastPathComponent + ".zip", zip)
    }

    func reveal(_ transfer: Transfer) {
        if case .done(let url?) = transfer.state { NSWorkspace.shared.activateFileViewerSelecting([url]) }
    }

    func clearFinishedTransfers() {
        transfers.removeAll { if case .active = $0.state { return false }; if case .waiting = $0.state { return false }; return true }
    }

    // MARK: Listener and beacon

    private func startListener() {
        let tcp = NWProtocolTCP.Options()
        tcp.enableKeepalive = true
        let params = NWParameters(tls: nil, tcp: tcp)
        params.allowLocalEndpointReuse = true
        guard let port = NWEndpoint.Port(rawValue: AppEnv.linkPort), let listener = try? NWListener(using: params, on: port) else {
            NSLog("GlassWidgets: couldn't listen on \(AppEnv.linkPort)")
            return
        }
        listener.newConnectionHandler = { [weak self] nw in
            guard let self else { return }
            let unauthenticated = self.connections.values.filter { $0.phase == .connecting || $0.phase == .handshaking }.count
            guard unauthenticated < 16 else {
                nw.cancel()
                return
            }
            let conn = LinkConnection(connection: nw, role: .responder, identity: self.identity)
            conn.delegate = self
            self.connections[ObjectIdentifier(conn)] = conn
            conn.start()
        }
        listener.stateUpdateHandler = { [weak self] state in
            switch state {
            case .ready: self?.listening = true
            case .failed(let e): self?.listening = false; NSLog("GlassWidgets: link listener failed: \(e)")
            default: break
            }
        }
        listener.start(queue: .main)
        self.listener = listener
    }

    private func startBeacon() {
        beaconFD = beacon_open(AppEnv.beaconPort)
        guard beaconFD >= 0 else {
            NSLog("GlassWidgets: discovery beacon unavailable")
            return
        }
        let source = DispatchSource.makeReadSource(fileDescriptor: beaconFD, queue: .main)
        source.setEventHandler { [weak self] in self?.readBeacons() }
        source.resume()
        beaconSource = source
        sendBeacon()
        timers.append(Timer.scheduledTimer(withTimeInterval: 5, repeats: true) { [weak self] _ in self?.sendBeacon() })
    }

    private func sendBeacon() {
        let payload: [String: Any] = ["gw": 2, "id": identity.id, "name": identity.name, "os": "mac", "port": Int(AppEnv.linkPort)]
        guard let data = try? JSONSerialization.data(withJSONObject: payload) else { return }
        _ = data.withUnsafeBytes { beacon_broadcast(beaconFD, $0.baseAddress, data.count, AppEnv.beaconPort) }
        let cutoff = Date().addingTimeInterval(-20)
        let before = nearbyTable.count
        nearbyTable = nearbyTable.filter { $0.value.seen >= cutoff }
        if nearbyTable.count != before { publishNearbySoon() }
    }

    /// Beacons are unauthenticated hints: they only fill the nearby list, never a paired record.
    private func readBeacons() {
        var buffer = [UInt8](repeating: 0, count: 2048)
        var ip = [CChar](repeating: 0, count: 64)
        while true {
            let n = beacon_receive(beaconFD, &buffer, buffer.count, &ip)
            if n <= 0 { break }
            guard let msg = (try? JSONSerialization.jsonObject(with: Data(buffer[0..<n]))) as? [String: Any],
                  (msg["gw"] as? Int) == 2, let id = msg["id"] as? String, !id.isEmpty, id.utf8.count <= 128, id != identity.id,
                  let port = msg["port"] as? Int, port > 0, port < 65536 else { continue }
            let host = String(cString: ip)
            let name = String((msg["name"] as? String ?? "Device").prefix(64)), os = msg["os"] as? String ?? "unknown"
            if var entry = nearbyTable[id] {
                // The first source keeps the entry until it expires, so spoofed beacons can't
                // redirect a Pair click or a reconnect.
                guard entry.host == host else { continue }
                let changed = entry.name != name || entry.os != os || entry.port != UInt16(port)
                entry.name = name
                entry.os = os
                entry.port = UInt16(port)
                entry.seen = Date()
                nearbyTable[id] = entry
                if changed { publishNearbySoon() }
            } else {
                guard nearbyTable.count < 32, nearbyTable.values.filter({ $0.host == host }).count < 2 else { continue }
                nearbyTable[id] = NearbyDevice(id: id, name: name, os: os, host: host, port: UInt16(port), seen: Date())
                publishNearbySoon()
            }
        }
    }

    private func publishNearbySoon() {
        guard !nearbyPublishPending else { return }
        nearbyPublishPending = true
        let wait = min(max(0, 1 - Date().timeIntervalSince(lastNearbyPublish)), 1)
        DispatchQueue.main.asyncAfter(deadline: .now() + wait) { [weak self] in
            guard let self else { return }
            self.nearbyPublishPending = false
            self.lastNearbyPublish = Date()
            self.nearby = self.nearbyTable.values.sorted { ($0.name, $0.id) < ($1.name, $1.id) }
        }
    }

    // MARK: Connection upkeep

    private func maintainConnections() {
        let now = Date()
        for device in devices where active[device.id] == nil && dialing[device.id] == nil {
            if let next = nextDial[device.id], next.at > now { continue }
            // The last authenticated address first, then wherever a beacon says the device is.
            let seen = nearbyTable[device.id]
            var candidates: [(host: String, port: UInt16)] = []
            // A record made by an incoming pairing has no port. A beacon from that same address
            // is the best guess at it, and dialing it stores nothing.
            if let host = device.host { candidates.append((host, device.port ?? seen.flatMap { $0.host == host ? $0.port : nil } ?? 47812)) }
            if let seen, !candidates.contains(where: { $0.host == seen.host && $0.port == seen.port }) {
                candidates.append((seen.host, seen.port))
            }
            guard !candidates.isEmpty else { continue }
            let attempt = dialAttempts[device.id, default: 0]
            dialAttempts[device.id] = attempt + 1
            let target = candidates[attempt % candidates.count]
            guard let port = NWEndpoint.Port(rawValue: target.port) else { continue }
            let conn = LinkConnection(to: .hostPort(host: NWEndpoint.Host(target.host), port: port), identity: identity, wantsPairing: false)
            conn.delegate = self
            dialing[device.id] = conn
            connections[ObjectIdentifier(conn)] = conn
            let delay = min((nextDial[device.id]?.delay ?? 1) * 2, 60)
            nextDial[device.id] = (now.addingTimeInterval(delay), delay)
            conn.start()
        }
    }

    private func refreshOnline() {
        let ids = Set(active.keys)
        if ids != online { online = ids }
        Self.anyPeerOnline = !ids.isEmpty
    }

    private func broadcastStatus() {
        guard !active.isEmpty else { return }
        let sys = Services.shared.system
        var msg: [String: Any] = [
            "t": "status", "cpu": sys.cpu, "mem_used": Double(sys.memoryUsed), "mem_total": Double(sys.memoryTotal),
            "charging": sys.battery.map { $0.charging || $0.pluggedIn } ?? false, "down": sys.netDown, "up": sys.netUp,
        ]
        msg["battery"] = sys.battery?.level ?? NSNull()
        msg["fan"] = sys.hasFan ? (sys.fanRPM ?? NSNull()) : NSNull()
        msg["temp"] = sys.temperature ?? NSNull()
        msg["gpu"] = sys.gpu ?? NSNull()
        for conn in active.values { conn.send(msg) }
    }

    // MARK: Persistence

    private func loadDevices() {
        guard let data = try? Data(contentsOf: storeURL) else { return }
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        devices = (try? decoder.decode([PairedDevice].self, from: data)) ?? []
    }

    private func saveDevices() {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        guard let data = try? encoder.encode(devices) else { return }
        try? data.write(to: storeURL, options: .atomic)
    }

    // MARK: Transfers (internals)

    private func updateTransfer(_ id: UUID, _ change: (inout Transfer) -> Void) {
        guard let i = transfers.firstIndex(where: { $0.id == id }) else { return }
        change(&transfers[i])
    }

    private func trimTransfers() {
        if transfers.count > 20 { transfers.removeLast(transfers.count - 20) }
    }

    private func pumpOutgoing() {
        guard sending == nil, !outgoingQueue.isEmpty else { return }
        var job = outgoingQueue.removeFirst()
        guard let conn = active[job.deviceId] else {
            updateTransfer(job.id) { $0.state = .failed("Device is offline") }
            cleanupOutgoing(job)
            pumpOutgoing()
            return
        }
        guard let handle = try? FileHandle(forReadingFrom: job.file) else {
            updateTransfer(job.id) { $0.state = .failed("Couldn't open the file") }
            cleanupOutgoing(job)
            pumpOutgoing()
            return
        }
        job.handle = handle
        job.conn = ObjectIdentifier(conn)
        sending = job
        updateTransfer(job.id) { $0.state = .active }
        conn.send(["t": "file-offer", "xfer": job.id.uuidString.lowercased(), "name": job.name, "size": job.size])
        sendNextChunk(conn, id: job.id)
    }

    private func sendNextChunk(_ conn: LinkConnection, id: UUID) {
        // A chunk completion can arrive after its transfer ended (file-done, or the connection
        // closed); it must not pick up whatever job is current now.
        guard var job = sending, job.id == id, job.conn == ObjectIdentifier(conn), let handle = job.handle else { return }
        guard conn.phase == .ready else { failSending("Connection lost"); return }
        let chunk = (try? handle.read(upToCount: LinkConnection.chunkSize)) ?? Data()
        if chunk.isEmpty {
            let hex = job.hasher.finalize().map { String(format: "%02x", $0) }.joined()
            try? handle.close()
            job.handle = nil
            sending = job
            conn.send(["t": "file-end", "xfer": job.id.uuidString.lowercased(), "sha256": hex])
            return   // finishes when the receiver sends file-done
        }
        job.hasher.update(data: chunk)
        let before = job.sent
        job.sent += Int64(chunk.count)
        sending = job
        if Self.percent(before, job.size) != Self.percent(job.sent, job.size) {
            let sent = job.sent
            updateTransfer(job.id) { $0.done = sent }
        }
        conn.sendFileData(transfer: job.id, data: chunk) { [weak self, weak conn] in
            guard let self, let conn else { return }
            self.sendNextChunk(conn, id: id)
        }
    }

    private static func percent(_ done: Int64, _ size: Int64) -> Int64 { size > 0 ? done * 100 / size : 0 }

    private func failSending(_ reason: String) {
        guard let job = sending else { return }
        finishSending(job, .failed(reason))
    }

    /// The one way a send ends, so the handle and temp zip are always released.
    private func finishSending(_ job: Outgoing, _ state: Transfer.State) {
        try? job.handle?.close()
        updateTransfer(job.id) {
            if case .done = state { $0.done = job.size }
            $0.state = state
        }
        cleanupOutgoing(job)
        if sending?.id == job.id { sending = nil }
        pumpOutgoing()
    }

    private func cleanupOutgoing(_ job: Outgoing) {
        if let temp = job.cleanup { try? FileManager.default.removeItem(at: temp) }
    }

    private static let maxNameBytes = 200
    private static let reservedNames = Set(["CON", "PRN", "AUX", "NUL"] + (1...9).flatMap { ["COM\($0)", "LPT\($0)"] })

    private static func safeFileName(_ raw: String) -> String {
        var name = (raw as NSString).lastPathComponent
        name = name.replacingOccurrences(of: ":", with: "-").replacingOccurrences(of: "/", with: "-")
        // Control and format characters (bidi overrides, zero-width spaces) can disguise an
        // extension. The zero-width joiner stays: emoji sequences need it.
        name = String(String.UnicodeScalarView(name.unicodeScalars.filter {
            $0 == "\u{200D}" || !(CharacterSet.controlCharacters.contains($0) || $0.properties.generalCategory == .format)
        }))
        name = name.trimmingCharacters(in: CharacterSet(charactersIn: ". ").union(.whitespacesAndNewlines))
        if name.isEmpty { name = "file" }
        // Windows treats "CON.tar.gz" like "CON", so check up to the first dot.
        if let head = name.split(separator: ".").first, reservedNames.contains(head.uppercased()) { name = "_" + name }
        let ext = (name as NSString).pathExtension
        let stem = (name as NSString).deletingPathExtension
        guard name.utf8.count > maxNameBytes else { return name }
        // APFS and NTFS limit names in bytes, not characters. Cut whole characters off the stem
        // and keep a short extension.
        let suffix = !ext.isEmpty && ext.utf8.count <= 20 ? "." + ext : ""
        var kept = ""
        var bytes = suffix.utf8.count
        for ch in (suffix.isEmpty ? name : stem) {
            let n = String(ch).utf8.count
            if bytes + n > maxNameBytes { break }
            kept.append(ch)
            bytes += n
        }
        if kept.isEmpty { kept = "file" }
        return kept + suffix
    }

    private static func exists(_ url: URL) -> Bool {
        // attributesOfItem doesn't follow symlinks, so a dangling link or a folder also counts as taken.
        FileManager.default.fileExists(atPath: url.path) || (try? FileManager.default.attributesOfItem(atPath: url.path)) != nil
    }

    private static func uniqueURL(in dir: URL, name: String) -> URL {
        var url = dir.appendingPathComponent(name)
        let base = (name as NSString).deletingPathExtension, ext = (name as NSString).pathExtension
        var n = 2
        while exists(url) {
            url = dir.appendingPathComponent(ext.isEmpty ? "\(base) \(n)" : "\(base) \(n).\(ext)")
            n += 1
        }
        return url
    }

    /// Marks a received file as downloaded from the network, so Gatekeeper checks it on first open.
    private static func quarantine(_ url: URL) {
        let value = String(format: "0083;%08x;Glass Widgets;", UInt32(truncatingIfNeeded: Int(Date().timeIntervalSince1970)))
        _ = value.withCString { setxattr(url.path, "com.apple.quarantine", $0, strlen($0), 0, 0) }
    }

    private func beginIncoming(_ msg: [String: Any], from deviceId: String, conn: LinkConnection) {
        guard let xs = msg["xfer"] as? String, let id = UUID(uuidString: xs),
              let size = (msg["size"] as? NSNumber)?.int64Value, size >= 0 else { return }
        guard incoming[id] == nil, !transfers.contains(where: { $0.id == id }) else {
            conn.send(["t": "file-done", "xfer": xs, "ok": false, "error": "Duplicate transfer"])
            return
        }
        let name = Self.safeFileName(msg["name"] as? String ?? "file")
        let dir = AppEnv.receivedFilesDirectory
        let temp = dir.appendingPathComponent(".\(id.uuidString.lowercased()).part")
        do {
            try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
            FileManager.default.createFile(atPath: temp.path, contents: nil)
            let handle = try FileHandle(forWritingTo: temp)
            incoming[id] = Incoming(id: id, deviceId: deviceId, conn: ObjectIdentifier(conn), name: name, size: size, temp: temp, handle: handle)
            let deviceName = devices.first { $0.id == deviceId }?.name ?? "device"
            transfers.insert(Transfer(id: id, name: name, size: size, done: 0, incoming: true, device: deviceName, state: .active), at: 0)
            trimTransfers()
        } catch {
            conn.send(["t": "file-done", "xfer": xs, "ok": false, "error": "Couldn't save to Downloads"])
        }
    }

    private func receiveData(_ data: Data, transfer id: UUID, conn: LinkConnection) {
        guard var job = incoming[id], job.conn == ObjectIdentifier(conn) else { return }
        let before = job.received
        job.received += Int64(data.count)
        guard job.received <= job.size else {
            abortIncoming(id, reason: "Received more data than expected", conn: conn)
            return
        }
        do { try job.handle.write(contentsOf: data) } catch {
            abortIncoming(id, reason: "Couldn't write the file (disk full?)", conn: conn)
            return
        }
        job.hasher.update(data: data)
        incoming[id] = job
        if Self.percent(before, job.size) != Self.percent(job.received, job.size) {
            let received = job.received
            updateTransfer(id) { $0.done = received }
        }
    }

    private func finishIncoming(_ msg: [String: Any], conn: LinkConnection) {
        guard let xs = msg["xfer"] as? String, let id = UUID(uuidString: xs),
              incoming[id]?.conn == ObjectIdentifier(conn), let job = incoming.removeValue(forKey: id) else { return }
        try? job.handle.close()
        let hex = job.hasher.finalize().map { String(format: "%02x", $0) }.joined()
        guard job.received == job.size, hex == (msg["sha256"] as? String)?.lowercased() else {
            try? FileManager.default.removeItem(at: job.temp)
            updateTransfer(id) { $0.state = .failed("File arrived damaged") }
            conn.send(["t": "file-done", "xfer": xs, "ok": false, "error": "Checksum mismatch"])
            return
        }
        Self.quarantine(job.temp)   // before the move, so the file never appears unmarked
        let final = Self.uniqueURL(in: AppEnv.receivedFilesDirectory, name: job.name)
        do {
            try FileManager.default.moveItem(at: job.temp, to: final)
            updateTransfer(id) { $0.done = job.size; $0.state = .done(final) }
            log("file received: \(final.lastPathComponent) \(job.size) bytes, sha256 ok")
            conn.send(["t": "file-done", "xfer": xs, "ok": true])
        } catch {
            try? FileManager.default.removeItem(at: job.temp)
            updateTransfer(id) { $0.state = .failed("Couldn't save the file") }
            conn.send(["t": "file-done", "xfer": xs, "ok": false, "error": "Couldn't save"])
        }
    }

    private func abortIncoming(_ id: UUID, reason: String, conn: LinkConnection?) {
        guard let job = incoming.removeValue(forKey: id) else { return }
        try? job.handle.close()
        try? FileManager.default.removeItem(at: job.temp)
        updateTransfer(id) { $0.state = .failed(reason) }
        conn?.send(["t": "file-done", "xfer": id.uuidString.lowercased(), "ok": false, "error": reason])
    }

    // MARK: Pairing limits

    private func backOffPairing(from host: String?) {
        guard let host else { return }
        let now = Date()
        pairBackoff = pairBackoff.filter { now.timeIntervalSince($0.value.until) < 600 }
        let delay = pairBackoff[host].map { min($0.delay * 2, 600) } ?? 30
        pairBackoff[host] = (now.addingTimeInterval(delay), delay)
    }

    private func inPairingBackoff(_ host: String?) -> Bool {
        guard let host, let entry = pairBackoff[host] else { return false }
        return entry.until > Date()
    }

    /// When a trusted peer's id changes (its settings were reset but its key wasn't), its record
    /// and everything keyed by the old id follow it.
    private func moveDeviceState(from old: String, to new: String) {
        func move<V>(_ dict: inout [String: V]) { if let v = dict.removeValue(forKey: old) { dict[new] = v } }
        move(&active)
        move(&dialing)
        move(&nextDial)
        move(&dialAttempts)
        move(&statuses)
        for c in connections.values where c.deviceId == old { c.deviceId = new }
        for (id, job) in incoming where job.deviceId == old { incoming[id]?.deviceId = new }
        for i in outgoingQueue.indices where outgoingQueue[i].deviceId == old { outgoingQueue[i].deviceId = new }
        if sending?.deviceId == old { sending?.deviceId = new }
        refreshOnline()
    }
}

// MARK: - Connection events

extension LinkService: LinkConnectionDelegate {
    func linkTrust(for connection: LinkConnection, peer: PeerHello) -> LinkTrust {
        let known = devices.contains { $0.key == peer.keyBase64 }
        switch connection.role {
        case .initiator:
            // Pair only if this side asked to; a reconnect never turns into pairing.
            if connection.wantsPairing { return connection === pairingConnection ? .pair : .reject }
            return known ? .trusted : .reject
        case .responder:
            if peer.wantsPairing {
                // LinkConnection only reports pair: true after the commitment checked out.
                guard pairingConnection == nil, !inPairingBackoff(connection.remoteHost) else { return .reject }
                pairingConnection = connection
                return .pair
            }
            return known ? .trusted : .reject
        }
    }

    func linkPairingCode(_ connection: LinkConnection, code: String) {
        guard let peer = connection.peer else { return }
        log("pairing code \(code) with \(peer.name)")
        pairing = .confirm(code: code, device: peer.name, incoming: connection.role == .responder)
        if connection.role == .responder, Date().timeIntervalSince(lastPairingPopup) >= 30 {
            lastPairingPopup = Date()
            onPairingRequest?()
        }
        if AppEnv.autoAcceptPairing { confirmPairing() }
    }

    func linkReady(_ connection: LinkConnection, newlyPaired: Bool) {
        guard let peer = connection.peer else { return }
        log("ready with \(peer.name) (\(peer.os)) newlyPaired=\(newlyPaired) role=\(connection.role)")
        for (id, c) in dialing where c === connection { dialing[id] = nil }

        var record: PairedDevice
        if newlyPaired {
            guard connection === pairingConnection else {
                connection.close(reason: "Pairing cancelled")
                return
            }
            pairingConnection = nil
            pairing = .done(peer.name)
            // A confirmed pairing replaces a record with the same id (the other device was reset)
            // or the same key, along with any connection that record had.
            let replaced = devices.filter { $0.id == peer.id || $0.key == peer.keyBase64 }
            devices.removeAll { $0.id == peer.id || $0.key == peer.keyBase64 }
            for old in replaced {
                if let c = active.removeValue(forKey: old.id), c !== connection { c.close(reason: "Paired again") }
                statuses[old.id] = nil
                nextDial[old.id] = nil
                dialAttempts[old.id] = nil
            }
            refreshOnline()
            record = PairedDevice(id: peer.id, name: peer.name, os: peer.os, key: peer.keyBase64, pairedAt: Date())
            devices.append(record)
        } else {
            // Trust comes from the key. A record removed since the hello stays removed.
            guard let i = devices.firstIndex(where: { $0.key == peer.keyBase64 }) else {
                connection.close(reason: "Unknown device")
                return
            }
            if devices[i].id != peer.id {
                guard !devices.contains(where: { $0.id == peer.id }) else {
                    connection.close(reason: "Another paired device has this id")
                    return
                }
                moveDeviceState(from: devices[i].id, to: peer.id)
                devices[i].id = peer.id
            }
            record = devices[i]
        }
        record.name = peer.name
        record.os = peer.os
        record.lastSeen = Date()
        if let host = connection.remoteHost, host != "127.0.0.1" || record.host == nil { record.host = host }
        if connection.role == .initiator, case .hostPort(_, let port) = connection.dialedEndpoint { record.port = port.rawValue }
        if let i = devices.firstIndex(where: { $0.id == record.id }) { devices[i] = record }
        saveDevices()

        let deviceId = record.id
        connection.deviceId = deviceId
        nextDial[deviceId] = nil
        dialAttempts[deviceId] = nil

        // Keep one connection per device: the one opened by the device with the smaller id.
        if let existing = active[deviceId], existing !== connection {
            let mineIsSmaller = Array(identity.id.utf8).lexicographicallyPrecedes(Array(deviceId.utf8))
            func openedBySmaller(_ c: LinkConnection) -> Bool { (c.role == .initiator) == mineIsSmaller }
            if openedBySmaller(connection) || !openedBySmaller(existing) {
                active[deviceId] = connection
                existing.close(reason: "Replaced by a newer connection")
            } else {
                connection.close(reason: "Already connected")
                return
            }
        }
        active[deviceId] = connection
        refreshOnline()
        broadcastStatus()
        #if DEBUG
        runTestActions(peerId: deviceId)
        #endif
    }

    func linkMessage(_ connection: LinkConnection, _ msg: [String: Any]) {
        guard let deviceId = connection.deviceId, active[deviceId] === connection,
              let peer = connection.peer, let t = msg["t"] as? String else { return }
        switch t {
        case "status":
            if statuses[deviceId] == nil { log("first status from \(peer.name): cpu=\(msg["cpu"] ?? "-") fan=\(msg["fan"] ?? "-")") }
            func num(_ k: String) -> Double? { (msg[k] as? NSNumber)?.doubleValue }
            statuses[deviceId] = PeerStatus(
                cpu: num("cpu") ?? 0, memUsed: num("mem_used") ?? 0, memTotal: num("mem_total") ?? 0,
                battery: num("battery"), charging: msg["charging"] as? Bool ?? false, fan: num("fan"), temp: num("temp"),
                gpu: num("gpu"), down: num("down") ?? 0, up: num("up") ?? 0, at: Date()
            )
        case "clip":
            let id = msg["id"] as? String ?? UUID().uuidString
            if msg["kind"] as? String == "image" {
                guard let b64 = msg["png"] as? String, let png = Data(base64Encoded: b64), png.count <= Self.maxClipImage,
                      NSImage(data: png) != nil else { return }
                addClip(ClipItem(id: id, incoming: true, device: peer.name, text: nil, png: png, at: Date()))
            } else if let text = msg["text"] as? String, !text.isEmpty, text.utf8.count <= Self.maxClipText {
                addClip(ClipItem(id: id, incoming: true, device: peer.name, text: text, png: nil, at: Date()))
                log("clip from \(peer.name): \(text)")
            }
        case "file-offer":
            beginIncoming(msg, from: deviceId, conn: connection)
        case "file-end":
            finishIncoming(msg, conn: connection)
        case "file-done":
            guard let job = sending, job.conn == ObjectIdentifier(connection),
                  (msg["xfer"] as? String)?.lowercased() == job.id.uuidString.lowercased() else { return }
            if msg["ok"] as? Bool == true {
                log("file delivered: \(job.name)")
                finishSending(job, .done(nil))
            } else {
                // Possibly mid-transfer: finishSending stops the chunk loop, which checks the job id.
                finishSending(job, .failed(msg["error"] as? String ?? "The other device couldn't save it"))
            }
        case "unpair":
            active[deviceId] = nil
            refreshOnline()
            forget(deviceId)
            connection.close(reason: "\(peer.name) removed this Mac")
        default:
            break
        }
    }

    func linkFileData(_ connection: LinkConnection, transfer: UUID, data: Data) {
        guard let deviceId = connection.deviceId, active[deviceId] === connection else { return }
        receiveData(data, transfer: transfer, conn: connection)
    }

    func linkClosed(_ connection: LinkConnection, reason: String?) {
        log("closed \(connection.peer?.name ?? "unknown"): \(reason ?? "-")")
        let oid = ObjectIdentifier(connection)
        connections[oid] = nil
        if connection === pairingConnection {
            pairingConnection = nil
            if connection.role == .responder { backOffPairing(from: connection.remoteHost) }
            if case .done = pairing {} else { pairing = .failed(reason ?? "Pairing failed") }
        }
        // A dial can reach a different device than the one it was for, so match by value.
        for (id, c) in dialing where c === connection { dialing[id] = nil }
        if let deviceId = connection.deviceId, active[deviceId] === connection {
            active[deviceId] = nil
            refreshOnline()
        }
        // Transfers belong to the connection, which may already have been replaced in `active`.
        for (id, job) in incoming where job.conn == oid { abortIncoming(id, reason: "Connection lost", conn: nil) }
        if let job = sending, job.conn == oid { failSending("Connection lost") }
    }
}

extension LinkService {
    func log(_ message: String) {
        #if DEBUG
        FileHandle.standardError.write(Data("[link \(identity.name)] \(message)\n".utf8))
        #endif
    }

    #if DEBUG
    /// Debug-build test hooks (GLASS_TEST_SEND_CLIP / GLASS_TEST_SEND_FILE).
    func runTestActions(peerId: String) {
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) {
            if let text = AppEnv.testClip { self.log("sending clip: \(self.sendClip(text: text, png: nil))") }
            if let path = AppEnv.testFile { self.send(files: [URL(fileURLWithPath: path)], to: peerId) }
        }
    }
    #endif
}
