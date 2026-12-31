import SwiftUI

/// Which models Ollama and LM Studio hold in memory. Only ever talks to this Mac.
final class LocalModelsStore: FeatureStore {
    static let shared = LocalModelsStore(.localModels)
    static let sample = LocalModelsStore(.localModels, sample: true)

    enum App: String, Codable {
        case ollama, lmStudio
        var title: String { self == .ollama ? "Ollama" : "LM Studio" }
        var path: String? {
            let name = self == .ollama ? "Ollama.app" : "LM Studio.app"
            return ["/Applications/\(name)", NSHomeDirectory() + "/Applications/\(name)"].first { FileManager.default.fileExists(atPath: $0) }
        }
    }

    enum State: Equatable {
        case notInstalled, notRunning, running
        /// It answered, but won't say what's loaded.
        case refused
    }

    struct Model: Equatable, Identifiable {
        var app: App
        /// What the app calls it when asked to unload it.
        var handle: String
        var name: String
        var bytes: Int64
        /// When it leaves memory by itself. nil if it stays, or the app doesn't say.
        var until: Date?
        var stays = false
        var id: String { app.rawValue + handle }
    }

    struct Ports: Codable, Equatable { var ollama = 11434; var lmStudio = 1234 }

    @Published private(set) var models: [Model] = []
    @Published private(set) var states: [App: State] = [:]
    @Published private(set) var unloading: Set<String> = []
    /// A model that wouldn't leave.
    @Published private(set) var stuck: String?
    @Published private(set) var ports = Ports()
    private var restored = false

    override var interval: TimeInterval { 15 }

    override func activeChanged(_ active: Bool) { restore() }

    func restore() {
        guard !restored, !isSample else { return }
        restored = true
        ports = load("ports") ?? Ports()
    }

    func setPorts(_ p: Ports) {
        restore()
        guard p != ports else { return }
        ports = p
        save(p, "ports")
        refreshNow()
    }

    override func refresh() async {
        let ports = await MainActor.run { () -> Ports in self.restore(); return self.ports }
        async let ollama = Self.askOllama(ports.ollama)
        async let lmStudio = Self.askLMStudio(ports.lmStudio)
        let (a, b) = await (ollama, lmStudio)
        let found = (a.models + b.models).sorted { $0.bytes > $1.bytes }, states: [App: State] = [.ollama: a.state, .lmStudio: b.state]
        publish {
            if self.models != found { self.models = found }
            if self.states != states { self.states = states }
            if let s = self.stuck, !found.contains(where: { $0.id == s }) { self.stuck = nil }
        }
    }

    // MARK: Asking the apps

    private static func local(_ port: Int, _ path: String) -> URL? { URL(string: "http://127.0.0.1:\(port)\(path)") }

    private static func askOllama(_ port: Int) async -> (state: State, models: [Model]) {
        if let url = local(port, "/api/ps"), let reply = await Net.send(url, timeout: 4), reply.ok, let models = ollama(reply.object) { return (.running, models) }
        if App.ollama.path != nil { return (.notRunning, []) }
        return (await Shell.which("ollama") == nil ? .notInstalled : .notRunning, [])
    }

    private static func askLMStudio(_ port: Int) async -> (state: State, models: [Model]) {
        let installed = App.lmStudio.path != nil || FileManager.default.fileExists(atPath: NSHomeDirectory() + "/.lmstudio")
        guard let url = local(port, "/api/v1/models"), let reply = await Net.send(url, timeout: 4) else { return (installed ? .notRunning : .notInstalled, []) }
        // Port 1234 is popular, so an answer in another shape is some other program's.
        if reply.ok, let models = lmStudio(reply.object) { return (.running, models) }
        return (installed ? (reply.status == 401 || reply.status == 403 ? .refused : .notRunning) : .notInstalled, [])
    }

    /// `size` is everything it takes up, in graphics and ordinary memory together.
    static func ollama(_ json: [String: Any]?) -> [Model]? {
        guard let rows = json?["models"] as? [[String: Any]] else { return nil }
        return rows.compactMap { row in
            guard let name = row["name"] as? String ?? row["model"] as? String else { return nil }
            let until = DateText.parse(ollamaTime(row["expires_at"] as? String))
            // "Keep forever" comes back as a time centuries away.
            let stays = until.map { $0.timeIntervalSinceNow > 366 * 86_400 } ?? false
            return Model(app: .ollama, handle: name, name: name.hasSuffix(":latest") ? String(name.dropLast(7)) : name,
                         bytes: Int64(ModelsJSON.double(row["size"]) ?? 0), until: stays ? nil : until, stays: stays)
        }
    }

