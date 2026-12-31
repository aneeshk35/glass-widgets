import AppKit
import CSystem
import ImageIO
import SwiftUI

/// Borderless panel that sits on the desktop: above the desktop icons, below every normal window,
/// on every Space, and never in the window switcher.
final class WidgetPanel: NSPanel {
    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { false }
}

/// Lets SwiftUI content move its own window by dragging anywhere that isn't a control.
final class WidgetContext: ObservableObject {
    let kind: WidgetKind
    weak var panel: NSPanel?
    private var dragStart: (mouse: NSPoint, origin: NSPoint)?

    init(kind: WidgetKind) { self.kind = kind }

    func dragChanged() {
        guard !Settings.shared.locked, let panel else { return }
        if dragStart == nil { WidgetPeek.shared.close() }
        let mouse = NSEvent.mouseLocation
        if dragStart == nil { dragStart = (mouse, panel.frame.origin) }
        guard let start = dragStart else { return }
        panel.setFrameOrigin(NSPoint(x: start.origin.x + mouse.x - start.mouse.x,
                                     y: start.origin.y + mouse.y - start.mouse.y))
    }

    func dragEnded() {
        dragStart = nil
        guard panel != nil, !Settings.shared.locked else { return }
        WidgetManager.shared.settle(kind)
    }

    func remove() { WidgetToggle.set(kind, false) }
}

extension Notification.Name {
    /// Posted when the widgets go from hidden to visible or back.
    static let widgetsVisibilityChanged = Notification.Name("GlassWidgets.visibilityChanged")
    /// Posted when a widget is turned on or off, or the app window starts or stops previewing,
    /// so data sources can stop work nothing shows.
    static let widgetConsumersChanged = Notification.Name("GlassWidgets.consumersChanged")
}

final class WidgetManager: ObservableObject {
    static let shared = WidgetManager()
    private var panels: [WidgetKind: (panel: WidgetPanel, host: GlassHostView, simple: Bool)] = [:]

    /// False while every widget is covered (full-screen app, windows on top, display asleep).
    /// Data sources pause while this is false, so hidden widgets cost almost nothing.
    private(set) var anyVisible = true
    /// Treat widgets as visible even when they're covered (used by `--preview`).
    var forceVisible = false { didSet { updateVisibility() } }
    /// True while the app window shows live widget previews, so data sources keep updating
    /// for them even when no widget is on the desktop.
    var previewing = false {
        didSet {
            guard previewing != oldValue else { return }
            updateVisibility()
            NotificationCenter.default.post(name: .widgetConsumersChanged, object: nil)
        }
    }
    private var occlusionObservers: [WidgetKind: NSObjectProtocol] = [:]

    private func updateVisibility() {
        let visible = forceVisible || previewing || panels.values.contains { $0.panel.occlusionState.contains(.visible) }
        guard visible != anyVisible else { return }
        anyVisible = visible
        NotificationCenter.default.post(name: .widgetsVisibilityChanged, object: nil)
    }

    func showEnabled() {
        let enabled = Settings.shared.enabled
        // Nothing saved yet means a first run: start from a tidy arrangement.
        let fresh = !enabled.contains { Self.savedFrame($0) != nil }
        for kind in WidgetKind.allCases where !enabled.contains(kind) { hide(kind) }
        for kind in Self.placingOrder(enabled) { show(kind, trusted: true) }
        if fresh { arrange(.right, animated: false, undoable: false) }
        guard screensObserver == nil else { return }
        screensObserver = NotificationCenter.default.addObserver(forName: NSApplication.didChangeScreenParametersNotification, object: nil, queue: .main) { [weak self] _ in
            // Several arrive while a display comes or goes.
            self?.screensWork?.cancel()
            let work = DispatchWorkItem { self?.screensChanged() }
            self?.screensWork = work
            DispatchQueue.main.asyncAfter(deadline: .now() + 1, execute: work)
        }
    }

    private var screensObserver: NSObjectProtocol?
    private var screensWork: DispatchWorkItem?

