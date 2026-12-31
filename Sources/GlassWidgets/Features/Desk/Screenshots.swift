import AppKit
import ImageIO
import Quartz
import SwiftUI
import UniformTypeIdentifiers

final class ScreenshotsStore: FeatureStore, @unchecked Sendable {
    static let shared = ScreenshotsStore(.screenshots)
    static let sample = ScreenshotsStore(.screenshots, sample: true)
    static let limit = 24

    struct Shot: Identifiable, Equatable {
        var url: URL
        var created: Date
        /// With the date, tells this file from a new one with the same name.
        var inode: UInt64
        var id: String { "\(inode) \(url.path)" }
    }

    enum Status: Equatable { case off, loading, denied, missing, moved, ready }

    @Published private(set) var status: Status = .off
    @Published private(set) var shots: [Shot] = []
    @Published private(set) var thumbnails: [Shot.ID: NSImage] = [:]
    @Published private(set) var problem: String?
    /// The newest one cut to a square, for the simple look.
    private var square: (id: Shot.ID, image: NSImage)?
    /// macOS is set to put screenshots on the clipboard, or in another app, without saving a file.
    @Published private(set) var savesNoFiles = false

    private let queue = DispatchQueue(label: "GlassWidgets.screenshots", qos: .utility)
    // Used on `queue` only.
    private var watcher: DispatchSourceFileSystemObject?
    private var watched: URL?
    private var watching = false

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        guard !sample else { return }
        if load("started") == true { status = .loading }
    }

    /// The folder is watched. This only catches the person choosing another folder for screenshots.
    override var interval: TimeInterval { status == .off ? .infinity : 120 }

    override func activeChanged(_ active: Bool) {
        queue.async {
            self.watching = active
            if !active { self.watch(nil) }
        }
        if active { refreshNow() }
    }

    /// The folder is usually the Desktop, which macOS asks about the first time. Main thread, from a button.
    func begin() {
        guard !isSample else { return }
        save(true, "started")
        save(Self.folder().path, "folder")
        status = .loading
        updateActive()
        refreshNow()
    }

    func stop() {
        save(false, "started")
        status = .off
        shots = []
        thumbnails = [:]
        updateActive()
        queue.async { self.watch(nil) }
    }

    override func refresh() async {
        guard await MainActor.run(body: { self.status }) != .off else { return }
        let folder = Self.folder()
        // macOS may ask before it opens another folder, so that takes another click.
        guard folder.path == load("folder") else { stopped(.moved); return }
        let noFiles = Self.savesNoFiles()
        let found: [Shot]
        do {
            found = try Self.find(in: folder, limit: Self.limit)
        } catch {
            let code = (error as NSError).code
            stopped(code == NSFileReadNoPermissionError ? .denied : .missing)
            return
        }
        queue.async { if self.watching { self.watch(folder) } }

        let known = await MainActor.run { self.thumbnails }
        publish {
            guard self.status != .off else { return }
            if self.savesNoFiles != noFiles { self.savesNoFiles = noFiles }
            if self.shots != found { self.shots = found }
            if self.status != .ready { self.status = .ready }
        }
        // Newest first, a page at a time, so the ones in view come quickly.
        var thumbs = known.filter { entry in found.contains { $0.id == entry.key } }
        if thumbs.count != known.count { let kept = thumbs; publish { self.thumbnails = kept } }
        let missing = found.filter { thumbs[$0.id] == nil }
        for start in stride(from: 0, to: missing.count, by: 4) {
            let batch = missing[start..<min(start + 4, missing.count)]
            var made = false
            for shot in batch { if let image = Self.thumbnail(shot.url) { thumbs[shot.id] = image; made = true } }
            let now = thumbs
            if made { publish { if self.status == .ready { self.thumbnails = now } } }
        }
    }

    private func stopped(_ why: Status) {
        queue.async { self.watch(nil) }
        publish { if self.status != .off { self.status = why; self.shots = []; self.thumbnails = [:] } }
    }

    /// On `queue`.
    private func watch(_ folder: URL?) {
        guard folder != watched || (folder != nil && watcher == nil) else { return }
        watcher?.cancel()
        watcher = nil
        watched = folder
        guard let folder else { return }
        let fd = Darwin.open(folder.path, O_EVTONLY)
        guard fd >= 0 else { watched = nil; return }
        let source = DispatchSource.makeFileSystemObjectSource(fileDescriptor: fd, eventMask: [.write, .delete, .rename], queue: queue)
        var waiting = false
        source.setEventHandler { [weak self] in
            guard let self, !waiting else { return }
            waiting = true
            // macOS writes a screenshot under a hidden name first; a moment later it's all there.
            self.queue.asyncAfter(deadline: .now() + 0.4) { waiting = false; self.refreshNow() }
        }
        source.setCancelHandler { close(fd) }
        source.resume()
        watcher = source
    }

    // MARK: Finding screenshots

    private static func setting(_ key: String) -> String? {
        CFPreferencesAppSynchronize("com.apple.screencapture" as CFString)
        return CFPreferencesCopyAppValue(key as CFString, "com.apple.screencapture" as CFString) as? String
    }

    static func folder() -> URL {
        if let path = setting("location"), !path.isEmpty { return URL(fileURLWithPath: (path as NSString).expandingTildeInPath, isDirectory: true) }
        return FileManager.default.urls(for: .desktopDirectory, in: .userDomainMask)[0]
    }

    private static func savesNoFiles() -> Bool {
        guard let target = setting("target-screenshot") ?? setting("target") else { return false }
        return target != "file"
    }

    static func find(in folder: URL, limit: Int) throws -> [Shot] {
        let keys: [URLResourceKey] = [.creationDateKey, .isRegularFileKey]
        let prefix = setting("name")
        let files = try FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: keys, options: [.skipsHiddenFiles])
        let images = files.compactMap { url -> (URL, Date)? in
            guard let type = UTType(filenameExtension: url.pathExtension), type.conforms(to: .image) || type.conforms(to: .pdf),
                  let v = try? url.resourceValues(forKeys: Set(keys)), v.isRegularFile == true, let date = v.creationDate else { return nil }
            return (url, date)
        }
        var shots: [Shot] = []
        for (url, date) in images.sorted(by: { $0.1 > $1.1 }) where isScreenshot(url, prefix: prefix) {
            guard let inode = inode(url) else { continue }
            shots.append(Shot(url: url, created: date, inode: inode))
            if shots.count == limit { break }
        }
        return shots
    }

    private static func inode(_ url: URL) -> UInt64? {
        var s = stat()
        return lstat(url.path, &s) == 0 ? UInt64(s.st_ino) : nil
    }

    /// macOS marks its own screenshots; the name helps with other tools and files that lost the mark.
    static func isScreenshot(_ url: URL, prefix: String? = nil) -> Bool {
        var buffer = [UInt8](repeating: 0, count: 256)
        let n = getxattr(url.path, "com.apple.metadata:kMDItemIsScreenCapture", &buffer, buffer.count, 0, XATTR_NOFOLLOW)
        if n > 0, let value = try? PropertyListSerialization.propertyList(from: Data(buffer.prefix(n)), format: nil) as? NSNumber { return value.boolValue }
        let name = url.lastPathComponent
        if let prefix, !prefix.isEmpty, name.hasPrefix(prefix) { return true }
        return names.contains { name.range(of: $0, options: [.caseInsensitive, .anchored]) != nil }
    }

    private static let names = [
        "Screenshot", "Screen Shot", "CleanShot", "SCR-", "Bildschirmfoto", "Capture d\u{2019}\u{E9}cran", "Capture d'\u{E9}cran", "Captura de pantalla",
        "Captura de Tela", "Captura de ecr\u{E3}", "Schermata", "Schermafbeelding", "Sk\u{E4}rmavbild", "Sk\u{E6}rmbillede", "Skjermbilde",
        "スクリーンショット", "截屏", "截圖", "스크린샷", "Снимок экрана",
    ]

    private static func thumbnail(_ url: URL) -> NSImage? {
        // A file that only lives in iCloud would be downloaded just to draw it.
        var s = stat()
        guard lstat(url.path, &s) == 0, s.st_flags & UInt32(SF_DATALESS) == 0 else { return nil }
        let options: [CFString: Any] = [kCGImageSourceCreateThumbnailFromImageAlways: true, kCGImageSourceThumbnailMaxPixelSize: 360,
                                        kCGImageSourceCreateThumbnailWithTransform: true, kCGImageSourceShouldCacheImmediately: true]
        guard let source = CGImageSourceCreateWithURL(url as CFURL, [kCGImageSourceShouldCache: false] as CFDictionary),
              let image = CGImageSourceCreateThumbnailAtIndex(source, 0, options as CFDictionary) else { return nil }
        return NSImage(cgImage: image, size: NSSize(width: image.width, height: image.height))
    }

    // MARK: Actions (main thread)

    /// Copies the picture and the file, so it pastes into a chat, a document or Finder.
    func copy(_ shot: Shot, then done: @escaping () -> Void = {}) {
        guard !isSample else { return }
        Task.detached(priority: .userInitiated) {
            let png = Self.png(shot.url)
            self.publish {
                guard let png else { self.tell("Couldn't read that screenshot"); return }
                let item = NSPasteboardItem()
                item.setString(shot.url.absoluteString, forType: .fileURL)
                item.setData(png, forType: .png)
                NSPasteboard.general.clearContents()
                NSPasteboard.general.writeObjects([item])
                done()
            }
        }
    }

    private static func png(_ url: URL) -> Data? {
        if url.pathExtension.lowercased() == "png" { return try? Data(contentsOf: url) }
        guard let source = CGImageSourceCreateWithURL(url as CFURL, nil), let image = CGImageSourceCreateImageAtIndex(source, 0, nil) else { return nil }
        let data = NSMutableData()
        guard let out = CGImageDestinationCreateWithData(data, UTType.png.identifier as CFString, 1, nil) else { return nil }
        CGImageDestinationAddImage(out, image, nil)
        return CGImageDestinationFinalize(out) ? data as Data : nil
    }

    func open(_ shot: Shot) {
        guard !isSample else { return }
        if !NSWorkspace.shared.open(shot.url) { tell("Couldn't open that screenshot") }
    }

    func reveal(_ shot: Shot) { if !isSample { OpenIn.finder(shot.url.path) } }

    func quickLook(_ shot: Shot) { if !isSample { ScreenshotsQuickLook.show(shot.url) } }

    func trash(_ shot: Shot) {
        guard !isSample else { return }
        Task.detached(priority: .userInitiated) {
            let ok = Self.moveToTrash(shot)
            self.publish {
                if ok { self.shots.removeAll { $0.id == shot.id } } else { self.tell("Couldn't move it to the Trash") }
            }
            self.refreshNow()
        }
    }

    /// Only if it's still the very file that was shown.
    static func moveToTrash(_ shot: Shot) -> Bool {
        let created = try? URL(fileURLWithPath: shot.url.path).resourceValues(forKeys: [.creationDateKey]).creationDate
        guard inode(shot.url) == shot.inode, created == shot.created else { return false }
        return (try? FileManager.default.trashItem(at: shot.url, resultingItemURL: nil)) != nil
    }

    private func tell(_ text: String) {
        problem = text
        DispatchQueue.main.asyncAfter(deadline: .now() + 4) { if self.problem == text { self.problem = nil } }
    }

    // MARK: Simple look

    static func age(_ shot: Shot, at now: Date) -> String {
        let s = DateText.short(shot.created, from: now)
        return s == "now" ? "just now" : "\(s) ago"
    }

    override func glance(at now: Date) -> Glance {
        switch status {
        case .off: return Glance(value: "", caption: "show screenshots", art: .symbol("photo.on.rectangle.angled"))
        case .denied: return Glance(value: "", caption: "no folder access", art: .symbol("folder.badge.questionmark"))
        case .missing: return Glance(value: "", caption: "folder is missing", art: .symbol("folder.badge.questionmark"))
        case .moved: return Glance(value: "", caption: "folder changed", art: .symbol("folder"))
        case .loading: return Glance(value: "", caption: "one moment", art: .symbol("photo.on.rectangle.angled"))
        case .ready:
            guard let newest = shots.first else { return Glance(value: "", caption: "no screenshots", art: .symbol("photo.on.rectangle.angled")) }
            return Glance(value: "", caption: Self.age(newest, at: now), art: squared(newest).map { .image($0) } ?? .symbol("photo"))
        }
    }

    private func squared(_ shot: Shot) -> NSImage? {
        if let square, square.id == shot.id { return square.image }
        guard let image = thumbnails[shot.id] else { return nil }
        let side = min(image.size.width, image.size.height)
        let part = NSRect(x: (image.size.width - side) / 2, y: (image.size.height - side) / 2, width: side, height: side)
        let made = NSImage(size: NSSize(width: 164, height: 164), flipped: false) { rect in
            image.draw(in: rect, from: part, operation: .copy, fraction: 1)
            return true
        }
        square = (shot.id, made)
        return made
    }

    override func loadSample() {
        status = .ready
        let ages: [Double] = [4, 38, 130, 1500, 2900]
        shots = ages.enumerated().map {
            Shot(url: URL(fileURLWithPath: "/Sample/Screenshot \($0).png"), created: Date().addingTimeInterval(-$1 * 60), inode: UInt64($0 + 1))
        }
        for (i, s) in shots.enumerated() { thumbnails[s.id] = ScreenshotsSample.image(i) }
    }
}

