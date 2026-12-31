import CryptoKit
import Foundation
import Network

struct PeerHello {
    var id: String
    var name: String
    var os: String
    var keyBase64: String
    var identityKey: P256.KeyAgreement.PublicKey
    var ephemeralKey: P256.KeyAgreement.PublicKey
    /// Only ever true for the initiator's hello, and only after its commitment checked out.
    var wantsPairing: Bool
}

enum LinkTrust { case trusted, pair, reject }

protocol LinkConnectionDelegate: AnyObject {
    /// Called once the peer's hello arrives. Decides whether this peer is known, should be paired, or refused.
    func linkTrust(for connection: LinkConnection, peer: PeerHello) -> LinkTrust
    func linkPairingCode(_ connection: LinkConnection, code: String)
    func linkReady(_ connection: LinkConnection, newlyPaired: Bool)
    func linkMessage(_ connection: LinkConnection, _ message: [String: Any])
    func linkFileData(_ connection: LinkConnection, transfer: UUID, data: Data)
    func linkClosed(_ connection: LinkConnection, reason: String?)
}

/// One TCP connection to another device, carrying the Glass Link protocol (see docs/PROTOCOL.md).
/// Everything runs on the main queue, which keeps the state simple; the work per frame is tiny.
final class LinkConnection {
    enum Role { case initiator, responder }
    enum Phase: Equatable { case connecting, handshaking, pairing, ready, closed }

    static let maxFrame = 12 * 1_048_576 + 64   // room for an 8 MiB image clip as base64
    /// Until a connection is ready its peer is unauthenticated, so it gets only enough room for a hello.
    static let maxHandshakeFrame = 16 * 1024
    static let chunkSize = 256 * 1024
    static let handshakeTimeout: TimeInterval = 15
    static let pairingTimeout: TimeInterval = 120

    let role: Role
    let wantsPairing: Bool
    weak var delegate: LinkConnectionDelegate?
    /// The paired record this connection belongs to, set by LinkService once it's ready.
    /// The record is found by key, so this can differ from `peer.id`.
    var deviceId: String?
    private(set) var phase: Phase = .connecting
    private(set) var peer: PeerHello?
    private(set) var pairingCode: String?
    /// The address this connection was opened to.
    var dialedEndpoint: NWEndpoint { connection.endpoint }

    var remoteHost: String? {
        guard case .hostPort(let host, _) = connection.currentPath?.remoteEndpoint ?? connection.endpoint else { return nil }
        return Self.storableHost(host)
    }

    /// Hosts are stored and compared without IPv6 scope, and IPv4-mapped addresses as plain IPv4,
    /// so the same machine always ends up with the same string.
    static func storableHost(_ host: NWEndpoint.Host) -> String {
        var s: String
        switch host {
        case .ipv6(let a) where a.isIPv4Mapped:
            s = a.asIPv4.map { "\($0)" } ?? "\(a)"
        default:
            s = "\(host)"
        }
        if let pct = s.firstIndex(of: "%") { s = String(s[..<pct]) }
        return s
    }

    private let connection: NWConnection
    private let identity: DeviceIdentity
    private let ephemeral = P256.KeyAgreement.PrivateKey()
    private var myHello = Data()
    private var helloSent = false
    /// Responder only: the hash an initiator committed to before asking to pair.
    private var commitment: Data?
    private var cipher: FrameCipher?
    private var trust: LinkTrust = .reject
    private var localPairOK = false
    private var remotePairOK = false
    private var remoteReady = false
    private var lastHeard = Date()
    private var keepAlive: Timer?
    private var deadline: Timer?
    private var closeReason: String?

    init(connection: NWConnection, role: Role, identity: DeviceIdentity, wantsPairing: Bool = false) {
        self.connection = connection
        self.role = role
        self.identity = identity
        self.wantsPairing = wantsPairing
    }

    convenience init(to endpoint: NWEndpoint, identity: DeviceIdentity, wantsPairing: Bool) {
        let tcp = NWProtocolTCP.Options()
        tcp.connectionTimeout = 8
        tcp.enableKeepalive = true
        let params = NWParameters(tls: nil, tcp: tcp)
        self.init(connection: NWConnection(to: endpoint, using: params), role: .initiator, identity: identity, wantsPairing: wantsPairing)
    }

