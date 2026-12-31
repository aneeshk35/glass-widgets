import SwiftUI

struct WidgetsPage: View {
    @ObservedObject var model: MainWindowModel
    @ObservedObject private var settings = Settings.shared

    @ObservedObject private var manager = WidgetManager.shared
    @State private var width: CGFloat = 700
    @State private var search = ""
    @State private var filter: Filter = .all

    private static let minCardWidth: CGFloat = 262
    private static let spacing: CGFloat = 16

    private enum Filter: Hashable {
        case all, on, category(WidgetCategory)
        var title: String {
            switch self {
            case .all: return "All"
            case .on: return "On"
            case .category(let c): return c.title
            }
        }
        static let options: [Filter] = [.all, .on] + WidgetCategory.allCases.map(Filter.category)
    }

    /// Section titles and rows of cards, flattened so the lazy stack only builds what's on screen.
    /// Rows (rather than a grid) let every card in a row share one height.
    private enum Entry: Hashable {
        case title(WidgetCategory)
        case row([WidgetKind])
    }

    private func matches(_ kind: WidgetKind) -> Bool {
        let words = search.lowercased().split(separator: " ")
        let text = "\(kind.title) \(kind.summary) \(kind.category.title)".lowercased()
        guard words.allSatisfy({ text.contains($0) }) else { return false }
        switch filter {
        case .all: return true
        case .on: return settings.enabled.contains(kind)
        case .category(let c): return kind.category == c
        }
    }

    private var entries: [Entry] {
        var out: [Entry] = []
        for category in WidgetCategory.allCases {
            let kinds = category.kinds.filter(matches)
            guard !kinds.isEmpty else { continue }
            out.append(.title(category))
            for start in stride(from: 0, to: kinds.count, by: columns) {
                out.append(.row(Array(kinds[start..<min(start + columns, kinds.count)])))
            }
        }
        return out
    }

    private var columns: Int { max(1, Int((width + Self.spacing) / (Self.minCardWidth + Self.spacing))) }

    var body: some View {
        Page("Widgets", subtitle: "Choose what sits on your desktop. Drag a widget there to move it.",
             accessory: AnyView(countLabel), lazy: true) {
            controls
            if entries.isEmpty {
                Text(filter == .on && search.isEmpty ? "No widgets are on yet." : "No widget matches \u{201C}\(search)\u{201D}.")
                    .foregroundStyle(.secondary).padding(.vertical, 40).frame(maxWidth: .infinity)
            }
            ForEach(entries, id: \.self) { entry in
                switch entry {
                case .title(let category):
                    SectionTitle(category.title)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .background(GeometryReader { geo in
                            Color.clear.preference(key: WidthKey.self, value: geo.size.width)
                        })
                        .padding(.top, 8)
                case .row(let kinds):
                    HStack(alignment: .top, spacing: Self.spacing) {
                        ForEach(kinds, id: \.self) { WidgetCard(kind: $0, model: model) }
                        ForEach(kinds.count..<columns, id: \.self) { _ in Color.clear.frame(maxWidth: .infinity, maxHeight: 1) }
                    }
                    .fixedSize(horizontal: false, vertical: true)
                    .padding(.top, -10)
                }
            }
        }
        .onPreferenceChange(WidthKey.self) { if $0 > 0, abs($0 - width) > 0.5 { width = $0 } }
        .onAppear { model.setPreviewing("widgets", true); ToolWatcher.shared.check(); PermissionWatcher.shared.check() }
        .onDisappear { model.setPreviewing("widgets", false) }
    }

    private var controls: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack(spacing: 10) {
                HStack(spacing: 7) {
                    Image(systemName: "magnifyingglass").foregroundStyle(.secondary)
                    TextField("Search \(WidgetKind.allCases.count) widgets", text: $search).textFieldStyle(.plain)
                    if !search.isEmpty {
                        Button { search = "" } label: { Image(systemName: "xmark.circle.fill").foregroundStyle(.secondary) }
                            .buttonStyle(.plain).accessibilityLabel("Clear search")
                    }
                }
                .font(.system(size: 13))
                .padding(.horizontal, 11).frame(height: 30)
                .background(GlassCardBackground(radius: 9))
                Picker("Look", selection: Binding(get: { settings.simpleLook }, set: { manager.setSimpleLook($0) })) {
                    Text("Detailed").tag(false)
                    Text("Simple").tag(true)
                }
                .pickerStyle(.segmented).labelsHidden().fixedSize()
                .help("Simple shows one big number or shape per widget. Click a widget for the rest.")
                CleanUpButton()
            }
            FlowLayout(spacing: 6) {
                ForEach(Filter.options, id: \.self) { option in
                    let on = filter == option
                    Button { filter = option } label: {
                        Text(option.title).font(.system(size: 11.5, weight: .medium))
                            .foregroundStyle(on ? Color.black.opacity(0.85) : Color.primary.opacity(0.8))
                            .padding(.horizontal, 10).frame(height: 23)
                            .background(Capsule().fill(on ? Color.white.opacity(0.92) : Color.white.opacity(0.09)))
                            .contentShape(Capsule())
                    }
                    .buttonStyle(.plain)
                    .accessibilityAddTraits(on ? .isSelected : [])
                }
            }
            if let note = manager.arrangeNote { NoteLine("rectangle.dashed", note) }
        }
    }

    private var countLabel: some View {
        let n = settings.enabled.count
        return Text(n == 0 ? "None on your desktop" : "\(n) on your desktop")
            .font(.system(size: 12, weight: .medium))
            .foregroundStyle(.secondary)
            .padding(.bottom, 3)
    }
}