    /// macOS squeezes widgets onto the displays that are left, often on top of each other. Each goes to its
    /// saved place, or a free spot until its display is back.
    private func screensChanged() {
        guard !NSScreen.screens.isEmpty else { return }
        glideID += 1
        var placed: [CGRect] = []
        for kind in Self.placingOrder(Array(panels.keys)) {
            guard let panel = panels[kind]?.panel else { continue }
            let before = panel.frame
            if restore(kind, panel, size: before.size, among: placed, trusted: true) == nil,
               placed.contains(where: { $0.intersects(Self.content(before)) }), let free = freeOrigin(for: before.size, among: placed) {
                panel.setFrameOrigin(free)
            }
            placed.append(Self.content(panel.frame))
            if panel.frame != before { canUndoArrange = false; undoOrigins = [:]; WidgetPeek.shared.close() }
        }
    }

    /// Widgets whose saved place still holds go first, so the ones that have to move see what's taken.
    private static func placingOrder(_ kinds: [WidgetKind]) -> [WidgetKind] {
        let all = WidgetKind.allCases.filter(kinds.contains), m = GlassHostView.margin
        let holds = all.filter { kind in
            guard let f = savedFrame(kind) else { return false }
            let size = kind.desktopSize.contentSize
            return f.size == CGSize(width: size.width + 2 * m, height: size.height + 2 * m) && NSScreen.screens.contains { $0.frame.intersects(f) }
        }
        return holds + all.filter { !holds.contains($0) }
    }

    func isEnabled(_ kind: WidgetKind) -> Bool { panels[kind] != nil }

    func setEnabled(_ kind: WidgetKind, _ on: Bool) {
        var list = Settings.shared.enabled.filter { $0 != kind }
        if on { list.append(kind) }
        Settings.shared.enabled = WidgetKind.allCases.filter { list.contains($0) }
        arrangeNote = nil
        // Undoing now could put a widget on top of the new one.
        if on { canUndoArrange = false; undoOrigins = [:] }
        if on {
            show(kind)
        } else {
            hide(kind)
        }
    }

    func restyle() {
        for (_, entry) in panels {
            entry.host.apply(style: Settings.shared.glassStyle, tint: Settings.shared.tint)
        }
    }

    // MARK: Look

    func setSimpleLook(_ simple: Bool) {
        Settings.shared.simpleLook = simple
        rebuild(Settings.shared.enabled)
    }

    func setSimple(_ kind: WidgetKind, _ simple: Bool) {
        Settings.shared.setSimple(kind, simple)
        rebuild([kind])
    }

    /// Redraws widgets in the look they have now. Each look keeps its own layout, so going back
    /// restores the old one; the first time, widgets settle into the grid near where they were.
    private func rebuild(_ kinds: [WidgetKind]) {
        WidgetPeek.shared.close()
        canUndoArrange = false
        undoOrigins = [:]
        arrangeNote = nil
        glideID += 1        // one still under way belongs to the other look
        var tops: [WidgetKind: NSPoint] = [:]
        let changed = kinds.filter { panels[$0] != nil && panels[$0]!.simple != Settings.shared.isSimple($0) }
        for kind in changed {
            let f = panels[kind]!.panel.frame
            tops[kind] = NSPoint(x: f.minX, y: f.maxY)
            hide(kind)
        }
        // A place saved in this look may be taken by now, by a widget that's in the other one.
        var unplaced: [WidgetKind] = []
        for kind in changed {
            if let saved = Self.savedFrame(kind), !overlapsOthers(saved) { show(kind) } else { unplaced.append(kind) }
        }
        for kind in unplaced {
            UserDefaults.standard.removeObject(forKey: Self.frameKey(kind))
            show(kind, topLeft: tops[kind])
        }
        if !unplaced.isEmpty { arrange(.nearest, only: Set(unplaced), animated: false, undoable: false) }
    }

    // MARK: Layout

    /// Where widgets were before the last Clean Up.
    private var undoOrigins: [WidgetKind: NSPoint] = [:]
    @Published private(set) var canUndoArrange = false
    /// What the last Clean Up couldn't do, in plain words, or nil.
    @Published private(set) var arrangeNote: String?

