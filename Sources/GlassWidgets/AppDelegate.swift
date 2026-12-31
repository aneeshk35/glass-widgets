import AppKit
import Combine

final class AppDelegate: NSObject, NSApplicationDelegate, NSMenuDelegate {
    private var statusItem: NSStatusItem?
    private var settingsObserver: AnyCancellable?
    private var signalSources: [DispatchSourceSignal] = []

    /// Started at login rather than by the person (Spotlight, Finder, the Dock).
    private var launchedAtLogin = false

    func applicationDidFinishLaunching(_ notification: Notification) {
        // The event is only there now, not yet in applicationWillFinishLaunching.
        let event = NSAppleEventManager.shared().currentAppleEvent
        launchedAtLogin = event?.eventID == kAEOpenApplication
            && event?.paramDescriptor(forKeyword: keyAEPropData)?.enumCodeValue == keyAELaunchedAsLogInItem
        let args = CommandLine.arguments
        // One copy at a time: two would both ask macOS for the browser's key and fight over the
        // same settings. A second copy brings the first forward and quits.
        if AppEnv.profile == nil, let id = Bundle.main.bundleIdentifier,
           let other = NSRunningApplication.runningApplications(withBundleIdentifier: id)
               .first(where: { $0.processIdentifier != ProcessInfo.processInfo.processIdentifier && !$0.isTerminated }) {
            other.activate()
            DispatchQueue.main.async { NSApp.terminate(nil) }
            return
        }
        // First, before Services creates the link identity: on a first launch Settings picks the
        // starting widgets by whether this copy has been run before.
        _ = Settings.shared
        quitCleanlyOnSignals()
        LocalServer.removeStaleInfoFile()
        WidgetManager.shared.forceVisible = args.contains("--preview")
        Services.shared.link.onPairingRequest = { MainWindowController.shared.showForRequest(.devices) }
        if AppEnv.headless {
            // Test mode: just the device link, no windows.
            WidgetManager.shared.forceVisible = true
            Services.shared.ensureLinkStarted()
            return
        }

        BundledFiles.install()

        // Debug: `GlassWidgets --window-preview dir` renders every page of the app window to PNGs, then quits.
        // It never puts widgets or a menu bar icon on screen.
        if let i = args.firstIndex(of: "--window-preview"), i + 1 < args.count {
            NSApp.mainMenu = makeMainMenu()
            WindowPreview.run(to: URL(fileURLWithPath: args[i + 1], isDirectory: true))
            return
        }

        if let i = args.firstIndex(of: "--layout-sheet"), i + 1 < args.count {
            WidgetSheet.layouts(to: URL(fileURLWithPath: args[i + 1], isDirectory: true))
            return
        }
        if let i = args.firstIndex(of: "--widget-sheet"), i + 1 < args.count {
            WidgetSheet.run(to: URL(fileURLWithPath: args[i + 1], isDirectory: true), kinds: Array(args[(i + 2)...]))
            return
        }

        NSApp.mainMenu = makeMainMenu()
        if Settings.shared.keepInDock { NSApp.setActivationPolicy(.regular) }
        Services.shared.ensureStarted(for: Settings.shared.enabled)
        WidgetManager.shared.showEnabled()
        if !Services.shared.link.devices.isEmpty { Services.shared.ensureLinkStarted() }
        updateStatusItem()
        // Settings change from the app window too; apply the ones that affect this class.
        settingsObserver = Settings.shared.objectWillChange
            .receive(on: RunLoop.main)
            .sink { [weak self] _ in self?.updateStatusItem() }

        // `--quiet`: just the widgets, no window. Used when reinstalling while the person is busy.
        if !args.contains("--preview") && !args.contains("--snapshot") && !args.contains("--quiet") {
            if !Settings.shared.onboarded {
                MainWindowController.shared.showWelcome()
            } else if !launchedAtLogin {
                // Opened on purpose: show the window, so the app never seems not to open (the menu
                // bar icon can sit hidden behind the notch).
                MainWindowController.shared.present()
            }
        }

        // Debug: `GlassWidgets --preview out.png` saves the widgets over the wallpaper, then quits.
        if let i = args.firstIndex(of: "--preview"), i + 1 < args.count {
            DispatchQueue.main.asyncAfter(deadline: .now() + 4) {
                WidgetManager.shared.preview(to: URL(fileURLWithPath: args[i + 1]))
                NSApp.terminate(nil)
            }
        }
        if let i = args.firstIndex(of: "--snapshot"), i + 1 < args.count {
            DispatchQueue.main.asyncAfter(deadline: .now() + 5) {
                WidgetManager.shared.snapshot(to: URL(fileURLWithPath: args[i + 1]))
                NSApp.terminate(nil)
            }
        }
    }