private struct WidthKey: PreferenceKey {
    static let defaultValue: CGFloat = 0
    static func reduce(value: inout CGFloat, nextValue: () -> CGFloat) { value = max(value, nextValue()) }
}

/// Clean Up, with the other arrangements behind it.
struct CleanUpButton: View {
    @ObservedObject private var manager = WidgetManager.shared

    var body: some View {
        Menu {
            Button("Centered") { manager.arrange(.centered) }
            Button("Left side") { manager.arrange(.left) }
            Button("Right side") { manager.arrange(.right) }
            Divider()
            Button("Undo Clean Up") { manager.undoArrange() }.disabled(!manager.canUndoArrange)
        } label: {
            Label("Clean Up", systemImage: "square.grid.3x3")
        } primaryAction: {
            manager.arrange(.nearest)
        }
        .fixedSize()
        .help("Lines your widgets up on a grid, each near where it is now")
    }
}

/// Turns a widget on or off, starting its data source first.
enum WidgetToggle {
    static func set(_ kind: WidgetKind, _ on: Bool) {
        // Fan on a Mac without one, say. One that's already on can still be turned off.
        if on && !kind.isAvailable { return }
        if on { Services.shared.ensureStarted(for: [kind]) }
        WidgetManager.shared.setEnabled(kind, on)
        if !on { Services.shared.stopUnused(windowOpen: MainWindowController.shared.isOpen) }
    }

    /// Starts what a preview needs, without anything that would ask the user for permission.
    static func startPreview(_ kind: WidgetKind) {
        guard kind.previewStartsServices else { return }
        // Batteries' accessory scan runs System Information every minute, so previews skip it.
        // Previews render offscreen in --window-preview, where account checks shouldn't run.
        let stand: WidgetKind = kind == .batteries ? .vitals : (kind == .aiLimits && WindowPreview.active ? .aiMonitor : kind)
        Services.shared.ensureStarted(for: [stand])
    }
}

struct WidgetCard: View {
    let kind: WidgetKind
    @ObservedObject var model: MainWindowModel
    @ObservedObject private var settings = Settings.shared

    @State private var showOptions = false

    private var on: Bool { settings.enabled.contains(kind) }

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            preview
                .frame(height: 150)
                .clipShape(UnevenRoundedRectangle(topLeadingRadius: UI.cardRadius, topTrailingRadius: UI.cardRadius, style: .continuous))
                .overlay(alignment: .bottom) { Rectangle().fill(UI.hairline).frame(height: 1) }