    /// Ollama writes nanoseconds, more digits than the date reader takes.
    static func ollamaTime(_ s: String?) -> String? {
        s?.replacingOccurrences(of: #"\.\d+"#, with: "", options: .regularExpression)
    }

    static func lmStudio(_ json: [String: Any]?) -> [Model]? {
        guard let rows = json?["models"] as? [[String: Any]], rows.allSatisfy({ $0["loaded_instances"] is [Any] }) else { return nil }
        return rows.flatMap { row -> [Model] in
            (row["loaded_instances"] as? [[String: Any]] ?? []).compactMap { instance in
                guard let id = instance["id"] as? String else { return nil }
                return Model(app: .lmStudio, handle: id, name: row["display_name"] as? String ?? id, bytes: Int64(ModelsJSON.double(row["size_bytes"]) ?? 0))
            }
        }
    }

    // MARK: Unloading

    /// Asks the app to let go of a model. A reply in progress is finished first.
    func unload(_ model: Model) {
        guard !isSample, !unloading.contains(model.id) else { return }
        unloading.insert(model.id)
        stuck = nil
        let ports = ports
        // Safe to hand over: state only changes on main, below.
        nonisolated(unsafe) let store = self
        Task.detached(priority: .userInitiated) {
            // It may have left on its own since the list was drawn. Asking again could load it.
            func loaded() async -> Bool {
                let list = model.app == .ollama ? await Self.askOllama(ports.ollama).models : await Self.askLMStudio(ports.lmStudio).models
                return list.contains { $0.handle == model.handle }
            }
            var gone = await !loaded()
            if !gone {
                var reply: Net.Reply?
                switch model.app {
                case .ollama:
                    guard let url = Self.local(ports.ollama, "/api/generate") else { break }
                    reply = await Net.send(url, method: "POST", body: ["model": model.handle, "keep_alive": 0, "stream": false] as [String: Any], timeout: 30)
                case .lmStudio:
                    guard let url = Self.local(ports.lmStudio, "/api/v1/models/unload") else { break }
                    reply = await Net.send(url, method: "POST", body: ["instance_id": model.handle], timeout: 30)
                }
                let accepted = reply?.ok == true
                for _ in 0..<5 where accepted && !gone {
                    try? await Task.sleep(nanoseconds: 600_000_000)
                    gone = await !loaded()
                }
            }
            let done = gone
            DispatchQueue.main.async {
                store.unloading.remove(model.id)
                if done { store.models.removeAll { $0.id == model.id } } else { store.stuck = model.id }
                store.refreshNow()
            }
        }
    }

    // MARK: What to say

    var totalBytes: Int64 { models.reduce(0) { $0 + $1.bytes } }

    var runningApps: [App] { [App.ollama, .lmStudio].filter { states[$0] == .running } }
    /// An app that's here but off or closed to us, worth a word when nothing is running.
    var idleApp: App? { [App.ollama, .lmStudio].first { states[$0] == .notRunning || states[$0] == .refused } }

    static func remaining(_ m: Model, at now: Date) -> String? {
        if m.stays { return "stays" }
        guard let until = m.until else { return nil }
        let s = until.timeIntervalSince(now)
        if s <= 0 { return "leaving" }
        return s < 60 ? "\(Int(s))s left" : s < 3600 ? "\(Int((s / 60).rounded()))m left" : "\(Int((s / 3600).rounded()))h left"
    }

    static func gigabytes(_ bytes: Int64) -> String {
        let gb = Double(bytes) / 1_000_000_000
        return String(format: gb >= 10 ? "%.0f" : "%.1f", gb)
    }

    override func glance(at now: Date) -> Glance {
        if let first = models.first {
            return Glance(value: Self.gigabytes(totalBytes), unit: "GB", caption: models.count == 1 ? first.name : "\(models.count) models loaded")
        }
        if states.isEmpty { return Glance(value: "", caption: "checking", art: .symbol("memorychip")) }
        let caption = !runningApps.isEmpty ? "nothing loaded" : idleApp.map { "\($0.title) is \(states[$0] == .refused ? "locked" : "off")" } ?? "no local models"
        return Glance(value: "", caption: caption, art: .symbol("memorychip"))
    }

    override func loadSample() {
        states = [.ollama: .running, .lmStudio: .notInstalled]
        models = [Model(app: .ollama, handle: "qwen3.5:9b", name: "qwen3.5:9b", bytes: 8_100_000_000, until: Date().addingTimeInterval(245)),
                  Model(app: .ollama, handle: "gemma4", name: "gemma4", bytes: 5_300_000_000, until: nil, stays: true)]
    }
}

struct LocalModelsWidget: FeatureWidget {
    static let shared = LocalModelsStore.shared
    static let sample = LocalModelsStore.sample
    static var options: AnyView? { AnyView(LocalModelsOptions(store: shared)) }
    @ObservedObject var store: LocalModelsStore

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Local Models", "memorychip")
            if !store.models.isEmpty { loaded }
            else if store.states.isEmpty { SetupHint("Checking") }
            else if !store.runningApps.isEmpty { empty }
            else if let app = store.idleApp { off(app) }
            else { SetupHint("Shows models you run with Ollama or LM Studio.", button: "Get Ollama") { OpenIn.url(CommandTool.ollama.website) } }
        }
    }

    private var loaded: some View {
        VStack(alignment: .leading, spacing: 0) {
            Spacer(minLength: 4)
            TimelineView(.periodic(from: .now, by: 15)) { context in
                VStack(alignment: .leading, spacing: 7) {
                    ForEach(store.models.prefix(2)) { block($0, context.date) }
                }
            }
            Spacer(minLength: 2)
            if store.models.count > 1 {
                Text(store.models.count > 2 ? "+\(store.models.count - 2) more, \(LocalModelsStore.gigabytes(store.totalBytes)) GB" : "\(LocalModelsStore.gigabytes(store.totalBytes)) GB in all")
                    .font(G.caption).foregroundStyle(G.secondary)
            }
        }
    }

    private func block(_ m: LocalModelsStore.Model, _ now: Date) -> some View {
        VStack(alignment: .leading, spacing: 1) {
            Text(m.name).font(G.bodyStrong).lineLimit(1).truncationMode(.middle)
            HStack(spacing: 4) {
                VStack(alignment: .leading, spacing: 0) {
                    Text("\(LocalModelsStore.gigabytes(m.bytes)) GB").font(G.number(10.5, weight: .medium)).foregroundStyle(G.secondary)
                    if let line = second(m, now) {
                        Text(line).font(.system(size: 9.5)).foregroundStyle(store.stuck == m.id ? G.alert : G.secondary)
                    }
                }
                .lineLimit(1)
                Spacer(minLength: 2)
                if store.unloading.contains(m.id) {
                    PulsingDot(active: true).padding(.trailing, 6)
                } else {
                    ConfirmChip("Unload") { store.unload(m) }.help("Free this memory. It loads again the next time it's used.")
                }
            }
        }
    }

    private func second(_ m: LocalModelsStore.Model, _ now: Date) -> String? {
        store.stuck == m.id ? "still loaded" : LocalModelsStore.remaining(m, at: now)
    }

    private var empty: some View {
        VStack(alignment: .leading, spacing: 3) {
            Spacer(minLength: 0)
            Image(systemName: "moon.zzz").font(.system(size: 22, weight: .light)).foregroundStyle(G.secondary).padding(.bottom, 4)
            Text("Nothing loaded").font(G.bodyStrong)
            Text("\(store.runningApps.map(\.title).joined(separator: " and ")) \(store.runningApps.count == 1 ? "is" : "are") ready").font(G.caption).foregroundStyle(G.secondary)
            Spacer(minLength: 0)
        }
    }

    @ViewBuilder private func off(_ app: LocalModelsStore.App) -> some View {
        if store.states[app] == .refused {
            SetupHint("LM Studio's server asks for a token, which this widget can't send.")
        } else if app == .lmStudio {
            SetupHint("LM Studio's local server is off, or older than 0.4.", button: app.path == nil ? nil : "Open") { open(app) }
        } else {
            SetupHint(app.path == nil ? "Ollama isn't running. Start it with \"ollama serve\" in Terminal." : "Ollama isn't running.", button: app.path == nil ? nil : "Open Ollama") { open(app) }
        }
    }

    private func open(_ app: LocalModelsStore.App) {
        guard let path = app.path else { return }
        NSWorkspace.shared.openApplication(at: URL(fileURLWithPath: path), configuration: NSWorkspace.OpenConfiguration())
    }
}

private struct LocalModelsOptions: View {
    @ObservedObject var store: LocalModelsStore
    @State private var ollama = ""
    @State private var lmStudio = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            field("Ollama port", $ollama)
            field("LM Studio port", $lmStudio)
            Text("Only change these if you moved the servers. The widget only talks to this Mac.")
                .font(.system(size: 11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        }
        .onAppear { store.restore(); ollama = "\(store.ports.ollama)"; lmStudio = "\(store.ports.lmStudio)" }
        .onDisappear(perform: apply)
    }

    private func field(_ title: String, _ text: Binding<String>) -> some View {
        HStack {
            Text(title)
            Spacer()
            TextField("", text: text).textFieldStyle(.roundedBorder).multilineTextAlignment(.trailing).frame(width: 80).onSubmit(apply)
        }
    }

    private func apply() {
        func port(_ s: String, _ old: Int) -> Int { Int(s).flatMap { (1...65_535).contains($0) ? $0 : nil } ?? old }
        store.setPorts(.init(ollama: port(ollama, store.ports.ollama), lmStudio: port(lmStudio, store.ports.lmStudio)))
    }
}
