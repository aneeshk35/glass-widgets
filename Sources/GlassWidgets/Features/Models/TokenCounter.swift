import SwiftUI
import UniformTypeIdentifiers

/// Tokens and price for text you paste or drop. The text is counted here and thrown away: it's never
/// saved and never leaves this Mac.
final class TokenCounterStore: FeatureStore {
    static let shared = TokenCounterStore(.tokenCounter)
    static let sample = TokenCounterStore(.tokenCounter, sample: true)

    struct Counted: Equatable { var source: String; var estimate: TokenEstimate }

    enum Trouble: Error, Equatable {
        case empty, notText, tooBig, folder, unreadable, nothingCopied
        var text: String {
            switch self {
            case .empty: return "That was empty."
            case .notText: return "That isn't a text file."
            case .tooBig: return "That's over 20 MB, too big to count here."
            case .folder: return "Drop files rather than a folder."
            case .unreadable: return "Couldn't read that file."
            case .nothingCopied: return "There's no text on the clipboard."
            }
        }
    }

    @Published private(set) var counted: Counted?
    @Published private(set) var trouble: Trouble?
    @Published private(set) var working = false
    @Published private(set) var models: [ModelsEntry] = []
    @Published private(set) var modelID: String?
    private var restored = false
    private var job = 0

    /// Only prices are fetched. They come from the list the Model Board uses.
    override var interval: TimeInterval { models.isEmpty ? 600 : 6 * 3600 }

    override func activeChanged(_ active: Bool) {
        guard !restored, !isSample else { return }
        restored = true
        modelID = load("model")
    }

    override func refresh() async {
        if let saved = await ModelsCatalog.shared.saved() { publish { if self.models.isEmpty { self.models = saved.models; self.updateActive() } } }
        guard let latest = await ModelsCatalog.shared.latest(maxAge: 5.5 * 3600) else { return }
        publish {
            let first = self.models.isEmpty
            if self.models != latest.models { self.models = latest.models }
            if first { self.updateActive() }
        }
    }

    func choose(_ m: ModelsEntry) { modelID = m.id; save(m.id, "model") }

    /// The model you picked, or the newest one from Anthropic, or simply the newest.
    var model: ModelsEntry? {
        models.first { $0.id == modelID } ?? models.first { $0.maker == "Anthropic" && $0.input > 0 } ?? models.first
    }

    var makers: [(name: String, models: [ModelsEntry])] {
        Dictionary(grouping: models.filter { $0.input > 0 || $0.output > 0 }, by: \.maker).map { ($0.key, $0.value) }
            .sorted { ($1.1.count, $0.0.lowercased()) < ($0.1.count, $1.0.lowercased()) }
    }

    // MARK: Counting

    func clear() { job += 1; counted = nil; trouble = nil; working = false }

    /// Only from the Paste button.
    func paste() {
        let board = NSPasteboard.general
        if let urls = board.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [URL], !urls.isEmpty { count(files: urls); return }
        guard let text = board.string(forType: .string) else { fail(.nothingCopied); return }
        count(text: text, source: "pasted text")
    }

    func count(text: String, source: String) {
        run { text.isEmpty ? .failure(.empty) : .success(Counted(source: source, estimate: TokenEstimate(text))) }
    }

    func count(files: [URL]) {
        guard let first = files.first else { return }
        run {
            var sum = TokenEstimate()
            for url in files {
                switch Self.read(url) {
                case .success(let text): sum = sum + TokenEstimate(text)
                case .failure(let why): return .failure(why)
                }
            }
            guard sum.scalars > 0 else { return .failure(.empty) }
            return .success(Counted(source: files.count == 1 ? first.lastPathComponent : "\(files.count) files", estimate: sum))
        }
    }

    func fail(_ why: Trouble) { trouble = why; working = false }

    private func run(_ work: @escaping () -> Result<Counted, Trouble>) {
        job += 1
        let mine = job
        working = true
        trouble = nil
        DispatchQueue.global(qos: .userInitiated).async {
            let result = work()
            DispatchQueue.main.async {
                // Something newer was dropped, or it was cleared, while this was being counted.
                guard mine == self.job else { return }
                self.working = false
                switch result {
                case .success(let c): self.counted = c
                case .failure(let why): self.trouble = why
                }
            }
        }
    }

