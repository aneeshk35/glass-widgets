import AppKit
import CSystem
import SwiftUI

// Which projects the Worktree Board and Unpushed Work look at, and what git says about them.
// Projects come from the folders Claude Code and Codex worked in, plus ones the person adds.

/// The person's choices, shared by both widgets. Main thread.
final class LocalCodeFolders: ObservableObject {
    static let shared = LocalCodeFolders()

    struct Saved: Codable, Equatable {
        var added: [String] = []
        /// They clicked "Include projects in Documents and Desktop".
        var includeProtected = false
        /// Projects they don't want to see, by main folder.
        var hidden: [String] = []
    }

    struct Known: Identifiable, Equatable { var name: String; var path: String; var id: String { path } }

    @Published private(set) var saved = Saved()
    @Published private(set) var known: [Known] = []
    private static let key = "feature.localCode.folders"

    private init() {
        if let data = AppEnv.defaults.data(forKey: Self.key), let s = try? JSONDecoder().decode(Saved.self, from: data) { saved = s }
    }

    func change(_ edit: (inout Saved) -> Void) {
        var next = saved
        edit(&next)
        guard next != saved else { return }
        saved = next
        if let data = try? JSONEncoder().encode(next) { AppEnv.defaults.set(data, forKey: Self.key) }
        if WorktreesStore.shared.active { WorktreesStore.shared.refreshNow() }
        if UnpushedStore.shared.active { UnpushedStore.shared.refreshNow() }
    }

    func found(_ repos: [LocalCodeRepo]) {
        let next = repos.map { Known(name: $0.name, path: $0.main) }.sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
        if next != known { known = next }
    }

    func addFolder() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.allowsMultipleSelection = true
        panel.prompt = "Add"
        panel.message = "Choose a project, or a folder that holds projects."
        NSApp.activate(ignoringOtherApps: true)
        panel.begin { result in
            guard result == .OK else { return }
            let paths = panel.urls.map(\.path).filter { $0 != LocalCodePath.home && $0 != "/" }
            self.change { s in for p in paths where !s.added.contains(p) { s.added.append(p) } }
        }
    }
}

struct LocalCodeTree: Equatable {
    var path: String
    var head = ""
    /// nil when no branch is checked out.
    var branch: String?
    var isMain = false
    var isBare = false
    var isLocked = false
    /// Its folder no longer exists.
    var isGone = false
    /// git answered for this folder. When false, none of the rest is known.
    var checked = false
    var changed = 0
    var changedSince: Date?
    /// Commits that aren't on any remote. nil when this project has no remote.
    var ahead: Int?
    var aheadSince: Date?
    var hasUpstream = false
    /// Part of the project's main branch (named in `LocalCodeRepo.defaultBranch`).
    var inDefault = false
    var pull: LocalCodePull?
    /// "rebase", "merge"… left half done.
    var operation: String?

    var hasCommits: Bool { !head.isEmpty && head.contains { $0 != "0" } }
    /// The branch was merged by a pull request, whatever the merge method was.
    var pullMerged: Bool { pull?.state == "MERGED" && pull?.head == head }
}

struct LocalCodePull: Equatable { var number: Int; var state: String; var branch: String; var head: String }

struct LocalCodeRepo: Equatable, Identifiable {
    var gitDir: String
    var main: String
    var defaultBranch: String?
    var hasRemote = false
    var trees: [LocalCodeTree] = []
    /// Commits on branches that no folder has checked out, and that aren't on any remote.
    var strayCommits = 0
    var strayBranches = 0
    var straySince: Date?
    /// Worktrees in folders this app hasn't been allowed to read.
    var skippedTrees = 0

    var id: String { gitDir }
    var name: String { ((main as NSString).lastPathComponent as NSString).replacingOccurrences(of: ".git", with: "") }
}

struct LocalCodeScan: Equatable {
    var repos: [LocalCodeRepo] = []
    /// Folders in Documents, Desktop or Downloads that weren't looked at.
    var skipped = 0
    /// Folders on other disks, in iCloud Drive or another cloud folder that weren't looked at.
    var elsewhere = 0
    /// Folders macOS refused to show.
    var blocked: [String] = []
    /// Projects git couldn't read, by name.
    var failed: [String] = []
    var gitMissing = false
}

/// Folders macOS asks the person about before an app may read them.
struct LocalCodeAccess {
    var saved: LocalCodeFolders.Saved
    var home = LocalCodePath.home