    /// Lines every widget up on the grid. Works while positions are locked too, since it's asked for.
    /// `gather` brings them all to the main screen.
    func arrange(_ arrangement: Arrangement, only: Set<WidgetKind>? = nil, animated: Bool = true, undoable: Bool = true, gather: Bool = false) {
        WidgetPeek.shared.close()
        let screens = NSScreen.screens
        guard !screens.isEmpty else { return }
        let grids = screens.map { DesktopGrid(visible: $0.visibleFrame) }
        let home = gather ? NSScreen.main.flatMap { screens.firstIndex(of: $0) } : nil
        let moving = Settings.shared.enabled.filter { panels[$0] != nil && (only?.contains($0) ?? true) }
        let staying: [CGRect] = panels.filter { !moving.contains($0.key) }.map { Self.content($0.value.panel.frame) }
        var targets: [WidgetKind: (screen: Int, cell: DesktopGrid.Cell)] = [:]
        var left: [WidgetKind] = []
        for (i, grid) in grids.enumerated() {
            let mine = moving.filter { (home ?? screenIndex(for: Self.content(panels[$0]!.panel.frame), screens)) == i }
            let items = mine.map { DesktopGrid.Item(id: $0, columns: $0.desktopSize.columns, frame: Self.content(panels[$0]!.panel.frame)) }
            let placed = grid.place(items, arrangement, taken: grid.taken(by: staying))
            for kind in mine {
                if let cell = placed[kind] { targets[kind] = (i, cell) } else { left.append(kind) }
            }
        }
        // More widgets than fit here: use the other screens.
        for kind in left {
            let span = kind.desktopSize.columns
            for (i, grid) in grids.enumerated() {
                let used = staying + targets.filter { $0.value.screen == i }.map { grid.frame($0.value.cell, columns: $0.key.desktopSize.columns) }
                if let cell = grid.firstFree(columns: span, taken: grid.taken(by: used)) { targets[kind] = (i, cell); break }
            }
        }
        let homeless = moving.filter { targets[$0] == nil }
        arrangeNote = homeless.isEmpty ? nil
            : "Your screen is full, so \(homeless.count == 1 ? "1 widget" : "\(homeless.count) widgets") stayed put. Turn a few off, or try the simple look: it's smaller."

        let m = GlassHostView.margin
        var moves: [(WidgetKind, NSPoint)] = []
        for (kind, spot) in targets {
            let f = grids[spot.screen].frame(spot.cell, columns: kind.desktopSize.columns)
            moves.append((kind, NSPoint(x: f.minX - m, y: f.minY - m)))
        }
        if undoable {
            undoOrigins = Dictionary(uniqueKeysWithValues: moves.map { ($0.0, panels[$0.0]!.panel.frame.origin) })
            canUndoArrange = moves.contains { panels[$0.0]!.panel.frame.origin != $0.1 }
        }
        glide(moves, animated: animated)
    }

    func undoArrange() {
        guard canUndoArrange else { return }
        canUndoArrange = false
        arrangeNote = nil
        glide(undoOrigins.filter { panels[$0.key] != nil }.map { ($0.key, $0.value) }, animated: true)
        undoOrigins = [:]
    }

    /// The end of a drag: the nearest free grid spot, or just an even position with snapping off.
    func settle(_ kind: WidgetKind) {
        guard let panel = panels[kind]?.panel else { return }
        canUndoArrange = false
        let m = GlassHostView.margin
        let here = Self.content(panel.frame)
        if Settings.shared.snapToGrid, let screen = NSScreen.screens[safe: screenIndex(for: here, NSScreen.screens)] {
            let grid = DesktopGrid(visible: screen.visibleFrame)
            let others = panels.filter { $0.key != kind }.map { Self.content($0.value.panel.frame) }
            let span = kind.desktopSize.columns
            if let cell = grid.nearest(to: here, columns: span, taken: grid.taken(by: others)) {
                let f = grid.frame(cell, columns: span)
                // On a packed screen the only free spot can be far off; then leave it where it was dropped.
                if hypot(f.minX - here.minX, f.maxY - here.maxY) < DesktopGrid.step * 1.5 {
                    glide([(kind, NSPoint(x: f.minX - m, y: f.minY - m))], animated: true, duration: 0.2)
                    return
                }
            }
        }
        let o = panel.frame.origin
        panel.setFrameOrigin(NSPoint(x: (o.x / 8).rounded() * 8, y: (o.y / 8).rounded() * 8))
        savePosition(kind)
    }

