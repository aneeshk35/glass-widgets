import SwiftUI

final class MyCommandStore: FeatureStore {
    static let shared = MyCommandStore(.myCommand)
    static let sample = MyCommandStore(.myCommand, sample: true)

    struct Setup: Codable, Equatable {
        var command = ""
        var label = ""
        var unit = ""
        var seconds = 60
        /// Light up when the output contains this.
        var alert = ""

        var isEmpty: Bool { command.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
    }

    struct Result: Equatable {
        var hero: String
        var rest: [String]
        /// nil when it worked.
        var problem: String?
        var alert = false
        var at: Date
    }

    @Published private(set) var setup = Setup()
    @Published private(set) var result: Result?
    /// The last one that worked, shown dimmed when a later run fails.
    @Published private(set) var good: Result?
    @Published private(set) var running = false

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        if !sample { setup = load("setup") ?? Setup() }
    }

    override var interval: TimeInterval { setup.isEmpty ? .infinity : TimeInterval(min(max(setup.seconds, 5), 3600)) }

    func save(_ next: Setup) {
        guard !isSample else { return }
        if next.command != setup.command { result = nil; good = nil }
        setup = next
        save(next, "setup")
        skipUntil = .distantPast
        updateActive()
        if active { refreshNow() }
    }

    /// Someone pressed refresh, so don't wait out a pause after a timeout.
    func runAgain() { skipUntil = .distantPast; refreshNow() }

    private static let timeout: TimeInterval = 30
    /// A command that never ends would otherwise be started again and again.
    private var skipUntil = Date.distantPast

    override func refresh() async {
        let setup = await MainActor.run { () -> Setup? in
            guard !self.setup.isEmpty, Date() >= self.skipUntil else { return nil }
            self.running = true
            return self.setup
        }
        guard let setup else { return }
        let home = URL(fileURLWithPath: LocalCodePath.home)
        let out = await Shell.runUserCommand(setup.command, cwd: home, timeout: Self.timeout)
        let next = Self.read(out, alert: setup.alert, at: Date())
        publish {
            self.running = false
            // Edited while it ran: that answer belongs to the old command.
            guard setup.command == self.setup.command else { return }
            if out?.timedOut == true { self.skipUntil = Date().addingTimeInterval(300) }
            self.result = next
            if next.problem == nil { self.good = next }
        }
    }

    static func read(_ out: Shell.Output?, alert: String, at date: Date) -> Result {
        guard let out else { return Result(hero: "", rest: [], problem: "Couldn't start your shell", at: date) }
        let lines = Self.lines(out.out), errors = Self.lines(out.err)
        let wanted = alert.trimmingCharacters(in: .whitespaces)
        let hit = !wanted.isEmpty && (lines + errors).contains { $0.localizedCaseInsensitiveContains(wanted) }
        if out.timedOut { return Result(hero: "", rest: Array((lines + errors).suffix(3)), problem: "Stopped after 30 s", alert: hit, at: date) }
        if out.status != 0 { return Result(hero: "", rest: Array((errors.isEmpty ? lines : errors).suffix(3)), problem: "Exit \(out.status)", alert: hit, at: date) }
        return Result(hero: lines.first ?? "", rest: Array(lines.dropFirst().suffix(3)), alert: hit, at: date)
    }

    /// Lines with something on them, without colors and other terminal codes.
    static func lines(_ text: String) -> [String] {
        let plain = text.replacingOccurrences(of: "\u{1B}(\\[[0-9;?]*[ -/]*[@-~]|\\][^\u{07}\u{1B}]*(\u{07}|\u{1B}\\\\)|[@-Z\\\\-_])", with: "", options: .regularExpression)
        return plain.replacingOccurrences(of: "\r\n", with: "\n").split(separator: "\n").map { line in
            // A progress line rewrites itself after each return; only the last version counts.
            String(line.split(separator: "\r").last ?? "").replacingOccurrences(of: "\t", with: " ").trimmingCharacters(in: .whitespaces)
        }
        .filter { !$0.isEmpty }.map { String($0.prefix(300)) }
    }