    private var asked: [String] { ["Desktop", "Documents", "Downloads"].map { "\(home)/\($0)" } }
    private var others: [String] { ["\(home)/Library/Mobile Documents", "\(home)/Library/CloudStorage", "/Volumes"] }

    /// Where a path really leads, reading only links outside those folders.
    func resolved(_ path: String) -> String {
        var done = "", hops = 0
        var rest = path.split(separator: "/").map(String.init)
        while !rest.isEmpty {
            let part = rest.removeFirst()
            if part == "." { continue }
            if part == ".." { done = (done as NSString).deletingLastPathComponent; if done == "/" { done = "" }; continue }
            let next = done + "/" + part
            if (asked + others).contains(where: { LocalCodePath.isInside(next, $0) }) { return ([next] + rest).joined(separator: "/") }
            if hops < 16, let target = try? FileManager.default.destinationOfSymbolicLink(atPath: next) {
                hops += 1
                if target.hasPrefix("/") { done = "" }
                rest = target.split(separator: "/").map(String.init) + rest
                continue
            }
            done = next
        }
        return done.isEmpty ? "/" : done
    }

    enum Answer { case yes, ask, no }

    func check(_ path: String) -> Answer {
        let real = resolved(path)
        if saved.added.contains(where: { LocalCodePath.isInside(real, $0) || LocalCodePath.isInside(path, $0) }) { return .yes }
        if asked.contains(where: { LocalCodePath.isInside(real, $0) }) { return saved.includeProtected ? .yes : .ask }
        return others.contains { LocalCodePath.isInside(real, $0) } ? .no : .yes
    }
}

