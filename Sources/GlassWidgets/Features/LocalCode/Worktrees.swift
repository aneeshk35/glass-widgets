import CSystem
import SwiftUI

final class WorktreesStore: FeatureStore {
    static let shared = WorktreesStore(.worktrees)
    static let sample = WorktreesStore(.worktrees, sample: true)

    enum Verdict: Equatable {
        /// Deleting the folder loses nothing. The text says why.
        case safe(String)
        case keep(String)

        var isSafe: Bool { if case .safe = self { return true }; return false }
        var text: String { switch self { case .safe(let t), .keep(let t): return t } }
    }

    struct Row: Identifiable, Equatable {
        var path: String
        var repo: String
        var main: String
        var gitDir: String
        var name: String
        /// nil when no branch is checked out.
        var branch: String?
        var head: String
        var isMain: Bool
        var agent: Bool
        var verdict: Verdict
        var id: String { path }
    }

    @Published private(set) var rows: [Row] = []
    @Published private(set) var scan: LocalCodeScan?
    @Published private(set) var removing: Set<String> = []
    @Published private(set) var note: (text: String, alert: Bool)?

    override var interval: TimeInterval { 120 }

    var safe: Int { rows.filter { $0.verdict.isSafe && !removing.contains($0.id) }.count }
    var linked: Int { rows.filter { !$0.isMain }.count }

    // MARK: Reading

    /// Who is working where, taken at one moment.
    struct Presence {
        var agents: [String] = []
        var others: [(folder: String, name: String)] = []

        func agent(in folder: String) -> Bool { agents.contains { LocalCodePath.isInside($0, folder) } }
        func process(in folder: String) -> String? { others.first { LocalCodePath.isInside($0.folder, folder) }?.name }

        static func now() async -> Presence {
            let sessions = await MainActor.run { Services.shared.ai.sessions.map(\.cwd) }
            var found = [ai_proc_t](repeating: ai_proc_t(), count: 128)
            let ids = Set(found.withUnsafeMutableBufferPointer { b in (0..<max(0, Int(ai_scan(b.baseAddress, 128)))).map { b[$0].pid } })
            var p = Presence(agents: sessions.filter { !$0.isEmpty })
            for proc in LocalCodeProcs.others() where proc.cwd.count > 1 {
                if ids.contains(proc.pid) { p.agents.append(proc.cwd) } else { p.others.append((proc.cwd, proc.name)) }
            }
            return p
        }
    }

    override func refresh() async {
        let (saved, live) = await MainActor.run {
            (LocalCodeFolders.shared.saved, Services.shared.ai.sessions.map(\.cwd).filter { $0.hasPrefix("/") })
        }
        let scan = await LocalCodeGit.shared.scan(saved, live: live)
        let who = await Presence.now()
        let git = await LocalCodeGit.git() ?? "git"
        var next: [Row] = []
        for repo in scan.repos where !saved.hidden.contains(repo.main) && repo.trees.contains(where: { !$0.isMain }) {
            for tree in repo.trees where !tree.isBare {
                var verdict = Self.verdict(tree, repo: repo, who: who)
                if verdict.isSafe, let kept = await Self.onlyHere(git, tree: tree.path, main: repo.main) { verdict = .keep(kept) }
                next.append(Row(path: tree.path, repo: repo.name, main: repo.main, gitDir: repo.gitDir, name: Self.name(tree), branch: tree.branch, head: tree.head,
                                isMain: tree.isMain, agent: who.agent(in: tree.path), verdict: verdict))
            }
        }
        next = Self.sorted(next)
        publish {
            if next != self.rows { self.rows = next }
            if scan != self.scan { self.scan = scan }
            LocalCodeFolders.shared.found(scan.repos)
        }
    }

    static func sorted(_ rows: [Row]) -> [Row] {
        func rank(_ r: Row) -> Int { r.isMain ? 3 : r.verdict.isSafe ? 0 : r.agent ? 1 : 2 }
        return rows.sorted { a, b in
            if rank(a) != rank(b) { return rank(a) < rank(b) }
            if a.repo != b.repo { return a.repo.localizedStandardCompare(b.repo) == .orderedAscending }
            return a.name.localizedStandardCompare(b.name) == .orderedAscending
        }
    }

    private static func name(_ tree: LocalCodeTree) -> String { tree.branch ?? (tree.path as NSString).lastPathComponent }

