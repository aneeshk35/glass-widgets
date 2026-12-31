import SwiftUI

/// Connecting a school, on the Accounts page.
struct SchoolAccountCard: View {
    @ObservedObject private var store = SchoolWorkStore.shared
    @ObservedObject private var permissions = PermissionWatcher.shared
    @State private var editing = false
    @State private var profiles: [SchoolProfile] = []
    @State private var chosen = ""
    @State private var address = ""
    @State private var useHome = true
    @State private var useClassroom = true
    @State private var direct = true
    @State private var suggestions: [String] = []
    @State private var searching = false

    private static let tint = Color(red: 0.62, green: 0.80, blue: 0.55)

    init() {}

    #if DEBUG
    /// For checking the card's states by eye.
    init(posing store: SchoolWorkStore, editing: Bool = false, profiles: [SchoolProfile] = [], suggestions: [String] = []) {
        _store = ObservedObject(wrappedValue: store)
        _editing = State(initialValue: editing)
        _profiles = State(initialValue: profiles)
        _chosen = State(initialValue: profiles.first?.id ?? "")
        _suggestions = State(initialValue: suggestions)
    }
    #endif

    var body: some View {
        GlassCard {
            VStack(alignment: .leading, spacing: 14) {
                SettingRow(symbol: "graduationcap.fill", title: "Your school", detail: detail, tint: Self.tint) {
                    HStack(spacing: 10) {
                        if store.checking || store.connecting { ProgressView().controlSize(.small) }
                        if editing {
                            Button("Cancel") { editing = false; store.clearError() }
                        } else if store.connection == nil {
                            Button("Connect") { begin() }.buttonStyle(.borderedProminent)
                        } else {
                            Button("Check now") { store.checkNow() }.disabled(store.checking)
                            Button("Change") { begin() }
                            Button("Disconnect") { store.disconnect() }.help("Forgets your school and deletes the saved assignments and grades from this Mac")
                        }
                    }
                }
                if let error = store.connectError { Text(error).font(.system(size: 11.5)).foregroundStyle(UI.warn).padding(.leading, 48) }
                if editing {
                    setup.padding(.leading, 48)
                } else if let c = store.connection {
                    VStack(alignment: .leading, spacing: 12) {
                        if c.home != nil { homeRow(c) }
                        switch c.classroom {
                        case .off: EmptyView()
                        case .direct: classroomRow(c)
                        case .calendars: calendarRow
                        }
                    }
                    .padding(.leading, 48)
                }
                if editing || store.connection != nil {
                    NoteLine("lock.fill", privacy)
                        .padding(.leading, 48)
                }
            }
        }
        .onChange(of: store.connects) { editing = false }
    }

    private var privacy: String {
        let google = editing ? useClassroom && direct : store.connection?.classroom == .direct
        return (google ? "Your Home Access sign-in is only sent to that site, and your Google sign-in only to Google Classroom." : "Your Home Access sign-in is only sent to that site. Your Google sign-in isn't used.")
            + " Schoolwork only reads: it can't turn work in or change anything at school. Assignments and grades stay on this Mac, and Disconnect deletes them."
    }

    private var detail: String {
        guard let c = store.connection else { return "Shows what's due, what's missing and your grades, using the Home Access and Google Classroom sign-ins already in your school browser profile." }
        return "Using the \(c.profileName) profile in \(c.browser?.name ?? "your browser"). Checked about every 10 minutes while your widgets are visible."
    }

    // MARK: Setting up

