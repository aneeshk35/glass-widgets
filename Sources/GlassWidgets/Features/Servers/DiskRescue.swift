import AppKit
import SwiftUI

/// Free space, and big folders that tools make again by themselves.
///
/// Sizes are only added up when asked, or once a day while the widget is on screen. A look that gets cut short
/// goes on later with the folders it hadn't done. Clearing works from
/// a fixed list of folders (plus the node_modules of projects the person added), empties a folder
/// rather than removing it, and never follows a link out of it.
final class DiskRescueStore: FeatureStore {
    static let shared = DiskRescueStore(.diskRescue)
    static let sample = DiskRescueStore(.diskRescue, sample: true)

    struct Item: Identifiable, Equatable {
        var target: DiskRescueTarget
        var bytes: Int64
        /// The old simulators that `bytes` adds up. Only these are ever removed.
        var simulators: [String] = []
        var id: String { target.id }
    }
    enum Note: Equatable { case removed(String), problem(String) }

    @Published private(set) var free: Int64?
    @Published private(set) var total: Int64?
    @Published private(set) var items: [Item] = []
    @Published private(set) var scannedAt: Date?
    /// What's being looked at right now.
    @Published private(set) var scanning: String?
    @Published private(set) var clearing: String?
    @Published private(set) var note: Note?
    /// Folders with a package.json and a node_modules, relative to the home folder.
    @Published private(set) var projects: [String] = []

