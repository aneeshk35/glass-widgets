import Combine
import SwiftUI

/// Lines added and removed since the last commit, in each project an agent is open in.
final class LiveDiffStore: FeatureStore {
    static let shared = LiveDiffStore(.liveDiff)
    static let sample = LiveDiffStore(.liveDiff, sample: true)

    struct Count: Equatable { var added = 0; var removed = 0; var files = 0; var capped = false }
    struct Project: Identifiable, Equatable {
        enum State: Equatable { case counted(Count), notGit, needsAccess, failed }
        var id: String      // the folder
        var name: String
        var agents: Int
        var working: Bool
        var state: State
        var count: Count? { if case .counted(let c) = state { return c }; return nil }
    }

    /// nil until agents were looked for.
    @Published private(set) var projects: [Project]?
    @Published private(set) var noGit = false
    private var folders: AnyCancellable?
    /// Only touched inside `refresh`, which never overlaps.
    private var roots: [String: (root: String?, at: Date)] = [:]
    private var last: [String: (state: Project.State, at: Date)] = [:]
    private var looks = 0

    override var interval: TimeInterval { 8 }

    override func activeChanged(_ active: Bool) {
        folders = !active ? nil : Services.shared.ai.$sessions.map { Set($0.map(\.cwd)) }.removeDuplicates().dropFirst()
            .receive(on: DispatchQueue.main).sink { [weak self] _ in self?.refreshNow() }
    }

    override func refresh() async {
        let sessions = await MainActor.run { Services.shared.ai.sessions }.filter { $0.cwd.hasPrefix("/") }
        looks += 1
        guard !sessions.isEmpty else {
            // The agent list needs a moment after launch, so don't say "none" on the very first look.
            if looks > 1 { publish { if self.projects != [] { self.projects = [] } } }
            return
        }
        guard let git = await Self.git() else { publish { self.noGit = true }; return }
        let done = await measure(sessions, git: git)
        publish {
            if self.noGit { self.noGit = false }
            if done != self.projects { self.projects = done }
        }
    }

    /// One entry per project, busy ones first, then by how much changed. Only called from `refresh`.
    func measure(_ sessions: [CodeSession], git: String) async -> [Project] {
        let now = Date()
        var groups: [String: (sessions: [CodeSession], state: Project.State?)] = [:]
        for s in sessions {
            guard AgentToolsFolder.canRead(s.cwd) else {
                groups[AgentToolsFolder.projectRoot(s.cwd), default: ([], .needsAccess)].sessions.append(s)
                continue
            }
            var root = roots[s.cwd]
            if root == nil || now.timeIntervalSince(root!.at) > 300 {
                let reply = await Shell.run(git, ["-C", s.cwd, "rev-parse", "--show-toplevel"], timeout: 8)
                let path = reply?.ok == true ? reply?.out.trimmingCharacters(in: .newlines) : nil
                root = (path?.isEmpty == false ? path : nil, now)
                roots[s.cwd] = root
            }
            if let path = root?.root { groups[path, default: ([], nil)].sessions.append(s) } else { groups[s.cwd, default: ([], .notGit)].sessions.append(s) }
        }
        var out: [Project] = []
        for (path, group) in groups {
            var state = group.state
            if state == nil {
                let active = group.sessions.map(\.lastActivity).max() ?? .distantPast
                // Nothing an agent did since the last count: a slow recount for the person's own edits is enough.
                if let l = last[path], active < l.at.addingTimeInterval(-3), now.timeIntervalSince(l.at) < 45 { state = l.state } else {
                    state = await Self.count(git, path).map { .counted($0) } ?? .failed
                    last[path] = (state!, now)
                }
            }
            out.append(Project(id: path, name: (path as NSString).lastPathComponent, agents: group.sessions.count,
                               working: group.sessions.contains(where: \.working), state: state!))
        }
        roots = roots.filter { key, _ in sessions.contains { $0.cwd == key } }
        last = last.filter { groups[$0.key] != nil }
        out.sort { a, b in
            let x = (a.working ? 1 : 0, (a.count?.added ?? -1) + (a.count?.removed ?? 0)), y = (b.working ? 1 : 0, (b.count?.added ?? -1) + (b.count?.removed ?? 0))
            return x == y ? a.id < b.id : x > y
        }
        return out
    }

    /// Without Apple's developer tools, /usr/bin/git only opens an installer, so check for them first.
    private static func git() async -> String? {
        guard let path = await Shell.which("git") else { return nil }
        guard path == "/usr/bin/git" else { return path }
        return await Shell.run("/usr/bin/xcode-select", ["-p"], timeout: 5)?.ok == true ? path : nil
    }

    // MARK: Counting

    static let fileLimit = 300, fileBytes = 512 << 10, totalBytes = 8 << 20

