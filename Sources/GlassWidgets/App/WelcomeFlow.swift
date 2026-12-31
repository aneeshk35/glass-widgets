import SwiftUI

/// First-run sheet: pick widgets, allow Accessibility, sign in. Every step can be skipped.
struct WelcomeFlow: View {
    enum Step: Int, CaseIterable { case widgets, accessibility, accounts }

    static let size = CGSize(width: 680, height: 600)

    var onFinish: () -> Void
    @State var step: Step = .widgets
    @ObservedObject private var settings = Settings.shared
    @ObservedObject private var access = AccessWatcher.shared

    var body: some View {
        VStack(spacing: 0) {
            Group {
                switch step {
                case .widgets: widgets
                case .accessibility: accessibility
                case .accounts: accounts
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
            .padding(.horizontal, 36)
            .padding(.top, 34)
            .transition(.asymmetric(insertion: .move(edge: .trailing).combined(with: .opacity),
                                    removal: .move(edge: .leading).combined(with: .opacity)))
            .id(step)

            footer
        }
        .frame(width: WelcomeFlow.size.width, height: WelcomeFlow.size.height)
        .background(Backdrop())
        .clipped()
        .environment(\.colorScheme, .dark)
        .watchesAccessibility()
    }

    // MARK: Steps

    private var widgets: some View {
        VStack(spacing: 22) {
            header(icon: Image(nsImage: NSApp.applicationIconImage), title: "Welcome to Glass Widgets",
                   text: "Dark glass widgets that fade into your wallpaper. A few are on already. Pick the ones you want, and find \(WidgetKind.allCases.count) in all in the app.")
            LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 10), count: 3), spacing: 10) {
                ForEach(Self.starters.filter(\.isAvailable), id: \.self) { kind in chip(kind) }
            }
            NoteLine("leaf", "Widgets only use power while they're on screen. Covered widgets pause.")
        }
    }

    /// A dozen to start with. The gallery has the rest.
    private static let starters: [WidgetKind] = [.aiMonitor, .aiLimits, .doneNeedsReview, .contextGauge, .pullRequests, .localhost,
                                                 .schoolWork, .vitals, .nowPlaying, .quickCapture, .focusSession, .clock]

    private func chip(_ kind: WidgetKind) -> some View {
        let on = settings.enabled.contains(kind)
        return Button { WidgetToggle.set(kind, !on) } label: {
            HStack(spacing: 9) {
                Image(systemName: kind.symbol).font(.system(size: 13, weight: .medium)).frame(width: 18)
                Text(kind.title).font(.system(size: 12.5, weight: .medium)).lineLimit(1)
                Spacer(minLength: 4)
                Image(systemName: on ? "checkmark.circle.fill" : "circle")
                    .foregroundStyle(on ? Color.accentColor : Color.secondary)
            }
            .padding(.horizontal, 12)
            .frame(height: 38)
            .background(GlassCardBackground(highlighted: on, radius: 10))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
    }

    private var accessibility: some View {
        VStack(spacing: 24) {
            header(symbol: "hand.raised.fill", tint: Color(red: 0.45, green: 0.68, blue: 1.0),
                   title: "See when AI is replying",
                   text: "With Accessibility, AI activity can count replies being written in the Claude, ChatGPT, Gemini and Grok apps and in your browsers.")
            GlassCard {
                VStack(alignment: .leading, spacing: 10) {
                    NoteLine("eye.slash", "It never reads or saves your chats. It only checks for the Stop button and limit notices.")
                    NoteLine("lock.fill", "Nothing leaves this Mac.")
                }
            }
            if access.granted {
                Label("Accessibility is on", systemImage: "checkmark.circle.fill")
                    .font(.system(size: 13, weight: .semibold)).foregroundStyle(UI.good)
            } else {
                VStack(spacing: 8) {
                    Button("Allow Accessibility…") { AccessibilityAccess.request() }
                        .buttonStyle(.borderedProminent).controlSize(.large)
                    Text("Turn on Glass Widgets in the list that opens, then come back here.")
                        .font(.system(size: 11.5)).foregroundStyle(.secondary)
                }
            }
        }
    }

    private var accounts: some View {
        VStack(spacing: 16) {
            header(symbol: "gauge.with.dots.needle.33percent", tint: Color(red: 0.93, green: 0.6, blue: 0.45),
                   title: "Know your limits",
                   text: "Click Sign in and the site opens in your browser. If you're already signed in there, AI limits shows how much you have left and when it resets.")
            BrowserCard(compact: true)
            VStack(spacing: 8) {
                ForEach(AISite.allCases) { AccountCard(site: $0, compact: true) }
            }
            NoteLine("lock.fill", "Only used to ask claude.ai, chatgpt.com, grok.com and cursor.com (for Grok Bot) for your usage.")
        }
        .onAppear {
            guard !WindowPreview.active else { return }
            Services.shared.accounts.start()
            Services.shared.browser.start()
        }
    }

    // MARK: Pieces

    private func header(icon: Image? = nil, symbol: String? = nil, tint: Color = .white, title: String, text: String) -> some View {
        VStack(spacing: 12) {
            if let icon {
                icon.resizable().frame(width: 64, height: 64).accessibilityHidden(true)
            } else if let symbol {
                SymbolTile(symbol: symbol, tint: tint, size: 54)
            }
            Text(title).font(.system(size: 22, weight: .bold))
            Text(text).font(.system(size: 13)).foregroundStyle(.secondary)
                .multilineTextAlignment(.center)
                .fixedSize(horizontal: false, vertical: true)
                .frame(maxWidth: 440)
        }
    }

    private var footer: some View {
        HStack {
            HStack(spacing: 6) {
                ForEach(Step.allCases, id: \.self) { s in
                    Capsule().fill(s == step ? Color.white : Color.white.opacity(0.25))
                        .frame(width: s == step ? 16 : 6, height: 6)
                }
            }
            Spacer()
            if step != .widgets {
                Button("Skip") { advance() }.buttonStyle(.plain).foregroundStyle(.secondary).padding(.trailing, 8)
            }
            Button(step == .accounts ? "Done" : "Continue") { advance() }
                .buttonStyle(.borderedProminent)
                .keyboardShortcut(.defaultAction)
        }
        .padding(.horizontal, 24)
        .padding(.vertical, 16)
        .background(Color.black.opacity(0.25))
        .overlay(alignment: .top) { Rectangle().fill(UI.hairline).frame(height: 1) }
        .animation(.easeOut(duration: 0.2), value: step)
    }

    private func advance() {
        guard let next = Step(rawValue: step.rawValue + 1) else { onFinish(); return }
        withAnimation(.easeInOut(duration: 0.3)) { step = next }
    }
}