    /// What the last look at each folder found, and when. Folders that weren't there have a date only.
    private var sizes: [String: Int64] = [:]
    private var looked: [String: Date] = [:]
    private var simulators: [String] = []
    /// No look starts by itself before this.
    private var pausedUntil: Date?
    private var cancel: DiskRescueCancel?
    private var scanIsDaily = false
    private var noteTimer: DispatchWorkItem?

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        guard !sample else { return }
        projects = load("projects") ?? []
        scannedAt = load("scannedAt")
        sizes = load("sizes") ?? [:]
        looked = load("looked") ?? [:]
        simulators = load("simulators") ?? []
        pausedUntil = load("pausedUntil")
        showItems()
    }

    override var interval: TimeInterval { 60 }

    override func refresh() async {
        let values = try? URL(fileURLWithPath: NSHomeDirectory())
            .resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey, .volumeAvailableCapacityKey, .volumeTotalCapacityKey])
        // The first counts space macOS frees by itself, like Finder does. It's 0 on some disks.
        let important = values?.volumeAvailableCapacityForImportantUsage ?? 0
        let free = important > 0 ? important : values?.volumeAvailableCapacity.map(Int64.init)
        let total = values?.volumeTotalCapacity.map(Int64.init)
        publish {
            // Whole tens of megabytes, so the view isn't redrawn for every log line written.
            let rounded = free.map { $0 / 10_000_000 * 10_000_000 }
            if rounded != self.free { self.free = rounded }
            if total != self.total { self.total = total }
            if self.active, Date() >= self.pausedUntil ?? .distantPast, !self.due.isEmpty { self.scan(byHand: false) }
        }
    }

    override func activeChanged(_ active: Bool) {
        // Covered or removed: stop reading the disk. The daily look goes on when it's back, but not at every
        // glance at the desktop, since the folder it was in the middle of has to be read from the start.
        guard !active, scanning != nil else { return }
        if scanIsDaily { pause(for: 3600) }
        stopScan()
    }

    private func pause(for seconds: TimeInterval) {
        pausedUntil = Date().addingTimeInterval(seconds)
        save(pausedUntil, "pausedUntil")
    }

    private var targets: [DiskRescueTarget] { DiskRescueTarget.known + projects.map(DiskRescueTarget.project) }

    /// What the daily look still has to do. Reading guarded folders by itself could make macOS ask for access, so only a click does.
    private var due: [DiskRescueTarget] {
        targets.filter { t in !t.isInProtectedFolder && looked[t.id].map { Date().timeIntervalSince($0) > 86_400 } ?? true }
    }

    // MARK: Looking

    func scan(byHand: Bool) {
        guard !isSample, scanning == nil, clearing == nil else { return }
        let flag = DiskRescueCancel(), targets = byHand ? targets : due
        cancel = flag
        scanIsDaily = !byHand
        scanning = "folders"
        // Background work is also last in line for the disk.
        DispatchQueue.global(qos: byHand ? .utility : .background).async {
            for target in targets where !flag.isSet {
                self.publish { if self.cancel === flag { self.scanning = target.title } }
                let found = DiskRescueFiles.size(of: target, home: NSHomeDirectory(), cancel: flag)
                guard !flag.isSet else { return }
                self.publish { if self.cancel === flag { self.measured(target, found) } }
            }
            DispatchQueue.main.async {
                guard self.cancel === flag else { return }
                self.scannedAt = Date()
                self.save(self.scannedAt, "scannedAt")
                self.stopScan()
            }
        }
    }

    /// Kept folder by folder, so a look that's cut short isn't lost.
    private func measured(_ target: DiskRescueTarget, _ found: DiskRescueFiles.Size?) {
        // They took this project off the list in the meantime.
        guard targets.contains(target) else { return }
        sizes[target.id] = found?.bytes
        looked[target.id] = Date()
        if target.kind == .simulators { simulators = found?.simulators ?? [] }
        saveScan()
    }

    /// Ends a look and shows what it found so far.
    func stopScan() {
        cancel?.set()
        cancel = nil
        scanning = nil
        showItems()
    }

    /// The person doesn't want it now, so it won't start again by itself today.
    func stopLooking() {
        pause(for: 86_400)
        stopScan()
    }

    private func showItems() {
        let next = Self.sorted(targets.compactMap { t in
            // Without knowing which ones were measured, nothing can be offered.
            if t.kind == .simulators, simulators.isEmpty { return nil }
            return sizes[t.id].map { Item(target: t, bytes: $0, simulators: t.kind == .simulators ? simulators : []) }
        })
        if next != items { items = next }
    }

    /// 9 GB, 31.2 GB, 1.9 TB
    static func size(_ bytes: Int64) -> String {
        let text = bytes >= 999_500_000_000 ? String(format: "%.1f TB", Double(bytes) / 1e12) : Format.size(bytes)
        return text.replacingOccurrences(of: ".0 ", with: " ")
    }

    private static func sorted(_ items: [Item]) -> [Item] {
        // Small ones aren't worth a decision.
        items.filter { $0.bytes >= 50_000_000 }.sorted { ($0.target.isClearable ? 1 : 0, $0.bytes) > ($1.target.isClearable ? 1 : 0, $1.bytes) }
    }

    private func saveScan() {
        save(sizes, "sizes")
        save(looked, "looked")
        save(simulators, "simulators")
    }

    // MARK: Clearing

    /// The second click on Clear lands here.
    func clear(_ item: Item) {
        guard !isSample, clearing == nil, item.target.isClearable, targets.contains(item.target) else { return }
        stopScan()
        clearing = item.id
        note = nil
        let target = item.target
        Task.detached(priority: .utility) {
            let result = await DiskRescueFiles.clear(target, simulators: item.simulators, home: NSHomeDirectory())
            self.publish { self.cleared(item, result) }
        }
    }

    private func cleared(_ item: Item, _ result: DiskRescueResult) {
        clearing = nil
        switch result {
        case .refused(let why):
            show(.problem(why))
        case .done(let removed, let left):
            // Not "freed": files that share their space with a package store give little or nothing back.
            if left > 0 {
                show(.problem("Removed \(Self.size(removed)), couldn't remove \(left) \(left == 1 ? "item" : "items")"))
            } else {
                show(.removed("Removed \(Self.size(removed))"))
            }
            sizes[item.id] = left > 0 ? max(0, item.bytes - removed) : nil
            saveScan()
            showItems()
            refreshNow()
        }
    }

    private func show(_ next: Note) {
        note = next
        noteTimer?.cancel()
        let work = DispatchWorkItem { [weak self] in self?.note = nil }
        noteTimer = work
        DispatchQueue.main.asyncAfter(deadline: .now() + (next.isProblem ? 20 : 60), execute: work)
    }

    // MARK: Projects

    /// Returns why a folder can't be added, or nil once it is.
    func addProject(_ url: URL) -> String? {
        switch DiskRescueFiles.project(at: url, home: NSHomeDirectory()) {
        case .failure(let problem): return problem.text
        case .success(let relative):
            guard !projects.contains(relative) else { return nil }
            projects.append(relative)
            save(projects, "projects")
            stopScan()
            scan(byHand: true)
            return nil
        }
    }

    func removeProject(_ relative: String) {
        projects.removeAll { $0 == relative }
        save(projects, "projects")
        let id = DiskRescueTarget.project(relative).id
        sizes[id] = nil
        looked[id] = nil
        saveScan()
        showItems()
    }

    // MARK: Looks

    var used: Double? {
        guard let free, let total, total > 0 else { return nil }
        return 1 - Double(free) / Double(total)
    }
    var isLow: Bool { free.map { $0 < 20_000_000_000 || (used ?? 0) > 0.95 } ?? false }
    var clearable: Int64 { items.filter(\.target.isClearable).reduce(0) { $0 + $1.bytes } }

    override func loadSample() {
        free = 86_400_000_000
        total = 494_380_000_000
        scannedAt = Date().addingTimeInterval(-3 * 3600)
        let sizes: [String: Int64] = ["xcode": 31_200_000_000, "simulators": 18_600_000_000, "gradle": 6_400_000_000, "npm": 3_900_000_000,
                                      "brew": 1_800_000_000, "ollama": 42_100_000_000]
        items = Self.sorted(DiskRescueTarget.known.compactMap { t in sizes[t.id].map { Item(target: t, bytes: $0) } })
    }

    override func glance(at now: Date) -> Glance {
        guard let free, let used else { return Glance(value: "", caption: "looking", art: .symbol("internaldrive")) }
        let big = free >= 1_000_000_000_000
        let value = big ? String(format: "%.1f", Double(free) / 1e12) : "\(free / 1_000_000_000)"
        return Glance(value: value, unit: big ? "TB" : "GB",
                      caption: clearable >= 5_000_000_000 ? "free, \(Self.size(clearable)) to clear" : "free",
                      art: .ring(used), alert: isLow)
    }
}