    /// Opening the app again (Finder, Spotlight, the Dock) shows the window. That's the way back
    /// in when the menu bar icon is hidden.
    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        if !AppEnv.headless { MainWindowController.shared.present() }
        return false
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { false }

    /// `kill`, `pkill`, `killall` and launchd stop apps with SIGTERM, which by default ends the process
    /// on the spot. Quitting normally instead lets the app clean up: switch browsers' accessibility mode
    /// back and remove `api.json`.
    private func quitCleanlyOnSignals() {
        for sig in [SIGTERM, SIGINT, SIGHUP] {
            signal(sig, SIG_IGN)
            let source = DispatchSource.makeSignalSource(signal: sig, queue: .main)
            source.setEventHandler { NSApp.terminate(nil) }
            source.resume()
            signalSources.append(source)
        }
    }

    private func updateStatusItem() {
        let show = Settings.shared.showMenuBarIcon
        if show, statusItem == nil {
            let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
            item.button?.image = NSImage(systemSymbolName: "square.grid.2x2", accessibilityDescription: "Glass Widgets")
            let menu = NSMenu()
            menu.delegate = self
            item.menu = menu
            statusItem = item
        } else if !show, let item = statusItem {
            NSStatusBar.system.removeStatusItem(item)
            statusItem = nil
        }
    }

    // MARK: Menu bar menu

    // Rebuilt every time it opens so checkmarks are always current.
    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.removeAllItems()