/// Runs git for both widgets, so turning on both doesn't double the work.
actor LocalCodeGit {
    static let shared = LocalCodeGit()

    private var last: (saved: LocalCodeFolders.Saved, at: Date, scan: LocalCodeScan)?
    private var running: (saved: LocalCodeFolders.Saved, task: Task<LocalCodeScan, Never>)?
    private var pulls: [String: (at: Date, list: [LocalCodePull]?)] = [:]
    private var logFolders: (at: Date, folders: [String])?
    private var logCache: [String: String] = [:]
    /// Answers about projects nobody has touched for weeks, by git folder.
    private var idle: [String: (saved: LocalCodeFolders.Saved, touched: Date, at: Date, repo: LocalCodeRepo)] = [:]

    // MARK: Whole scan

    func scan(_ saved: LocalCodeFolders.Saved, live: [String], maxAge: TimeInterval = 45) async -> LocalCodeScan {
        if let last, last.saved == saved, !FeatureStore.isDue(last.at, every: maxAge) { return last.scan }
        if let running, running.saved == saved { return await running.task.value }
        let task = Task { await self.fresh(saved, live: live) }
        running = (saved, task)
        let result = await task.value
        last = (saved, Date(), result)
        running = nil
        return result
    }

    func forget() { last = nil; idle = [:] }

    private func fresh(_ saved: LocalCodeFolders.Saved, live: [String]) async -> LocalCodeScan {
        var result = LocalCodeScan()
        guard let git = await Self.git() else { result.gitMissing = true; return result }
        let access = LocalCodeAccess(saved: saved)
        var roots: [String: String] = [:]      // git folder -> a folder in the project
        var skipped = Set<String>(), elsewhere = Set<String>()
        // A disk that isn't connected has nothing to check. This lists names only, which never prompts.
        let disks = Set((try? FileManager.default.contentsOfDirectory(atPath: "/Volumes")) ?? [])
        for folder in Set(foldersInLogs() + live).sorted() {
            // Scratch folders come and go, and Homebrew is itself a git folder. Neither is a project.
            if ["/private/tmp", "/tmp", "/private/var", "/var", "/opt", "/usr"].contains(where: { LocalCodePath.isInside(folder, $0) }) { continue }
            switch access.check(folder) {
            case .yes: if let (root, gitDir) = Self.root(of: folder, access: access) { roots[gitDir] = roots[gitDir] ?? root }
            case .ask: skipped.insert(folder)
            case .no:
                let parts = access.resolved(folder).split(separator: "/").map(String.init)
                if parts.first != "Volumes" || parts.count > 1 && disks.contains(parts[1]) { elsewhere.insert(folder) }
            }
        }
        for folder in saved.added {
            guard let names = try? FileManager.default.contentsOfDirectory(atPath: folder) else {
                if FileManager.default.fileExists(atPath: folder) { result.blocked.append(folder) }
                continue
            }
            if let (root, gitDir) = Self.root(of: folder, access: access) { roots[gitDir] = roots[gitDir] ?? root; continue }
            for name in names.sorted().prefix(400) where !name.hasPrefix(".") {
                let sub = "\(folder)/\(name)"
                if FileManager.default.fileExists(atPath: sub + "/.git"), let (root, gitDir) = Self.root(of: sub, access: access) {
                    roots[gitDir] = roots[gitDir] ?? root
                }
            }
        }
        result.skipped = skipped.count
        result.elsewhere = elsewhere.count

        let work = roots.sorted { $0.key < $1.key }
        await withTaskGroup(of: (String, LocalCodeRepo?).self) { group in
            var next = 0
            func add() {
                guard next < work.count else { return }
                let (gitDir, root) = work[next]
                next += 1
                group.addTask { (root, await self.repo(gitDir: gitDir, root: root, access: access, git: git, live: live)) }
            }
            for _ in 0..<3 { add() }
            for await (root, repo) in group {
                if let repo { result.repos.append(repo) } else { result.failed.append((root as NSString).lastPathComponent) }
                add()
            }
        }
        var seen = Set<String>()
        result.repos = result.repos.sorted { $0.gitDir < $1.gitDir }.filter { seen.insert($0.main).inserted }
        result.failed.sort()
        return result
    }

    /// Without the developer tools, /usr/bin/git only opens an installer window, so it's never run then.
    static func git() async -> String? {
        guard let path = await Shell.which("git") else { return nil }
        guard path == "/usr/bin/git" else { return path }
        let fm = FileManager.default
        let real = fm.fileExists(atPath: "/Library/Developer/CommandLineTools/usr/bin/git")
            || (try? fm.destinationOfSymbolicLink(atPath: "/var/db/xcode_select_link")) != nil
            || fm.fileExists(atPath: "/Applications/Xcode.app/Contents/Developer")
        return real ? path : nil
    }

    // MARK: Finding projects

    /// The project a folder belongs to and that project's git folder. Reads one small file at most.
    static func root(of folder: String, access: LocalCodeAccess) -> (root: String, gitDir: String)? {
        let fm = FileManager.default
        var path = access.resolved(folder)
        // Never the home folder itself: asking git about it would read everything in it.
        while path.count > 1, path != access.home, !LocalCodePath.isInside(access.home, path) {
            let dot = path + "/.git"
            var isDir: ObjCBool = false
            if fm.fileExists(atPath: dot, isDirectory: &isDir) {
                if isDir.boolValue { return (path, dot) }
                if let text = try? String(contentsOfFile: dot, encoding: .utf8), let gitDir = commonDir(fromLink: text, at: path),
                   access.check(gitDir) == .yes, fm.fileExists(atPath: gitDir) { return (path, gitDir) }
            }
            path = (path as NSString).deletingLastPathComponent
        }
        return nil
    }

    /// The shared git folder a worktree's `.git` file leads to. nil for a submodule, whose project is further up.
    static func commonDir(fromLink text: String, at folder: String) -> String? {
        guard let line = text.split(whereSeparator: \.isNewline).first, line.hasPrefix("gitdir: ") else { return nil }
        var target = String(line.dropFirst(8))
        if !target.hasPrefix("/") { target = (folder as NSString).appendingPathComponent(target) }
        // Not `standardizingPath`: it also drops /private, and the same project would then show up twice.
        var parts: [Substring] = []
        for part in target.split(separator: "/") where part != "." {
            if part == ".." { _ = parts.popLast() } else { parts.append(part) }
        }
        target = "/" + parts.joined(separator: "/")
        guard let cut = target.range(of: "/worktrees/", options: .backwards) else { return nil }
        return String(target[..<cut.lowerBound])
    }

    /// Working folders named at the start of Claude Code and Codex logs. Nothing else in them is used.
    private func foldersInLogs() -> [String] {
        if let logFolders, Date().timeIntervalSince(logFolders.at) < 600 { return logFolders.folders }
        let fm = FileManager.default, env = ProcessInfo.processInfo.environment
        var files: [String] = []
        let claude = (env["CLAUDE_CONFIG_DIR"].flatMap { $0.isEmpty ? nil : $0 } ?? "\(LocalCodePath.home)/.claude") + "/projects"
        for dir in (try? fm.contentsOfDirectory(atPath: claude)) ?? [] {
            let names = ((try? fm.contentsOfDirectory(atPath: "\(claude)/\(dir)")) ?? []).filter { $0.hasSuffix(".jsonl") }.sorted()
            // Every session in one of these folders ran in the same place, so the first log that says where will do.
            let paths = names.map { "\(claude)/\(dir)/\($0)" }
            if let file = paths.first(where: { logCache[$0] != nil }) ?? paths.prefix(4).first(where: { Self.workingFolder(ofLog: $0) != nil }) { files.append(file) }
        }
        let codex = (env["CODEX_HOME"].flatMap { $0.isEmpty ? nil : $0 } ?? "\(LocalCodePath.home)/.codex") + "/sessions"
        var days: [String] = []
        for y in ((try? fm.contentsOfDirectory(atPath: codex)) ?? []).sorted().reversed() where days.count < 90 {
            for m in ((try? fm.contentsOfDirectory(atPath: "\(codex)/\(y)")) ?? []).sorted().reversed() where days.count < 90 {
                for d in ((try? fm.contentsOfDirectory(atPath: "\(codex)/\(y)/\(m)")) ?? []).sorted().reversed() { days.append("\(codex)/\(y)/\(m)/\(d)") }
            }
        }
        for day in days {
            files += ((try? fm.contentsOfDirectory(atPath: day)) ?? []).filter { $0.hasSuffix(".jsonl") }.map { "\(day)/\($0)" }
            if files.count > 600 { break }
        }
        var folders = Set<String>()
        var kept: [String: String] = [:]
        for file in files {
            guard let folder = logCache[file] ?? Self.workingFolder(ofLog: file) else { continue }
            kept[file] = folder
            folders.insert(folder)
        }
        logCache = kept
        let list = folders.sorted()
        logFolders = (Date(), list)
        return list
    }

    private static func workingFolder(ofLog file: String) -> String? {
        guard let handle = FileHandle(forReadingAtPath: file) else { return nil }
        defer { try? handle.close() }
        var data = Data()
        while data.count < 512 << 10, let chunk = try? handle.read(upToCount: 64 << 10), !chunk.isEmpty {
            data.append(chunk)
            if let folder = workingFolder(in: data) { return folder }
        }
        return nil
    }

    /// The first `"cwd":"…"` in a log. Quotes inside a message are escaped there, so text in a chat can't match.
    static func workingFolder(in data: Data) -> String? {
        guard let key = data.range(of: Data("\"cwd\":\"".utf8)) else { return nil }
        var end = key.upperBound
        while end < data.endIndex, data[end] != UInt8(ascii: "\"") { end += data[end] == UInt8(ascii: "\\") ? 2 : 1 }
        guard end < data.endIndex, let folder = try? JSONDecoder().decode(String.self, from: data[data.index(before: key.upperBound)...end]),
              folder.hasPrefix("/") else { return nil }
        return folder
    }

    // MARK: One project

    private struct Refs { var heads: [(name: String, oid: String, upstream: String)] = []; var remotes: [String: String] = [:]; var remoteHead: String? }

    static func run(_ git: String, _ folder: String, _ args: [String], timeout: TimeInterval = 30, limit: Int = 4 << 20) async -> Shell.Output? {
        // A file-watching helper the project may have set up must not start because a widget looked.
        await Shell.run(git, ["-C", folder, "-c", "core.fsmonitor=false"] + args, timeout: timeout, limit: limit)
    }

    /// Asks git, except about a project untouched for two weeks: that one is only checked once an hour.
    private func repo(gitDir: String, root: String, access: LocalCodeAccess, git: String, live: [String]) async -> LocalCodeRepo? {
        let touched = Self.touched(gitDir), now = Date()
        if let known = idle[gitDir], known.saved == access.saved, known.touched == touched, now.timeIntervalSince(known.at) < 3600,
           !live.contains(where: { folder in known.repo.trees.contains { LocalCodePath.isInside(folder, $0.path) } }) { return known.repo }
        let repo = await inspect(gitDir: gitDir, root: root, access: access, git: git)
        idle[gitDir] = nil
        if let repo, repo.trees.allSatisfy({ $0.checked || $0.isBare || $0.isGone }), let touched, now.timeIntervalSince(touched) > 14 * 86_400 {
            idle[gitDir] = (access.saved, touched, now, repo)
        }
        return repo
    }

    /// When git last wrote something about a project or one of its worktrees. nil when that can't be told.
    static func touched(_ gitDir: String) -> Date? {
        let fm = FileManager.default
        let trees = ((try? fm.contentsOfDirectory(atPath: "\(gitDir)/worktrees")) ?? []).map { "\(gitDir)/worktrees/\($0)" }
        let files = [gitDir] + trees + ([gitDir] + trees).flatMap { dir in ["HEAD", "index", "logs/HEAD"].map { "\(dir)/\($0)" } }
            + ["FETCH_HEAD", "packed-refs", "config", "refs/heads", "refs/remotes/origin", "worktrees"].map { "\(gitDir)/\($0)" }
        return files.compactMap { path -> Date? in
            var s = stat()
            return stat(path, &s) == 0 ? Date(timeIntervalSince1970: Double(s.st_mtimespec.tv_sec) + Double(s.st_mtimespec.tv_nsec) / 1e9) : nil
        }.max()
    }

    /// nil when git can't read it.
    func inspect(gitDir: String, root: String, access: LocalCodeAccess, git: String) async -> LocalCodeRepo? {
        guard var trees = await Self.worktrees(git, root), let first = trees.first else { return nil }
        var repo = LocalCodeRepo(gitDir: gitDir, main: first.isBare && first.path.hasSuffix("/.bare") ? (first.path as NSString).deletingLastPathComponent : first.path)
        let all = trees.count
        trees = trees.filter { access.check($0.path) == .yes }
        repo.skippedTrees = all - trees.count

        guard let list = await Self.run(git, root, ["for-each-ref", "--format=%(refname) %(objectname) %(symref) %(upstream)", "refs/heads", "refs/remotes"]), list.ok else { return nil }
        let refs = Self.parseRefs(list.out)
        let remoteOids = Set(refs.remotes.values)
        let urls = await Self.run(git, root, ["config", "--get-regexp", "^remote\\..*\\.url$"])?.out ?? ""
        repo.hasRemote = !urls.isEmpty

        // The main branch, here and on the server.
        var mains: [(name: String, oid: String)] = []
        if let head = refs.remoteHead, let oid = refs.remotes[head] { mains.append((head, oid)) }
        for name in ["main", "master"] where mains.isEmpty {
            if let oid = refs.remotes["refs/remotes/origin/\(name)"] { mains.append(("refs/remotes/origin/\(name)", oid)) }
        }
        let short = mains.first.flatMap { $0.name.split(separator: "/", maxSplits: 3).last.map(String.init) }
        for name in short.map({ [$0] }) ?? ["main", "master"] {
            if let h = refs.heads.first(where: { $0.name == name }) { mains.append((h.name, h.oid)); break }
        }
        repo.defaultBranch = short ?? mains.first?.name

        for i in trees.indices where !trees[i].isBare && !trees[i].isGone {
            await fill(&trees[i], git: git, refs: refs, mains: mains, hasRemote: repo.hasRemote)
        }

        // Ask GitHub only about branches git itself can't place.
        let used = Set(trees.compactMap(\.branch))
        var stray = refs.heads.filter { h in
            !used.contains(h.name) && !remoteOids.contains(h.oid) && !mains.contains { $0.oid == h.oid }
                // Its branch on the server is gone, so it was pushed once and most likely merged there.
                && (h.upstream.isEmpty || refs.remotes[h.upstream] != nil)
        }
        let open = trees.contains { $0.checked && !$0.isMain && $0.branch != nil && !$0.inDefault } || trees.contains { ($0.ahead ?? 0) > 0 && $0.branch != nil } || !stray.isEmpty
        if open, urls.lowercased().contains("github"), let list = await pullRequests(gitDir: gitDir, root: root) {
            for i in trees.indices {
                guard let branch = trees[i].branch else { continue }
                trees[i].pull = list.first { $0.branch == branch && $0.head == trees[i].head && $0.state == "MERGED" }
                    ?? list.first { $0.branch == branch && $0.state == "OPEN" }
            }
            stray.removeAll { h in list.contains { $0.branch == h.name && $0.head == h.oid && $0.state == "MERGED" } }
        }
        if repo.hasRemote, !stray.isEmpty {
            let heads = trees.filter(\.hasCommits).map { "^\($0.head)" }
            if let out = await Self.run(git, root, ["rev-list", "--timestamp"] + stray.prefix(200).map(\.oid) + heads + ["--not", "--remotes"]), out.ok {
                let (count, since) = Self.parseStamps(out.out)
                if count > 0 { repo.strayCommits = count; repo.straySince = since; repo.strayBranches = stray.count }
            }
        }
        repo.trees = trees
        return repo
    }

    private func fill(_ tree: inout LocalCodeTree, git: String, refs: Refs, mains: [(name: String, oid: String)], hasRemote: Bool) async {
        guard let out = await Self.run(git, tree.path, ["status", "--porcelain=v2", "--branch", "-z", "--untracked-files=normal"]), out.ok else { return }
        let status = Self.parseStatus(out.out)
        tree.changed = status.paths.count
        tree.changedSince = Self.oldest(status.paths.prefix(80).map { tree.path + "/" + $0 })
        tree.operation = Self.operation(in: tree.path)
        let head = tree.head
        if let branch = tree.branch, let h = refs.heads.first(where: { $0.name == branch }) { tree.hasUpstream = refs.remotes[h.upstream] != nil }
        if tree.hasCommits {
            tree.inDefault = mains.contains { $0.oid == head }
            for main in mains where !tree.inDefault {
                tree.inDefault = await Self.run(git, tree.path, ["merge-base", "--is-ancestor", head, main.oid])?.ok ?? false
            }
            if hasRemote {
                if refs.remotes.values.contains(head) {
                    tree.ahead = 0
                } else {
                    guard let out = await Self.run(git, tree.path, ["rev-list", "--timestamp", head, "--not", "--remotes"]), out.ok else { return }
                    let (count, since) = Self.parseStamps(out.out)
                    tree.ahead = count
                    tree.aheadSince = since
                }
            }
        }
        tree.checked = true
    }

    static func worktrees(_ git: String, _ root: String) async -> [LocalCodeTree]? {
        if let out = await run(git, root, ["worktree", "list", "--porcelain", "-z"]), out.ok { return parseWorktrees(out.out, separator: "\0") }
        // git before 2.36 has no -z here.
        guard let out = await run(git, root, ["worktree", "list", "--porcelain"]), out.ok else { return nil }
        return parseWorktrees(out.out, separator: "\n")
    }

    static func parseWorktrees(_ text: String, separator: Character) -> [LocalCodeTree] {
        var trees: [LocalCodeTree] = []
        for line in text.split(separator: separator, omittingEmptySubsequences: true) {
            let parts = line.split(separator: " ", maxSplits: 1)
            let value = parts.count > 1 ? String(parts[1]) : ""
            if parts.first == "worktree" { trees.append(LocalCodeTree(path: value, isMain: trees.isEmpty)); continue }
            guard !trees.isEmpty else { continue }
            let i = trees.count - 1
            switch parts.first {
            case "HEAD": trees[i].head = value
            case "branch": trees[i].branch = value.hasPrefix("refs/heads/") ? String(value.dropFirst(11)) : value
            case "bare": trees[i].isBare = true
            case "locked": trees[i].isLocked = true
            case "prunable": trees[i].isGone = true
            default: break
            }
        }
        return trees
    }

    private static func parseRefs(_ text: String) -> Refs {
        var refs = Refs()
        for line in text.split(separator: "\n") {
            let p = line.split(separator: " ", omittingEmptySubsequences: false).map(String.init)
            guard p.count == 4 else { continue }
            if p[0].hasPrefix("refs/heads/") { refs.heads.append((String(p[0].dropFirst(11)), p[1], p[3])) }
            else if !p[2].isEmpty { if p[0] == "refs/remotes/origin/HEAD" || refs.remoteHead == nil { refs.remoteHead = p[2] } }
            else { refs.remotes[p[0]] = p[1] }
        }
        return refs
    }

    static func parseStatus(_ text: String) -> (paths: [String], branch: String?) {
        var paths: [String] = [], branch: String?
        var parts = text.split(separator: "\0", omittingEmptySubsequences: true).makeIterator()
        while let entry = parts.next() {
            let spaces: Int
            switch entry.first {
            case "#":
                if entry.hasPrefix("# branch.head ") { branch = String(entry.dropFirst(14)) }
                continue
            case "1": spaces = 8
            case "2": spaces = 9; _ = parts.next()      // the name before the rename
            case "u": spaces = 10
            case "?": spaces = 1
            default: continue
            }
            let fields = entry.split(separator: " ", maxSplits: spaces, omittingEmptySubsequences: false)
            if fields.count == spaces + 1 { paths.append(String(fields[spaces])) }
        }
        return (paths, branch)
    }

    /// "<seconds> <commit>" lines from `git rev-list --timestamp`.
    static func parseStamps(_ text: String) -> (count: Int, oldest: Date?) {
        var count = 0, oldest: Double?
        for line in text.split(separator: "\n") {
            guard let t = line.split(separator: " ").first.flatMap({ Double($0) }) else { continue }
            count += 1
            oldest = min(oldest ?? t, t)
        }
        return (count, oldest.map { Date(timeIntervalSince1970: $0) })
    }

    /// When the longest-waiting of these files last changed on this disk. Not the modification date, which copies keep.
    private static func oldest(_ paths: [String]) -> Date? {
        paths.compactMap { path -> Double? in
            var s = stat()
            return lstat(path, &s) == 0 ? Double(s.st_ctimespec.tv_sec) : nil
        }.min().map { Date(timeIntervalSince1970: $0) }
    }

    private static func operation(in tree: String) -> String? {
        let dot = tree + "/.git"
        var dir = dot
        if let text = try? String(contentsOfFile: dot, encoding: .utf8), let line = text.split(whereSeparator: \.isNewline).first, line.hasPrefix("gitdir: ") {
            dir = String(line.dropFirst(8))
            if !dir.hasPrefix("/") { dir = tree + "/" + dir }
        }
        for (file, name) in [("rebase-merge", "rebase"), ("rebase-apply", "rebase"), ("MERGE_HEAD", "merge"), ("CHERRY_PICK_HEAD", "cherry-pick"),
                             ("REVERT_HEAD", "revert"), ("BISECT_LOG", "bisect")] where FileManager.default.fileExists(atPath: "\(dir)/\(file)") { return name }
        return nil
    }

    /// Recent pull requests, from the GitHub CLI and its own sign-in. nil when it can't say.
    private func pullRequests(gitDir: String, root: String) async -> [LocalCodePull]? {
        if let known = pulls[gitDir], Date().timeIntervalSince(known.at) < (known.list == nil ? 1800 : 900) { return known.list }
        let out = await Shell.run("gh", ["pr", "list", "--state", "all", "--limit", "100", "--json", "number,state,headRefName,headRefOid"],
                                  cwd: URL(fileURLWithPath: root), env: ["GH_PROMPT_DISABLED": "1"], timeout: 20)
        let list = out.flatMap { $0.ok ? Self.parsePulls($0.out) : nil }
        pulls[gitDir] = (Date(), list)
        return list
    }

    static func parsePulls(_ text: String) -> [LocalCodePull]? {
        guard let rows = (try? JSONSerialization.jsonObject(with: Data(text.utf8))) as? [[String: Any]] else { return nil }
        return rows.compactMap { r in
            guard let n = r["number"] as? Int, let s = r["state"] as? String, let b = r["headRefName"] as? String, let h = r["headRefOid"] as? String else { return nil }
            return LocalCodePull(number: n, state: s, branch: b, head: h)
        }
    }
}