extension DiskRescueStore.Note {
    var isProblem: Bool { if case .problem = self { return true }; return false }
    var text: String { switch self { case .removed(let t), .problem(let t): return t } }
}

/// One folder worth looking at. `known` and the person's own projects are all there is.
struct DiskRescueTarget: Equatable, Identifiable {
    enum Kind: Equatable {
        /// Emptied by this app. The tools that write to it must not be running.
        case folder([Tool])
        /// Removed by Apple's own command.
        case simulators
        /// Shown for its size only: whatever is in it was chosen by the person.
        case showOnly
        case nodeModules
    }

    /// How a running tool is recognised in the process list.
    struct Tool: Equatable {
        var title: String
        var names: Set<String> = []         // the program's file name
        var contains: [String] = []         // anywhere in its command
    }

    var id: String
    var title: String
    var path: String                        // relative to the home folder
    var about: String
    var kind: Kind

    var isClearable: Bool { kind != .showOnly }

    /// Desktop, Documents, Downloads and iCloud Drive, which macOS guards.
    var isInProtectedFolder: Bool {
        kind == .nodeModules && ["Desktop/", "Documents/", "Downloads/", "Library/"].contains { path.hasPrefix($0) }
    }

    static func project(_ relative: String) -> DiskRescueTarget {
        let name = relative.split(separator: "/").last.map(String.init) ?? relative
        return DiskRescueTarget(id: "project:\(relative)", title: "\(name) packages", path: "\(relative)/node_modules",
                                about: "Run your package manager's install in \(name) to get them back", kind: .nodeModules)
    }