    func start() {
        connection.stateUpdateHandler = { [weak self] state in
            guard let self else { return }
            switch state {
            case .ready:
                guard self.phase == .connecting else { return }
                self.phase = .handshaking
                // The responder says nothing until it has the initiator's first frame, so it knows
                // whether pairing was asked for and can't be used to try out hellos.
                if self.role == .initiator { self.sendOpening() }
                self.readFrame()
            case .failed(let error):
                self.close(reason: "Couldn't connect: \(error.localizedDescription)")
            case .waiting(let error):
                // Network.framework keeps retrying in .waiting; give up so the caller can back off.
                self.close(reason: "Couldn't reach the device (\(error.localizedDescription))")
            case .cancelled:
                self.finishClose()
            default:
                break
            }
        }
        connection.start(queue: .main)
        keepAlive = Timer.scheduledTimer(withTimeInterval: 15, repeats: true) { [weak self] _ in self?.tickKeepAlive() }
        // Unauthenticated connections must not linger: a silent peer would otherwise hold a socket
        // and block redialing that device.
        deadline = Timer.scheduledTimer(withTimeInterval: Self.handshakeTimeout, repeats: false) { [weak self] _ in
            guard let self, self.phase == .connecting || self.phase == .handshaking else { return }
            self.close(reason: "The other device didn't answer in time")
        }
    }

    func close(reason: String? = nil) {
        guard phase != .closed else { return }
        if closeReason == nil { closeReason = reason }
        phase = .closed
        stopTimers()
        connection.cancel()
        finishClose()
    }

    private var notifiedClose = false
    private func finishClose() {
        phase = .closed
        stopTimers()
        guard !notifiedClose else { return }
        notifiedClose = true
        delegate?.linkClosed(self, reason: closeReason)
    }

    private func stopTimers() {
        keepAlive?.invalidate()
        deadline?.invalidate()
    }

    // MARK: Pairing

    func confirmPairing() {
        guard phase == .pairing else { return }
        localPairOK = true
        send(["t": "pair-ok"])
        finishPairingIfReady()
    }

    /// Cancels in every phase. Only a connection that has shown a code has anyone to tell.
    func declinePairing() {
        guard phase != .closed else { return }
        localPairOK = false   // a pair-ok still in flight from the other side must not complete it
        if phase == .pairing { send(["t": "pair-no"]) }
        close(reason: "Pairing cancelled")
    }

    private func finishPairingIfReady() {
        guard localPairOK, remotePairOK, phase == .pairing else { return }
        becomeReady(newlyPaired: true)
    }

    // MARK: Sending

    /// A JSON message as frame plaintext: type byte, then UTF-8 JSON.
    static func encode(_ message: [String: Any]) -> Data? {
        guard let json = try? JSONSerialization.data(withJSONObject: message, options: .withoutEscapingSlashes) else { return nil }
        var payload = Data([0x01])
        payload.append(json)
        return payload
    }

    /// Whether an encoded message fits in one frame once the connection is ready.
    static func fitsReadyFrame(_ payload: Data) -> Bool { payload.count + 16 <= maxFrame }

    @discardableResult
    func send(_ message: [String: Any], completion: (() -> Void)? = nil) -> Bool {
        guard let payload = Self.encode(message) else { return false }
        return send(encoded: payload, completion: completion)
    }

    @discardableResult
    func send(encoded payload: Data, completion: (() -> Void)? = nil) -> Bool {
        sendEncrypted(payload, completion: completion)
    }

    func sendFileData(transfer: UUID, data: Data, completion: @escaping () -> Void) {
        var payload = Data([0x02])
        withUnsafeBytes(of: transfer.uuid) { payload.append(contentsOf: $0) }
        payload.append(data)
        sendEncrypted(payload, completion: completion)
    }

    private var frameLimit: Int { phase == .ready ? Self.maxFrame : Self.maxHandshakeFrame }

    @discardableResult
    private func sendEncrypted(_ payload: Data, completion: (() -> Void)?) -> Bool {
        // Check before sealing so a refused frame doesn't use up a nonce.
        guard phase != .closed, payload.count + 16 <= frameLimit, var c = cipher, let sealed = try? c.seal(payload) else { return false }
        cipher = c
        return sendFrame(sealed, completion: completion)
    }

    @discardableResult
    private func sendFrame(_ body: Data, completion: (() -> Void)? = nil) -> Bool {
        // The other side closes the connection on an oversized frame, so refuse it here instead.
        guard body.count <= frameLimit else { return false }
        var frame = Data(count: 4)
        let n = UInt32(body.count)
        frame[0] = UInt8(n >> 24); frame[1] = UInt8(n >> 16 & 0xff); frame[2] = UInt8(n >> 8 & 0xff); frame[3] = UInt8(n & 0xff)
        frame.append(body)
        connection.send(content: frame, completion: .contentProcessed { [weak self] error in
            if let error { self?.close(reason: "Send failed: \(error.localizedDescription)") }
            completion?()
        })
        return true
    }