/// Drawn stand-ins for screenshots, in grays.
private enum ScreenshotsSample {
    static func image(_ index: Int) -> NSImage {
        NSImage(size: NSSize(width: 320, height: 210), flipped: true) { rect in
            func box(_ x: CGFloat, _ y: CGFloat, _ w: CGFloat, _ h: CGFloat, _ gray: CGFloat, _ r: CGFloat = 4) {
                NSColor(white: gray, alpha: 1).setFill()
                NSBezierPath(roundedRect: NSRect(x: x, y: y, width: w, height: h), xRadius: r, yRadius: r).fill()
            }
            let dark = index % 2 == 0
            let back: CGFloat = dark ? 0.16 : 0.9, soft: CGFloat = dark ? 0.27 : 0.8, line: CGFloat = dark ? 0.55 : 0.55
            NSColor(white: back, alpha: 1).setFill()
            rect.fill()
            switch index % 4 {
            case 0:
                box(0, 0, 84, 210, soft, 0)
                for i in 0..<5 { box(14, 24 + CGFloat(i) * 22, 54, 8, line * 0.8) }
                for i in 0..<7 { box(106, 26 + CGFloat(i) * 22, [180, 130, 160, 90, 150, 110, 60][i], 9, line) }
            case 1:
                box(20, 20, 120, 14, 0.35)
                for i in 0..<6 { let h: CGFloat = [50, 78, 64, 104, 92, 128][i]; box(26 + CGFloat(i) * 46, 190 - h, 30, h, i == 5 ? 0.3 : 0.62) }
            case 2:
                box(0, 0, 320, 26, soft, 0)
                for i in 0..<3 { box(12 + CGFloat(i) * 16, 8, 10, 10, line, 5) }
                box(24, 48, 272, 74, soft, 8)
                box(24, 136, 128, 50, soft, 8); box(168, 136, 128, 50, soft, 8)
            default:
                box(60, 28, 200, 154, 1, 8)
                for i in 0..<5 { box(80, 50 + CGFloat(i) * 22, [150, 120, 160, 100, 70][i], 8, 0.6) }
            }
            return true
        }
    }
}