    static let known: [DiskRescueTarget] = [
        .init(id: "xcode", title: "Xcode builds", path: "Library/Developer/Xcode/DerivedData", about: "Xcode makes these again the next time you build",
              kind: .folder([Tool(title: "Xcode", names: ["xcodebuild", "SWBBuildService", "XCBBuildService"], contains: ["/Contents/MacOS/Xcode"])])),
        .init(id: "simulators", title: "Old simulators", path: "Library/Developer/CoreSimulator/Devices", about: "Simulators your Xcode can't run any more, with the apps and data in them",
              kind: .simulators),
        .init(id: "npm", title: "npm cache", path: ".npm/_cacache", about: "npm downloads packages again when you install them",
              kind: .folder([Tool(title: "npm", names: ["npm", "npx"], contains: ["/bin/npm ", "npm-cli.js"])])),
        .init(id: "brew", title: "Homebrew downloads", path: "Library/Caches/Homebrew", about: "Installers Homebrew kept. Installed apps aren't touched",
              kind: .folder([Tool(title: "Homebrew", names: ["brew"], contains: ["/brew.rb", "/brew.sh"])])),
        .init(id: "pip", title: "pip cache", path: "Library/Caches/pip", about: "pip downloads packages again when you install them",
              kind: .folder([Tool(title: "pip", names: ["pip", "pip3"], contains: [" -m pip", "/bin/pip"])])),
        .init(id: "yarn", title: "Yarn cache", path: "Library/Caches/Yarn", about: "Yarn downloads packages again when you install them",
              kind: .folder([Tool(title: "Yarn", names: ["yarn", "yarnpkg"], contains: ["/yarn.js", "/bin/yarn"])])),
        .init(id: "pods", title: "CocoaPods cache", path: "Library/Caches/CocoaPods", about: "CocoaPods downloads pods again when you install them",
              kind: .folder([Tool(title: "CocoaPods", names: ["pod"], contains: ["/bin/pod "])])),
        .init(id: "playwright", title: "Playwright browsers", path: "Library/Caches/ms-playwright", about: "Get them back with npx playwright install",
              kind: .folder([Tool(title: "Playwright", contains: ["ms-playwright/", "playwright"])])),
        .init(id: "go", title: "Go build cache", path: "Library/Caches/go-build", about: "Go makes this again the next time you build",
              kind: .folder([Tool(title: "Go", names: ["go", "gopls", "golangci-lint"])])),
        .init(id: "cargo", title: "Cargo downloads", path: ".cargo/registry/cache", about: "Cargo downloads crates again when a build needs them",
              kind: .folder([Tool(title: "Cargo", names: ["cargo", "rustc"])])),
        .init(id: "gradle", title: "Gradle cache", path: ".gradle/caches", about: "Gradle downloads and makes these again the next time you build",
              kind: .folder([Tool(title: "Gradle", names: ["gradle"], contains: ["org.gradle.", "GradleDaemon"])])),
        .init(id: "huggingface", title: "Hugging Face models", path: ".cache/huggingface/hub", about: "Models you'd have to download again", kind: .showOnly),
        .init(id: "ollama", title: "Ollama models", path: ".ollama/models", about: "Models you'd have to download again", kind: .showOnly),
    ]
}

final class DiskRescueCancel: @unchecked Sendable {
    private let lock = NSLock()
    private var on = false
    var isSet: Bool { lock.withLock { on } }
    func set() { lock.withLock { on = true } }
}

enum DiskRescueResult: Equatable {
    case done(removed: Int64, left: Int)
    case refused(String)
}

/// Measuring and emptying folders. Every step goes through an open folder handle that refuses links,
/// so a folder swapped for a link halfway through can't lead anywhere else.
enum DiskRescueFiles {
    struct Problem: Error { var text: String }

    // MARK: Opening

    /// Walks from the home folder to `relative` one folder at a time. nil if a step is missing, is a
    /// link, or isn't the person's own.
    private static func open(_ relative: String, home: String) -> Int32? {
        let steps = relative.split(separator: "/", omittingEmptySubsequences: false).map(String.init)
        guard !steps.isEmpty, steps.allSatisfy({ !$0.isEmpty && $0 != "." && $0 != ".." }) else { return nil }
        var fd = Darwin.open(home, O_RDONLY | O_DIRECTORY | O_CLOEXEC)
        for step in steps {
            guard fd >= 0 else { return nil }
            let next = openat(fd, step, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC)
            close(fd)
            fd = next
        }
        guard fd >= 0 else { return nil }
        var s = stat()
        guard fstat(fd, &s) == 0, s.st_uid == getuid() else { close(fd); return nil }
        return fd
    }

    private struct Walk {
        var bytes: Int64 = 0
        var left = 0
        var device: dev_t
        var seen = Set<UInt64>()
        let deleting: Bool
        let cancel: DiskRescueCancel?
    }

    private static func names(in fd: Int32) -> [String]? {
        let copy = openat(fd, ".", O_RDONLY | O_DIRECTORY | O_CLOEXEC)
        guard copy >= 0, let dir = fdopendir(copy) else { if copy >= 0 { close(copy) }; return nil }
        defer { closedir(dir) }
        var result: [String] = []
        while let entry = readdir(dir) {
            let name = withUnsafePointer(to: &entry.pointee.d_name) {
                $0.withMemoryRebound(to: CChar.self, capacity: Int(entry.pointee.d_namlen) + 1) { String(cString: $0) }
            }
            if name != ".", name != ".." { result.append(name) }
        }
        return result
    }

