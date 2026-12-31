import AppKit
import SwiftUI

/// Pages of the app window. Widgets call `MainWindowController.shared.show(_:)` to open one.
enum MainSection: String, CaseIterable, Identifiable {
    case widgets, accounts, permissions, devices, appearance, general
    var id: String { rawValue }

    var title: String {
        switch self {
        case .widgets: return "Widgets"
        case .accounts: return "Accounts"
        case .permissions: return "Permissions"
        case .devices: return "Devices"
        case .appearance: return "Appearance"
        case .general: return "General"
        }
    }

    var symbol: String {
        switch self {
        case .widgets: return "square.grid.2x2"
        case .accounts: return "person.crop.circle"
        case .permissions: return "hand.raised"
        case .devices: return "laptopcomputer.and.iphone"
        case .appearance: return "paintbrush"
        case .general: return "gearshape"
        }
    }
}

/// What the window shows. Main thread only.
final class MainWindowModel: ObservableObject {
    @Published var section: MainSection = .widgets
    @Published var showWelcome = false
    /// The window is on screen and not fully covered.
    @Published fileprivate(set) var windowVisible = false
    private var previewers = Set<String>()

    /// Pages with live widget previews register here, so data sources keep running for them.
    func setPreviewing(_ id: String, _ on: Bool) {
        if on { previewers.insert(id) } else { previewers.remove(id) }
        updatePreviewing()
    }

    fileprivate func reset() {
        previewers.removeAll()
        windowVisible = false
        showWelcome = false
        updatePreviewing()
    }

    fileprivate func updatePreviewing() {
        WidgetManager.shared.previewing = windowVisible && !previewers.isEmpty
    }
}

final class MainWindowController: NSObject, NSWindowDelegate {
    static let shared = MainWindowController()
    let model = MainWindowModel()
    private(set) var window: NSWindow?
    private var occlusionObserver: NSObjectProtocol?

    var isOpen: Bool { window != nil }

    /// Opens or raises the window on `section`.
    func show(_ section: MainSection = .widgets) {
        model.section = section
        present()
    }

    /// Opens or raises the window on whatever page it last showed.
    func present() {
        let w = window ?? makeWindow()
        NSApp.setActivationPolicy(.regular)
        NSApp.activate(ignoringOtherApps: true)
        w.makeKeyAndOrderFront(nil)
    }

    /// A pairing request from another computer: shows the Devices page without taking focus from
    /// the app being used, so a keystroke meant for it can't answer the request.
    func showForRequest(_ section: MainSection) {
        if NSApp.isActive {
            show(section)
            return
        }
        model.section = section
        let w = window ?? makeWindow()
        NSApp.setActivationPolicy(.regular)
        w.orderFrontRegardless()
        NSApp.requestUserAttention(.informationalRequest)
    }

    /// The app is in the Dock while any of its titled windows (this one, a sign-in window) is open,
    /// and leaves it when the last one closes, unless Keep in Dock is on.
    func updateActivationPolicy(closing: NSWindow? = nil) {
        guard !Settings.shared.keepInDock else { return }
        let open = NSApp.windows.contains { w in
            w !== closing && w.styleMask.contains(.titled) && (w.isVisible || w.isMiniaturized)
        }
        if !open { NSApp.setActivationPolicy(.accessory) }
    }