    static func count(_ git: String, _ root: String) async -> Count? {
        // No external diff tools, no file monitor: a project's own settings can't make this run anything.
        let base = ["-C", root, "-c", "core.fsmonitor=false", "-c", "core.quotepath=false"]
        func diff(_ against: String) async -> Shell.Output? {
            await Shell.run(git, base + ["diff", "--numstat", "-z", "--no-ext-diff", "--no-textconv", "--ignore-submodules=dirty", against, "--"], timeout: 15)
        }
        var tracked = await diff("HEAD")
        if tracked?.ok != true {
            // Before the first commit there is no HEAD, so everything counts as new.
            guard let head = await Shell.run(git, base + ["rev-parse", "--verify", "-q", "HEAD"], timeout: 5), !head.timedOut, head.status == 1,
                  let empty = await Shell.run(git, base + ["hash-object", "-t", "tree", "--stdin"], input: Data(), timeout: 5), empty.ok else { return nil }
            tracked = await diff(empty.out.trimmingCharacters(in: .whitespacesAndNewlines))
        }
        guard let tracked, tracked.ok,
              let others = await Shell.run(git, base + ["ls-files", "--others", "--exclude-standard", "-z"], timeout: 15), others.ok else { return nil }
        var c = numstat(tracked.out)
        let names = others.out.split(separator: "\0")
        c.files += names.count
        c.capped = names.count > fileLimit
        var budget = totalBytes
        for name in names.prefix(fileLimit) {
            let (lines, bytes) = newLines(root + "/" + name)
            guard let lines else { c.capped = true; continue }
            c.added += lines
            budget -= bytes
            if budget < 0 { c.capped = true; break }
        }
        return c
    }

    /// `added TAB removed TAB path`, separated by NUL. A renamed file has an empty path followed by both names; "-" is a binary file.
    static func numstat(_ text: String) -> Count {
        var c = Count()
        let parts = text.split(separator: "\0", omittingEmptySubsequences: false)
        var i = 0
        while i < parts.count {
            let f = parts[i].split(separator: "\t", maxSplits: 2, omittingEmptySubsequences: false)
            i += 1
            guard f.count == 3 else { continue }
            if f[2].isEmpty { i += 2 }
            c.added += Int(f[0]) ?? 0
            c.removed += Int(f[1]) ?? 0
            c.files += 1
        }
        return c
    }

    /// Lines in a new file; 0 for pictures and other binary files, nil when it's too big to read.
    private static func newLines(_ path: String) -> (Int?, Int) {
        var info = stat()
        guard lstat(path, &info) == 0, info.st_mode & S_IFMT == S_IFREG else { return (0, 0) }
        guard info.st_size <= fileBytes else { return (nil, 0) }
        guard let data = FileManager.default.contents(atPath: path) else { return (0, 0) }
        return (lines(data), data.count)
    }

    static func lines(_ data: Data) -> Int {
        guard !data.isEmpty, !data.prefix(8000).contains(0) else { return 0 }
        return data.reduce(0) { $1 == 0x0A ? $0 + 1 : $0 } + (data.last == 0x0A ? 0 : 1)
    }

    func allow(_ project: Project) {
        AgentToolsFolder.ask(for: project.id) { [weak self] _ in self?.refreshNow() }
    }

    override func loadSample() {
        func make(_ name: String, _ a: Int, _ r: Int, _ f: Int, agents: Int = 1, working: Bool = false) -> Project {
            Project(id: "/Users/you/code/\(name)", name: name, agents: agents, working: working, state: .counted(Count(added: a, removed: r, files: f)))
        }
        projects = [make("storefront", 1284, 318, 24, agents: 2, working: true), make("api-server", 212, 64, 9, working: true), make("docs-site", 0, 0, 0)]
    }

    var total: Count {
        (projects ?? []).compactMap(\.count).reduce(into: Count()) { t, c in
            t.added += c.added; t.removed += c.removed; t.files += c.files; t.capped = t.capped || c.capped
        }
    }

    override func glance(at now: Date) -> Glance {
        let symbol = Glance.Art.symbol("plus.forwardslash.minus")
        if noGit { return Glance(value: "", caption: "needs git", art: symbol) }
        guard let projects else { return Glance(value: "", caption: "looking", art: symbol) }
        guard !projects.isEmpty else { return Glance(value: "", caption: "no agents running", art: symbol) }
        let unread = projects.filter { $0.state == .needsAccess || $0.state == .failed }
        guard projects.contains(where: { $0.count != nil }) else {
            return Glance(value: "", caption: projects.contains { $0.state == .needsAccess } ? "click to allow" : unread.isEmpty ? "nothing to compare" : "couldn't check", art: symbol)
        }
        let t = total
        if t.files == 0, !unread.isEmpty {
            return Glance(value: "", caption: unread.count == 1 ? "1 project not checked" : "\(unread.count) projects not checked", art: symbol)
        }
        guard t.files > 0 else { return Glance(value: "", caption: "no changes yet", art: .symbol("checkmark")) }
        return Glance(value: "+\(Format.compact(t.added))", caption: "−\(Format.compact(t.removed)) in \(t.files == 1 ? "1 file" : "\(Format.compact(t.files)) files")",
                      art: .ring(Double(t.added) / Double(max(t.added + t.removed, 1))))
    }
}