    /// Whether deleting this folder would lose anything git knows about. When in doubt, keep.
    static func verdict(_ tree: LocalCodeTree, repo: LocalCodeRepo, who: Presence) -> Verdict {
        if tree.isGone { return .keep("folder is gone") }
        if who.agent(in: tree.path) { return .keep("agent working here") }
        if tree.isMain { return .keep(tree.changed > 0 ? "main folder · \(tree.changed) changed" : "main folder") }
        if tree.isLocked { return .keep("locked") }
        if !tree.checked { return .keep("couldn't check") }
        if let op = tree.operation { return .keep("\(op) not finished") }
        if tree.changed > 0 { return .keep("\(tree.changed) \(tree.changed == 1 ? "file" : "files") changed") }
        if !tree.hasCommits { return .keep("no commits yet") }
        if let name = who.process(in: tree.path) { return .keep(["zsh", "bash", "fish", "sh", "nu"].contains(name) ? "open in a terminal" : "in use by \(name)") }
        if tree.pullMerged, let pull = tree.pull { return .safe("#\(pull.number) merged") }
        if tree.inDefault { return .safe("in \(repo.defaultBranch ?? "main")") }
        if tree.ahead == 0 { return .safe(tree.pull.map { "pushed · #\($0.number) open" } ?? "pushed, not merged") }
        if let ahead = tree.ahead { return .keep("\(ahead) not pushed") }
        return .keep("not merged")
    }

    // MARK: Files git ignores

    /// Things a build or an install makes again, so losing them is fine. Only names that can't mean anything else:
    /// "out", "logs" or "build" may just as well hold results that took days.
    private static let remade: Set<String> = [
        "node_modules", ".build", ".next", ".nuxt", ".svelte-kit", ".turbo", ".cache", ".parcel-cache", ".vite",
        "__pycache__", ".pytest_cache", ".mypy_cache", ".ruff_cache", ".venv", "venv", ".tox", ".nyc_output", "deriveddata", "pods",
        ".gradle", ".dart_tool", ".terraform", ".idea", ".swiftpm", ".expo", ".output", "xcuserdata",
        ".ds_store", "next-env.d.ts", ".eslintcache", "thumbs.db", "settings.local.json",
        "npm-debug.log", "yarn-debug.log", "yarn-error.log", "pnpm-debug.log", "lerna-debug.log",
    ]
    /// Where compilers and bundlers put their work. What they write there is known by its kind.
    private static let built: Set<String> = ["build", "dist", "out", "target"]

    static func isRemade(_ path: String) -> Bool {
        let parts = path.lowercased().split(separator: "/").map(String.init)
        if parts.contains(where: remade.contains) { return parts.last != "settings.local.json" || parts.dropLast().last == ".claude" }
        guard let last = parts.last else { return true }
        if [".pyc", ".tsbuildinfo", ".swp", ".o", ".class", ".egg-info"].contains(where: last.hasSuffix) { return true }
        return parts.dropLast().contains(where: built.contains)
            && (last == "index.html" || [".js", ".mjs", ".cjs", ".css", ".map", ".d.ts"].contains(where: last.hasSuffix))
    }

    /// Whether the tool that filled a folder signed it: Cargo and others leave a standard tag, Composer and Go their own files.
    private static func isSigned(_ folder: String) -> Bool {
        let marks = (folder as NSString).lastPathComponent == "vendor" ? ["CACHEDIR.TAG", "autoload.php", "modules.txt"] : ["CACHEDIR.TAG"]
        return marks.contains { FileManager.default.fileExists(atPath: "\(folder)/\($0)") }
    }