// MARK: Options and hints

/// Shown by both widgets when every project they know is in a folder macOS guards.
struct LocalCodeIncludeHint: View {
    let count: Int
    var body: some View {
        SetupHint("Your agents worked in \(count == 1 ? "a folder" : "\(count) folders") in Documents, Desktop or Downloads. macOS asks before a widget may look there.",
                  button: count == 1 ? "Include it" : "Include them") { LocalCodeFolders.shared.change { $0.includeProtected = true } }
    }
}

extension LocalCodeScan {
    /// What to say when there are no projects at all.
    enum Missing { case git, ask, blocked, none }

    var missing: Missing? {
        if gitMissing { return .git }
        guard repos.isEmpty, failed.isEmpty else { return nil }
        if !blocked.isEmpty { return .blocked }
        return skipped > 0 ? .ask : Missing.none
    }

    private var skippedTrees: Int { repos.reduce(0) { $0 + $1.skippedTrees } }
    /// Folders that weren't looked at, so nothing can be said about them.
    var unseen: Int { skipped + elsewhere > 0 ? skipped + elsewhere : skippedTrees }
    /// "3 projects"
    var projects: String { "\(repos.count) \(repos.count == 1 ? "project" : "projects")" }

    /// Said quietly under the list while those folders are left out.
    var leftOut: String? {
        guard unseen > 0 else { return nil }
        if skipped + elsewhere == 0 { return "\(unseen) \(unseen == 1 ? "worktree" : "worktrees") in other folders not checked" }
        let place = elsewhere == 0 ? " in Documents or Desktop" : skipped == 0 ? " on other disks or in iCloud" : ""
        return "\(unseen) \(unseen == 1 ? "folder" : "folders")\(place) not checked"
    }