    /// First run: the window with the welcome flow on top.
    func showWelcome() {
        show(.widgets)
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.35) { self.model.showWelcome = true }
    }

    func makeWindow() -> NSWindow {
        let w = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 1040, height: 720),
            styleMask: [.titled, .closable, .miniaturizable, .resizable, .fullSizeContentView],
            backing: .buffered, defer: false
        )
        w.title = "Glass Widgets"
        w.titleVisibility = .hidden
        w.titlebarAppearsTransparent = true
        w.appearance = NSAppearance(named: .darkAqua)
        w.isReleasedWhenClosed = false
        w.minSize = NSSize(width: 820, height: 560)
        w.tabbingMode = .disallowed
        w.collectionBehavior = [.fullScreenPrimary]

        let host = NSHostingController(rootView: MainView(model: model))
        host.sizingOptions = []
        w.contentViewController = host
        w.setContentSize(NSSize(width: 1040, height: 720))
        // Previews and test profiles keep their own frame, so a render never resizes the real window.
        let frameName = "GlassWidgets.MainWindow" + (AppEnv.profile.map { ".\($0)" } ?? "")
        if !WindowPreview.active {
            if w.setFrameUsingName(frameName), let screen = w.screen ?? NSScreen.main {
                // A frame saved on a bigger display could hang off this one.
                let visible = screen.visibleFrame
                var f = w.frame
                f.size.width = min(f.width, visible.width)
                f.size.height = min(f.height, visible.height)
                f.origin.x = min(max(f.minX, visible.minX), visible.maxX - f.width)
                f.origin.y = min(max(f.minY, visible.minY), visible.maxY - f.height)
                if f != w.frame { w.setFrame(f, display: false) }
            } else {
                w.center()
            }
            w.setFrameAutosaveName(frameName)
        }
        w.delegate = self

        occlusionObserver = NotificationCenter.default.addObserver(
            forName: NSWindow.didChangeOcclusionStateNotification, object: w, queue: .main
        ) { [weak self] _ in self?.occlusionChanged() }
        window = w
        Wallpaper.shared.load()
        return w
    }

    private func occlusionChanged() {
        model.windowVisible = window?.occlusionState.contains(.visible) ?? false
        model.updatePreviewing()
    }

    // MARK: NSWindowDelegate

    /// The window is thrown away on close so nothing in it keeps running.
    func windowWillClose(_ notification: Notification) {
        guard let w = window else { return }
        if let token = occlusionObserver { NotificationCenter.default.removeObserver(token) }
        occlusionObserver = nil
        if model.showWelcome { Settings.shared.onboarded = true }   // closing the window skips it
        model.reset()
        AccessWatcher.shared.stopAll()
        window = nil
        DispatchQueue.main.async {
            w.contentViewController = nil
            guard self.window == nil else { return }   // reopened in the meantime
            Wallpaper.shared.unload()
            self.updateActivationPolicy(closing: w)
            Services.shared.stopUnused(windowOpen: false)
        }
    }
}

// MARK: Root view

struct MainView: View {
    @ObservedObject var model: MainWindowModel
    @ObservedObject private var access = AccessWatcher.shared

    var body: some View {
        NavigationSplitView {
            List(selection: Binding<MainSection?>(get: { model.section }, set: { if let s = $0 { model.section = s } })) {
                ForEach(MainSection.allCases) { section in
                    sidebarRow(section).tag(section)
                }
            }
            .listStyle(.sidebar)
            .navigationSplitViewColumnWidth(min: 190, ideal: 210, max: 260)
            .toolbar(removing: .sidebarToggle)
        } detail: {
            page
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                .background(Backdrop())
        }
        .navigationSplitViewStyle(.balanced)
        .environment(\.colorScheme, .dark)
        .watchesAccessibility()
        .sheet(isPresented: $model.showWelcome, onDismiss: { Settings.shared.onboarded = true }) {
            WelcomeFlow { model.showWelcome = false }
        }
    }

    private func sidebarRow(_ section: MainSection) -> some View {
        HStack {
            Label(section.title, systemImage: section.symbol)
            Spacer()
            if section == .permissions && !access.granted {
                Circle().fill(UI.warn).frame(width: 7, height: 7)
                    .help("Accessibility is off")
                    .accessibilityHidden(true)
            }
        }
        .accessibilityElement(children: .combine)
        .accessibilityValue(section == .permissions && !access.granted ? "Accessibility is off" : "")
    }

    @ViewBuilder private var page: some View {
        switch model.section {
        case .widgets: WidgetsPage(model: model)
        case .accounts: AccountsPage()
        case .permissions: PermissionsPage()
        case .devices: DevicesPage()
        case .appearance: AppearancePage(model: model)
        case .general: GeneralPage()
        }
    }
}