            VStack(alignment: .leading, spacing: 7) {
                HStack(alignment: .center, spacing: 8) {
                    Image(systemName: kind.symbol).font(.system(size: 12, weight: .semibold)).foregroundStyle(.secondary)
                        .frame(width: 16)
                    Text(kind.title).font(.system(size: 13.5, weight: .semibold))
                    Spacer(minLength: 8)
                    if let options = kind.feature?.options() {
                        Button { showOptions = true } label: { Image(systemName: "gearshape").foregroundStyle(.secondary) }
                            .buttonStyle(.plain).help("\(kind.title) options").accessibilityLabel("\(kind.title) options")
                            .popover(isPresented: $showOptions, arrowEdge: .bottom) { WidgetOptionsView(title: kind.title, content: options) }
                    }
                    Toggle(kind.title, isOn: Binding(get: { on }, set: { WidgetToggle.set(kind, $0) }))
                        .toggleStyle(.switch)
                        .labelsHidden()
                        .controlSize(.small)
                        .disabled(!kind.isAvailable && !on)
                }
                Text(kind.summary)
                    .font(.system(size: 12))
                    .foregroundStyle(.secondary)
                    .lineLimit(2, reservesSpace: true)
                    .fixedSize(horizontal: false, vertical: true)
                badges
            }
            .padding(.horizontal, 14)
            .padding(.top, 12)
            .padding(.bottom, 14)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
        .background(GlassCardBackground(highlighted: on))
        .onAppear { WidgetToggle.startPreview(kind) }
        .animation(.easeOut(duration: 0.2), value: on)
    }

    @ViewBuilder private var preview: some View {
        let focus = CGPoint(x: Self.focus(kind).x, y: Self.focus(kind).y)
        if let reason = kind.unavailableReason {
            DesktopSurface(scale: 0.64, focus: focus) {
                Color.black.opacity(0.35)
                Label(reason, systemImage: "slash.circle")
                    .font(.system(size: 12, weight: .medium))
                    .foregroundStyle(.secondary)
                    .padding(.horizontal, 12).padding(.vertical, 7)
                    .background(Capsule().fill(.black.opacity(0.45)))
            }
        } else {
            let simple = settings.isSimple(kind)
            GlassPreview(size: kind.desktopSize, scale: 0.64, focus: focus, dimmed: !on, padding: simple ? 0 : 16) {
                // Off, it shows made-up data: the real thing would need its permissions and accounts.
                simple ? kind.simpleView(sample: !on) : kind.detailView(sample: !on)
            }
        }
    }

    @ViewBuilder private var badges: some View {
        if !kind.requirements.isEmpty {
            FlowLayout(spacing: 6) {
                ForEach(kind.requirements, id: \.self) { RequirementBadge(requirement: $0, model: model) }
            }
            .padding(.top, 3)
        }
    }

    /// Each card looks at a different part of the wallpaper, like small windows onto the desktop.
    private static func focus(_ kind: WidgetKind) -> CGPoint {
        let i = CGFloat(WidgetKind.allCases.firstIndex(of: kind) ?? 0)
        return CGPoint(x: (0.15 + i * 0.37).truncatingRemainder(dividingBy: 1),
                       y: (0.3 + i * 0.23).truncatingRemainder(dividingBy: 1))
    }
}

/// Shows whether a widget's requirement is met; clicking opens the page that sorts it out.
struct RequirementBadge: View {
    let requirement: WidgetRequirement
    @ObservedObject var model: MainWindowModel
    @ObservedObject private var access = AccessWatcher.shared
    @ObservedObject private var accounts = Services.shared.accounts
    @ObservedObject private var browser = Services.shared.browser
    @ObservedObject private var link = Services.shared.link
    @ObservedObject private var ai = Services.shared.ai
    @ObservedObject private var tools = ToolWatcher.shared
    @ObservedObject private var secrets = Secrets.shared
    @ObservedObject private var permissions = PermissionWatcher.shared

    var body: some View {
        Button {
            if case .tool(let tool) = requirement { NSWorkspace.shared.open(tool.website) } else { model.section = target }
        } label: {
            HStack(spacing: 4) {
                Image(systemName: met ? "checkmark" : symbol).font(.system(size: 9, weight: .bold))
                Text(met ? metTitle : requirement.title)
            }
            .font(.system(size: 10.5, weight: .medium))
            .padding(.horizontal, 7)
            .padding(.vertical, 3)
            .foregroundStyle(met ? UI.good : (optional ? Color.secondary : UI.warn))
            .background(Capsule().fill((met ? UI.good : (optional ? Color.white : UI.warn)).opacity(0.12)))
            .fixedSize()
        }
        .buttonStyle(.plain)
        .help(help)
    }

    private var optional: Bool {
        switch requirement {
        case .browserExtension, .musicAccess, .location: return true
        // Not checked yet isn't the same as missing.
        case .tool(let t): return tools.found[t] == nil
        default: return false
        }
    }

    private var help: String {
        if case .tool(let t) = requirement { return met ? "\(t.title) is installed" : "Get \(t.title)" }
        return "Open \(target.title)"
    }

    private var symbol: String {
        switch requirement {
        case .accessibility: return "hand.raised.fill"
        case .signIn: return "person.fill"
        case .pairedComputer: return "link"
        case .browserExtension: return "puzzlepiece.extension.fill"
        case .musicAccess: return "music.note"
        case .calendar: return "calendar"
        case .reminders: return "checklist"
        case .location: return "location.fill"
        case .agentHook: return "hand.tap.fill"
        case .school: return "graduationcap.fill"
        case .tool: return "arrow.down.circle.fill"
        case .key: return "key.fill"
        }
    }

