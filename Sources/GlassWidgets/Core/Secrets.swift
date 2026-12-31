import CSystem
import Foundation
import Security

/// Whether macOS may show its keychain dialog is one switch for the whole app, so reads take turns.
enum Keychain {
    static let gate = NSLock()

    /// Reads without ever showing a dialog. Waits out other quiet reads, which take milliseconds, and
    /// gives up (nil) while one that may show a dialog is still open.
    static func quietly<T>(_ read: () -> T) -> T? {
        guard gate.lock(before: Date().addingTimeInterval(2)) else { return nil }
        keychain_allow_dialogs(0)
        defer { keychain_allow_dialogs(1); gate.unlock() }
        return read()
    }
}

/// Services that need a key the user pastes on the Accounts page.
enum ServiceKey: String, CaseIterable, Hashable, Identifiable {
    case openRouter, xai, anthropicAdmin, openAIAdmin, vercel, sentry, langfuse, linear, huggingFace, runpod
    var id: String { rawValue }

    struct Field: Identifiable {
        var id: String
        var label: String
        var secret = true
        var placeholder = ""
        var optional = false
    }

    var title: String {
        switch self {
        case .openRouter: return "OpenRouter"
        case .xai: return "xAI"
        case .anthropicAdmin: return "Anthropic admin"
        case .openAIAdmin: return "OpenAI admin"
        case .vercel: return "Vercel"
        case .sentry: return "Sentry"
        case .langfuse: return "Langfuse"
        case .linear: return "Linear"
        case .huggingFace: return "Hugging Face"
        case .runpod: return "Runpod"
        }
    }

    /// Which widgets use it, and what the key should be allowed to do.
    var detail: String {
        switch self {
        case .openRouter: return "Provider Bills and Credits Left. A management key also shows your balance."
        case .xai: return "Provider Bills and Credits Left. Use a management key, not a normal API key."
        case .anthropicAdmin: return "Provider Bills. Only organizations can create admin keys."
        case .openAIAdmin: return "Provider Bills. Only organization owners can create admin keys."
        case .vercel: return "Deploy Board."
        case .sentry: return "Error Pulse. Give it only the event:read scope."
        case .langfuse: return "Production LLM Pulse."
        case .linear: return "Next Ticket, beside your GitHub issues."
        case .huggingFace: return "Credits Left."
        case .runpod: return "Credits Left. Read-only access is enough."
        }
    }

    var page: URL {
        switch self {
        case .openRouter: return URL(string: "https://openrouter.ai/settings/keys")!
        case .xai: return URL(string: "https://console.x.ai")!
        case .anthropicAdmin: return URL(string: "https://platform.claude.com/settings/admin-keys")!
        case .openAIAdmin: return URL(string: "https://platform.openai.com/settings/organization/admin-keys")!
        case .vercel: return URL(string: "https://vercel.com/account/settings/tokens")!
        case .sentry: return URL(string: "https://sentry.io/settings/account/api/auth-tokens/")!
        case .langfuse: return URL(string: "https://cloud.langfuse.com")!
        case .linear: return URL(string: "https://linear.app/settings/account/security")!
        case .huggingFace: return URL(string: "https://huggingface.co/settings/tokens")!
        case .runpod: return URL(string: "https://console.runpod.io/user/settings")!
        }
    }

    var fields: [Field] {
        let key = Field(id: "key", label: "Key")
        switch self {
        case .xai: return [key, Field(id: "team", label: "Team ID", secret: false)]
        case .sentry: return [Field(id: "key", label: "Token"), Field(id: "org", label: "Organization slug", secret: false, placeholder: "my-team"),
                              Field(id: "host", label: "Server", secret: false, placeholder: "sentry.io", optional: true)]
        case .langfuse: return [Field(id: "public", label: "Public key", secret: false, placeholder: "pk-lf-…"), Field(id: "key", label: "Secret key"),
                                Field(id: "host", label: "Server", secret: false, placeholder: "cloud.langfuse.com", optional: true)]
        default: return [key]
        }
    }
}

/// Keys the user pastes, kept in their login keychain and nowhere else. Main thread for changes;
/// `values` can be read from any thread.
final class Secrets: ObservableObject {
    static let shared = Secrets()
    /// Which services have a key. Kept in settings, so showing a badge never touches the keychain.
    @Published private(set) var saved: Set<ServiceKey>
    /// Keys macOS wants to ask about first. The Accounts page has a button for that.
    @Published private(set) var locked: Set<ServiceKey> = []
    private let lock = NSLock()
    private var cache: [ServiceKey: [String: String]] = [:]
    private static let service = "app.glasswidgets.keys" + (AppEnv.profile.map { ".\($0)" } ?? "")