    private var glideID = 0

    private func glide(_ moves: [(WidgetKind, NSPoint)], animated: Bool, duration: TimeInterval = 0.45) {
        glideID += 1
        let id = glideID
        func finish() {
            for (kind, origin) in moves {
                panels[kind]?.panel.setFrameOrigin(origin)
                savePosition(kind)
            }
        }
        guard animated, !NSWorkspace.shared.accessibilityDisplayShouldReduceMotion else { finish(); return }
        NSAnimationContext.runAnimationGroup({ context in
            context.duration = duration
            context.timingFunction = CAMediaTimingFunction(controlPoints: 0.2, 0.9, 0.25, 1)
            for (kind, origin) in moves {
                guard let panel = panels[kind]?.panel else { continue }
                panel.animator().setFrame(NSRect(origin: origin, size: panel.frame.size), display: true)
            }
        }, completionHandler: { if id == self.glideID { finish() } })
        // Saved right away as well, so quitting mid-glide keeps the new layout.
        for (kind, origin) in moves {
            guard let panel = panels[kind]?.panel else { continue }
            Self.saveFrame(kind, NSRect(origin: origin, size: panel.frame.size), on: panel.screen)
        }
    }

    /// The widget itself, without the soft glass edge around it.
    private static func content(_ frame: NSRect) -> CGRect { frame.insetBy(dx: GlassHostView.margin, dy: GlassHostView.margin) }

    private func screenIndex(for frame: CGRect, _ screens: [NSScreen]) -> Int {
        let areas = screens.map { s -> CGFloat in
            let i = s.frame.intersection(frame)
            return i.isNull ? 0 : i.width * i.height
        }
        if let best = areas.indices.max(by: { areas[$0] < areas[$1] }), areas[best] > 0 { return best }
        return NSScreen.main.flatMap { screens.firstIndex(of: $0) } ?? 0
    }

    func resetLayout() {
        for kind in WidgetKind.allCases {
            for simple in [false, true] { UserDefaults.standard.removeObject(forKey: Self.frameKey(kind, simple: simple)) }
        }
        arrange(.right, gather: true)
    }

    /// Saves where a widget is. Positions are saved only when the user (or Reset layout) puts a
    /// widget somewhere, never when the app moves one to fit the screens it has right now, so a
    /// launch without the external display doesn't lose the layout made on it.
    func savePosition(_ kind: WidgetKind) {
        panels[kind]?.panel.saveFrame(usingName: Self.autosaveName(kind))
    }

    func preview(to url: URL) {
        PreviewRenderer.render(panels: panels.values.map { ($0.panel, $0.host) }, to: url)
    }

    /// Debug helper: saves a PNG of the screen area covered by the widgets.
    func snapshot(to url: URL) {
        guard let mainHeight = NSScreen.screens.first?.frame.height else { return }
        let union = panels.values.map(\.panel.frame).reduce(NSRect.null) { $0.union($1) }
        guard !union.isNull else { return }
        let cgRect = CGRect(x: union.minX, y: mainHeight - union.maxY, width: union.width, height: union.height)
        let ours = Set(panels.values.map { $0.panel.windowNumber })
        let ordered = (NSWindow.windowNumbers(options: []) ?? []).map(\.intValue) + NSApp.orderedWindows.map(\.windowNumber)
        guard let front = ordered.first(where: ours.contains) ?? ours.first else {
            NSLog("GlassWidgets: snapshot found no widget windows")
            return
        }
        guard let image = gw_capture_below(cgRect, UInt32(front))?.takeRetainedValue(),
              let dest = CGImageDestinationCreateWithURL(url as CFURL, "public.png" as CFString, 1, nil) else {
            NSLog("GlassWidgets: snapshot failed")
            return
        }
        CGImageDestinationAddImage(dest, image, nil)
        CGImageDestinationFinalize(dest)
    }