    private var met: Bool {
        switch requirement {
        case .accessibility: return access.granted
        case .signIn:
            return AISite.allCases.contains {
                if browser.account($0)?.signedIn == true { return true }
                if case .signedIn = accounts.state($0) { return true } else { return false }
            }
        case .pairedComputer: return !link.devices.isEmpty
        case .browserExtension: return ai.extensionConnected
        case .musicAccess: return false
        case .calendar: return permissions.calendar
        case .reminders: return permissions.reminders
        case .location: return permissions.location
        case .agentHook: return permissions.agentHook
        case .school: return permissions.school
        case .tool(let t): return tools.found[t] == true
        case .key(let k): return secrets.saved.contains(k)
        }
    }

    private var metTitle: String {
        switch requirement {
        case .accessibility: return "Accessibility on"
        case .signIn: return "Signed in"
        case .pairedComputer: return "Paired"
        case .browserExtension: return "Extension connected"
        case .musicAccess: return requirement.title
        case .calendar: return "Calendar on"
        case .reminders: return "Reminders on"
        case .location: return "Location on"
        case .agentHook: return "Hook installed"
        case .school: return "School connected"
        case .tool(let t): return "\(t.title) installed"
        case .key(let k): return "\(k.title) key saved"
        }
    }

    private var target: MainSection {
        switch requirement {
        case .accessibility, .browserExtension, .musicAccess, .calendar, .reminders, .location, .agentHook, .tool: return .permissions
        case .signIn, .school, .key: return .accounts
        case .pairedComputer: return .devices
        }
    }
}

/// A live widget drawn on an approximation of its desktop glass, over the user's wallpaper.
/// The real widgets use the system's live blur; here a pre-blurred copy of the wallpaper is
/// masked into the glass shape, which costs nothing per frame. Inside a `DesktopSurface` the
/// blur lines up with that surface; on its own it brings its own.
struct GlassPreview<Content: View>: View {
    var size: WidgetSize
    var scale: CGFloat
    var focus = CGPoint(x: 0.5, y: 0.5)
    var dimmed = false
    var style: GlassStyle?
    var tint: Double?
    var padding: CGFloat = 16
    @ViewBuilder var content: Content
    @Environment(\.desktopGeometry) private var surface

    var body: some View {
        if surface == nil {
            DesktopSurface(scale: scale, focus: focus) { glass }
        } else {
            glass
        }
    }

    private var glass: some View {
        GlassPane(size: size, scale: scale, dimmed: dimmed, style: style, tint: tint, padding: padding) { content }
    }
}

private struct GlassPane<Content: View>: View {
    var size: WidgetSize
    var scale: CGFloat
    var dimmed: Bool
    var style: GlassStyle?
    var tint: Double?
    var padding: CGFloat = 16
    @ViewBuilder var content: Content
    @Environment(\.desktopGeometry) private var surface
    @ObservedObject private var settings = Settings.shared
    @ObservedObject private var wallpaper = Wallpaper.shared

    var body: some View {
        let s = size.contentSize
        let w = s.width * scale, h = s.height * scale
        let chosen = style ?? settings.glassStyle
        let feathered = chosen == .feathered || !GlassStyle.liquidAvailable
        let shade = min(0.9, (tint ?? settings.tint) + (feathered ? 0.18 : 0.1))
        let radius = GlassHostView.cornerRadius * scale
        let rim = feathered ? 2 * scale : 0

        ZStack {
            GeometryReader { geo in
                let origin = geo.frame(in: .named(DesktopGeometry.space)).origin
                let rect = (surface?.imageRect ?? .zero).offsetBy(dx: -origin.x, dy: -origin.y)
                DesktopImage(image: wallpaper.frost, rect: rect)
                    .overlay(Color.black.opacity(shade))
            }
            .mask {
                if feathered {
                    // Solid over the content, fading out over the window margin like Feather.mask.
                    let grow = 9 * scale
                    RoundedRectangle(cornerRadius: radius + grow, style: .continuous)
                        .frame(width: w + grow * 2, height: h + grow * 2)
                        .blur(radius: 7 * scale)
                } else {
                    RoundedRectangle(cornerRadius: radius, style: .continuous).frame(width: w, height: h)
                }
            }
            RoundedRectangle(cornerRadius: radius - rim, style: .continuous)
                .strokeBorder(
                    LinearGradient(colors: [Color.white.opacity(feathered ? 0.22 : 0.42), Color.white.opacity(feathered ? 0.02 : 0.1)],
                                   startPoint: .topLeading, endPoint: UnitPoint(x: 0.8, y: 1)),
                    lineWidth: 1
                )
                .frame(width: w - rim, height: h - rim)
            content
                .padding(padding)
                .frame(width: s.width, height: s.height, alignment: .topLeading)
                .foregroundStyle(G.primary)
                .environment(\.colorScheme, .dark)
                .scaleEffect(scale)
                .frame(width: w, height: h)
                .opacity(dimmed ? 0.45 : 1)
                .allowsHitTesting(false)
                .accessibilityHidden(true)
        }
    }
}