    /// Adds up what's inside a folder, and removes it too when deleting. The folder itself stays.
    private static func walk(_ fd: Int32, _ w: inout Walk, depth: Int = 0) {
        // Each level holds a folder open, and an app may only have 256 files open by default.
        guard depth < 120, let names = names(in: fd) else { if w.deleting { w.left += 1 }; return }
        for name in names {
            if w.cancel?.isSet == true { return }
            var s = stat()
            guard fstatat(fd, name, &s, AT_SYMLINK_NOFOLLOW) == 0 else { if w.deleting, errno != ENOENT { w.left += 1 }; continue }
            let size = Int64(s.st_blocks) * 512
            if s.st_mode & S_IFMT == S_IFDIR {
                // Another disk mounted in here isn't this folder's to count or empty.
                guard s.st_dev == w.device else { if w.deleting { w.left += 1 }; continue }
                if w.deleting, s.st_mode & 0o700 != 0o700, s.st_uid == getuid() {
                    _ = fchmodat(fd, name, s.st_mode & 0o7777 | 0o700, AT_SYMLINK_NOFOLLOW)
                }
                let child = openat(fd, name, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC)
                guard child >= 0 else { if w.deleting { w.left += 1 }; continue }
                let leftBefore = w.left
                walk(child, &w, depth: depth + 1)
                close(child)
                if w.deleting {
                    if unlinkat(fd, name, AT_REMOVEDIR) == 0 { w.bytes += size } else if w.left == leftBefore { w.left += 1 }
                } else {
                    w.bytes += size
                }
            } else if w.deleting {
                // Counted the same way as when measuring, though a file's other names may have gone by now.
                if unlinkat(fd, name, 0) == 0 {
                    if s.st_nlink > 1 ? w.seen.insert(s.st_ino).inserted : !w.seen.contains(s.st_ino) { w.bytes += size }
                } else { w.left += 1 }
            } else if s.st_nlink <= 1 || w.seen.insert(s.st_ino).inserted {
                w.bytes += size
            }
        }
    }

    // MARK: Measuring

    struct Size { var bytes: Int64; var simulators: [String] = [] }

    /// Space the folder takes on disk. nil when it isn't there or the look was stopped.
    static func size(of target: DiskRescueTarget, home: String, cancel: DiskRescueCancel) -> Size? {
        if target.kind == .simulators {
            let ids = oldSimulators()
            return ids.isEmpty ? nil : Size(bytes: ids.reduce(0) { $0 + (size("\(target.path)/\($1)", home: home, cancel: cancel) ?? 0) }, simulators: ids)
        }
        return size(target.path, home: home, cancel: cancel).map { Size(bytes: $0) }
    }

    static func size(_ relative: String, home: String, cancel: DiskRescueCancel) -> Int64? {
        guard let fd = open(relative, home: home) else { return nil }
        defer { close(fd) }
        var s = stat()
        guard fstat(fd, &s) == 0 else { return nil }
        var w = Walk(device: s.st_dev, deleting: false, cancel: cancel)
        walk(fd, &w)
        return cancel.isSet ? nil : w.bytes
    }

    // MARK: Emptying

    /// Checks everything again, then empties the folder.
    static func clear(_ target: DiskRescueTarget, simulators: [String], home: String) async -> DiskRescueResult {
        if target.kind == .simulators { return await clearSimulators(target, shown: simulators, home: home) }
        if let problem = await problem(with: target, home: home) { return .refused(problem) }
        return await withCheckedContinuation { done in
            DispatchQueue.global(qos: .utility).async { done.resume(returning: empty(target.path, home: home)) }
        }
    }

    static func empty(_ relative: String, home: String) -> DiskRescueResult {
        guard let fd = open(relative, home: home) else { return .refused("That folder moved or is a link, so it was left alone") }
        defer { close(fd) }
        var s = stat()
        guard fstat(fd, &s) == 0 else { return .refused("That folder can't be read") }
        var w = Walk(device: s.st_dev, deleting: true, cancel: nil)
        walk(fd, &w)
        return .done(removed: w.bytes, left: w.left)
    }

