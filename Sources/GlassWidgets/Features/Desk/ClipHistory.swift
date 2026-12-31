import AppKit
import ImageIO
import SwiftUI
import UniformTypeIdentifiers

/// Watches the clipboard once the person has pressed Start. What was copied is never logged or sent
/// anywhere, and only kept in memory unless they choose otherwise.
final class ClipHistoryStore: FeatureStore, @unchecked Sendable {
    static let shared = ClipHistoryStore(.clipHistory)
    static let sample = ClipHistoryStore(.clipHistory, sample: true)

    enum Limit {
        static let items = 30
        static let text = 500_000            // characters
        static let picture = 8 << 20         // bytes
        static let raw = 256 << 20           // bytes, for pictures that arrive uncompressed
        static let pictures = 48 << 20       // bytes, all together
    }

    struct Item: Identifiable, Equatable, Codable {
        enum Kind: String, Codable { case text, link, picture, files }
        var id = UUID()
        var kind: Kind
        /// The text or link, or one file path per line.
        var text: String
        var date: Date
        var pinned = false
        /// The picture as it was copied. Never saved to disk.
        var data: Data?
        var type: String?
        /// Width and height of a picture.
        var pixels: [Int]?

        private enum CodingKeys: String, CodingKey { case id, kind, text, date, pinned }

        /// The same content, copied again.
        func same(as other: Item) -> Bool { kind == other.kind && text == other.text && data == other.data }

        var title: String {
            switch kind {
            case .text: return Self.oneLine(text)
            case .link:
                let short = text.range(of: "://").map { String(text[$0.upperBound...]) } ?? text
                return short.hasPrefix("www.") ? String(short.dropFirst(4)) : short
            case .picture: return pixels.map { "Picture, \($0[0]) × \($0[1])" } ?? "Picture"
            case .files:
                let names = text.split(separator: "\n").map { ($0 as NSString).lastPathComponent }
                return names.count > 1 ? "\(names[0]) and \(names.count - 1) more" : names.first ?? "File"
            }
        }

        var symbol: String {
            switch kind {
            case .text: return "text.alignleft"
            case .link: return "link"
            case .picture: return "photo"
            case .files: return "doc"
            }
        }

        static func oneLine(_ text: String) -> String {
            text.prefix(300).split(whereSeparator: \.isWhitespace).joined(separator: " ")
        }
    }

    enum Forget: String, Codable, CaseIterable {
        case hour, workday, day, week, never
        var title: String {
            switch self {
            case .hour: return "An hour"
            case .workday: return "8 hours"
            case .day: return "A day"
            case .week: return "A week"
            case .never: return "Never"
            }
        }
        var seconds: TimeInterval {
            switch self {
            case .hour: return 3600
            case .workday: return 8 * 3600
            case .day: return 86_400
            case .week: return 7 * 86_400
            case .never: return .infinity
            }
        }
    }

    /// Whether macOS lets this app read what other apps copied.
    enum Access { case allowed, notAsked, asksEveryTime, denied }

    @Published private(set) var started = false
    @Published private(set) var paused = false
    @Published private(set) var access: Access = .allowed
    @Published private(set) var items: [Item] = []
    @Published private(set) var remembers = false
    @Published private(set) var forget: Forget = .day

    private let board: NSPasteboard
    private var seen = 0
    private var timer: Timer?
    private var pruned = Date.distantPast
    private var pictures: [UUID: NSImage] = [:]
    private let disk = DispatchQueue(label: "GlassWidgets.clipHistory", qos: .utility)
    private var saving: DispatchWorkItem?
    /// Apps that were in front at any time since the last look.
    private var recentApps: Set<String> = []
    private var appObserver: NSObjectProtocol?

    override init(_ kind: WidgetKind, sample: Bool = false) {
        board = .general
        super.init(kind, sample: sample)
        guard !sample else { return }
        started = load("started") ?? false
        paused = load("paused") ?? false
        remembers = load("remembers") ?? false
        forget = load("forget") ?? .day
    }