    // MARK: Private

    /// Each test profile keeps its own layout, so a preview copy never moves the real widgets.
    /// The two looks have different sizes, so each has its own layout too.
    private static func autosaveName(_ kind: WidgetKind, simple: Bool? = nil) -> String {
        let simple = simple ?? Settings.shared.isSimple(kind)
        return "GlassWidget.\(AppEnv.profile.map { "\($0)." } ?? "")\(kind.rawValue)\(simple ? ".simple" : "")"
    }

    /// Writes a frame the way AppKit does, for a window that's still on its way there.
    private static func saveFrame(_ kind: WidgetKind, _ f: NSRect, on screen: NSScreen?) {
        let s = (NSScreen.screens.first { $0.frame.intersects(f) } ?? screen)?.frame ?? .zero
        let text = [f.minX, f.minY, f.width, f.height, s.minX, s.minY, s.width, s.height].map { String(Int($0.rounded())) }.joined(separator: " ") + " "
        UserDefaults.standard.set(text, forKey: frameKey(kind))
    }

    /// Where AppKit keeps a saved frame (in the standard defaults, also for test profiles).
    static func frameKey(_ kind: WidgetKind, simple: Bool? = nil) -> String { "NSWindow Frame \(autosaveName(kind, simple: simple))" }

    /// The saved frame, from the start of AppKit's "x y w h sx sy sw sh" string.
    private static func savedFrame(_ kind: WidgetKind) -> NSRect? {
        guard let text = UserDefaults.standard.string(forKey: frameKey(kind)) else { return nil }
        let n = text.split(separator: " ").prefix(4).compactMap { Double($0) }.map { CGFloat($0) }
        guard n.count == 4 else { return nil }
        return NSRect(x: n[0], y: n[1], width: n[2], height: n[3])
    }

