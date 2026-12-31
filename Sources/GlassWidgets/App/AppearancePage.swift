import SwiftUI

struct AppearancePage: View {
    @ObservedObject var model: MainWindowModel
    @ObservedObject private var settings = Settings.shared
    @ObservedObject private var manager = WidgetManager.shared
    @State private var restylePending = false

    var body: some View {
        Page("Appearance", subtitle: "How the widgets look on your desktop.") {
            hero
            VStack(alignment: .leading, spacing: 12) {
                SectionTitle("Look")
                HStack(spacing: 14) {
                    lookTile(simple: false)
                    lookTile(simple: true)
                }
                if settings.simpleLook {
                    GlassCard {
                        SettingRow(symbol: "textformat", title: "Lettering", detail: "The type simple widgets use.") {
                            Picker("Lettering", selection: Binding(get: { settings.simpleFont }, set: { settings.simpleFont = $0 })) {
                                ForEach(SimpleFont.allCases, id: \.self) { Text($0.title).tag($0) }
                            }
                            .pickerStyle(.segmented).labelsHidden().fixedSize()
                        }
                    }
                }
            }
            VStack(alignment: .leading, spacing: 12) {
                SectionTitle("Glass")
                HStack(spacing: 14) {
                    ForEach(GlassStyle.allCases, id: \.self) { styleTile($0) }
                }
            }
            GlassCard {
                VStack(alignment: .leading, spacing: 12) {
                    HStack {
                        Text("Darkness").font(.system(size: 13, weight: .semibold))
                        Spacer()
                        if abs(settings.tint - Settings.defaultTint) > 0.005 {
                            Button("Reset") { setTint(Settings.defaultTint) }
                                .buttonStyle(.link).font(.system(size: 12))
                        }
                    }
                    HStack(spacing: 12) {
                        Image(systemName: "circle.lefthalf.filled").foregroundStyle(.secondary)
                        Slider(value: Binding(get: { settings.tint }, set: setTint), in: Settings.tintRange)
                        Image(systemName: "circle.fill").foregroundStyle(.secondary)
                    }
                    Text("Lighter glass shows more of your wallpaper. Darker glass is easier to read on busy wallpapers.")
                        .font(.system(size: 12)).foregroundStyle(.secondary)
                }
            }
            VStack(alignment: .leading, spacing: 12) {
                SectionTitle("Layout")
                GlassCard {
                    VStack(spacing: 14) {
                        SettingRow(symbol: "square.grid.3x3", title: "Clean Up",
                                   detail: manager.arrangeNote ?? "Lines every widget up on a grid with even gaps, each near where it is now.") {
                            CleanUpButton()
                        }
                        Divider().opacity(0.5)
                        SettingRow(symbol: "rectangle.grid.2x2", title: "Snap to grid",
                                   detail: "Widgets you drag settle into the nearest free spot.") {
                            Toggle("Snap to grid", isOn: Binding(get: { settings.snapToGrid }, set: { settings.snapToGrid = $0 }))
                                .toggleStyle(.switch).labelsHidden()
                        }
                        Divider().opacity(0.5)
                        SettingRow(symbol: "lock.fill", title: "Lock positions",
                                   detail: "Stops widgets moving when you drag them by accident.") {
                            Toggle("Lock positions", isOn: Binding(get: { settings.locked }, set: { settings.locked = $0 }))
                                .toggleStyle(.switch).labelsHidden()
                        }
                        Divider().opacity(0.5)
                        SettingRow(symbol: "arrow.counterclockwise", title: "Reset layout",
                                   detail: "Puts every widget back in tidy columns on the right of your screen.") {
                            Button("Reset") { WidgetManager.shared.resetLayout() }
                        }
                    }
                }
            }
        }
        .onAppear { model.setPreviewing("appearance", true); WidgetToggle.startPreview(.vitals); WidgetToggle.startPreview(.aiMonitor) }
        .onDisappear { model.setPreviewing("appearance", false) }
    }

