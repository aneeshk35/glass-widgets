import AppKit
import SwiftUI

/// Debug helper: `GlassWidgets --widget-sheet <dir> [kind…]` draws each widget with sample data,
/// detailed and simple, into `<dir>/<kind>.png`, plus `all-simple.png`, then quits. No windows,
/// no permission prompts, and no data from this Mac apart from its wallpaper.
enum WidgetSheet {
    /// `--layout-sheet <dir>`: every arrangement of a scattered desktop, detailed and simple.
    static func layouts(to dir: URL) {
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        Wallpaper.shared.load()
        let screen = CGRect(x: 0, y: 0, width: 1512, height: 875)
        let grid = DesktopGrid(visible: screen)
        let kinds: [WidgetKind] = [.aiMonitor, .aiLimits, .vitals, .clock, .contextGauge, .schoolWork, .weather, .fan, .pullRequests, .focusSession, .batteries]
        var pages: [(String, NSView, NSWindow)] = []
        for simple in [false, true] {
            // Scattered the way a hand-placed desktop is.
            let items = kinds.enumerated().map { i, kind -> DesktopGrid.Item<WidgetKind> in
                let size = simple ? WidgetSize.small.contentSize : kind.size.contentSize
                let x = CGFloat((i * 397 + 60) % Int(screen.width - size.width)), y = CGFloat((i * 211 + 90) % Int(screen.height - size.height))
                return .init(id: kind, columns: simple ? 1 : kind.size.columns, frame: CGRect(origin: CGPoint(x: x, y: y), size: size))
            }
            for mode in [nil] + Arrangement.allCases.map(Optional.some) {
                let cells = mode.map { grid.place(items, $0) }
                let view = DesktopSurface(scale: 0.6, focus: CGPoint(x: 0.5, y: 0.5)) {
                    ZStack {
                        ForEach(items, id: \.id) { item in
                            let f = cells == nil ? item.frame : cells![item.id].map { grid.frame($0, columns: item.columns) } ?? item.frame
                            GlassPreview(size: item.columns == 2 ? .medium : .small, scale: 0.6, padding: simple ? 0 : 16) {
                                simple ? item.id.simpleView(sample: true) : item.id.detailView(sample: true)
                            }
                            .frame(width: f.width * 0.6 + 24, height: f.height * 0.6 + 24)
                            .position(x: f.midX * 0.6, y: (screen.height - f.midY) * 0.6)
                        }
                    }
                }
                let host = NSHostingView(rootView: view.environment(\.colorScheme, .dark))
                host.frame = NSRect(x: 0, y: 0, width: screen.width * 0.6, height: screen.height * 0.6)
                let w = NSWindow(contentRect: host.frame, styleMask: [.borderless], backing: .buffered, defer: true)
                w.contentView = host
                pages.append(("\(simple ? "simple" : "detailed")-\(mode?.rawValue ?? "before")", host, w))
            }
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + 2) {
            for (name, view, _) in pages { WindowPreview.save(view, to: dir.appendingPathComponent("\(name).png")) }
            exit(0)
        }
    }

    static func run(to dir: URL, kinds names: [String]) {
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let kinds = names.isEmpty ? WidgetKind.allCases.filter { $0.feature != nil } : names.compactMap(WidgetKind.init(rawValue:))
        Wallpaper.shared.load()
        var pages: [(String, CGSize, AnyView)] = kinds.map { kind in
            let w = kind.size.contentSize.width + WidgetSize.unit + 150
            return (kind.rawValue, CGSize(width: w, height: 250), AnyView(
                DesktopSurface(scale: 1, focus: CGPoint(x: 0.6, y: 0.5)) {
                    HStack(spacing: WidgetSize.gap) {
                        GlassPreview(size: kind.size, scale: 1) { kind.detailView(sample: true) }
                            .frame(width: kind.size.contentSize.width + 50)
                        GlassPreview(size: .small, scale: 1, padding: 0) { kind.simpleView(sample: true) }
                            .frame(width: WidgetSize.unit + 50)
                    }
                }))
        }
        let rows = stride(from: 0, to: kinds.count, by: 6).map { Array(kinds[$0..<min($0 + 6, kinds.count)]) }
        pages.append(("all-simple", CGSize(width: 6 * 190 + 40, height: CGFloat(rows.count) * 190 + 40), AnyView(
            DesktopSurface(scale: 1, focus: CGPoint(x: 0.5, y: 0.5)) {
                VStack(spacing: 0) {
                    ForEach(rows, id: \.self) { row in
                        HStack(spacing: 0) {
                            ForEach(row, id: \.self) { kind in
                                GlassPreview(size: .small, scale: 1, padding: 0) { kind.simpleView(sample: true) }.frame(width: 190, height: 190)
                            }
                        }
                    }
                }
            })))
        let hosts = pages.map { name, size, view -> (String, NSView, NSWindow) in
            let host = NSHostingView(rootView: view.environment(\.colorScheme, .dark))
            host.frame = NSRect(origin: .zero, size: size)
            let w = NSWindow(contentRect: host.frame, styleMask: [.borderless], backing: .buffered, defer: true)
            w.appearance = NSAppearance(named: .darkAqua)
            w.contentView = host
            return (name, host, w)
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + 2) {
            for (name, view, _) in hosts { WindowPreview.save(view, to: dir.appendingPathComponent("\(name).png")) }
            exit(0)
        }
    }
}