        menu.addItem(withTitle: "Open Glass Widgets…", action: #selector(openWindow), keyEquivalent: ",").target = self
        menu.addItem(.separator())

        let widgetsItem = NSMenuItem(title: "Widgets", action: nil, keyEquivalent: "")
        let widgets = NSMenu()
        // Otherwise AppKit enables every item with a target, unavailable ones included.
        widgets.autoenablesItems = false
        for category in WidgetCategory.allCases {
            let group = NSMenu()
            group.autoenablesItems = false
            for kind in category.kinds {
                let item = NSMenuItem(title: kind.title, action: #selector(toggleWidget(_:)), keyEquivalent: "")
                item.representedObject = kind.rawValue
                item.target = self
                item.state = WidgetManager.shared.isEnabled(kind) ? .on : .off
                if !kind.isAvailable && item.state == .off {
                    item.isEnabled = false
                    item.toolTip = kind.unavailableReason
                }
                group.addItem(item)
            }
            let on = group.items.filter { $0.state == .on }.count
            let item = NSMenuItem(title: on > 0 ? "\(category.title) (\(on) on)" : category.title, action: nil, keyEquivalent: "")
            item.submenu = group
            widgets.addItem(item)
        }
        widgetsItem.submenu = widgets
        menu.addItem(widgetsItem)

        let styleItem = NSMenuItem(title: "Glass", action: nil, keyEquivalent: "")
        let styles = NSMenu()
        styles.autoenablesItems = false
        for style in GlassStyle.allCases {
            let item = NSMenuItem(title: style.title, action: #selector(setStyle(_:)), keyEquivalent: "")
            item.representedObject = style.rawValue
            item.target = self
            item.state = Settings.shared.glassStyle == style ? .on : .off
            if style == .liquid && !GlassStyle.liquidAvailable { item.isEnabled = false }
            styles.addItem(item)
        }
        styles.addItem(.separator())
        for (title, value) in [("Lighter", 0.25), ("Dark", Settings.defaultTint), ("Darker", 0.6)] {
            let item = NSMenuItem(title: title, action: #selector(setTint(_:)), keyEquivalent: "")
            item.representedObject = value
            item.target = self
            item.state = abs(Settings.shared.tint - value) < 0.01 ? .on : .off
            styles.addItem(item)
        }
        styleItem.submenu = styles
        menu.addItem(styleItem)

        let simple = NSMenuItem(title: "Simple look", action: #selector(toggleSimple), keyEquivalent: "")
        simple.target = self
        simple.state = Settings.shared.simpleLook ? .on : .off
        menu.addItem(simple)

        menu.addItem(.separator())
        menu.addItem(withTitle: "Clean Up", action: #selector(cleanUp(_:)), keyEquivalent: "").target = self
        let arrangeItem = NSMenuItem(title: "Arrange", action: nil, keyEquivalent: "")
        let arrange = NSMenu()
        for a in Arrangement.allCases where a != .nearest {
            let item = NSMenuItem(title: a.title, action: #selector(cleanUp(_:)), keyEquivalent: "")
            item.representedObject = a.rawValue
            item.target = self
            arrange.addItem(item)
        }
        arrangeItem.submenu = arrange
        menu.addItem(arrangeItem)
        if WidgetManager.shared.canUndoArrange {
            menu.addItem(withTitle: "Undo Clean Up", action: #selector(undoCleanUp), keyEquivalent: "").target = self
        }
        let lock = NSMenuItem(title: "Lock positions", action: #selector(toggleLock), keyEquivalent: "")
        lock.target = self
        lock.state = Settings.shared.locked ? .on : .off
        menu.addItem(lock)
        menu.addItem(withTitle: "Reset layout", action: #selector(resetLayout), keyEquivalent: "").target = self
        menu.addItem(withTitle: "Devices…", action: #selector(showDevices), keyEquivalent: "").target = self

        menu.addItem(.separator())
        menu.addItem(withTitle: "Quit Glass Widgets", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
    }

    @objc private func openWindow() { MainWindowController.shared.present() }

    @objc private func toggleWidget(_ sender: NSMenuItem) {
        guard let raw = sender.representedObject as? String, let kind = WidgetKind(rawValue: raw) else { return }
        WidgetToggle.set(kind, !WidgetManager.shared.isEnabled(kind))
    }

    @objc private func cleanUp(_ sender: NSMenuItem) {
        WidgetManager.shared.arrange((sender.representedObject as? String).flatMap(Arrangement.init(rawValue:)) ?? .nearest)
    }

    @objc private func undoCleanUp() { WidgetManager.shared.undoArrange() }
    @objc private func toggleSimple() { WidgetManager.shared.setSimpleLook(!Settings.shared.simpleLook) }

    @objc private func setStyle(_ sender: NSMenuItem) {
        guard let raw = sender.representedObject as? String, let style = GlassStyle(rawValue: raw) else { return }
        Settings.shared.glassStyle = style
        WidgetManager.shared.restyle()
    }

    @objc private func setTint(_ sender: NSMenuItem) {
        guard let value = sender.representedObject as? Double else { return }
        Settings.shared.tint = value
        WidgetManager.shared.restyle()
    }

    @objc private func showDevices() { MainWindowController.shared.show(.devices) }
    @objc private func toggleLock() { Settings.shared.locked.toggle() }
    @objc private func resetLayout() { WidgetManager.shared.resetLayout() }
    @objc private func showAbout() {
        NSApp.activate(ignoringOtherApps: true)
        NSApp.orderFrontStandardAboutPanel(nil)
    }

    // MARK: Main menu

    /// Shown while the app is in the Dock. The Edit menu also makes copy and paste work in
    /// text fields (the window's address field and the Quick capture widget).
    private func makeMainMenu() -> NSMenu {
        let main = NSMenu()

        let app = NSMenu(title: "Glass Widgets")
        app.addItem(withTitle: "About Glass Widgets", action: #selector(showAbout), keyEquivalent: "").target = self
        app.addItem(.separator())
        app.addItem(withTitle: "Settings…", action: #selector(openWindow), keyEquivalent: ",").target = self
        app.addItem(.separator())
        app.addItem(withTitle: "Hide Glass Widgets", action: #selector(NSApplication.hide(_:)), keyEquivalent: "h")
        let others = app.addItem(withTitle: "Hide Others", action: #selector(NSApplication.hideOtherApplications(_:)), keyEquivalent: "h")
        others.keyEquivalentModifierMask = [.command, .option]
        app.addItem(withTitle: "Show All", action: #selector(NSApplication.unhideAllApplications(_:)), keyEquivalent: "")
        app.addItem(.separator())
        app.addItem(withTitle: "Quit Glass Widgets", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        main.addItem(submenu(app))

        let edit = NSMenu(title: "Edit")
        edit.addItem(withTitle: "Undo", action: Selector(("undo:")), keyEquivalent: "z")
        let redo = edit.addItem(withTitle: "Redo", action: Selector(("redo:")), keyEquivalent: "z")
        redo.keyEquivalentModifierMask = [.command, .shift]
        edit.addItem(.separator())
        edit.addItem(withTitle: "Cut", action: #selector(NSText.cut(_:)), keyEquivalent: "x")
        edit.addItem(withTitle: "Copy", action: #selector(NSText.copy(_:)), keyEquivalent: "c")
        edit.addItem(withTitle: "Paste", action: #selector(NSText.paste(_:)), keyEquivalent: "v")
        edit.addItem(withTitle: "Select All", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a")
        main.addItem(submenu(edit))

        let window = NSMenu(title: "Window")
        window.addItem(withTitle: "Minimize", action: #selector(NSWindow.performMiniaturize(_:)), keyEquivalent: "m")
        window.addItem(withTitle: "Zoom", action: #selector(NSWindow.performZoom(_:)), keyEquivalent: "")
        window.addItem(.separator())
        window.addItem(withTitle: "Close", action: #selector(NSWindow.performClose(_:)), keyEquivalent: "w")
        main.addItem(submenu(window))
        NSApp.windowsMenu = window
        return main
    }

    private func submenu(_ menu: NSMenu) -> NSMenuItem {
        let item = NSMenuItem(title: menu.title, action: nil, keyEquivalent: "")
        item.submenu = menu
        return item
    }
}