    /// Puts a widget on the desktop where it was last time, else at `topLeft`, else in the first free spot.
    /// `trusted` is for widgets that were all there together, so an overlap is one the user made.
    private func show(_ kind: WidgetKind, topLeft: NSPoint? = nil, trusted: Bool = false) {
        if panels[kind] != nil { return }
        let simple = Settings.shared.isSimple(kind)
        let size = kind.desktopSize.contentSize
        let context = WidgetContext(kind: kind)
        let root = AnyView(WidgetChrome(context: context, simple: simple) { simple ? kind.simpleView() : kind.detailView() })
        let host = GlassHostView(content: root, contentSize: size)

        let panel = WidgetPanel(
            contentRect: host.frame,
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        panel.contentView = host
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = false
        panel.level = NSWindow.Level(rawValue: Int(CGWindowLevelForKey(.desktopIconWindow)) + 1)
        panel.collectionBehavior = [.canJoinAllSpaces, .stationary, .ignoresCycle, .fullScreenNone]
        panel.isReleasedWhenClosed = false
        panel.hidesOnDeactivate = false
        // Widgets are part of the desktop, so hiding the app (⌘H in its window) leaves them alone.
        panel.canHide = false
        panel.becomesKeyOnlyIfNeeded = true
        panel.isMovable = true
        context.panel = panel

        // The panel is never given an autosave name: AppKit would then save every move, including
        // the ones it makes itself when a display goes away. `savePosition` saves on purpose instead.
        let others = panels.values.map { Self.content($0.panel.frame) }
        var save = false
        if let known = restore(kind, panel, size: host.frame.size, among: others, trusted: trusted) {
            save = known
        } else {
            if let topLeft {
                panel.setFrameOrigin(NSPoint(x: topLeft.x, y: topLeft.y - host.frame.height))
            } else if let free = freeOrigin(for: host.frame.size, among: others) {
                panel.setFrameOrigin(free)
            } else if let area = NSScreen.main?.visibleFrame {
                // No free spot left: in the middle, where it's easy to grab, and never right on top of another.
                var spot = NSPoint(x: (area.midX - host.frame.width / 2).rounded(), y: (area.midY - host.frame.height / 2).rounded())
                while panels.values.contains(where: { $0.panel.frame.origin == spot }) { spot.x += 28; spot.y -= 28 }
                panel.setFrameOrigin(spot)
                arrangeNote = "There's no free spot left, so \(kind.title) is in the middle of your screen. Turn a few off, or try the simple look: it's smaller."
            }
            save = topLeft == nil
        }
        if save { panel.saveFrame(usingName: Self.autosaveName(kind)) }
        panel.orderFront(nil)
        panels[kind] = (panel, host, simple)
        occlusionObservers[kind] = NotificationCenter.default.addObserver(
            forName: NSWindow.didChangeOcclusionStateNotification, object: panel, queue: .main
        ) { [weak self] _ in self?.updateVisibility() }
        updateVisibility()
        NotificationCenter.default.post(name: .widgetConsumersChanged, object: nil)
    }

    /// Moves a panel to its widget's saved place, or a free spot if that's taken. nil when nothing is saved,
    /// else whether the place it got should be saved.
    private func restore(_ kind: WidgetKind, _ panel: NSPanel, size: CGSize, among others: [CGRect], trusted: Bool) -> Bool? {
        guard let saved = Self.savedFrame(kind), panel.setFrameUsingName(Self.autosaveName(kind)) else { return nil }
        // Saved on a display that's gone or has another size now: AppKit has squeezed it onto what's
        // there, where widgets that sat side by side can land on each other.
        let squeezed = hypot(panel.frame.minX - saved.minX, panel.frame.minY - saved.minY) > 1
        panel.setFrame(NSRect(origin: panel.frame.origin, size: size), display: false)
        // A widget that grew in an update (AI limits went from small to medium) would cover its
        // neighbours where it used to fit, and one that was off may have lost its place to another.
        // Widgets the user overlapped on purpose stay put.
        let resized = saved.size != size
        if resized || squeezed || !trusted, others.contains(where: { $0.intersects(Self.content(panel.frame)) }),
           let free = freeOrigin(for: size, among: others) {
            panel.setFrameOrigin(free)
        }
        // A spot found only to fit the displays connected right now isn't saved, so the layout comes
        // back when the other display does.
        return (resized || !trusted) && !squeezed
    }

    private func hide(_ kind: WidgetKind) {
        guard let entry = panels.removeValue(forKey: kind) else { return }
        if let token = occlusionObservers.removeValue(forKey: kind) { NotificationCenter.default.removeObserver(token) }
        if WidgetPeek.shared.kind == kind { WidgetPeek.shared.close() }
        entry.panel.orderOut(nil)
        entry.panel.close()
        updateVisibility()
        NotificationCenter.default.post(name: .widgetConsumersChanged, object: nil)
    }

    /// Whether a panel frame would cover another widget. Panels are larger than their widgets by the
    /// glass margin, so the widgets themselves are compared.
    private func overlapsOthers(_ frame: NSRect) -> Bool {
        let m = GlassHostView.margin
        let mine = frame.insetBy(dx: m, dy: m)
        return panels.values.contains { $0.panel.frame.insetBy(dx: m, dy: m).intersects(mine) }
    }

    /// The first free spot on the grid, from the top right of the main screen, then on other screens.
    private func freeOrigin(for size: CGSize, among others: [CGRect]) -> NSPoint? {
        let m = GlassHostView.margin
        let span = size.width - 2 * m > WidgetSize.unit + 1 ? 2 : 1
        let main = NSScreen.main
        for screen in [main].compactMap({ $0 }) + NSScreen.screens.filter({ $0 != main }) {
            let grid = DesktopGrid(visible: screen.visibleFrame)
            if let cell = grid.firstFree(columns: span, taken: grid.taken(by: others)) {
                let f = grid.frame(cell, columns: span)
                return NSPoint(x: f.minX - m, y: f.minY - m)
            }
        }
        return nil
    }
}

extension Array {
    subscript(safe i: Int) -> Element? { indices.contains(i) ? self[i] : nil }
}
