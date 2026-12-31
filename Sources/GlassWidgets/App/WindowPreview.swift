import AppKit
import SwiftUI

/// Debug helper for `GlassWidgets --window-preview <dir>`: renders every page of the app window,
/// and each welcome step, offscreen at 2x into `<dir>/<page>.png`, then quits. Nothing is shown
/// on screen. The sidebar's system material can't be captured offscreen, so it renders flat.
enum WindowPreview {
    /// Pages skip side effects (network, sign-in checks) while rendering.
    private(set) static var active = false

    static func run(to dir: URL) {
        active = true
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        // A bare debug binary has no icon of its own; use the project's when run from the root.
        if Bundle.main.image(forResource: "AppIcon") == nil,
           let icon = NSImage(contentsOfFile: FileManager.default.currentDirectoryPath + "/Resources/AppIcon.icns") {
            NSApp.applicationIconImage = icon
        }
        WidgetManager.shared.forceVisible = true
        // GLASS_PREVIEW_SAMPLES=1 fills in made-up usage so the layout of a signed-in account can be judged.
        if ProcessInfo.processInfo.environment["GLASS_PREVIEW_SAMPLES"] == "1" {
            let now = Date()
            Services.shared.limits.update(site: .claude, windows: [
                UsageWindow(id: "five_hour", label: "Session", usedFraction: 0.34, resetsAt: now.addingTimeInterval(7_800)),
                UsageWindow(id: "seven_day", label: "Weekly", usedFraction: 0.88, resetsAt: now.addingTimeInterval(300_000)),
            ], source: .account)
            Services.shared.limits.update(site: .grok, windows: [
                UsageWindow(id: "grok", label: "Grok 4", remaining: 14, total: 20, resetsAt: now.addingTimeInterval(5_400)),
            ], source: .account, asOf: now.addingTimeInterval(-2_400))
            Services.shared.limits.update(site: .grokBot, windows: [
                UsageWindow(id: "grokbot_weekly", label: "Weekly", usedFraction: 0.27, resetsAt: now.addingTimeInterval(200_000)),
            ], source: .account, asOf: now)
            Services.shared.limits.update(site: .chatgpt, windows: [
                UsageWindow(id: "codex_primary", label: "Codex 5-hour", usedFraction: 0.12, resetsAt: now.addingTimeInterval(9_000)),
                UsageWindow(id: "codex_secondary", label: "Codex weekly", usedFraction: 0.41, resetsAt: now.addingTimeInterval(400_000)),
            ], source: .codexLogs, asOf: now.addingTimeInterval(-600))
            #if DEBUG
            Services.shared.accounts.previewState(.claude, .signedIn(detail: "Max plan"))
            Services.shared.accounts.previewState(.grok, .signedIn(detail: nil), problem: "Couldn't read usage")
            #endif
        }
        let controller = MainWindowController.shared
        let window = controller.makeWindow()
        window.setFrame(NSRect(x: 0, y: 0, width: 1040, height: 720), display: false)

        var pages: [(String, () -> NSView)] = MainSection.allCases.map { section in
            (section.rawValue, {
                controller.model.section = section
                return window.contentView!.superview ?? window.contentView!
            })
        }
        // The whole gallery, in a window tall enough to show every card.
        pages.append(("widgets-all", {
            window.setFrame(NSRect(x: 0, y: 0, width: 1040, height: 7600), display: false)
            controller.model.section = .widgets
            return window.contentView!.superview ?? window.contentView!
        }))
        // The whole Permissions page, including the optional extension and terminal cards.
        pages.append(("permissions-all", {
            window.setFrame(NSRect(x: 0, y: 0, width: 1040, height: 1200), display: false)
            controller.model.section = .permissions
            return window.contentView!.superview ?? window.contentView!
        }))
        for step in WelcomeFlow.Step.allCases {
            pages.append(("welcome-\(step.rawValue + 1)", {
                let host = NSHostingView(rootView: WelcomeFlow(onFinish: {}, step: step))
                let w = NSWindow(contentRect: NSRect(origin: .zero, size: WelcomeFlow.size), styleMask: [.borderless], backing: .buffered, defer: true)
                w.appearance = NSAppearance(named: .darkAqua)
                w.contentView = host
                return host
            }))
        }

        // Give the wallpaper and the first data samples time to arrive, then render one page at a time.
        func next(_ i: Int) {
            guard i < pages.count else { NSApp.terminate(nil); return }
            let view = pages[i].1()
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.2) {
                save(view, to: dir.appendingPathComponent("\(pages[i].0).png"))
                next(i + 1)
            }
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + 2.5) { next(0) }
    }

    static func save(_ view: NSView, to url: URL) {
        view.layoutSubtreeIfNeeded()
        let size = view.bounds.size
        guard let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: Int(size.width * 2), pixelsHigh: Int(size.height * 2),
                                         bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                                         colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0) else { return }
        rep.size = size
        view.cacheDisplay(in: view.bounds, to: rep)
        try? rep.representation(using: .png, properties: [:])?.write(to: url)
        print("wrote", url.path)
    }
}