    /// `git worktree remove` also deletes ignored files without a word, so a .env that exists only
    /// here (or differs from the main folder's) means the folder isn't safe to delete. The same goes for
    /// a file git was told to overlook (skip-worktree, assume-unchanged): a change in it shows up nowhere.
    static func onlyHere(_ git: String, tree: String, main: String) async -> String? {
        // A longer answer is cut off, and then it isn't known what else is there.
        let most = 64 << 20
        guard let out = await LocalCodeGit.run(git, tree, ["ls-files", "--others", "--ignored", "--exclude-standard", "--directory", "-z"], limit: most), out.ok,
              let tracked = await LocalCodeGit.run(git, tree, ["ls-files", "-v", "-z"], limit: most), tracked.ok,
              max(out.out.utf8.count, tracked.out.utf8.count) < most else { return "couldn't check" }
        let fm = FileManager.default
        func own(_ relative: String) -> Bool {
            let here = "\(tree)/\(relative)", there = "\(main)/\(relative)"
            if (try? fm.destinationOfSymbolicLink(atPath: here)) != nil { return false }
            return !fm.contentsEqual(atPath: here, andPath: there)
        }
        /// Keys someone put inside a folder that's otherwise made again.
        func keys(in folder: String) -> String? {
            ((try? fm.contentsOfDirectory(atPath: "\(tree)/\(folder)")) ?? []).first { $0.hasPrefix(".env") && own("\(folder)/\($0)") }.map { "has its own \($0)" }
        }
        // "S path" is skip-worktree and a small letter assume-unchanged. A sparse checkout marks files that aren't here at all.
        // By bytes: there can be very many, and a name that starts with an accent would swallow the space before it.
        for entry in tracked.out.utf8.split(separator: 0) where entry.first.map({ $0 == UInt8(ascii: "S") || $0 >= UInt8(ascii: "a") }) == true {
            let path = String(Substring(entry.dropFirst(2)))
            if fm.fileExists(atPath: "\(tree)/\(path)"), own(path) { return "has its own \((path as NSString).lastPathComponent)" }
        }
        for entry in out.out.split(separator: "\0").map(String.init) {
            if entry.hasSuffix("/") {
                let folder = String(entry.dropLast()), name = (folder as NSString).lastPathComponent
                if isRemade(folder) || isSigned("\(tree)/\(folder)") {
                    if let found = keys(in: folder) { return found }
                    continue
                }
                var count = 0
                guard let walker = fm.enumerator(atPath: "\(tree)/\(folder)") else { return "couldn't check" }
                while let sub = walker.nextObject() as? String {
                    let type = walker.fileAttributes?[.type] as? FileAttributeType
                    let path = "\(folder)/\(sub)"
                    if type == .typeDirectory {
                        if isRemade(path) || isSigned("\(tree)/\(path)") {
                            if let found = keys(in: path) { return found }
                            walker.skipDescendants()
                        }
                        continue
                    }
                    if isRemade(path) { continue }
                    count += 1
                    if count > 200 || own(path) { return "own files in \(name)" }
                }
            } else if !isRemade(entry), own(entry) {
                return "has its own \((entry as NSString).lastPathComponent)"
            }
        }
        return nil
    }

    // MARK: Removing

    func remove(_ row: Row) {
        guard !isSample, !removing.contains(row.id), !row.isMain else { return }
        removing.insert(row.id)
        let saved = LocalCodeFolders.shared.saved
        Task.detached(priority: .userInitiated) {
            let problem = await Self.remove(row, saved: saved)
            await LocalCodeGit.shared.forget()
            self.publish {
                self.removing.remove(row.id)
                if problem == nil { self.rows.removeAll { $0.id == row.id } }
                self.say(problem ?? "Removed \(row.name). \(Self.kept(row))", alert: problem != nil)
                self.refreshNow()
            }
        }
    }

    /// Where the work is after its folder has gone.
    static func kept(_ row: Row) -> String {
        if row.branch != nil { return "Its branch is still there." }
        return row.verdict.text.hasPrefix("in ") ? "Its commits are \(row.verdict.text)." : "Its commits are on the remote."
    }

    /// Checks everything again, then lets git do it, without --force, so git's own checks apply too. Returns what went wrong.
    static func remove(_ row: Row, saved: LocalCodeFolders.Saved) async -> String? {
        guard let git = await LocalCodeGit.git(),
              let repo = await LocalCodeGit.shared.inspect(gitDir: row.gitDir, root: row.gitDir, access: LocalCodeAccess(saved: saved), git: git) else {
            return "Couldn't check \(row.name) again"
        }
        guard let tree = repo.trees.first(where: { $0.path == row.path }), tree.head == row.head else { return "\(row.name) has changed since" }
        let verdict = verdict(tree, repo: repo, who: await Presence.now())
        guard verdict.isSafe else { return "Kept \(row.name): \(verdict.text)" }
        if let kept = await onlyHere(git, tree: tree.path, main: repo.main) { return "Kept \(row.name): \(kept)" }
        guard let out = await LocalCodeGit.run(git, row.gitDir, ["worktree", "remove", "--", row.path], timeout: 600) else { return "Couldn't run git" }
        if out.timedOut { return "Removing \(row.name) took too long" }
        guard out.ok else {
            let reason = out.err.split(whereSeparator: \.isNewline).last.map { $0.replacingOccurrences(of: "fatal: ", with: "") } ?? "no reason given"
            return "git: \(reason)"
        }
        return nil
    }

    private var noteTurn = 0
    private func say(_ text: String, alert: Bool) {
        note = (text, alert)
        noteTurn += 1
        let turn = noteTurn
        DispatchQueue.main.asyncAfter(deadline: .now() + 10) { if self.noteTurn == turn { self.note = nil } }
    }

    // MARK: Looks