    #if DEBUG
    /// A store on a pasteboard of its own, for tests that must not touch the real one.
    init(testing board: NSPasteboard) {
        self.board = board
        super.init(.clipHistory, sample: true)
        items = []
        started = true
        seen = board.changeCount
    }
    #endif

    /// A timer of its own does the watching: NSPasteboard belongs on the main thread.
    override var interval: TimeInterval { .infinity }
    /// People copy while other windows cover the desktop.
    override var runsWhenCovered: Bool { started }

    var watching: Bool { started && !paused && access == .allowed }

    override func activeChanged(_ active: Bool) {
        if active {
            // Whatever was copied before now isn't this widget's business.
            seen = board.changeCount
            if remembers, items.isEmpty { recall() }
            prune()
            access = currentAccess()
        } else if !enabled {
            // The widget was removed: nothing stays behind, and adding it again starts with Start.
            items = []
            pictures = [:]
            started = false
            remembers = false
            save(false, "started")
            save(false, "remembers")
            deleteFile()
        }
        setTimer(active)
    }

    private func recall() {
        disk.async {
            let kept = Self.read(from: Self.file)
            self.publish {
                guard self.remembers, !kept.isEmpty else { return }
                self.items = Self.trimmed(self.items + kept.filter { old in !self.items.contains { $0.same(as: old) } })
                self.prune()
            }
        }
    }

    private func setTimer(_ on: Bool) {
        timer?.invalidate()
        timer = nil
        if let appObserver { NSWorkspace.shared.notificationCenter.removeObserver(appObserver) }
        appObserver = nil
        guard on, started else { return }
        if watching {
            recentApps = Self.frontApp
            appObserver = NSWorkspace.shared.notificationCenter.addObserver(forName: NSWorkspace.didActivateApplicationNotification, object: nil, queue: .main) { [weak self] note in
                guard let app = note.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication, let id = app.bundleIdentifier else { return }
                self?.recentApps.insert(id)
            }
        }
        let every = watching ? 0.8 : 10
        let t = Timer(timeInterval: every, repeats: true) { [weak self] _ in self?.tick() }
        t.tolerance = every * 0.25
        RunLoop.main.add(t, forMode: .common)
        timer = t
    }

    private static var frontApp: Set<String> { Set([NSWorkspace.shared.frontmostApplication?.bundleIdentifier].compactMap { $0 }) }

    private func tick() {
        if Date().timeIntervalSince(pruned) > 60 { prune() }
        if watching {
            // The copy may come from an app that was left again since the last look.
            let front = Self.frontApp, apps = recentApps.union(front)
            recentApps = front
            check(from: apps)
        } else if !paused { updateAccess() }
    }

    // MARK: Reading the clipboard (main thread)

    /// Asking for the change count is free and private. Contents are only read after it changed.
    func check(from apps: Set<String>) {
        let count = board.changeCount
        guard count != seen else { return }
        seen = count
        let types = board.types ?? []
        guard Self.mayKeep(types: types.map(\.rawValue), from: apps) else { return }
        if !isSample { updateAccess() }
        guard watching else { return }
        if types.contains(Self.source), let app = board.string(forType: Self.source), !Self.mayKeep(types: [], from: [app]) { return }
        if let item = capture(types) { add(item) }
        if !isSample { updateAccess() }
    }

