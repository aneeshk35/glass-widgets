import CryptoKit
import Foundation

/// This device's long-lived identity. The private key never leaves the machine.
struct DeviceIdentity {
    let id: String
    let name: String
    let key: P256.KeyAgreement.PrivateKey
    var publicKeyBase64: String { key.publicKey.x963Representation.base64EncodedString() }

    static func loadOrCreate() -> DeviceIdentity {
        let defaults = AppEnv.defaults
        let id: String
        if let saved = defaults.string(forKey: "link.deviceId") {
            id = saved
        } else {
            id = UUID().uuidString.lowercased()
            defaults.set(id, forKey: "link.deviceId")
        }

        // Stored as a file only the user can read, like an SSH key. (The Keychain would prompt on
        // every rebuild of an ad-hoc signed app; switch to it once builds are Developer ID signed.)
        let url = AppEnv.supportDirectory.appendingPathComponent("identity.key")
        let key: P256.KeyAgreement.PrivateKey
        if let raw = try? Data(contentsOf: url), let loaded = try? P256.KeyAgreement.PrivateKey(rawRepresentation: raw) {
            key = loaded
        } else {
            key = P256.KeyAgreement.PrivateKey()
            FileManager.default.createFile(atPath: url.path, contents: key.rawRepresentation, attributes: [.posixPermissions: 0o600])
        }

        var name = Host.current().localizedName ?? "Mac"
        if let p = AppEnv.profile { name += " (\(p))" }
        return DeviceIdentity(id: id, name: name, key: key)
    }
}

enum LinkCrypto {
    static let sessionInfo = Data("glass-widgets/2 session".utf8)

    static func transcript(initiatorHello: Data, responderHello: Data) -> Data {
        var h = SHA256()
        h.update(data: Data("GW2".utf8))
        h.update(data: initiatorHello)
        h.update(data: responderHello)
        return Data(h.finalize())
    }

    /// Returns (initiator→responder key, responder→initiator key).
    static func sessionKeys(
        ephemeral: P256.KeyAgreement.PrivateKey, identity: P256.KeyAgreement.PrivateKey,
        peerEphemeral: P256.KeyAgreement.PublicKey, peerIdentity: P256.KeyAgreement.PublicKey,
        transcript: Data
    ) throws -> (SymmetricKey, SymmetricKey) {
        let s1 = try ephemeral.sharedSecretFromKeyAgreement(with: peerEphemeral).withUnsafeBytes { Data($0) }
        let s2 = try identity.sharedSecretFromKeyAgreement(with: peerIdentity).withUnsafeBytes { Data($0) }
        let okm = HKDF<SHA256>.deriveKey(
            inputKeyMaterial: SymmetricKey(data: s1 + s2), salt: transcript, info: sessionInfo, outputByteCount: 64
        )
        let bytes = okm.withUnsafeBytes { Data($0) }
        return (SymmetricKey(data: bytes.prefix(32)), SymmetricKey(data: bytes.suffix(32)))
    }

    /// Six digits both screens show during pairing. Different transcripts give different codes.
    static func pairingCode(transcript: Data) -> String {
        var h = SHA256()
        h.update(data: Data("GW2-pair".utf8))
        h.update(data: transcript)
        let d = Array(h.finalize())
        let n = (UInt32(d[0]) << 24 | UInt32(d[1]) << 16 | UInt32(d[2]) << 8 | UInt32(d[3])) % 1_000_000
        return String(format: "%06u", n)
    }

    /// What a pairing initiator sends before its hello, so it can't change the hello after
    /// seeing the responder's.
    static func commitment(_ hello: Data) -> Data { Data(SHA256.hash(data: hello)) }

    static func publicKey(base64: String) -> P256.KeyAgreement.PublicKey? {
        guard let data = Data(base64Encoded: base64) else { return nil }
        return try? P256.KeyAgreement.PublicKey(x963Representation: data)
    }
}

/// AES-256-GCM with a per-direction frame counter as the nonce.
struct FrameCipher {
    let sendKey: SymmetricKey
    let receiveKey: SymmetricKey
    private var sendCounter: UInt64 = 0
    private var receiveCounter: UInt64 = 0

    init(sendKey: SymmetricKey, receiveKey: SymmetricKey) {
        self.sendKey = sendKey
        self.receiveKey = receiveKey
    }

    private static func nonce(_ counter: UInt64) -> AES.GCM.Nonce {
        var bytes = [UInt8](repeating: 0, count: 12)
        for i in 0..<8 { bytes[4 + i] = UInt8(truncatingIfNeeded: counter >> (56 - 8 * UInt64(i))) }
        return try! AES.GCM.Nonce(data: bytes)
    }

    mutating func seal(_ plaintext: Data) throws -> Data {
        let box = try AES.GCM.seal(plaintext, using: sendKey, nonce: Self.nonce(sendCounter))
        sendCounter += 1
        return box.ciphertext + box.tag
    }

    mutating func open(_ frame: Data) throws -> Data {
        guard frame.count >= 16 else { throw CryptoKitError.incorrectParameterSize }
        let box = try AES.GCM.SealedBox(nonce: Self.nonce(receiveCounter), ciphertext: frame.dropLast(16), tag: frame.suffix(16))
        let plain = try AES.GCM.open(box, using: receiveKey)
        receiveCounter += 1
        return plain
    }
}