    private var hero: some View {
        DesktopSurface(scale: 0.85, focus: CGPoint(x: 0.7, y: 0.35)) {
            HStack(spacing: WidgetSize.gap * 0.85) {
                if settings.simpleLook {
                    ForEach([WidgetKind.vitals, .clock, .contextGauge], id: \.self) { kind in
                        GlassPreview(size: .small, scale: 0.85, padding: 0) { kind.simpleView(sample: true) }
                            .frame(width: WidgetSize.unit * 0.85 + 10)
                    }
                } else {
                    GlassPreview(size: .small, scale: 0.85) { WidgetKind.vitals.view }
                        .frame(width: WidgetSize.small.contentSize.width * 0.85 + 40)
                    GlassPreview(size: .medium, scale: 0.85) { WidgetKind.aiMonitor.view }
                        .frame(width: WidgetSize.medium.contentSize.width * 0.85 + 40)
                }
            }
        }
        .frame(height: 210)
        .clipShape(RoundedRectangle(cornerRadius: UI.cardRadius, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: UI.cardRadius, style: .continuous).strokeBorder(UI.hairline))
    }

    private func lookTile(simple: Bool) -> some View {
        tile(title: simple ? "Simple" : "Detailed",
             caption: simple ? "One big number or shape. Click for the rest." : "Everything at a glance, with buttons",
             selected: settings.simpleLook == simple, action: { manager.setSimpleLook(simple) }) {
            GlassPreview(size: .small, scale: 0.6, focus: CGPoint(x: simple ? 0.7 : 0.35, y: 0.4), padding: simple ? 0 : 16) {
                simple ? WidgetKind.vitals.simpleView() : WidgetKind.vitals.detailView()
            }
        }
    }

    private func tile<P: View>(title: String, caption: String, selected: Bool, enabled: Bool = true, action: @escaping () -> Void,
                               @ViewBuilder preview: () -> P) -> some View {
        Button(action: action) {
            VStack(alignment: .leading, spacing: 10) {
                preview()
                    .frame(height: 110)
                    .clipShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
                HStack {
                    VStack(alignment: .leading, spacing: 2) {
                        Text(title).font(.system(size: 13, weight: .semibold))
                        Text(caption).font(.system(size: 11.5)).foregroundStyle(.secondary)
                    }
                    Spacer()
                    Image(systemName: selected ? "checkmark.circle.fill" : "circle")
                        .font(.system(size: 16))
                        .foregroundStyle(selected ? Color.accentColor : Color.secondary)
                }
            }
            .padding(12)
            .background(GlassCardBackground(highlighted: selected))
            .overlay(
                RoundedRectangle(cornerRadius: UI.cardRadius, style: .continuous)
                    .strokeBorder(Color.accentColor.opacity(selected ? 0.8 : 0), lineWidth: 1.5)
            )
            .contentShape(RoundedRectangle(cornerRadius: UI.cardRadius))
        }
        .buttonStyle(.plain)
        .disabled(!enabled)
        .opacity(enabled ? 1 : 0.5)
    }

    private func styleTile(_ style: GlassStyle) -> some View {
        let available = style != .liquid || GlassStyle.liquidAvailable
        return tile(title: style.title, caption: caption(style, available: available), selected: settings.glassStyle == style,
                    enabled: available, action: {
            settings.glassStyle = style
            manager.restyle()
        }) {
            GlassPreview(size: .small, scale: 0.5, focus: CGPoint(x: style == .liquid ? 0.8 : 0.2, y: 0.6), style: style) {
                WidgetKind.vitals.view
            }
        }
    }

    private func caption(_ style: GlassStyle, available: Bool) -> String {
        switch style {
        case .feathered: return "Fades into your wallpaper"
        case .liquid: return available ? "Apple's glass with a crisp edge" : "Needs macOS 26 or later"
        }
    }

    /// The slider fires on every pixel of a drag; rebuilding the glass once per frame is plenty.
    private func setTint(_ value: Double) {
        settings.tint = value
        guard !restylePending else { return }
        restylePending = true
        DispatchQueue.main.async {
            restylePending = false
            WidgetManager.shared.restyle()
        }
    }
}