    private func capture(_ types: [NSPasteboard.PasteboardType]) -> Item? {
        if types.contains(.fileURL) {
            let paths = (board.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [URL] ?? []).map(\.path)
            guard !paths.isEmpty, paths.count <= 200 else { return nil }
            return Item(kind: .files, text: paths.joined(separator: "\n"), date: Date())
        }
        if types.contains(.string) {
            guard let text = board.string(forType: .string), text.utf16.count <= Limit.text, text.contains(where: { !$0.isWhitespace }) else { return nil }
            let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
            return Self.isLink(trimmed) ? Item(kind: .link, text: trimmed, date: Date()) : Item(kind: .text, text: text, date: Date())
        }
        if types.contains(.png) { return board.data(forType: .png).flatMap { Self.picture(png: $0) } }
        if types.contains(.tiff), let data = board.data(forType: .tiff), data.count <= Limit.raw {
            // Usually not compressed at all, and packing it takes a moment.
            let date = Date()
            disk.async {
                guard let png = Self.packed(data), let item = Self.picture(png: png, date: date) else { return }
                self.publish { if self.watching { self.add(item) } }
            }
        }
        return nil
    }

    static func picture(png data: Data, date: Date = Date()) -> Item? {
        guard data.count <= Limit.picture, let source = CGImageSourceCreateWithData(data as CFData, nil),
              let p = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let w = p[kCGImagePropertyPixelWidth] as? Int, let h = p[kCGImagePropertyPixelHeight] as? Int else { return nil }
        return Item(kind: .picture, text: "", date: date, data: data, type: NSPasteboard.PasteboardType.png.rawValue, pixels: [w, h])
    }

    /// Any picture as PNG.
    static func packed(_ data: Data) -> Data? {
        let out = NSMutableData()
        guard let source = CGImageSourceCreateWithData(data as CFData, nil),
              let to = CGImageDestinationCreateWithData(out, UTType.png.identifier as CFString, 1, nil) else { return nil }
        CGImageDestinationAddImageFromSource(to, source, 0, nil)
        return CGImageDestinationFinalize(to) ? out as Data : nil
    }

    static func isLink(_ text: String) -> Bool {
        guard text.count < 4000, !text.contains(where: \.isWhitespace), let url = URL(string: text), let scheme = url.scheme?.lowercased() else { return false }
        return ["http", "https"].contains(scheme) && url.host?.isEmpty == false
    }

    /// False for passwords and for things nobody meant to copy (nspasteboard.org), and for copies
    /// from another device: fetching those can hold up this app for seconds.
    static func mayKeep(types: [String], from apps: Set<String>) -> Bool {
        let marked = types.contains { t in
            (t.hasPrefix("org.nspasteboard.") && t != "org.nspasteboard.source") || privateTypes.contains(t)
        }
        if marked { return false }
        return !apps.contains { app in passwordApps.contains { app.lowercased().contains($0) } }
    }

    /// Where some apps say which app a copy came from.
    private static let source = NSPasteboard.PasteboardType("org.nspasteboard.source")

    private static let privateTypes: Set<String> = [
        "com.agilebits.onepassword", "de.petermaurer.TransientPasteboardType", "com.typeit4me.clipping", "Pasteboard generator type",
        "com.apple.is-remote-clipboard",
    ]

    /// Parts of the bundle ids of password managers.
    static let passwordApps = [
        "1password", "onepassword", "bitwarden", "lastpass", "dashlane", "keepass", "enpass", "nordpass", "proton.pass", "roboform", "strongbox",
        "macpass", "keepersecurity", "callpod", "com.apple.passwords", "com.apple.keychainaccess", "outercorner.secrets", "stickypassword", "authenticator",
    ]

    private func add(_ item: Item) {
        var item = item
        if let old = items.firstIndex(where: { $0.same(as: item) }) {
            item.id = items[old].id
            item.pinned = items[old].pinned
            items.remove(at: old)
        }
        items = Self.trimmed([item] + items)
        changed()
    }

    /// Keeps every pinned item, then the newest up to the limits.
    static func trimmed(_ items: [Item]) -> [Item] {
        var count = items.filter(\.pinned).count, bytes = items.filter(\.pinned).reduce(0) { $0 + ($1.data?.count ?? 0) }
        return items.filter { item in
            if item.pinned { return true }
            let size = item.data?.count ?? 0
            guard count < Limit.items, bytes + size <= Limit.pictures else { return false }
            count += 1
            bytes += size
            return true
        }
    }