    /// Why a folder must not be emptied now, or nil.
    private static func problem(with target: DiskRescueTarget, home: String) async -> String? {
        guard isAllowed(target) else { return "That folder isn't on the list" }
        guard let ps = await Shell.run("/bin/ps", ["-axww", "-o", "command="], timeout: 10, limit: 16 << 20), ps.ok else {
            return "Couldn't check what's running, so nothing was cleared"
        }
        let commands = ps.out.split(separator: "\n").map(String.init)
        switch target.kind {
        case .folder(let tools):
            if let tool = tools.first(where: { runs($0, in: commands) }) { return "\(tool.title) is running. Quit it, then clear" }
        case .nodeModules:
            let project = String(target.path.dropLast("/node_modules".count)), full = "\(home)/\(project)"
            guard FileManager.default.fileExists(atPath: "\(full)/package.json") else { return "That project has no package.json now, so it was left alone" }
            // The system reports folders without any links in their path.
            guard let real = realpath(full, nil), let working = workingFolders() else { return "Couldn't check what's running, so nothing was cleared" }
            defer { free(real) }
            let folder = String(cString: real)
            if commands.contains(where: { $0.contains("\(full)/") || $0.contains("\(folder)/") }) || working.contains(where: { $0 == folder || $0.hasPrefix("\(folder)/") }) {
                return "Something is running in that project. Stop it, then clear"
            }
        case .simulators, .showOnly:
            return "That folder isn't cleared here"
        }
        return nil
    }

    /// Only folders written into this file, or the node_modules right inside a project.
    static func isAllowed(_ target: DiskRescueTarget) -> Bool {
        if DiskRescueTarget.known.contains(target) { return target.isClearable }
        guard target.kind == .nodeModules, target.path.hasSuffix("/node_modules") else { return false }
        return target == .project(String(target.path.dropLast("/node_modules".count)))
    }

    static func runs(_ tool: DiskRescueTarget.Tool, in commands: [String]) -> Bool {
        commands.contains { command in
            // `npm exec` stays running for as long as the tool it started, long after npm used its cache.
            if tool.names.contains("npm"), command.hasPrefix("npm exec ") || command.contains("npm-cli.js exec ") { return false }
            if tool.contains.contains(where: command.contains) { return true }
            let program = command.split(separator: " ", maxSplits: 1).first ?? ""
            return tool.names.contains(String(program.split(separator: "/").last ?? program))
        }
    }

    /// Folders that programs such as node work in. Shells don't count: a Terminal window open there is fine.
    private static func workingFolders() -> [String]? {
        var pids = [Int32](repeating: 0, count: 8192)
        let count = Int(proc_listallpids(&pids, Int32(pids.count * MemoryLayout<Int32>.size)))
        guard count > 0 else { return nil }
        return pids.prefix(count).compactMap { pid in
            var name = [CChar](repeating: 0, count: 64)
            proc_name(pid, &name, UInt32(name.count))
            guard ["node", "npm", "pnpm", "yarn", "bun", "deno"].contains(where: String(cString: name).hasPrefix) else { return nil }
            var info = proc_vnodepathinfo()
            let size = Int32(MemoryLayout<proc_vnodepathinfo>.size)
            guard proc_pidinfo(pid, PROC_PIDVNODEPATHINFO, 0, &info, size) == size else { return nil }
            return withUnsafePointer(to: &info.pvi_cdir.vip_path) {
                $0.withMemoryRebound(to: CChar.self, capacity: Int(MAXPATHLEN)) { String(cString: $0) }
            }
        }
    }

    // MARK: Simulators

    /// Where Xcode's own simctl is. `xcrun` without Xcode would pop up an install window, so look first.
    private static func hasSimctl() -> Bool {
        guard let r = Shell.runNow("/usr/bin/xcode-select", ["-p"]), r.ok else { return false }
        return FileManager.default.isExecutableFile(atPath: r.out.trimmingCharacters(in: .whitespacesAndNewlines) + "/usr/bin/simctl")
    }

    private static func oldSimulators() -> [String] {
        guard hasSimctl(), let r = Shell.runNow("/usr/bin/xcrun", ["simctl", "list", "devices", "unavailable", "-j"], timeout: 40), r.ok else { return [] }
        return unavailable(in: Data(r.out.utf8))
    }