/// A Quick Look window of its own: the shared Quick Look panel needs an app with ordinary windows.
private enum ScreenshotsQuickLook {
    private final class Window: NSWindow {
        override func cancelOperation(_ sender: Any?) { close() }
        override func keyDown(with event: NSEvent) { if event.keyCode == 49 { close() } else { super.keyDown(with: event) } }
    }

    private static var window: NSWindow?

    static func show(_ url: URL) {
        window?.close()
        var size = NSSize(width: 900, height: 600)
        if let source = CGImageSourceCreateWithURL(url as CFURL, nil), let p = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
           let w = p[kCGImagePropertyPixelWidth] as? Double, let h = p[kCGImagePropertyPixelHeight] as? Double, w > 0, h > 0 {
            let area = NSScreen.main?.visibleFrame.size ?? size
            // Points at the usual 2x, no larger than most of the screen.
            let scale = min(0.5, area.width * 0.7 / w, area.height * 0.75 / h)
            size = NSSize(width: max(w * scale, 320), height: max(h * scale, 200))
        }
        guard let view = QLPreviewView(frame: NSRect(origin: .zero, size: size), style: .normal) else { NSWorkspace.shared.open(url); return }
        view.shouldCloseWithWindow = true
        view.previewItem = url as NSURL
        let w = Window(contentRect: view.frame, styleMask: [.titled, .closable, .resizable], backing: .buffered, defer: false)
        w.title = url.lastPathComponent
        w.contentView = view
        w.isReleasedWhenClosed = false
        w.level = .floating
        w.center()
        window = w
        NSApp.activate(ignoringOtherApps: true)
        w.makeKeyAndOrderFront(nil)
    }
}