    private func prune() {
        pruned = Date()
        let kept = Self.kept(items, forget: forget, at: pruned)
        guard kept.count != items.count else { return }
        items = kept
        changed()
    }

    static func kept(_ items: [Item], forget: Forget, at now: Date) -> [Item] {
        items.filter { $0.pinned || now.timeIntervalSince($0.date) < forget.seconds }
    }

    private func changed() {
        let ids = Set(items.map(\.id))
        pictures = pictures.filter { ids.contains($0.key) }
        guard remembers, !isSample else { return }
        saving?.cancel()
        let now = items
        let work = DispatchWorkItem { Self.write(now, to: Self.file) }
        saving = work
        disk.asyncAfter(deadline: .now() + 0.3, execute: work)
    }

    // MARK: macOS's own switch

    private func currentAccess() -> Access {
        guard #available(macOS 15.4, *) else { return .allowed }
        switch NSPasteboard.general.accessBehavior {
        case .alwaysDeny: return .denied
        case .ask: return .asksEveryTime
        case .alwaysAllow: return .allowed
        // macOS may ask at the first read. It didn't if one went through and this is still the answer.
        default: return load("readFreely") == true ? .allowed : .notAsked
        }
    }

    /// Reads something once, inside a click, so that if macOS asks, the person knows why. What it
    /// reads is thrown away: it was copied before Start, maybe from a password manager.
    private func tryReading() {
        guard currentAccess() == .notAsked, let types = board.types, !types.isEmpty, Self.mayKeep(types: types.map(\.rawValue), from: []),
              board.data(forType: types.contains(.string) ? .string : types[0]) != nil else { return }
        if currentAccess() == .notAsked { save(true, "readFreely") }
    }

    private func updateAccess() {
        let now = currentAccess()
        guard now != access else { return }
        let was = access
        access = now
        // Copies made while it was off stay unread.
        if was != .allowed { seen = board.changeCount }
        setTimer(active)
    }

    func openSettings() { PrivacyPane.open("Privacy_Pasteboard") }

    // MARK: Actions (main thread)

    /// Keeps what's copied from now on.
    func begin() {
        guard !isSample else { return }
        started = true
        paused = false
        save(true, "started")
        save(false, "paused")
        tryReading()
        access = currentAccess()
        seen = board.changeCount
        updateActive()
        setTimer(active)
    }

    func setPaused(_ new: Bool) {
        guard !isSample else { return }
        paused = new
        save(new, "paused")
        seen = board.changeCount
        setTimer(active)
    }

    func copy(_ item: Item) {
        guard let i = items.firstIndex(where: { $0.id == item.id }) else { return }
        let entry = NSPasteboardItem()
        board.clearContents()
        switch item.kind {
        case .text: entry.setString(item.text, forType: .string)
        case .link:
            entry.setString(item.text, forType: .string)
            entry.setString(item.text, forType: .URL)
        case .picture: entry.setData(item.data ?? Data(), forType: .init(item.type ?? NSPasteboard.PasteboardType.png.rawValue))
        case .files: break
        }
        if item.kind == .files {
            board.writeObjects(item.text.split(separator: "\n").map { URL(fileURLWithPath: String($0)) as NSURL })
        } else {
            board.writeObjects([entry])
        }
        seen = board.changeCount
        var moved = items.remove(at: i)
        moved.date = Date()
        items.insert(moved, at: 0)
        changed()
    }

    func togglePin(_ item: Item) {
        guard let i = items.firstIndex(where: { $0.id == item.id }) else { return }
        items[i].pinned.toggle()
        items = Self.trimmed(items)
        changed()
    }

    func remove(_ item: Item) {
        items.removeAll { $0.id == item.id }
        changed()
    }