    private var setup: some View {
        VStack(alignment: .leading, spacing: 14) {
            if profiles.isEmpty, !searching {
                Text("No Chrome profile found. Open Chrome, sign in with your school account, then try again.").font(.system(size: 12)).foregroundStyle(.secondary)
                Button("Try again") { begin() }
            } else {
                HStack(spacing: 10) {
                    Text("School profile").frame(width: 130, alignment: .leading).foregroundStyle(.secondary)
                    Picker("School profile", selection: $chosen) {
                        ForEach(profiles) { p in Text(manyBrowsers ? "\(p.browser.name): \(p.title)" : p.title).tag(p.id) }
                    }
                    .labelsHidden().frame(maxWidth: 320)
                    .onChange(of: chosen) {
                        // An address found in the other profile may be another school's.
                        if suggestions.contains(where: { site($0) == address }) { address = "" }
                        suggestions = []
                        findSites()
                    }
                }
                HStack(alignment: .firstTextBaseline, spacing: 10) {
                    Toggle("Home Access Center", isOn: $useHome).toggleStyle(.checkbox).frame(width: 130 + 20, alignment: .leading).fixedSize()
                    VStack(alignment: .leading, spacing: 7) {
                        TextField("Paste any page from it, like https://hac.yourschool.org/HomeAccess", text: $address)
                            .textFieldStyle(.roundedBorder).disabled(!useHome)
                        if useHome, !suggestions.isEmpty {
                            HStack(spacing: 6) {
                                Text("Found in this profile:").foregroundStyle(.secondary)
                                ForEach(suggestions, id: \.self) { host in
                                    Button(host) { address = site(host) }.buttonStyle(.link)
                                }
                            }
                            .font(.system(size: 11.5))
                        }
                        if useHome, let base { Text("Will read \(base)").font(.system(size: 11.5)).foregroundStyle(.secondary) }
                        else if useHome, !address.isEmpty { Text("That doesn't look like a web address.").font(.system(size: 11.5)).foregroundStyle(UI.warn) }
                    }
                }
                HStack(alignment: .firstTextBaseline, spacing: 10) {
                    Toggle("Google Classroom", isOn: $useClassroom).toggleStyle(.checkbox).frame(width: 130 + 20, alignment: .leading).fixedSize()
                    VStack(alignment: .leading, spacing: 7) {
                        Picker("How to read Google Classroom", selection: $direct) {
                            Text("Use the sign-in in this profile").tag(true)
                            Text("Only use class calendars on this Mac").tag(false)
                        }
                        .pickerStyle(.radioGroup).labelsHidden().disabled(!useClassroom)
                        Text(direct ? "Shows what's due and what's missing. Google has no official way to do this for students, so it can stop working when Google changes Classroom."
                             : "Shows due dates once your school account is in Calendar on this Mac. It can't show what's missing or turned in.")
                            .font(.system(size: 11.5)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                    }
                }
                HStack(spacing: 12) {
                    Button(store.connecting ? "Waiting for macOS" : "Connect") { connect() }.buttonStyle(.borderedProminent).disabled(!ready || store.connecting)
                    if useHome || (useClassroom && direct) {
                        Text("macOS asks once to let Glass Widgets use your browser's saved sign-ins. Choose Always Allow.")
                            .font(.system(size: 11.5)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                    }
                }
            }
        }
        .font(.system(size: 12))
    }

    private var manyBrowsers: Bool { Set(profiles.map(\.browser.bundleID)).count > 1 }
    private var base: String? { HomeAccess.base(from: address) }
    private var ready: Bool { profiles.contains { $0.id == chosen } && (useHome || useClassroom) && (!useHome || base != nil) }

    /// Reads profile names, and which sites each has cookies for, so the right one can be suggested.
    private func begin() {
        editing = true
        store.clearError()
        searching = true
        suggestions = []
        address = store.connection?.home ?? ""
        useHome = store.connection == nil || store.connection?.home != nil
        useClassroom = store.connection?.classroom != .off
        direct = store.connection?.classroom != .calendars
        let current = store.connection.map { $0.browserID + "|" + $0.profile }
        DispatchQueue.global(qos: .userInitiated).async {
            let found = SchoolChrome.profiles()
            var hosts: [String: [String]] = [:]
            let best = SchoolChrome.suggested(found) { p in
                if let known = hosts[p.id] { return known }
                let h = SchoolChrome.hosts(p.browser, profile: p.folder)
                hosts[p.id] = h
                return h
            }
            DispatchQueue.main.async {
                profiles = found
                searching = false
                chosen = found.contains { $0.id == current } ? current! : best?.id ?? ""
                findSites()
            }
        }
    }

    private func site(_ host: String) -> String { "https://\(host)\(HomeAccess.commonPath)" }

    /// Offers what it finds and never fills it in: this is where the school password goes, so the
    /// person says which site is theirs.
    private func findSites() {
        guard let p = profiles.first(where: { $0.id == chosen }) else { suggestions = []; return }
        DispatchQueue.global(qos: .userInitiated).async {
            let found = SchoolChrome.homeSuggestions(SchoolChrome.hosts(p.browser, profile: p.folder), domain: p.domain ?? p.email.split(separator: "@").last.map(String.init))
            DispatchQueue.main.async {
                guard chosen == p.id else { return }
                suggestions = found
            }
        }
    }

    private func connect() {
        guard let p = profiles.first(where: { $0.id == chosen }) else { return }
        // The profile's own account, when it's a school's. If not, it's looked for among the others there.
        let account = p.email.isEmpty || (p.domain == nil && SchoolChrome.isPersonal(p.email)) ? nil : GoogleClassroom.mark(p.email)
        // Unless another was picked with Account.
        let known = store.connection.flatMap { $0.browserID == p.browser.bundleID && $0.profile == p.folder ? $0.account : nil }
        let way: SchoolConnection.Classroom = !useClassroom ? .off : direct ? .direct : .calendars
        store.connect(SchoolConnection(browserID: p.browser.bundleID, profile: p.folder, profileName: p.name.isEmpty ? p.folder : p.name,
                                       home: useHome ? base : nil, classroom: way, account: way == .direct ? known ?? account : nil))
    }

    // MARK: Connected

    private func homeRow(_ c: SchoolConnection) -> some View {
        HStack(alignment: .center, spacing: 12) {
            words("Home Access Center", homeText(c))
            Spacer(minLength: 12)
            pill(store.home)
            switch store.home {
            case .signedOut: Button("Sign in") { store.openHome() }.buttonStyle(.borderedProminent)
            case .trouble(.needsAllow): Button("Allow again") { store.allowAgain() }.buttonStyle(.borderedProminent)
            case .trouble(.folderBlocked): Button("Open Full Disk Access") { PrivacyPane.open("Privacy_AllFiles") }.buttonStyle(.borderedProminent)
            case .trouble(.otherStudent): Button("Switch") { store.switchStudent() }.buttonStyle(.borderedProminent)
            default: Button("Open") { store.openHome() }
            }
        }
    }

    @ViewBuilder private func pill(_ status: SchoolStatus) -> some View {
        switch status {
        case .off: StatusPill(text: "Not set up")
        case .unchecked: StatusPill(text: "Not checked yet")
        // Not "Signed in": the browser's own sign-in may have run out while this one was kept going.
        case .ok: StatusPill(text: "Connected", tone: .good)
        case .signedOut: StatusPill(text: "Signed out", tone: .warn)
        case .trouble(.empty): StatusPill(text: "No classes")
        case .trouble(.otherStudent): StatusPill(text: "Another student", tone: .warn)
        case .trouble(.partly): StatusPill(text: "Partly read", tone: .warn)
        case .trouble: StatusPill(text: "Couldn't read", tone: .warn)
        }
    }

    private func classroomRow(_ c: SchoolConnection) -> some View {
        HStack(alignment: .center, spacing: 12) {
            words("Google Classroom", directText(c))
            Spacer(minLength: 12)
            pill(store.classroom)
            let others = store.data.classroomAccounts
            if others.contains(where: { $0 != store.data.classroomEmail }) {
                Menu("Account") {
                    ForEach(others, id: \.self) { email in
                        Button { store.useAccount(email) } label: {
                            if email == store.data.classroomEmail { Label(email, systemImage: "checkmark") } else { Text(email) }
                        }
                    }
                }
                .fixedSize()
            }
            switch store.classroom {
            case .signedOut: Button("Sign in") { store.openClassroom() }.buttonStyle(.borderedProminent)
            case .trouble(.needsAllow): if c.home == nil { Button("Allow again") { store.allowAgain() }.buttonStyle(.borderedProminent) }
            case .trouble(.folderBlocked): if c.home == nil { Button("Open Full Disk Access") { PrivacyPane.open("Privacy_AllFiles") }.buttonStyle(.borderedProminent) }
            default: Button("Open") { store.openClassroom() }
            }
        }
    }

    private func directText(_ c: SchoolConnection) -> String {
        let browser = c.browser?.name ?? "Chrome", email = store.data.classroomEmail ?? ""
        let last = store.data.classroomReadAt.map { "Last read \(AccountCard.relative($0))." }
        switch store.classroom {
        case .off, .unchecked: return email.isEmpty ? "What's due and what's missing." : email
        case .ok: return said(email + ".", last)
        case .signedOut where store.accountMissing: return said("Your school account isn't signed in to this \(browser) profile. Sign in to it, or pick another one with Account.", last)
        case .signedOut: return said("Google wants a fresh sign-in. If \(browser) hasn't been open for a while, opening Classroom there is usually enough.", last)
        case .trouble(let t):
            switch t {
            case .offline: return said("Couldn't reach it. Check your connection.", last)
            case .slowDown: return said("Google asked for fewer checks, so this waits an hour.", last)
            case .changed: return said("Google changed Classroom, so this version can't read it. Until it's updated, choose Change and use your class calendars instead.", last)
            case .empty: return said("\(email) isn't in any classes. If yours are under another account, "
                + (store.data.classroomAccounts.count > 1 ? "pick it with Account, " : "sign in to it in this \(browser) profile and choose Check now, ") + "or choose Change for another profile.", last)
            case .needsAllow: return said("macOS isn't letting Glass Widgets use \(browser)'s sign-ins.", last)
            case .folderBlocked: return said("macOS is keeping Glass Widgets out of \(browser)'s folder. Turn it on in Full Disk Access, then check again.", last)
            case .partly: return said("Read, but some of it is in a form this version doesn't know, so check the site too.", last)
            case .busy: return said("Waiting for macOS. It tries again by itself.", last)
            case .unreadable: return said("Couldn't read \(browser)'s sign-ins for this profile. Open \(browser) once and check again, or choose Change and pick the profile again.", last)
            case .failed, .choose, .otherStudent: return said("Classroom isn't answering properly right now. If this goes on, your school may block it: choose Change and use your class calendars instead.", last)
            }
        }
    }

    private var calendarRow: some View {
        HStack(alignment: .center, spacing: 12) {
            words("Google Classroom calendars", calendarText)
            Spacer(minLength: 12)
            switch store.calendars {
            case .off, .unchecked:
                StatusPill(text: "Not checked yet")
            case .notAllowed:
                StatusPill(text: "Not set up")
                Button("Allow Calendar") { store.allowCalendar() }
            case .found(0):
                StatusPill(text: "None found")
                Button("Choose calendars") { store.chooseCalendars() }.help("Opens Google's page for choosing which calendars it sends to your Mac")
                Button("Add account") { SchoolWorkStore.openInternetAccounts() }
            case .found(let n):
                StatusPill(text: n == 1 ? "1 class" : "\(n) classes", tone: .good)
                Button("Choose calendars") { store.chooseCalendars() }.help("Opens Google's page for choosing which calendars it sends to your Mac")
            }
        }
    }

    private var calendarText: String {
        switch store.calendars {
        case .off, .unchecked, .notAllowed:
            return "Google puts each class in its own calendar. Add your school Google account to this Mac with Calendars on, and allow Calendar here to see due dates."
        case .found(0):
            return "Add your school Google account to this Mac with Calendars on. If it's there already, tick your classes on Google's page with Choose calendars."
        case .found:
            return "Due dates from your class calendars, as fresh as Calendar's last sync. If a class isn't counted here, tick it with Choose calendars. They can't show what's missing or turned in, so tick finished work off yourself."
        }
    }

    private func words(_ title: String, _ detail: String) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            Text(title).font(.system(size: 12.5, weight: .medium))
            Text(detail).font(.system(size: 11.5)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        }
    }

    private func homeText(_ c: SchoolConnection) -> String {
        let browser = c.browser?.name ?? "Chrome", host = c.home.flatMap { URL(string: $0)?.host } ?? "", name = store.data.student?.name ?? ""
        let last = store.data.homeReadAt.map { "Last read \(AccountCard.relative($0))." }
        switch store.home {
        case .off, .unchecked: return host
        case .ok:
            let whose = name.isEmpty ? "If your sign-in has several students, this is the one chosen in Home Access." : "Showing \(name)."
            return ["\(host).", "\(store.data.grades.count) classes.", last, whose].compactMap { $0 }.joined(separator: " ")
        case .signedOut: return said("It usually signs you out after about 20 quiet minutes, for example while your Mac sleeps.", last)
        case .trouble(let t):
            switch t {
            case .offline: return said("Couldn't reach it. Check your connection.", last)
            case .failed, .slowDown: return said("The site isn't answering properly right now.", last)
            case .changed: return said("Home Access Center changed its page, so this version can't read it.", last)
            case .empty: return said("Home Access shows no classes right now. That's normal between terms. If you expected some, open it and look for a message.", last)
            case .choose: return said("Home Access is asking for a marking period, so Schoolwork can't read it right now.", last)
            case .otherStudent: return said("Another student is open in Home Access, so this still shows \(name.isEmpty ? "the one from before" : name). Switch to show the other one, or change it back there.", last)
            case .needsAllow: return said("macOS isn't letting Glass Widgets use \(browser)'s sign-ins.", last)
            case .folderBlocked: return said("macOS is keeping Glass Widgets out of \(browser)'s folder. Turn it on in Full Disk Access, then check again.", last)
            case .partly: return said("Read, but some of it is in a form this version doesn't know, so check the site too.", last)
            case .busy: return said("Waiting for macOS. It tries again by itself.", last)
            case .unreadable: return said("Couldn't read \(browser)'s sign-ins for this profile. Open \(browser) once and check again, or choose Change and pick the profile again.", last)
            }
        }
    }

    private func said(_ text: String, _ last: String?) -> String { [text, last].compactMap { $0 }.joined(separator: " ") }
}