/// Sits over a thumbnail: a click calls `clicked`, a drag carries the file out. SwiftUI's own drag
/// would compete with the one that moves the widget.
struct ScreenshotsHandle: NSViewRepresentable {
    let url: URL
    let image: NSImage?
    let label: String
    let clicked: () -> Void

    func makeNSView(context: Context) -> HandleView { HandleView() }

    func updateNSView(_ view: HandleView, context: Context) {
        view.url = url
        view.image = image
        view.clicked = clicked
        view.toolTip = label
        view.setAccessibilityLabel(label)
    }

    final class HandleView: NSView, NSDraggingSource {
        var url: URL?
        var image: NSImage?
        var clicked: () -> Void = {}
        private var down: NSEvent?

        override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
        override var mouseDownCanMoveWindow: Bool { false }
        override func isAccessibilityElement() -> Bool { true }
        override func accessibilityRole() -> NSAccessibility.Role? { .button }
        override func accessibilityPerformPress() -> Bool { clicked(); return true }

        override func mouseDown(with event: NSEvent) { down = event }

        override func mouseDragged(with event: NSEvent) {
            guard let start = down, hypot(event.locationInWindow.x - start.locationInWindow.x, event.locationInWindow.y - start.locationInWindow.y) > 3 else { return }
            down = nil
            startDrag(start)
        }