    func clear(pinnedToo: Bool = false) {
        items = pinnedToo ? [] : items.filter(\.pinned)
        changed()
    }

    func setRemembers(_ on: Bool) {
        remembers = on
        save(on, "remembers")
        if on { changed() } else { deleteFile() }
    }

    private func deleteFile() {
        saving?.cancel()
        disk.async { try? FileManager.default.removeItem(at: Self.file) }
    }

    func setForget(_ new: Forget) {
        forget = new
        save(new, "forget")
        prune()
    }

    // MARK: Kept file

    private static var file: URL { AppEnv.supportDirectory.appendingPathComponent("clipboard-history.json") }

    /// Pictures are left out. Only this user's account can read the file.
    static func write(_ items: [Item], to file: URL) {
        let words = items.filter { $0.kind != .picture }
        guard let data = try? JSONEncoder().encode(words) else { return }
        // Written next to it with the right permissions from the start, then swapped in.
        var fresh = file.deletingLastPathComponent().appendingPathComponent(".\(file.lastPathComponent).new")
        try? FileManager.default.removeItem(at: fresh)
        guard FileManager.default.createFile(atPath: fresh.path, contents: data, attributes: [.posixPermissions: 0o600]) else { return }
        // A backup would keep copies long after they were to be forgotten.
        var values = URLResourceValues()
        values.isExcludedFromBackup = true
        try? fresh.setResourceValues(values)
        if rename(fresh.path, file.path) != 0 { try? FileManager.default.removeItem(at: fresh) }
    }

    static func read(from file: URL) -> [Item] {
        (try? Data(contentsOf: file)).flatMap { try? JSONDecoder().decode([Item].self, from: $0) } ?? []
    }

    /// A small version of a copied picture, made once.
    func picture(_ item: Item) -> NSImage? {
        if let made = pictures[item.id] { return made }
        guard let data = item.data, let source = CGImageSourceCreateWithData(data as CFData, nil),
              let image = CGImageSourceCreateThumbnailAtIndex(source, 0, [kCGImageSourceCreateThumbnailFromImageAlways: true,
                                                                         kCGImageSourceThumbnailMaxPixelSize: 64] as CFDictionary) else { return nil }
        let small = NSImage(cgImage: image, size: NSSize(width: image.width, height: image.height))
        pictures[item.id] = small
        return small
    }

    // MARK: Simple look

    override func glance(at now: Date) -> Glance {
        if !started { return Glance(value: "", caption: "tap to start", art: .symbol("list.clipboard")) }
        if access == .notAsked { return Glance(value: "", caption: "tap to start", art: .symbol("list.clipboard")) }
        if access != .allowed { return Glance(value: "", caption: "needs permission", art: .symbol("hand.raised")) }
        if paused { return Glance(value: "", caption: "paused", art: .symbol("pause.circle")) }
        if items.isEmpty { return Glance(value: "", caption: "nothing copied yet", art: .symbol("list.clipboard")) }
        // What was copied stays out of a widget anyone can glance at.
        return Glance(value: "\(items.count)", caption: items.count == 1 ? "copy kept" : "copies kept", art: .dots(on: min(items.count, 30) * 10 / 30, of: 10))
    }

    override func loadSample() {
        started = true
        let now = Date()
        func item(_ kind: Item.Kind, _ text: String, _ minutes: Double, pinned: Bool = false) -> Item {
            Item(kind: kind, text: text, date: now.addingTimeInterval(-minutes * 60), pinned: pinned)
        }
        items = [
            item(.text, "Thanks, Thursday at 3 works for me", 0),
            item(.link, "https://developer.apple.com/design/human-interface-guidelines", 6),
            item(.text, "npm run build", 9),
            item(.files, "/Sample/Budget 2027.numbers", 24),
            item(.text, "Dear Maya, thank you for the lovely flowers", 41),
            item(.text, "hello@example.com", 300, pinned: true),
            item(.text, "Order 48-2210", 900, pinned: true),
        ]
    }
}

