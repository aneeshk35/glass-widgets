import AppKit
import SwiftUI

/// What uses the most processor and memory, with a careful way to quit it. Samples only while visible.
final class ProcessKillerStore: FeatureStore {
    static let shared = ProcessKillerStore(.processKiller)
    static let sample = ProcessKillerStore(.processKiller, sample: true)

    enum Order: String, Codable { case cpu, memory }
    struct Row: Identifiable, Equatable {
        /// `rest` is everything that can't be listed: macOS itself and other users.
        enum Kind: Equatable { case app, process, system, rest }
        var id: String
        var kind: Kind
        var name: String
        var detail: String
        /// 1 is one full processor core.
        var cpu: Double
        var memory: UInt64
        /// The process to quit: the app itself, or the one process of the row.
        var target: AgentToolsProc.ID?
        var path: String
    }

    @Published private(set) var rows: [Row] = []
    @Published private(set) var order = Order.cpu
    @Published private(set) var looked = false
    @Published private(set) var note: String?

    private struct Times { var cpu: [AgentToolsProc.ID: UInt64]; var at: UInt64; var whole: Double? }
    /// Only touched inside `refresh`, which never overlaps.
    private var before: Times?
    private var paths: [AgentToolsProc.ID: String] = [:]

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        if !sample { order = load("order") ?? .cpu }
    }

    override var interval: TimeInterval { 4 }

    override func refresh() async {
        if before == nil || Self.seconds(since: before!.at) > 15 {
            // Processor use is a difference between two looks, so a fresh start needs a first one.
            before = Times(cpu: Dictionary(AgentToolsProc.all().compactMap { p in AgentToolsProc.usage(p.id.pid).map { (p.id, $0.cpu) } }, uniquingKeysWith: { a, _ in a }),
                           at: DispatchTime.now().uptimeNanoseconds, whole: AgentToolsProc.everything()?.cpu)
            try? await Task.sleep(for: .seconds(1))
        }
        let apps = await MainActor.run {
            NSWorkspace.shared.runningApplications.compactMap { a -> (String, Int32, String)? in
                a.bundleURL.map { ($0.path, a.processIdentifier, a.localizedName ?? $0.deletingPathExtension().lastPathComponent) }
            }
        }
        guard let before else { return }
        let past = Self.seconds(since: before.at), whole = AgentToolsProc.everything()
        var now = Times(cpu: [:], at: DispatchTime.now().uptimeNanoseconds, whole: whole?.cpu)
        var list: [Sample] = []
        var known: [AgentToolsProc.ID: String] = [:]
        for p in AgentToolsProc.all() {
            guard let u = AgentToolsProc.usage(p.id.pid) else { continue }
            now.cpu[p.id] = u.cpu
            let path = paths[p.id] ?? AgentToolsProc.path(p.id.pid)
            known[p.id] = path
            let used = before.cpu[p.id].map { u.cpu > $0 ? u.cpu - $0 : 0 } ?? 0
            list.append(Sample(id: p.id, name: p.name, path: path, cpu: Double(used) / 1e9 / max(past, 0.1), memory: u.memory))
        }
        self.before = now
        paths = known
        let all = Self.group(list, apps: Dictionary(apps.map { ($0.0, (pid: $0.1, name: $0.2)) }, uniquingKeysWith: { a, _ in a }))
        // Enough for either order.
        let top = Set(all.sorted { $0.cpu > $1.cpu }.prefix(8).map(\.id) + all.sorted { $0.memory > $1.memory }.prefix(8).map(\.id))
        var rows = all.filter { top.contains($0.id) }.map { row -> Row in
            guard row.kind == .process, let t = row.target else { return row }
            var r = row
            r.name = AgentToolsProc.label(t.pid, name: row.name)
            r.detail = AgentToolsFolder.name(AgentToolsProc.folder(t.pid))
            if r.detail == "/" || r.detail == "Home" { r.detail = "" }
            return r
        }
        if let whole, let earlier = before.whole {
            rows.append(Self.rest(cpu: (whole.cpu - earlier) / max(past, 0.1), memory: whole.memory, listed: list))
        }
        let done = rows
        publish {
            self.rows = done
            self.looked = true
        }
    }

    /// What's left of the whole Mac's use after everything this widget can look into.
    static func rest(cpu: Double, memory: UInt64, listed: [Sample]) -> Row {
        let seen = listed.reduce(UInt64(0)) { $0 + $1.memory }
        return Row(id: "rest", kind: .rest, name: "Everything else", detail: "macOS and other users", cpu: max(0, cpu - listed.reduce(0) { $0 + $1.cpu }),
                   memory: memory > seen ? memory - seen : 0, target: nil, path: "")
    }

    private static func seconds(since t: UInt64) -> Double { Double(DispatchTime.now().uptimeNanoseconds - t) / 1e9 }

    struct Sample { var id: AgentToolsProc.ID; var name: String; var path: String; var cpu: Double; var memory: UInt64 }

    /// An app and its helpers are one row. Other programs get a row each, since quitting "all of node"
    /// would hit unrelated work. Parts of macOS are added up by name and can't be quit.
    static func group(_ samples: [Sample], apps: [String: (pid: Int32, name: String)]) -> [Row] {
        var rows: [String: Row] = [:]
        var parts: [String: Int] = [:]
        for s in samples {
            var row: Row
            if let bundle = appPath(s.path), let app = apps[bundle] {
                let main = samples.first { $0.id.pid == app.pid }
                let guarded = AgentToolsProc.isProtected(pid: app.pid, name: main?.name ?? app.name, path: main?.path ?? s.path)
                row = Row(id: bundle, kind: guarded ? .system : .app, name: app.name, detail: "", cpu: 0, memory: 0, target: guarded ? nil : main?.id, path: main?.path ?? "")
            } else if AgentToolsProc.isProtected(pid: s.id.pid, name: s.name, path: s.path) {
                let name = s.name.hasPrefix("com.apple.WebKit.WebContent") ? "Web pages" : s.name.hasPrefix("com.apple.") ? String(s.name.dropFirst(10)) : s.name
                row = Row(id: "system \(name)", kind: .system, name: name, detail: "part of macOS", cpu: 0, memory: 0, target: nil, path: s.path)
            } else {
                row = Row(id: "pid \(s.id.pid) \(s.id.start)", kind: .process, name: s.name, detail: "", cpu: 0, memory: 0, target: s.id, path: s.path)
            }
            if let old = rows[row.id] { row = old }
            row.cpu += s.cpu
            row.memory += s.memory
            rows[row.id] = row
            parts[row.id, default: 0] += 1
        }
        return rows.values.map { r in
            var r = r
            if r.kind == .app, let n = parts[r.id], n > 1 { r.detail = "\(n) processes" }
            return r
        }
    }

    /// "/Applications/Chrome.app" for anything inside it, but not for command line tools an app ships with.
    static func appPath(_ path: String) -> String? {
        guard let r = path.range(of: ".app/"), !path.contains(".app/Contents/Developer/") else { return nil }
        return String(path[..<r.lowerBound]) + ".app"
    }

    func set(_ order: Order) { self.order = order; save(order, "order") }

    var sorted: [Row] {
        rows.sorted { a, b in
            let x = order == .cpu ? a.cpu : Double(a.memory), y = order == .cpu ? b.cpu : Double(b.memory)
            return x == y ? a.id < b.id : x > y
        }
    }

    /// Only from the confirmed button. Checked again right before: same process, same program.
    func quit(_ row: Row) {
        guard !isSample, let target = row.target else { return }
        let asked: Bool
        if row.kind == .app {
            guard let app = NSRunningApplication(processIdentifier: target.pid), let now = AgentToolsProc.info(target.pid), now.id == target, now.mine,
                  app.bundleURL?.path == row.id, AgentToolsProc.path(target.pid) == row.path,
                  !AgentToolsProc.isProtected(pid: target.pid, name: now.name, path: row.path) else { say("\(row.name) already changed"); return }
            asked = app.terminate()
        } else {
            asked = AgentToolsProc.quit(target, path: row.path)
        }
        guard asked else { say("Couldn't quit \(row.name)"); return }
        say("Asked \(row.name) to quit", for: 4)
        DispatchQueue.main.asyncAfter(deadline: .now() + 4) {
            if AgentToolsProc.isAlive(target) {
                self.say(row.kind == .app ? "\(row.name) is still open. It may be asking to save." : "\(row.name) is still running")
            }
            self.refreshNow()
        }
    }

    private func say(_ text: String, for seconds: TimeInterval = 6) {
        note = text
        DispatchQueue.main.asyncAfter(deadline: .now() + seconds) { if self.note == text { self.note = nil } }
    }

    override func loadSample() {
        looked = true
        func make(_ name: String, _ kind: Row.Kind, _ detail: String, _ cpu: Double, _ memory: UInt64) -> Row {
            Row(id: name, kind: kind, name: name, detail: detail, cpu: cpu, memory: memory * 1_000_000, target: kind == .system ? nil : .init(pid: 0, start: 0), path: "")
        }
        rows = [make("Google Chrome", .app, "34 processes", 1.42, 6200), make("vite", .process, "storefront", 0.88, 940), make("Web pages", .system, "part of macOS", 0.31, 820),
                make("Figma", .app, "7 processes", 0.24, 2400), make("Slack", .app, "6 processes", 0.06, 1100)]
    }

    static func percent(_ v: Double) -> String { "\(Int((v * 100).rounded()))%" }

    override func glance(at now: Date) -> Glance {
        // The rest is many things added up, so it only leads when it alone keeps a whole core busy.
        guard looked, let first = sorted.first(where: { $0.kind != .rest || (order == .cpu && $0.cpu >= 1) }) else { return Glance(value: "", caption: "measuring", art: .symbol("flame")) }
        // The ring is its share of the whole Mac.
        if order == .cpu {
            return Glance(value: "\(Int((first.cpu * 100).rounded()))", unit: "%", caption: first.name,
                          art: .ring(first.cpu / Double(max(ProcessInfo.processInfo.activeProcessorCount, 1))))
        }
        let parts = Format.size(Int64(first.memory)).split(separator: " ")
        return Glance(value: String(parts[0]), unit: String(parts[1]), caption: first.name,
                      art: .ring(Double(first.memory) / Double(ProcessInfo.processInfo.physicalMemory)))
    }
}