    private func makeHello(pair: Bool) -> Data {
        let hello: [String: Any] = [
            "t": "hello", "v": 2, "id": identity.id, "name": identity.name, "os": "mac",
            "key": identity.publicKeyBase64,
            "eph": ephemeral.publicKey.x963Representation.base64EncodedString(),
            "pair": pair,
        ]
        return (try? JSONSerialization.data(withJSONObject: hello, options: .withoutEscapingSlashes)) ?? Data()
    }

    /// The initiator's first frame: its hello when reconnecting, or a commitment to it when pairing.
    private func sendOpening() {
        myHello = makeHello(pair: wantsPairing)
        if wantsPairing {
            let commit: [String: Any] = ["t": "commit", "v": 2, "h": LinkCrypto.commitment(myHello).base64EncodedString()]
            guard let data = try? JSONSerialization.data(withJSONObject: commit) else { return }
            sendFrame(data)
        } else {
            sendMyHello()
        }
    }

    private func sendMyHello() {
        helloSent = true
        sendFrame(myHello)
    }

    // MARK: Receiving

    private func readFrame() {
        connection.receive(minimumIncompleteLength: 4, maximumLength: 4) { [weak self] header, _, _, error in
            guard let self, self.phase != .closed else { return }
            guard let header, header.count == 4, error == nil else {
                self.close(reason: self.phase == .handshaking ? "The other device refused the connection" : "Connection closed")
                return
            }
            let b = [UInt8](header)
            let length = Int(UInt32(b[0]) << 24 | UInt32(b[1]) << 16 | UInt32(b[2]) << 8 | UInt32(b[3]))
            guard length > 0, length <= self.frameLimit else {
                self.close(reason: "Invalid frame")
                return
            }
            self.connection.receive(minimumIncompleteLength: length, maximumLength: length) { [weak self] body, _, _, error in
                guard let self, self.phase != .closed else { return }
                guard let body, body.count == length, error == nil else {
                    self.close(reason: "Connection closed")
                    return
                }
                self.lastHeard = Date()
                self.handle(frame: body)
                if self.phase != .closed { self.readFrame() }
            }
        }
    }