    static func read(_ url: URL) -> Result<String, Trouble> {
        guard let info = try? url.resourceValues(forKeys: [.isDirectoryKey, .fileSizeKey]) else { return .failure(.unreadable) }
        if info.isDirectory == true { return .failure(.folder) }
        guard (info.fileSize ?? 0) <= 20 << 20 else { return .failure(.tooBig) }
        guard let data = try? Data(contentsOf: url) else { return .failure(.unreadable) }
        return text(data).map { .success($0) } ?? .failure(.notText)
    }

    /// UTF-8, or UTF-16 with its marker, or old Western text. Zero bytes mean it isn't text at all.
    static func text(_ data: Data) -> String? {
        if data.starts(with: [0xFF, 0xFE]) || data.starts(with: [0xFE, 0xFF]) { return String(data: data, encoding: .utf16) }
        if data.contains(0) { return nil }
        if let s = String(data: data, encoding: .utf8) { return s }
        // Pictures and archives without a zero byte are rare, but full of control characters.
        let odd = data.prefix(4096).filter { $0 < 0x20 && ![0x09, 0x0A, 0x0C, 0x0D, 0x1B].contains($0) }.count
        return odd * 50 > min(data.count, 4096) ? nil : String(data: data, encoding: .windowsCP1252)
    }

    /// Reads whatever was dropped: files first, else text.
    func drop(_ providers: [NSItemProvider]) -> Bool {
        let files = providers.filter { $0.hasItemConformingToTypeIdentifier(UTType.fileURL.identifier) }
        if !files.isEmpty {
            var urls: [URL] = []
            let group = DispatchGroup()
            for p in files.prefix(200) {
                group.enter()
                _ = p.loadObject(ofClass: URL.self) { url, _ in DispatchQueue.main.async { if let url { urls.append(url) }; group.leave() } }
            }
            group.notify(queue: .main) { urls.isEmpty ? self.fail(.unreadable) : self.count(files: urls) }
            return true
        }
        guard let p = providers.first(where: { $0.canLoadObject(ofClass: String.self) }) else { return false }
        _ = p.loadObject(ofClass: String.self) { text, _ in
            DispatchQueue.main.async { if let text { self.count(text: text, source: "dropped text") } else { self.fail(.unreadable) } }
        }
        return true
    }

    // MARK: What to say

    var tokens: Int? { counted.map { $0.estimate.tokens(maker: model?.maker ?? "") } }

    override func glance(at now: Date) -> Glance {
        guard let tokens else { return Glance(value: "", caption: working ? "counting" : trouble != nil ? "couldn't count that" : "count some text", art: .symbol("number")) }
        let cost = model.map { "tokens, \(ModelsPrice.cost($0.inputCost(tokens: tokens)))" }
        return Glance(value: Format.compact(tokens), caption: cost ?? "tokens, roughly")
    }

    override func loadSample() {
        models = [ModelsEntry(id: "anthropic/claude-opus-5.6", name: "Claude Opus 5.6", maker: "Anthropic", created: Date(), input: 4, output: 20, context: 1_000_000)]
        var text = ""
        for i in 0..<1240 { text += "Section \(i % 10): the quick brown fox jumps over the lazy dog.\n" }
        counted = Counted(source: "handbook.md", estimate: TokenEstimate(text))
    }
}