struct ProcessKillerWidget: FeatureWidget {
    static let shared = ProcessKillerStore.shared
    static let sample = ProcessKillerStore.sample
    static var options: AnyView? { AnyView(ProcessKillerOptions()) }
    @ObservedObject var store: ProcessKillerStore
    @State private var frozen: [String]?

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Process Killer", "flame") {
                HStack(spacing: 10) {
                    tab("Processor", .cpu)
                    tab("Memory", .memory)
                }
            }
            if !store.looked {
                EmptyHint(text: "Measuring").frame(maxHeight: .infinity)
            } else {
                VStack(spacing: 1) { ForEach(shown) { row($0) } }
                    .padding(.top, 6)
                    .onHover { inside in frozen = inside ? shown.map(\.id) : nil }
                Spacer(minLength: 0)
                if let note = store.note { Text(note).font(G.caption).foregroundStyle(G.primary).lineLimit(1) }
            }
        }
    }

    /// The same rows in the same places while the pointer is on them.
    private var shown: [ProcessKillerStore.Row] {
        let limit = store.note == nil ? 5 : 4
        guard let frozen else { return Array(store.sorted.prefix(limit)) }
        return Array(frozen.compactMap { id in store.rows.first { $0.id == id } }.prefix(limit))
    }

    private func tab(_ title: String, _ order: ProcessKillerStore.Order) -> some View {
        Button { store.set(order); frozen = nil } label: {
            Text(title).font(.system(size: 10.5, weight: store.order == order ? .semibold : .regular))
                .foregroundStyle(store.order == order ? G.primary : G.tertiary).contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(store.order == order ? .isSelected : [])
    }

    private func row(_ r: ProcessKillerStore.Row) -> some View {
        WidgetRow(r.name, detail: r.detail.isEmpty ? nil : r.detail) {
            HStack(spacing: 8) {
                Text(store.order == .cpu ? ProcessKillerStore.percent(r.cpu) : Format.size(Int64(r.memory)))
                    .font(G.number(11.5, weight: .medium)).foregroundStyle(G.primary)
                Group {
                    if r.target != nil { ConfirmChip("Quit") { store.quit(r) } } else {
                        Image(systemName: "lock").font(.system(size: 9, weight: .medium)).foregroundStyle(G.tertiary)
                            .help(r.kind == .rest ? "Activity Monitor can show what this is" : "Part of macOS, so it can't be quit here")
                    }
                }
                .frame(width: 46, alignment: .trailing)
            }
        }
        .help(r.path.isEmpty ? r.name : "\(r.name)\n\(r.path)")
    }
}

private struct ProcessKillerOptions: View {
    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("100% is one full processor core, so a busy app can go above that. Memory is counted the way Activity Monitor does it.")
            Text("Quit asks an app to close, like choosing Quit in its menu, so it can still ask you to save. Nothing is ever forced. Parts of macOS can't be quit here.")
            Text("macOS only lets this widget look into your own programs. What the system, security tools, backups and other users take is added up as \"Everything else\".")
        }
        .font(G.body)
        .fixedSize(horizontal: false, vertical: true)
    }
}