    /// One line about what couldn't be looked at.
    var caveat: String? {
        if let first = blocked.first { return "macOS won't show \((first as NSString).lastPathComponent)" }
        if failed.count == 1 { return "Couldn't check \(failed[0])" }
        if failed.count > 1 { return "Couldn't check \(failed.count) projects" }
        let trees = repos.reduce(0) { $0 + $1.trees.filter { !$0.checked && !$0.isBare && !$0.isGone }.count }
        return trees > 0 ? "Couldn't check \(trees) \(trees == 1 ? "folder" : "folders")" : nil
    }
}

struct LocalCodeMissingView: View {
    let missing: LocalCodeScan.Missing
    let scan: LocalCodeScan

    var body: some View {
        switch missing {
        case .git:
            SetupHint("Git isn't installed on this Mac. It comes with Apple's command line tools.", button: "How to get it") {
                OpenIn.url(URL(string: "https://git-scm.com/install/mac"))
            }
        case .blocked:
            SetupHint("macOS won't let Glass Widgets read \(scan.blocked.first.map { "\u{201C}\(($0 as NSString).lastPathComponent)\u{201D}" } ?? "that folder"). Allow it under Files and Folders.",
                      button: "Open settings") { PrivacyPane.open("Privacy_FilesAndFolders") }
        case .ask:
            LocalCodeIncludeHint(count: scan.skipped)
        case .none:
            SetupHint("Projects you open with Claude Code or Codex show up here. You can also add a folder.", button: "Add a folder") {
                LocalCodeFolders.shared.addFolder()
            }
        }
    }
}