    static func toRemove(shown: [String], now: [String]) -> [String] { shown.filter(now.contains) }

    static func unavailable(in json: Data) -> [String] {
        guard let o = try? JSONSerialization.jsonObject(with: json) as? [String: Any], let runtimes = o["devices"] as? [String: [[String: Any]]] else { return [] }
        return runtimes.values.joined().compactMap { device in
            guard device["isAvailable"] as? Bool == false, let id = device["udid"] as? String, UUID(uuidString: id) != nil else { return nil }
            return id
        }
    }

    /// Removes the ones that were `shown`, if they're still unusable. Others may have joined them since, such as all of a
    /// system version someone is about to download again.
    private static func clearSimulators(_ target: DiskRescueTarget, shown: [String], home: String) async -> DiskRescueResult {
        await withCheckedContinuation { done in
            DispatchQueue.global(qos: .utility).async {
                func measure(_ ids: [String]) -> Int64 {
                    ids.reduce(0) { $0 + (size("\(target.path)/\($1)", home: home, cancel: DiskRescueCancel()) ?? 0) }
                }
                let ids = toRemove(shown: shown, now: oldSimulators())
                guard !ids.isEmpty else { done.resume(returning: .done(removed: 0, left: 0)); return }
                let before = measure(ids)
                let r = Shell.runNow("/usr/bin/xcrun", ["simctl", "delete"] + ids, timeout: 180)
                let left = oldSimulators().filter(ids.contains)
                if r?.ok != true, left.count == ids.count { done.resume(returning: .refused("Xcode couldn't remove them. Try again later")); return }
                done.resume(returning: .done(removed: max(0, before - measure(ids)), left: left.count))
            }
        }
    }

    // MARK: Projects

    /// The folder relative to home, if it's a project whose packages can be installed again.
    static func project(at url: URL, home: String) -> Result<String, Problem> {
        let path = url.resolvingSymlinksInPath().path, root = URL(fileURLWithPath: home).resolvingSymlinksInPath().path
        guard path.hasPrefix(root + "/") else { return .failure(Problem(text: "Pick a folder inside your home folder.")) }
        let relative = String(path.dropFirst(root.count + 1))
        guard FileManager.default.fileExists(atPath: "\(path)/package.json") else {
            return .failure(Problem(text: "There's no package.json in that folder, so its packages couldn't be installed again."))
        }
        guard let fd = open("\(relative)/node_modules", home: home) else { return .failure(Problem(text: "There's no node_modules folder in there.")) }
        close(fd)
        return .success(relative)
    }
}

private extension Shell {
    /// `run`, for code that's already on a background thread of its own.
    static func runNow(_ tool: String, _ args: [String], timeout: TimeInterval = 20) -> Output? {
        final class Box: @unchecked Sendable { var value: Output? }
        let box = Box(), done = DispatchSemaphore(value: 0)
        Task.detached(priority: .utility) { box.value = await run(tool, args, timeout: timeout); done.signal() }
        done.wait()
        return box.value
    }
}

// MARK: - Views

struct DiskRescueWidget: FeatureWidget {
    static let shared = DiskRescueStore.shared
    static let sample = DiskRescueStore.sample
    static var options: AnyView? { AnyView(DiskRescueOptions(store: .shared)) }
    @ObservedObject var store: DiskRescueStore
    @State private var page = 0