struct ClipHistoryWidget: FeatureWidget {
    static let shared = ClipHistoryStore.shared
    static let sample = ClipHistoryStore.sample
    static var options: AnyView? { AnyView(ClipHistoryOptions(store: .shared)) }
    @ObservedObject var store: ClipHistoryStore
    @State private var page = 0
    @State private var searching = false
    @State private var query = ""
    @State private var copied: UUID?
    @FocusState private var focused: Bool

    /// Header, then this many lines of 20 points.
    private static let lines = 5, pinsShown = 3

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            if !store.started {
                WidgetHeader("Clipboard History", "list.clipboard")
                SetupHint("Keeps your last 30 copies on this Mac\(store.remembers ? "" : ", and forgets them when you quit"). Skips password managers. macOS may ask you to allow it.",
                          button: "Start") { store.begin() }
            } else if store.access == .notAsked {
                WidgetHeader("Clipboard History", "list.clipboard")
                SetupHint("Copy any text first, then press Start. macOS may ask if this app can see what you copy.", button: "Start") { store.begin() }
            } else if store.access != .allowed {
                WidgetHeader("Clipboard History", "list.clipboard")
                SetupHint(store.access == .denied ? "macOS isn't letting this app see what you copy. Allow it under Paste from Other Apps."
                          : "macOS would ask you every time you copy something. To stop that, allow this app under Paste from Other Apps.",
                          button: "Open Settings") { store.openSettings() }
            } else {
                list
            }
        }
    }

    @ViewBuilder private var list: some View {
        let pins = Array(store.items.filter(\.pinned).prefix(Self.pinsShown)), pinned = Set(pins.map(\.id))
        let found = searching && !query.isEmpty ? store.items.filter { $0.title.localizedCaseInsensitiveContains(query) || $0.text.localizedCaseInsensitiveContains(query) }
            : store.items.filter { !pinned.contains($0.id) }
        let showPins = !pins.isEmpty && !searching
        let rows = Self.lines - (showPins ? 1 : 0) - (searching ? 1 : 0)
        WidgetHeader("Clipboard History", "list.clipboard") {
            HStack(spacing: 0) {
                DeskPager(page: $page, pages: DeskPager.pages(found.count, per: rows))
                IconButton(searching ? "xmark" : "magnifyingglass", searching ? "Close search" : "Search", size: 9.5) {
                    searching.toggle(); query = ""; page = 0; focused = searching
                }
                IconButton(store.paused ? "play.fill" : "pause.fill", store.paused ? "Keep copies again" : "Pause", size: 9.5) { store.setPaused(!store.paused) }
                if !store.items.isEmpty, !searching {
                    // Pinned copies stay, until they're all that's left.
                    let onlyPins = store.items.allSatisfy(\.pinned)
                    ConfirmChip("Clear", confirm: onlyPins ? "Clear pins?" : showPins ? "Clear unpinned?" : "Clear all?") { store.clear(pinnedToo: onlyPins); page = 0 }
                        .id(onlyPins).padding(.leading, 4)
                }
            }
        }
        .padding(.bottom, 6)
        if searching {
            TextField("", text: $query, prompt: Text("Search your copies").foregroundStyle(G.tertiary))
                .focused($focused).widgetField(focused: focused).frame(height: 20).padding(.bottom, 2)
                .onChange(of: query) { page = 0 }
        }
        if showPins {
            HStack(spacing: 6) { ForEach(pins) { pin($0) } }.frame(height: 20).padding(.bottom, 2)
        }
        if found.isEmpty {
            Text(emptyText(pins: showPins)).font(G.body).foregroundStyle(G.secondary).frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
        } else {
            VStack(spacing: 2) { ForEach(DeskPager.slice(found, page: page, per: rows)) { row($0) } }
            Spacer(minLength: 0)
        }
    }

    private func emptyText(pins: Bool) -> String {
        if searching, !query.isEmpty { return "Nothing you copied matches that." }
        if store.paused { return "Paused. Nothing you copy is being kept." }
        return pins ? "Your next copy shows up here." : "Copy something and it shows up here."
    }

    private func pin(_ item: ClipHistoryStore.Item) -> some View {
        HStack(spacing: 4) {
            Button { store.togglePin(item) } label: {
                Image(systemName: "pin.fill").font(.system(size: 8, weight: .semibold)).foregroundStyle(G.secondary).frame(width: 14, height: 18).contentShape(Rectangle())
            }
            .buttonStyle(.plain).help("Unpin").accessibilityLabel("Unpin")
            Button { copy(item) } label: {
                Text(copied == item.id ? "Copied" : item.title).font(.system(size: 10.5, weight: .semibold)).lineLimit(1)
                    .frame(maxWidth: .infinity, alignment: .leading).contentShape(Rectangle())
            }
            .buttonStyle(.plain).help("Copy again")
        }
        .padding(.leading, 4).padding(.trailing, 8)
        .frame(height: 18)
        .frame(maxWidth: 160)
        .background(Capsule().fill(G.chip))
    }

    private func row(_ item: ClipHistoryStore.Item) -> some View {
        WidgetRow(item.title, mark: .symbol(item.symbol), strong: false, action: { copy(item) }) {
            HStack(spacing: 0) {
                if let image = item.kind == .picture ? store.picture(item) : nil {
                    Image(nsImage: image).resizable().aspectRatio(contentMode: .fill).frame(width: 28, height: 18)
                        .clipShape(RoundedRectangle(cornerRadius: 4, style: .continuous)).padding(.trailing, 6)
                }
                Text(copied == item.id ? "Copied" : DateText.short(item.date)).font(G.number(10.5, weight: .medium)).foregroundStyle(G.secondary)
                    .padding(.trailing, 4)
                IconButton(item.pinned ? "pin.fill" : "pin", item.pinned ? "Unpin" : "Pin", size: 9) { store.togglePin(item) }
                IconButton("xmark", "Forget this one", size: 8.5) { store.remove(item) }
            }
        }
        .help("Click to copy again")
    }

    private func copy(_ item: ClipHistoryStore.Item) {
        guard !store.isSample else { return }
        store.copy(item)
        copied = item.id
        page = 0
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { if copied == item.id { copied = nil } }
    }
}

