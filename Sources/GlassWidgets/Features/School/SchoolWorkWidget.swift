import SwiftUI

struct SchoolWorkWidget: FeatureWidget {
    static let shared = SchoolWorkStore.shared
    static let sample = SchoolWorkStore.sample
    static var options: AnyView? { AnyView(SchoolWorkOptions(store: shared)) }
    @ObservedObject var store: SchoolWorkStore

    var body: some View {
        // Once a minute, so "tomorrow" becomes "today" by itself.
        TimelineView(.periodic(from: .now, by: 60)) { context in
            let board = store.board(at: context.date)
            VStack(alignment: .leading, spacing: 0) {
                WidgetHeader("Schoolwork", "graduationcap") {
                    if store.connection != nil, store.showGrades, store.connection?.home != nil, !board.waiting { tabs }
                }
                if store.connection == nil, store.connecting {
                    waiting("Waiting for macOS", "Choose Always Allow when it asks about \(store.askedBrowser)'s saved sign-ins.")
                } else if store.connection == nil {
                    SetupHint("See what's due, what's missing and your grades, from Home Access Center and Google Classroom.", button: "Connect your school") {
                        guard !store.isSample else { return }
                        MainWindowController.shared.show(.accounts)
                    }
                } else if board.waiting {
                    waiting("Reading your classes")
                } else if grades {
                    SchoolGrades(store: store, board: board, act: act)
                } else if board.allSignedOut {
                    signedOut(board)
                } else {
                    dueList(board, now: context.date)
                }
            }
        }
    }

    private func waiting(_ title: String, _ detail: String? = nil) -> some View {
        HStack(spacing: 9) {
            // Drawn, not a system spinner, which goes black on glass.
            PulsingDot(active: true)
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(G.bodyStrong)
                if let detail { Text(detail).font(G.caption).foregroundStyle(G.secondary).lineLimit(2).fixedSize(horizontal: false, vertical: true) }
            }
        }
        .frame(maxHeight: .infinity)
    }

    private var grades: Bool { store.showGrades && store.showingGrades && store.connection?.home != nil }

    private var tabs: some View {
        HStack(spacing: 10) {
            tab("Due", !grades) { store.show(grades: false) }
            tab("Grades", grades) { store.show(grades: true) }
        }
    }

    private func tab(_ title: String, _ on: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(title).font(G.label).foregroundStyle(on ? G.primary : G.tertiary).contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(on ? .isSelected : [])
    }

    // MARK: Signed out, nothing to show

    private func signedOut(_ board: SchoolBoard) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            ForEach(board.notices) { n in
                HStack(spacing: 8) {
                    Image(systemName: "person.crop.circle.badge.exclamationmark").font(.system(size: 13)).foregroundStyle(G.alert).frame(width: 18)
                    Text(n.text).font(G.bodyStrong).lineLimit(1)
                    Spacer(minLength: 4)
                    if let b = n.button, let a = n.action { ActionChip(b, prominent: true) { act(a) } }
                }
            }
            Text("Sign in opens your school profile in \(store.connection?.browser?.name ?? "Chrome")." + (board.readAt.map { " Last read \(DateText.short($0)) ago." } ?? ""))
                .font(G.caption).foregroundStyle(G.secondary).lineLimit(2).fixedSize(horizontal: false, vertical: true)
        }
        .frame(maxHeight: .infinity)
    }

    // MARK: Due

    @ViewBuilder private func dueList(_ board: SchoolBoard, now: Date) -> some View {
        let notices = Array(board.notices.prefix(2))
        let rows = SchoolPlan.top(board.missing, board.due, rows: notices.count == 2 ? 3 : 4)
        let rest = board.missing.count + board.due.count - rows.count
        if rows.isEmpty, board.checking {
            waiting("Checking what's due")
        } else if rows.isEmpty {
            empty(board)
        } else {
            VStack(spacing: 0) {
                ForEach(rows) { item in
                    SchoolRow(store: store, item: item, now: now, more: rest > 0 && item.id == rows.last?.id ? rest : 0)
                }
            }
            .padding(.top, 5)
            Spacer(minLength: 0)
        }
        ForEach(notices) { notice($0) }
    }

    private func empty(_ board: SchoolBoard) -> some View {
        HStack(spacing: 10) {
            Image(systemName: board.certain ? "checkmark" : board.covered == nil ? "questionmark.circle" : "tray")
                .font(.system(size: 20, weight: .light)).frame(width: 26).foregroundStyle(board.certain ? G.primary : G.secondary)
            VStack(alignment: .leading, spacing: 2) {
                Text(board.certain ? "Nothing due" : board.covered.map { "Nothing due in \($0)" } ?? "Couldn't check what's due").font(G.bodyStrong).lineLimit(2)
                Text(board.covered == nil && !board.certain ? "It's checked again every 10 minutes." : "For the next \(board.days) days.")
                    .font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
            }
        }
        .frame(maxHeight: .infinity)
    }

    private func notice(_ n: SchoolBoard.Notice) -> some View {
        HStack(spacing: 6) {
            Circle().fill(G.alert).frame(width: 5, height: 5).padding(.horizontal, 3.5)
            Text(n.text).font(.system(size: 10.5, weight: .medium)).foregroundStyle(G.alert).lineLimit(1).layoutPriority(1)
            if let age = n.age { Text("last read \(age)").font(G.caption).foregroundStyle(G.secondary).lineLimit(1) }
            Spacer(minLength: 4)
            if let b = n.button, let a = n.action { ActionChip(b) { act(a) } }
        }
        .frame(height: 21)
    }

    private func act(_ action: SchoolBoard.Notice.Action) {
        guard !store.isSample else { return }
        switch action {
        case .signIn, .openHome: store.openHome()
        case .signInClassroom, .openClassroom: store.openClassroom()
        case .account: MainWindowController.shared.show(.accounts)
        case .switchStudent: store.switchStudent()
        case .allow: store.allowAgain()
        case .calendar: store.allowCalendar()
        case .addAccount: SchoolWorkStore.openInternetAccounts()
        case .fullDisk: PrivacyPane.open("Privacy_AllFiles")
        case .retry: store.checkNow()
        }
    }
}