struct LiveDiffWidget: FeatureWidget {
    static let shared = LiveDiffStore.shared
    static let sample = LiveDiffStore.sample
    @ObservedObject var store: LiveDiffStore

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Live Diff Meter", "plus.forwardslash.minus") {
                if let projects = store.projects, projects.count > 1, store.total.files > 0 { LiveDiffNumbers(count: store.total, size: 10.5) }
            }
            if store.noGit {
                SetupHint("This needs git, which comes with Apple's free command line tools. Run \"xcode-select --install\" in Terminal to get it.")
            } else if let projects = store.projects {
                if projects.isEmpty {
                    EmptyHint(text: "No agents are running. When one is, the lines it adds and removes show up here.").frame(maxHeight: .infinity)
                } else {
                    let cut = projects.count > 5, few = projects.count < 4
                    VStack(spacing: few ? 5 : 1) {
                        ForEach(projects.prefix(cut ? 4 : 5)) { row($0, tall: few) }
                    }
                    .padding(.top, few ? 10 : 6)
                    if cut { Text("+\(projects.count - 4) more").font(G.caption).foregroundStyle(G.tertiary).frame(height: 16) }
                    Spacer(minLength: 0)
                }
            } else {
                EmptyHint(text: "Looking for running agents").frame(maxHeight: .infinity)
            }
        }
    }

    private func row(_ p: LiveDiffStore.Project, tall: Bool) -> some View {
        VStack(spacing: 3) {
            WidgetRow(p.name, detail: p.count != nil && p.name.count > 16 ? nil : detail(p), mark: p.working ? .pulse : .dot(G.tertiary), action: { if !store.isSample { OpenIn.editor(p.id) } }) {
                switch p.state {
                case .counted(let c): if c.files > 0 { LiveDiffNumbers(count: c, size: 12) }
                case .needsAccess: ActionChip("Allow") { store.allow(p) }
                case .notGit, .failed: EmptyView()
                }
            }
            if tall, let c = p.count { LiveDiffBar(count: c, most: (store.projects ?? []).compactMap(\.count).map { $0.added + $0.removed }.max() ?? 0) }
        }
        .help("\(AgentToolsFolder.short(p.id))\nClick to open in your editor")
    }

    private func detail(_ p: LiveDiffStore.Project) -> String {
        switch p.state {
        case .counted(let c): return c.files == 0 ? "no changes" : c.files == 1 ? "1 file" : "\(c.files)\(c.capped ? "+" : "") files"
        case .needsAccess: return "macOS will ask to open this folder"
        case .notGit: return "not a git project"
        case .failed: return "couldn't read changes"
        }
    }
}

private struct LiveDiffNumbers: View {
    let count: LiveDiffStore.Count
    let size: CGFloat

    var body: some View {
        HStack(spacing: 6) {
            Text("+\(count.added.formatted())\(count.capped ? "+" : "")").foregroundStyle(G.primary)
            Text("−\(count.removed.formatted())").foregroundStyle(G.secondary)
        }
        .font(G.number(size))
        .lineLimit(1)
        .help(count.capped ? "At least this many. Very big new files aren't counted." : "Lines since the last commit")
        .accessibilityLabel("\(count.added) added, \(count.removed) removed")
    }
}

/// Added bright, removed dim, as long as the project's share of the biggest change.
private struct LiveDiffBar: View {
    let count: LiveDiffStore.Count
    let most: Int

    var body: some View {
        GeometryReader { geo in
            let unit = most > 0 ? geo.size.width / CGFloat(most) : 0
            ZStack(alignment: .leading) {
                Capsule().fill(G.track)
                HStack(spacing: 1.5) {
                    if count.added > 0 { Capsule().fill(Color.white.opacity(0.88)).frame(width: max(3, CGFloat(count.added) * unit - 1.5)) }
                    if count.removed > 0 { Capsule().fill(Color.white.opacity(0.38)).frame(width: max(3, CGFloat(count.removed) * unit)) }
                }
            }
        }
        .frame(height: 3)
        .animation(.easeOut(duration: 0.6), value: count)
        .accessibilityHidden(true)
    }
}