    override func loadSample() {
        func row(_ repo: String, _ name: String, _ v: Verdict, main: Bool = false, agent: Bool = false) -> Row {
            Row(path: "/Users/me/code/\(repo)-\(name)", repo: repo, main: "/Users/me/code/\(repo)", gitDir: "", name: name, branch: name, head: "", isMain: main, agent: agent, verdict: v)
        }
        rows = [
            row("storefront", "fix-cart-total", .safe("#212 merged")),
            row("storefront", "search-index", .safe("in main")),
            row("orders", "webhook-retries", .keep("agent working here"), agent: true),
            row("storefront", "new-checkout", .keep("3 files changed")),
            row("orders", "main", .keep("main folder"), main: true),
            row("storefront", "main", .keep("main folder"), main: true),
        ]
        scan = LocalCodeScan(repos: [LocalCodeRepo(gitDir: "", main: "/Users/me/code/storefront")])
    }

    override func glance(at now: Date) -> Glance {
        guard let scan else { return Glance(value: "", caption: "Looking…", art: .symbol("arrow.triangle.branch")) }
        switch scan.missing {
        case .git: return Glance(value: "", caption: "Git isn't installed", art: .symbol("arrow.triangle.branch"))
        case .ask, .blocked, Optional.some(.none): return Glance(value: "", caption: "Choose your projects", art: .symbol("folder.badge.plus"))
        case nil: break
        }
        if linked == 0 {
            if scan.caveat != nil { return Glance(value: "", caption: "Couldn't check", art: .symbol("questionmark.folder")) }
            return scan.unseen > 0 ? Glance(value: "", caption: "\(scan.unseen) not checked", art: .symbol("folder"))
                : Glance(value: "", caption: "No extra worktrees", art: .symbol("arrow.triangle.branch"))
        }
        if safe > 0 { return Glance(value: "\(safe)", caption: "safe to delete", art: .dots(on: safe, of: linked)) }
        return Glance(value: "\(linked)", caption: linked == 1 ? "worktree in use" : "worktrees in use", art: .dots(on: 0, of: linked))
    }
}

struct WorktreesWidget: FeatureWidget {
    static let shared = WorktreesStore.shared
    static let sample = WorktreesStore.sample
    static var options: AnyView? { AnyView(LocalCodeFolderOptions()) }
    @ObservedObject var store: WorktreesStore

    var body: some View {
        VStack(alignment: .leading, spacing: 7) {
            WidgetHeader("Worktrees", "arrow.triangle.branch") {
                if store.safe > 0, store.scan?.missing == nil, store.scan != nil { Text("\(store.safe) safe to delete").font(G.caption).foregroundStyle(G.secondary) }
            }
            if let scan = store.scan {
                if let missing = scan.missing {
                    LocalCodeMissingView(missing: missing, scan: scan)
                } else if store.linked == 0 {
                    LocalCodeCalm(symbol: scan.caveat == nil ? "arrow.triangle.branch" : "questionmark.folder",
                                  text: scan.caveat ?? (scan.unseen > 0 ? "No extra worktrees in \(scan.projects)" : "No extra worktrees"),
                                  detail: store.note?.text ?? scan.leftOut.map { $0 + "." } ?? "Looked in \(scan.projects).")
                } else {
                    let note = store.note?.text ?? scan.caveat ?? scan.leftOut
                    LocalCodeRows(items: store.rows, note: note, noteAlert: store.note?.alert ?? false,
                                  noteAction: note != nil && store.note == nil ? { WidgetOptions.show(.worktrees) } : nil) { row($0) }
                }
            } else {
                LocalCodeCalm(text: "Looking through your projects…")
            }
        }
    }

    private func row(_ r: WorktreesStore.Row) -> some View {
        let name = LocalCodePath.short(r.name, 24)
        // The verdict matters more than the project's name when there isn't room for both.
        return WidgetRow(name, detail: name.count + r.repo.count + r.verdict.text.count <= (r.verdict.isSafe ? 36 : 46) ? r.repo : nil, mark: .symbol(r.agent ? "sparkles" : r.isMain ? "house" : r.verdict.isSafe ? "checkmark" : "arrow.triangle.branch"),
                  strong: !r.isMain, action: { if !store.isSample { OpenIn.editor(r.path) } }) {
            Text(r.verdict.text).font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
            if store.removing.contains(r.id) {
                Text("Removing").font(G.caption).foregroundStyle(G.secondary)
            } else if r.verdict.isSafe {
                ConfirmChip("Remove") { store.remove(r) }
            }
        }
        .help("\(r.name)\n\(LocalCodePath.tidy(r.path))\n\(r.verdict.text)")
    }
}