struct TokenCounterWidget: FeatureWidget {
    static let shared = TokenCounterStore.shared
    static let sample = TokenCounterStore.sample
    @ObservedObject var store: TokenCounterStore
    @State private var targeted = false

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Token Counter", "number") {
                if store.counted != nil {
                    HStack(spacing: 6) {
                        ActionChip("Paste") { store.paste() }
                        IconButton("xmark", "Clear") { store.clear() }
                    }
                }
            }
            if let counted = store.counted, store.trouble == nil { result(counted) } else { invite }
        }
        .contentShape(Rectangle())
        .onDrop(of: [.fileURL, .plainText], isTargeted: $targeted) { store.drop($0) }
        .overlay {
            if targeted, store.counted != nil {
                RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(Color.white.opacity(0.5), lineWidth: 1).padding(-6)
            }
        }
    }

    private var invite: some View {
        VStack(spacing: 9) {
            Text(store.working ? "Counting" : store.trouble?.text ?? "Drop text or files here")
                .font(G.bodyStrong).foregroundStyle(store.trouble == nil ? G.primary : G.alert).lineLimit(1)
            HStack(spacing: 8) {
                ActionChip("Paste", prominent: true) { store.paste() }
                ActionChip("Choose a file") { choose() }
            }
            Text("Counted on this Mac, never sent or saved").font(G.caption).foregroundStyle(G.secondary)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .background(RoundedRectangle(cornerRadius: 14, style: .continuous)
            .strokeBorder(Color.white.opacity(targeted ? 0.7 : 0.25), style: StrokeStyle(lineWidth: 1, dash: [4, 3])))
        .padding(.top, 9)
    }

    private func result(_ counted: TokenCounterStore.Counted) -> some View {
        let model = store.model, tokens = store.tokens ?? 0
        return HStack(alignment: .top, spacing: 18) {
            VStack(alignment: .leading, spacing: 1) {
                Spacer(minLength: 0)
                Text(TokenEstimate.rounded(tokens)).font(G.number(32)).lineLimit(1).minimumScaleFactor(0.6)
                Text("tokens, roughly").font(G.caption).foregroundStyle(G.secondary)
                Text(counted.source).font(G.caption).foregroundStyle(G.secondary).lineLimit(1).truncationMode(.middle)
                Spacer(minLength: 0)
            }
            .frame(width: 118, alignment: .leading)
            VStack(alignment: .leading, spacing: 0) {
                picker(model)
                if let model {
                    line(model.varies == true ? "As a prompt, varies by hour" : "As a prompt", ModelsPrice.cost(model.inputCost(tokens: tokens)))
                    line("Of its \(ModelsPrice.context(model.context)) context", share(tokens, model.context), alert: tokens > model.context && model.context > 0)
                    MeterBar(value: model.context > 0 ? Double(tokens) / Double(model.context) : 0, height: 3.5).padding(.top, 3)
                } else {
                    Text("Prices will appear once the model list loads.").font(G.caption).foregroundStyle(G.secondary).lineLimit(2).padding(.top, 4)
                }
                Spacer(minLength: 4)
                Text(counted.estimate.margin(maker: model?.maker ?? "").map { "A rough estimate, can be \($0)% off" } ?? "A guess, could be far off").font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
                    .help(counted.estimate.margin(maker: model?.maker ?? "") == nil ? "Emoji, symbols, codes and some scripts are split very differently by each maker."
                          : "Worked out from words, digits and punctuation. Each maker splits text its own way, so the exact count differs.")
            }
            .frame(maxWidth: .infinity, alignment: .leading)
        }
        .padding(.top, 10)
        .opacity(store.working ? 0.5 : 1)
    }

    private func line(_ title: String, _ value: String, alert: Bool = false) -> some View {
        HStack {
            Text(title).font(G.caption).foregroundStyle(G.secondary)
            Spacer(minLength: 4)
            Text(value).font(G.number(11.5)).foregroundStyle(alert ? G.alert : G.primary)
        }
        .lineLimit(1).frame(height: 18)
    }

    private func share(_ tokens: Int, _ context: Int) -> String {
        guard context > 0 else { return "unknown" }
        let v = Double(tokens) / Double(context) * 100
        if v > 100 { return "too long" }
        return v < 0.1 ? "<0.1%" : String(format: v < 10 ? "%.1f%%" : "%.0f%%", v)
    }

    private func picker(_ model: ModelsEntry?) -> some View {
        Menu {
            ForEach(store.makers, id: \.name) { maker in
                Menu(maker.name) { ForEach(maker.models) { m in Button("\(m.name)   \(m.priceText)") { store.choose(m) } } }
            }
        } label: {
            HStack(spacing: 4) {
                Text(model?.name ?? "No model list yet").font(G.bodyStrong).lineLimit(1)
                Image(systemName: "chevron.up.chevron.down").font(.system(size: 8, weight: .bold)).foregroundStyle(G.secondary)
                Spacer(minLength: 0)
            }
            .frame(height: 20).contentShape(Rectangle())
        }
        .menuStyle(.button).buttonStyle(.plain).menuIndicator(.hidden)
        .disabled(store.models.isEmpty)
        .help("Choose the model to price it for")
    }

    private func choose() {
        let panel = NSOpenPanel()
        panel.allowsMultipleSelection = true
        panel.canChooseDirectories = false
        panel.prompt = "Count"
        NSApp.activate(ignoringOtherApps: true)
        panel.begin { if $0 == .OK { store.count(files: panel.urls) } }
    }
}