struct LocalCodeFolderOptions: View {
    @ObservedObject private var folders = LocalCodeFolders.shared

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Finds the folders Claude Code and Codex worked in, plus any you add. Used by Worktree Board and Unpushed Work. Projects you haven't used for two weeks are checked once an hour.")
                .font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            Toggle("Include projects in Documents and Desktop", isOn: Binding(
                get: { folders.saved.includeProtected }, set: { on in folders.change { $0.includeProtected = on } }))
            Text("Downloads too. macOS will ask you to allow each of these folders once. Until you turn this on, they aren't touched.")
                .font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            Divider()
            HStack {
                Text("Folders you added").font(.caption).foregroundStyle(.secondary)
                Spacer()
                Button("Add…") { folders.addFolder() }.controlSize(.small)
            }
            ForEach(folders.saved.added, id: \.self) { path in
                HStack {
                    Text(LocalCodePath.tidy(path)).lineLimit(1).truncationMode(.head).help(path)
                    Spacer()
                    Button { folders.change { $0.added.removeAll { $0 == path } } } label: { Image(systemName: "minus.circle") }
                        .buttonStyle(.plain).foregroundStyle(.secondary).help("Stop looking here").accessibilityLabel("Stop looking in \(path)")
                }
            }
            Divider()
            Text("Projects").font(.caption).foregroundStyle(.secondary)
            if folders.known.isEmpty {
                Text("They're listed here once the widget has looked for them.").font(.caption).foregroundStyle(.secondary)
            } else {
                ScrollView {
                    VStack(alignment: .leading, spacing: 6) {
                        ForEach(folders.known) { p in
                            Toggle(isOn: Binding(
                                get: { !folders.saved.hidden.contains(p.path) },
                                set: { on in folders.change { s in s.hidden.removeAll { $0 == p.path }; if !on { s.hidden.append(p.path) } } })) {
                                Text(p.name).lineLimit(1)
                            }
                            .help(p.path)
                        }
                    }
                    .frame(maxWidth: .infinity, alignment: .leading)
                }
                .frame(height: min(CGFloat(folders.known.count) * 22, 150))
            }
        }
        .toggleStyle(.checkbox)
        .font(.system(size: 12.5))
    }
}