private struct ClipHistoryOptions: View {
    @ObservedObject var store: ClipHistoryStore
    @State private var sure = false

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Toggle("Keep what I copy", isOn: Binding(get: { store.started && !store.paused }, set: { on in
                if !on { store.setPaused(true) } else if store.started { store.setPaused(false) } else { store.begin() }
            }))
            Picker("Forget after", selection: Binding(get: { store.forget }, set: { store.setForget($0) })) {
                ForEach(ClipHistoryStore.Forget.allCases, id: \.self) { Text($0.title).tag($0) }
            }
            Toggle("Remember after quitting", isOn: Binding(get: { store.remembers }, set: { store.setRemembers($0) }))
            DeskNote(store.remembers ? "Text, links and file names are saved in a file only your account on this Mac can read. It isn't encrypted. Pictures aren't saved."
                     : "Your copies, pinned ones too, are only in memory and are gone when Glass Widgets quits.")
            DeskNote("Skipped: anything marked private, copies made in password manager apps, copies from your iPhone or iPad, and pictures over 8 MB. A password copied from a browser or a web page can't be told apart, so pause first or forget it after.")
            Button(sure ? "Click again to forget everything" : "Forget everything") {
                if sure { store.clear(pinnedToo: true) }
                sure.toggle()
                DispatchQueue.main.asyncAfter(deadline: .now() + 3) { sure = false }
            }
            .disabled(store.items.isEmpty)
        }
        .font(.system(size: 12.5))
    }
}