    private static let perPage = 3

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Disk Space Rescue", "internaldrive") { status }
            space.padding(.top, 5)
            Spacer(minLength: 4)
            folders
        }
    }

    @ViewBuilder private var status: some View {
        if let scanning = store.scanning {
            Text("Checking \(scanning)").font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
            IconButton("xmark", "Stop looking for today", size: 9) { store.stopLooking() }
        } else if store.clearing == nil {
            if let at = store.scannedAt {
                TimelineView(.periodic(from: .now, by: 60)) { context in
                    let age = DateText.short(at, from: context.date)
                    Text(age == "now" ? "Checked now" : "Checked \(age) ago").font(G.caption).foregroundStyle(G.tertiary)
                }
            }
            IconButton("arrow.clockwise", "Look again") { store.scan(byHand: true) }
        }
    }

    private var space: some View {
        VStack(alignment: .leading, spacing: 5) {
            HStack(alignment: .firstTextBaseline, spacing: 5) {
                Text(store.free.map(DiskRescueStore.size) ?? "–").font(G.number(20)).foregroundStyle(store.isLow ? G.alert : G.primary)
                Text(store.total.map { store.note?.isProblem == true ? "free" : "free of \(DiskRescueStore.size($0))" } ?? "").font(G.caption).foregroundStyle(G.secondary)
                Spacer(minLength: 4)
                if let note = store.note {
                    Text(note.text).font(G.caption).foregroundStyle(note.isProblem ? G.alert : G.primary).minimumScaleFactor(0.85)
                } else if store.clearable > 0 {
                    Text("\(DiskRescueStore.size(store.clearable)) to clear").font(G.caption).foregroundStyle(G.secondary)
                }
            }
            .lineLimit(1)
            MeterBar(value: store.used ?? 0)
        }
    }

    @ViewBuilder private var folders: some View {
        let all = store.items
        if all.isEmpty {
            Group {
                if store.scanning != nil { Text("Adding up the big folders") }
                else if store.scannedAt != nil { Text("Nothing big to clear") }
                else { ActionChip("Look for big folders", prominent: true) { store.scan(byHand: true) } }
            }
            .font(G.body).foregroundStyle(G.secondary)
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
        } else {
            let pages = (all.count + Self.perPage - 1) / Self.perPage, at = min(page, pages - 1)
            let shown = Array(all.dropFirst(at * Self.perPage).prefix(Self.perPage))
            VStack(spacing: 2) {
                ForEach(shown) { row($0) }
            }
            .frame(maxHeight: .infinity, alignment: .top)
            if pages > 1 {
                Button { page = (at + 1) % pages } label: {
                    let more = all.count - (at + 1) * Self.perPage
                    Text(more > 0 ? "+\(more) more" : "Back to the biggest").font(G.caption).foregroundStyle(G.secondary)
                        .frame(height: 12).contentShape(Rectangle())
                }
                .buttonStyle(.plain)
            }
        }
    }

    /// Keeps the word that says what will be cleared when a project has a long name.
    private static func fitted(_ title: String) -> String {
        title.count > 30 ? "\(title.prefix(17))…\(title.suffix(12))" : title
    }

    private func row(_ item: DiskRescueStore.Item) -> some View {
        WidgetRow(Self.fitted(item.target.title), detail: item.target.kind == .simulators ? "with their app data" : item.target.isClearable ? nil : "download again if removed", strong: false,
                  action: { if !store.isSample { OpenIn.finder("\(NSHomeDirectory())/\(item.target.path)") } }) {
            HStack(spacing: 8) {
                Text(DiskRescueStore.size(item.bytes)).font(G.number(11, weight: .medium)).foregroundStyle(G.secondary)
                if store.clearing == item.id {
                    Text("Clearing").font(G.caption).foregroundStyle(G.secondary)
                } else if item.target.isClearable {
                    ConfirmChip("Clear", confirm: "Delete?") { store.clear(item) }.disabled(store.clearing != nil)
                }
            }
        }
        .help(item.target.about)
    }
}

private struct DiskRescueOptions: View {
    @ObservedObject var store: DiskRescueStore
    @State private var problem: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("Old projects").font(.system(size: 12, weight: .semibold))
            ForEach(store.projects, id: \.self) { project in
                HStack {
                    Text("~/\(project)").font(.system(size: 12)).lineLimit(1).truncationMode(.head)
                    Spacer()
                    Button("Remove") { store.removeProject(project) }
                }
            }
            Button("Add a project folder") {
                let panel = NSOpenPanel()
                panel.canChooseDirectories = true
                panel.canChooseFiles = false
                panel.prompt = "Add"
                panel.message = "Choose a project you don't work on now. Only its node_modules folder can be cleared."
                if panel.runModal() == .OK, let url = panel.url { problem = store.addProject(url) }
            }
            if let problem { Text(problem).font(.system(size: 11)).foregroundStyle(G.alert).fixedSize(horizontal: false, vertical: true) }
            Text("Looks through a fixed list of caches once a day while the widget is visible, or when you press the arrow. Clear deletes what's inside a folder right away, without the Trash. Tools download or make those things again, except old simulators: the apps and data in them are gone for good. Models are only listed.")
                .font(.system(size: 11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        }
    }
}