    override func loadSample() {
        setup = Setup(command: "df -h /", label: "Free disk", unit: "", seconds: 300)
        result = Result(hero: "214Gi", rest: ["460Gi in all", "53% used"], at: Date())
    }

    /// What to keep showing after a failure. Not when the output has the text they want to be told about: then the failure is the news.
    static func stillShown(_ good: Result?, after r: Result) -> Result? {
        guard r.problem != nil, !r.alert, let good, !good.hero.isEmpty else { return nil }
        return good
    }

    var title: String { setup.label.isEmpty ? "My command" : setup.label }

    override func glance(at now: Date) -> Glance {
        if setup.isEmpty { return Glance(value: "", caption: "Set a command", art: .symbol("terminal")) }
        guard let r = result else { return Glance(value: "", caption: title, art: .symbol("terminal")) }
        if let problem = r.problem, let old = Self.stillShown(good, after: r), old.hero.count <= 12 {
            let age = DateText.short(old.at, from: now)
            return Glance(value: old.hero, unit: setup.unit.isEmpty ? nil : setup.unit, caption: age == "now" ? problem : "\(problem), \(age) old", alert: true)
        }
        if let problem = r.problem { return Glance(value: "", caption: problem, art: .symbol("exclamationmark.triangle"), alert: true) }
        if r.hero.isEmpty { return Glance(value: "", caption: "\(title): no output", art: .symbol("checkmark"), alert: r.alert) }
        if r.hero.count > 12 {
            return Glance(value: "", caption: title, art: .view(AnyView(
                Text(r.hero).font(.system(size: 14, weight: .regular)).multilineTextAlignment(.center).lineLimit(4).minimumScaleFactor(0.8)
                    .frame(width: 100))), alert: r.alert)
        }
        return Glance(value: r.hero, unit: setup.unit.isEmpty ? nil : setup.unit, caption: title, alert: r.alert)
    }
}