    private init() {
        saved = Set((AppEnv.defaults.stringArray(forKey: "savedKeys") ?? []).compactMap(ServiceKey.init(rawValue:)))
    }

    /// For widgets' own refreshes, so it never shows a dialog: nil if macOS would have to ask first.
    func values(_ key: ServiceKey) -> [String: String]? {
        lock.lock(); let known = cache[key]; lock.unlock()
        if let known { return known }
        guard (AppEnv.defaults.stringArray(forKey: "savedKeys") ?? []).contains(key.rawValue) else { return nil }
        return Keychain.quietly { read(key) } ?? nil
    }

    /// Reads a key again after a click, letting macOS ask.
    func unlock(_ key: ServiceKey) {
        DispatchQueue.global(qos: .userInitiated).async {
            Keychain.gate.lock()
            let found = self.read(key) != nil
            Keychain.gate.unlock()
            guard found else { return }
            DispatchQueue.main.async { NotificationCenter.default.post(name: .serviceKeysChanged, object: nil) }
        }
    }

    private func read(_ key: ServiceKey) -> [String: String]? {
        var item: CFTypeRef?
        let query: [CFString: Any] = [kSecClass: kSecClassGenericPassword, kSecAttrService: Self.service, kSecAttrAccount: key.rawValue,
                                      kSecReturnData: true, kSecMatchLimit: kSecMatchLimitOne]
        let status = SecItemCopyMatching(query as CFDictionary, &item)
        let dict = status == errSecSuccess ? (item as? Data).flatMap { try? JSONDecoder().decode([String: String].self, from: $0) } : nil
        if let dict { lock.lock(); cache[key] = dict; lock.unlock() }
        let asks = dict == nil && status != errSecItemNotFound
        DispatchQueue.main.async {
            if asks != self.locked.contains(key) { if asks { self.locked.insert(key) } else { self.locked.remove(key) } }
        }
        return dict
    }

    /// "https://sentry.example.com:9000" from what was typed as the server, or `fallback` when nothing was.
    /// nil when it can't be used: a key must never go to another server than the one meant.
    static func server(_ typed: String?, fallback: String) -> String? {
        let text = (typed ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty else { return "https://\(fallback)" }
        func local(_ host: String) -> Bool { ["localhost", "127.0.0.1"].contains(host) }
        let bare = !text.contains("://")
        guard let c = URLComponents(string: bare ? "https://" + text : text), let host = c.host?.lowercased(), !host.isEmpty,
              !host.contains(where: { $0 == "%" || $0 == "," || $0.isWhitespace }), c.user == nil, c.password == nil else { return nil }
        let scheme = bare && local(host) ? "http" : (c.scheme ?? "").lowercased()
        guard scheme == "https" || (scheme == "http" && local(host)) else { return nil }
        return "\(scheme)://\(host)" + (c.port.map { ":\($0)" } ?? "")
    }

    @discardableResult
    func set(_ key: ServiceKey, _ values: [String: String]) -> Bool {
        let clean = values.mapValues { $0.trimmingCharacters(in: .whitespacesAndNewlines) }.filter { !$0.value.isEmpty }
        guard let data = try? JSONEncoder().encode(clean) else { return false }
        let base: [CFString: Any] = [kSecClass: kSecClassGenericPassword, kSecAttrService: Self.service, kSecAttrAccount: key.rawValue]
        var status = SecItemUpdate(base as CFDictionary, [kSecValueData: data] as CFDictionary)
        if status == errSecItemNotFound {
            var add = base
            add[kSecValueData] = data
            add[kSecAttrLabel] = "Glass Widgets: \(key.title)"
            status = SecItemAdd(add as CFDictionary, nil)
        }
        guard status == errSecSuccess else { return false }
        lock.lock(); cache[key] = clean; lock.unlock()
        locked.remove(key)
        saved.insert(key)
        remember()
        return true
    }

    func remove(_ key: ServiceKey) {
        SecItemDelete([kSecClass: kSecClassGenericPassword, kSecAttrService: Self.service, kSecAttrAccount: key.rawValue] as CFDictionary)
        lock.lock(); cache[key] = nil; lock.unlock()
        saved.remove(key)
        locked.remove(key)
        remember()
    }

    private func remember() {
        AppEnv.defaults.set(saved.map(\.rawValue).sorted(), forKey: "savedKeys")
        NotificationCenter.default.post(name: .serviceKeysChanged, object: nil)
    }
}

extension Notification.Name {
    /// A key was added, changed or removed.
    static let serviceKeysChanged = Notification.Name("GlassWidgets.serviceKeysChanged")
}
