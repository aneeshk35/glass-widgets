import AppKit
import SwiftUI

/// The detailed version of a simple widget, floating beside it until the person clicks elsewhere.
final class WidgetPeek {
    static let shared = WidgetPeek()
    private(set) var kind: WidgetKind?
    private var panel: NSPanel?
    private var monitors: [Any] = []

    func toggle(_ kind: WidgetKind, beside anchor: NSPanel?) {
        let same = self.kind == kind
        close()
        if !same, let anchor { open(kind, beside: anchor) }
    }

    private func open(_ kind: WidgetKind, beside anchor: NSPanel) {
        let root = AnyView(
            kind.detailView()
                .padding(16)
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
                .foregroundStyle(G.primary)
                .environment(\.colorScheme, .dark)
        )
        let host = GlassHostView(content: root, contentSize: kind.size.contentSize)
        let p = WidgetPanel(contentRect: host.frame, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        p.contentView = host
        p.isOpaque = false
        p.backgroundColor = .clear
        p.hasShadow = false
        p.level = .floating
        p.collectionBehavior = [.moveToActiveSpace, .ignoresCycle]
        p.isReleasedWhenClosed = false
        p.hidesOnDeactivate = false
        p.becomesKeyOnlyIfNeeded = true

        let a = anchor.frame, size = host.frame.size
        let area = (anchor.screen ?? NSScreen.main)?.visibleFrame ?? a
        // Beside the widget, on whichever side has room.
        var x = a.maxX - GlassHostView.margin
        if x + size.width > area.maxX { x = a.minX + GlassHostView.margin - size.width }
        x = min(max(x, area.minX), max(area.minX, area.maxX - size.width))
        let y = min(max(a.maxY - size.height, area.minY), max(area.minY, area.maxY - size.height))
        p.setFrameOrigin(NSPoint(x: x, y: y))
        p.alphaValue = 0
        p.orderFrontRegardless()
        NSAnimationContext.runAnimationGroup { $0.duration = 0.16; p.animator().alphaValue = 1 }
        panel = p
        self.kind = kind

        let anchorNumber = anchor.windowNumber
        monitors = [
            NSEvent.addGlobalMonitorForEvents(matching: [.leftMouseDown, .rightMouseDown]) { [weak self] _ in self?.close() },
            NSEvent.addLocalMonitorForEvents(matching: [.leftMouseDown, .rightMouseDown, .keyDown]) { [weak self] event in
                if event.type == .keyDown {
                    guard event.keyCode == 53, event.window === self?.panel else { return event }
                    self?.close()
                    return nil
                }
                // A click on the widget itself is handled by its own tap, which closes this.
                if event.window !== self?.panel, event.window?.windowNumber != anchorNumber, event.window?.level != .popUpMenu { self?.close() }
                return event
            },
        ].compactMap { $0 }
    }

    func close() {
        monitors.forEach(NSEvent.removeMonitor)
        monitors = []
        kind = nil
        guard let p = panel else { return }
        panel = nil
        NSAnimationContext.runAnimationGroup({ $0.duration = 0.12; p.animator().alphaValue = 0 }, completionHandler: { p.close() })
    }
}

/// A small window with one widget's own settings, opened from its right-click menu.
enum WidgetOptions {
    private static var window: NSWindow?

    static func show(_ kind: WidgetKind) {
        guard let options = kind.feature?.options() else { return }
        window?.close()
        let host = NSHostingController(rootView: WidgetOptionsView(title: kind.title, content: options))
        let w = NSWindow(contentViewController: host)
        w.title = "\(kind.title) options"
        w.styleMask = [.titled, .closable]
        w.appearance = NSAppearance(named: .darkAqua)
        w.isReleasedWhenClosed = false
        w.level = .floating
        w.center()
        window = w
        NSApp.activate(ignoringOtherApps: true)
        w.makeKeyAndOrderFront(nil)
    }
}

struct WidgetOptionsView: View {
    let title: String
    let content: AnyView

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text(title).font(.system(size: 14, weight: .semibold))
            content
        }
        .padding(18)
        .frame(width: 360, alignment: .leading)
        .environment(\.colorScheme, .dark)
    }
}