struct MyCommandWidget: FeatureWidget {
    static let shared = MyCommandStore.shared
    static let sample = MyCommandStore.sample
    static var options: AnyView? { AnyView(MyCommandOptions(store: .shared)) }
    @ObservedObject var store: MyCommandStore

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            WidgetHeader(store.title, "terminal") {
                if !store.setup.isEmpty {
                    IconButton("arrow.clockwise", "Run it now") { store.runAgain() }.opacity(store.running ? 0.35 : 1).disabled(store.running)
                }
            }
            if store.setup.isEmpty {
                SetupHint("Shows the output of any command you type.", button: "Set a command") { WidgetOptions.show(.myCommand) }
            } else if let r = store.result {
                if let old = MyCommandStore.stillShown(store.good, after: r) { show(old, failed: r) } else { show(r) }
            } else {
                LocalCodeCalm(text: "Running…")
            }
        }
    }

    private func show(_ r: MyCommandStore.Result, failed: MyCommandStore.Result? = nil) -> some View {
        VStack(alignment: .leading, spacing: 3) {
            Spacer(minLength: 0)
            if let problem = r.problem {
                Text(problem).font(G.number(20)).foregroundStyle(G.alert).lineLimit(1).minimumScaleFactor(0.6)
            } else if r.hero.isEmpty {
                Text("No output").font(G.body).foregroundStyle(G.secondary)
            } else {
                HStack(alignment: .firstTextBaseline, spacing: 3) {
                    Text(r.hero).font(G.number(r.hero.count > 12 ? 15 : 32)).lineLimit(r.hero.count > 12 ? 2 : 1).minimumScaleFactor(0.5)
                    if !store.setup.unit.isEmpty { Text(store.setup.unit).font(G.body).foregroundStyle(G.secondary).lineLimit(1) }
                }
                .foregroundStyle(r.alert ? G.alert : G.primary)
                .opacity(failed == nil ? 1 : 0.5)
            }
            if let problem = failed?.problem { Text(problem).font(G.caption).foregroundStyle(G.alert).lineLimit(1) }
            ForEach(Array((failed ?? r).rest.suffix(failed != nil ? 1 : r.hero.count > 12 ? 2 : 3).enumerated()), id: \.offset) { _, line in
                Text(line).font(.system(size: 9.5, design: .monospaced)).foregroundStyle(G.secondary).lineLimit(1)
            }
            Spacer(minLength: 0)
            TimelineView(.periodic(from: .now, by: 30)) { context in
                let age = DateText.short(r.at, from: context.date)
                Text(age == "now" ? "just now" : "\(age) ago").font(.system(size: 9.5)).foregroundStyle(G.tertiary)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
        .help(([failed?.problem ?? r.problem ?? r.hero] + (failed ?? r).rest).joined(separator: "\n"))
    }
}

enum MyCommandPresets {
    /// Starting points. None of them run until the person saves.
    static let all: [(String, MyCommandStore.Setup)] = [
        ("Free disk space", .init(command: "df -h / | awk 'NR==2 {print $4}'", label: "Free disk", seconds: 300)),
        ("Reviews waiting for you on GitHub", .init(command: "gh search prs --review-requested=@me --state=open --json number --jq length", label: "Reviews", seconds: 300)),
        ("Is a website up", .init(command: "curl -s -o /dev/null -m 10 -w '%{http_code}\\n' https://example.com", label: "example.com", seconds: 300, alert: "000")),
        ("Days until a date", .init(command: "echo $(( ($(date -j -f %Y-%m-%d 2027-06-01 +%s) - $(date +%s)) / 86400 ))", label: "Until June 1", unit: "days", seconds: 3600)),
        ("Homebrew updates", .init(command: "brew outdated --quiet | wc -l | tr -d ' '", label: "Homebrew", unit: "to update", seconds: 3600)),
    ]

    static var count: Int { all.count }
}

private struct MyCommandOptions: View {
    @ObservedObject var store: MyCommandStore
    @State private var draft = MyCommandStore.Setup()

    private static let times = [(5, "5 seconds"), (10, "10 seconds"), (30, "30 seconds"), (60, "minute"), (300, "5 minutes"), (900, "15 minutes"),
                                (1800, "30 minutes"), (3600, "hour")]

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            VStack(alignment: .leading, spacing: 4) {
                Text("Command").font(.caption).foregroundStyle(.secondary)
                TextField("uptime", text: $draft.command, axis: .vertical)
                    .font(.system(size: 12, design: .monospaced)).lineLimit(2...5).textFieldStyle(.roundedBorder).autocorrectionDisabled()
                Text("Runs in your own shell, from your home folder. The first line it prints is the big value.")
                    .font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            }
            HStack {
                TextField("Label", text: $draft.label)
                TextField("Unit", text: $draft.unit).frame(width: 90)
            }
            .textFieldStyle(.roundedBorder)
            Picker("Run every", selection: $draft.seconds) {
                ForEach(Self.times, id: \.0) { Text($0.1).tag($0.0) }
            }
            HStack {
                Text("Alert when it contains")
                TextField("error", text: $draft.alert).textFieldStyle(.roundedBorder)
            }
            HStack {
                Menu("Start from…") {
                    ForEach(MyCommandPresets.all, id: \.0) { name, preset in Button(name) { draft = preset } }
                }
                .fixedSize()
                Spacer()
                if store.setup != draft { Text("Not saved").font(.caption).foregroundStyle(.secondary) }
                Button("Save and run") { store.save(draft) }.keyboardShortcut(.defaultAction)
                    .disabled(store.setup == draft || (draft.isEmpty && store.setup.isEmpty))
            }
            Text("Nothing runs until you save. A command is stopped after 30 seconds. It's kept in this app's settings, so leave passwords out of it.")
                .font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        }
        .font(.system(size: 12.5))
        .onAppear { draft = store.setup }
    }
}