    private func handle(frame: Data) {
        if cipher == nil {
            switch role {
            case .initiator: handleResponderHello(frame)
            case .responder: handleInitiatorFrame(frame)
            }
            return
        }
        guard var c = cipher, let plain = try? c.open(frame), let kind = plain.first else {
            close(reason: "Couldn't decrypt data from the other device")
            return
        }
        cipher = c
        let body = plain.dropFirst()
        switch kind {
        case 0x01:
            guard let msg = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any],
                  let t = msg["t"] as? String else { return }
            handleMessage(t, msg)
        case 0x02:
            guard phase == .ready, body.count >= 16 else { return }
            let idBytes = [UInt8](body.prefix(16))
            let uuid = UUID(uuid: (idBytes[0], idBytes[1], idBytes[2], idBytes[3], idBytes[4], idBytes[5], idBytes[6], idBytes[7],
                                   idBytes[8], idBytes[9], idBytes[10], idBytes[11], idBytes[12], idBytes[13], idBytes[14], idBytes[15]))
            delegate?.linkFileData(self, transfer: uuid, data: Data(body.dropFirst(16)))
        default:
            break
        }
    }

    private static let incompatible = "The other device isn't running a compatible version"

    private func handleInitiatorFrame(_ frame: Data) {
        guard let msg = (try? JSONSerialization.jsonObject(with: frame)) as? [String: Any] else {
            close(reason: Self.incompatible)
            return
        }
        if let commitment {
            // Reveal: it must be exactly the hello committed to, before any key or code exists.
            guard msg["t"] as? String == "hello", msg["pair"] as? Bool == true,
                  LinkCrypto.commitment(frame) == commitment, let hello = parseHello(msg, pairing: true) else {
                close(reason: "The pairing request didn't match its commitment")
                return
            }
            establish(peer: hello, initiatorHello: frame, responderHello: myHello)
            return
        }
        switch msg["t"] as? String {
        case "commit":
            guard (msg["v"] as? Int) == 2, let h = (msg["h"] as? String).flatMap({ Data(base64Encoded: $0) }), h.count == 32 else {
                close(reason: Self.incompatible)
                return
            }
            commitment = h
            myHello = makeHello(pair: false)
            sendMyHello()
        case "hello":
            // Pairing without a commitment first would let the initiator grind for matching codes.
            guard msg["pair"] as? Bool != true else {
                close(reason: "Pairing request without a commitment")
                return
            }
            guard let hello = parseHello(msg, pairing: false) else {
                close(reason: Self.incompatible)
                return
            }
            myHello = makeHello(pair: false)
            sendMyHello()
            establish(peer: hello, initiatorHello: frame, responderHello: myHello)
        default:
            close(reason: Self.incompatible)
        }
    }

    private func handleResponderHello(_ frame: Data) {
        guard let msg = (try? JSONSerialization.jsonObject(with: frame)) as? [String: Any],
              msg["t"] as? String == "hello",
              // The responder's pair flag means nothing; whether to pair is the initiator's call.
              let hello = parseHello(msg, pairing: false) else {
            close(reason: Self.incompatible)
            return
        }
        if !helloSent { sendMyHello() }   // pairing: reveal only now that the responder's hello is fixed
        establish(peer: hello, initiatorHello: myHello, responderHello: frame)
    }

    private func parseHello(_ msg: [String: Any], pairing: Bool) -> PeerHello? {
        guard msg["t"] as? String == "hello", (msg["v"] as? Int) == 2,
              let id = msg["id"] as? String, !id.isEmpty, id.utf8.count <= 128,
              let keyB64 = msg["key"] as? String, let ephB64 = msg["eph"] as? String,
              let idKey = LinkCrypto.publicKey(base64: keyB64), let ephKey = LinkCrypto.publicKey(base64: ephB64),
              id != identity.id else { return nil }
        return PeerHello(
            id: id, name: String((msg["name"] as? String ?? "Device").prefix(64)), os: msg["os"] as? String ?? "unknown",
            keyBase64: keyB64, identityKey: idKey, ephemeralKey: ephKey, wantsPairing: pairing
        )
    }

    private func establish(peer hello: PeerHello, initiatorHello: Data, responderHello: Data) {
        peer = hello
        let transcript = LinkCrypto.transcript(initiatorHello: initiatorHello, responderHello: responderHello)
        guard let (i2r, r2i) = try? LinkCrypto.sessionKeys(
            ephemeral: ephemeral, identity: identity.key, peerEphemeral: hello.ephemeralKey, peerIdentity: hello.identityKey, transcript: transcript
        ) else {
            close(reason: "Key exchange failed")
            return
        }
        cipher = role == .initiator ? FrameCipher(sendKey: i2r, receiveKey: r2i) : FrameCipher(sendKey: r2i, receiveKey: i2r)

        trust = delegate?.linkTrust(for: self, peer: hello) ?? .reject
        switch trust {
        case .reject:
            close(reason: "Not paired with \(hello.name)")
        case .trusted:
            send(["t": "ready"])
            if remoteReady { becomeReady(newlyPaired: false) }
        case .pair:
            phase = .pairing
            // Absolute: frames don't extend it, so an unconfirmed request can't hold the pairing slot.
            deadline?.invalidate()
            deadline = Timer.scheduledTimer(withTimeInterval: Self.pairingTimeout, repeats: false) { [weak self] _ in
                guard let self, self.phase == .pairing else { return }
                self.close(reason: "Pairing timed out")
            }
            let code = LinkCrypto.pairingCode(transcript: transcript)
            pairingCode = code
            delegate?.linkPairingCode(self, code: code)
        }
    }

    private func becomeReady(newlyPaired: Bool) {
        guard phase == (newlyPaired ? .pairing : .handshaking) else { return }
        phase = .ready
        deadline?.invalidate()
        lastHeard = Date()
        delegate?.linkReady(self, newlyPaired: newlyPaired)
    }

    private func handleMessage(_ t: String, _ msg: [String: Any]) {
        switch t {
        case "ready":
            remoteReady = true
            if trust == .trusted { becomeReady(newlyPaired: false) }
        case "pair-ok":
            guard phase == .pairing else { return }
            remotePairOK = true
            finishPairingIfReady()
        case "pair-no":
            guard phase == .pairing else { return }
            close(reason: "\(peer?.name ?? "The other device") declined pairing")
        case "ping":
            if phase == .ready { send(["t": "pong"]) }
        case "pong":
            break
        default:
            if phase == .ready { delegate?.linkMessage(self, msg) }
        }
    }

    private func tickKeepAlive() {
        // No pings while pairing: that phase has its own fixed deadline.
        guard phase == .ready else { return }
        if Date().timeIntervalSince(lastHeard) > 45 {
            close(reason: "Connection timed out")
        } else {
            send(["t": "ping"])
        }
    }
}