private struct SchoolRow: View {
    @ObservedObject var store: SchoolWorkStore
    let item: SchoolItem
    let now: Date
    let more: Int
    @State private var hovering = false

    var body: some View {
        let when = SchoolText.due(item, at: now), today = when.hasPrefix("today")
        HStack(spacing: 6) {
            Button { withAnimation(.easeOut(duration: 0.2)) { store.hide(item) } } label: {
                Image(systemName: hovering ? "checkmark.circle" : "circle").font(.system(size: 11, weight: .regular))
                    .foregroundStyle(hovering ? G.primary : G.tertiary)
                    .frame(width: 12, height: 21).contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .onHover { hovering = $0 }
            .help("Hide this here. It doesn't turn anything in.")
            .accessibilityLabel("Hide \(item.title)")
            Button { store.open(item) } label: {
                HStack(spacing: 6) {
                    Text(item.title).font(G.bodyStrong).lineLimit(1).truncationMode(.tail).layoutPriority(1)
                    Text(item.course).font(G.caption).foregroundStyle(G.secondary).lineLimit(1).truncationMode(.tail).frame(minWidth: 44, alignment: .leading)
                    Spacer(minLength: 0)
                    Text(when).font(G.number(10.5, weight: .medium)).foregroundStyle(item.needsYou ? G.alert : today ? G.primary : G.secondary)
                        .fixedSize().layoutPriority(2)
                }
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .help(SchoolText.full(item))
            if more > 0 { Text("+\(more) more").font(G.caption).foregroundStyle(G.tertiary).fixedSize() }
        }
        .frame(height: 22)
    }
}

private struct SchoolGrades: View {
    @ObservedObject var store: SchoolWorkStore
    let board: SchoolBoard
    let act: (SchoolBoard.Notice.Action) -> Void

    var body: some View {
        // Whose grades these are, since one sign-in can hold several children.
        let notice = board.homeNotice, name = store.data.student?.name ?? ""
        if board.grades.isEmpty {
            Text(board.gradesKnown ? "No grades yet this term." : board.checking ? "Checking your grades." : "No grades have been read yet.")
                .font(G.body).foregroundStyle(G.secondary).frame(maxHeight: .infinity)
        } else {
            let shown = Array(board.grades.prefix(board.grades.count > 8 ? 7 : 8)), half = (shown.count + 1) / 2
            Button { store.openGrades() } label: {
                HStack(alignment: .top, spacing: 18) {
                    column(Array(shown.prefix(max(half, min(shown.count, 4)))), more: 0)
                    column(Array(shown.dropFirst(max(half, min(shown.count, 4)))), more: board.grades.count - shown.count)
                }
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .padding(.top, 6)
            .help("Open Home Access")
            Spacer(minLength: 0)
        }
        HStack(spacing: 6) {
            if let notice { Text(notice.text).font(.system(size: 10.5, weight: .medium)).foregroundStyle(G.alert).lineLimit(1) }
            if let age = board.gradesAge { Text("last read \(age)").font(G.caption).foregroundStyle(G.secondary).lineLimit(1) }
            if notice == nil, !name.isEmpty { Text(name).font(G.caption).foregroundStyle(G.tertiary).lineLimit(1) }
            Spacer(minLength: 4)
            if let b = notice?.button, let a = notice?.action { ActionChip(b) { act(a) } }
        }
        .frame(height: notice == nil && board.gradesAge == nil && name.isEmpty ? 0 : 21)
    }

    private func column(_ grades: [SchoolGrade], more: Int) -> some View {
        VStack(spacing: 0) {
            ForEach(grades) { g in
                HStack(spacing: 6) {
                    Text(g.course).font(G.body).foregroundStyle(G.secondary).lineLimit(1).truncationMode(.tail)
                    Spacer(minLength: 0)
                    Text(g.average ?? "–").font(G.number(12.5)).foregroundStyle(g.average == nil ? G.tertiary : G.primary).fixedSize()
                }
                .frame(height: 22)
                .help(g.average.map { "\(g.course): \($0)" } ?? "\(g.course): no average yet")
            }
            if more > 0 { Text("+\(more) more").font(G.caption).foregroundStyle(G.tertiary).frame(maxWidth: .infinity, alignment: .leading).frame(height: 22) }
        }
        .frame(maxWidth: .infinity)
    }
}

/// The gear on the widget's card, and "Schoolwork options…" from its right-click menu.
private struct SchoolWorkOptions: View {
    @ObservedObject var store: SchoolWorkStore

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Picker("Look ahead", selection: Binding(get: { store.days }, set: store.setDays)) {
                ForEach(SchoolWorkStore.dayChoices, id: \.self) { Text("\($0) days").tag($0) }
            }
            Picker("Missing work from", selection: Binding(get: { store.back }, set: store.setBack)) {
                ForEach(SchoolWorkStore.backChoices, id: \.self) { Text($0 == 0 ? "Any time" : "The past \($0) days").tag($0) }
            }
            Toggle("Show grades", isOn: Binding(get: { store.showGrades }, set: store.setShowGrades))
            Toggle("Show your average in the simple look when nothing is due", isOn: Binding(get: { store.gradesInSimple }, set: store.setGradesInSimple))
                .disabled(!store.showGrades)
            if !store.courses.isEmpty {
                Divider()
                Text("Classes").font(.system(size: 12, weight: .semibold))
                ScrollView {
                    VStack(alignment: .leading, spacing: 6) {
                        ForEach(store.courses, id: \.self) { course in
                            Toggle(isOn: Binding(get: { !store.isMuted(course) }, set: { store.setMuted(course, !$0) })) { Text(course).lineLimit(1) }
                        }
                    }
                    .frame(maxWidth: .infinity, alignment: .leading)
                }
                .frame(height: min(CGFloat(store.courses.count) * 24, 190))
            }
            if !store.data.hidden.isEmpty { Button("Bring back everything you ticked off") { store.unhideAll() } }
            Button(store.connection == nil ? "Connect your school…" : "School account…") { MainWindowController.shared.show(.accounts) }.buttonStyle(.link)
        }
        .font(.system(size: 12))
    }
}