        override func mouseUp(with event: NSEvent) {
            guard down != nil else { return }
            down = nil
            clicked()
        }

        func startDrag(_ event: NSEvent) {
            guard let url, FileManager.default.fileExists(atPath: url.path) else { return }
            let item = NSDraggingItem(pasteboardWriter: url as NSURL)
            item.setDraggingFrame(bounds, contents: image ?? NSWorkspace.shared.icon(forFile: url.path))
            beginDraggingSession(with: [item], event: event, source: self)
        }

        /// Copy only, so dropping one in a folder or the Trash never takes it from where it is.
        func draggingSession(_ session: NSDraggingSession, sourceOperationMaskFor context: NSDraggingContext) -> NSDragOperation { .copy }
    }
}

struct ScreenshotsWidget: FeatureWidget {
    static let shared = ScreenshotsStore.shared
    static let sample = ScreenshotsStore.sample
    static var options: AnyView? { AnyView(ScreenshotsOptions(store: .shared)) }
    @ObservedObject var store: ScreenshotsStore
    @State private var page = 0
    @State private var selected: ScreenshotsStore.Shot.ID?
    @State private var copied: ScreenshotsStore.Shot.ID?

    private static let perPage = 4

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Screenshot Tray", "photo.on.rectangle.angled") {
                if store.status == .ready { DeskPager(page: $page, pages: DeskPager.pages(store.shots.count, per: Self.perPage)) }
            }
            switch store.status {
            case .off:
                SetupHint("Keeps your latest screenshots here to drag, copy or open. macOS may ask to let the app see your Desktop.",
                          button: "Show my screenshots") { store.begin() }
            case .loading: SetupHint("Looking for your screenshots…")
            case .denied:
                SetupHint("macOS isn't letting this app see the folder your screenshots go to. Allow it under Files and Folders.",
                          button: "Open Settings") { PrivacyPane.open("Privacy_FilesAndFolders") }
            case .missing:
                SetupHint("The folder your screenshots go to can't be opened. It may have been moved or be on a drive that isn't connected.",
                          button: "Check again") { store.refreshNow() }
            case .moved:
                SetupHint("Your screenshots now go to \u{201C}\(ScreenshotsStore.folder().lastPathComponent)\u{201D}. macOS may ask to let the app see that folder.",
                          button: "Show them") { store.begin() }
            case .ready:
                if store.shots.isEmpty {
                    SetupHint(store.savesNoFiles ? "Your Mac doesn't save screenshots as files. Press \u{21E7}\u{2318}5, then Options, to save them to a folder."
                              : "No screenshots yet. Press \u{21E7}\u{2318}4 to take one, and it shows up here.")
                } else {
                    tray
                }
            }
        }
        .onChange(of: store.shots.first?.id) { page = 0; selected = nil }
    }

    private var tray: some View {
        let shown = DeskPager.slice(store.shots, page: page, per: Self.perPage)
        let current = shown.first { $0.id == selected } ?? shown[0]
        return VStack(alignment: .leading, spacing: 0) {
            Spacer(minLength: 6)
            HStack(spacing: 10) {
                ForEach(shown) { shot in thumbnail(shot, selected: shot.id == current.id) }
                ForEach(shown.count..<max(shown.count, Self.perPage), id: \.self) { _ in Color.clear.frame(maxWidth: .infinity) }
            }
            .frame(height: 66)
            Spacer(minLength: 6)
            TimelineView(.periodic(from: .now, by: 30)) { context in
                HStack(spacing: 3) {
                    if let problem = store.problem {
                        Text(problem).font(G.caption).foregroundStyle(G.alert).lineLimit(1)
                    } else {
                        Text(copied == current.id ? "Copied" : ScreenshotsStore.age(current, at: context.date).capitalizedFirst)
                            .font(G.bodyStrong).lineLimit(1)
                    }
                    Spacer(minLength: 4)
                    IconButton("eye", "Quick Look") { store.quickLook(current) }
                    IconButton("arrow.up.forward.square", "Open") { store.open(current) }
                    IconButton("folder", "Show in Finder") { store.reveal(current) }
                    ConfirmChip("Trash", confirm: "Move to Trash?") { store.trash(current) }
                        .id(current.id)
                        .padding(.leading, 5)
                }
            }
            .frame(height: 20)
        }
    }

    private func thumbnail(_ shot: ScreenshotsStore.Shot, selected on: Bool) -> some View {
        let shape = RoundedRectangle(cornerRadius: 8, style: .continuous)
        return Color.clear
            .overlay {
                if let image = store.thumbnails[shot.id] {
                    Image(nsImage: image).resizable().aspectRatio(contentMode: .fill)
                } else {
                    ZStack { G.chip; Image(systemName: "photo").foregroundStyle(G.tertiary) }
                }
            }
            .clipShape(shape)
            .overlay(shape.strokeBorder(.white.opacity(on ? 0.9 : 0.14), lineWidth: on ? 1.5 : 0.5))
            .opacity(on ? 1 : 0.75)
            .overlay {
                ScreenshotsHandle(url: shot.url, image: store.thumbnails[shot.id], label: "Click to copy, drag to use the file") {
                    selected = shot.id
                    store.copy(shot) {
                        copied = shot.id
                        DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { if copied == shot.id { copied = nil } }
                    }
                }
            }
    }
}

private extension String {
    var capitalizedFirst: String { prefix(1).uppercased() + dropFirst() }
}

private struct ScreenshotsOptions: View {
    @ObservedObject var store: ScreenshotsStore

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Toggle("Show my screenshots", isOn: Binding(get: { store.status != .off }, set: { $0 ? store.begin() : store.stop() }))
            LabeledContent("Folder") { Text((ScreenshotsStore.folder().path as NSString).abbreviatingWithTildeInPath).lineLimit(1).truncationMode(.middle) }
            DeskNote("This is the folder macOS saves screenshots to. To change it, press \u{21E7}\u{2318}5 and choose Options. Your screenshots stay on this Mac.")
        }
        .font(.system(size: 12.5))
    }
}
