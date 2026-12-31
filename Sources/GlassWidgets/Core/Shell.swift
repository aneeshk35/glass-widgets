import AppKit
import Foundation

/// Command-line tools some widgets use when they're installed.
enum CommandTool: String, CaseIterable, Hashable {
    case claude, codex, gh, docker, ollama

    var title: String {
        switch self {
        case .claude: return "Claude Code"
        case .codex: return "Codex"
        case .gh: return "GitHub CLI"
        case .docker: return "Docker"
        case .ollama: return "Ollama"
        }
    }

    var website: URL {
        switch self {
        case .claude: return URL(string: "https://code.claude.com/docs/en/setup")!
        case .codex: return URL(string: "https://developers.openai.com/codex/cli")!
        case .gh: return URL(string: "https://cli.github.com")!
        case .docker: return URL(string: "https://orbstack.dev")!
        case .ollama: return URL(string: "https://ollama.com/download")!
        }
    }
}

/// Which tools are installed, for the gallery's badges.
final class ToolWatcher: ObservableObject, @unchecked Sendable {
    static let shared = ToolWatcher()
    @Published private(set) var found: [CommandTool: Bool] = [:]
    private var checking = false

    func check() {
        guard !checking else { return }
        checking = true
        Task.detached(priority: .utility) {
            var result: [CommandTool: Bool] = [:]
            // A tool installed a moment ago may have added its folder to the PATH.
            await Shell.forgetPath()
            for tool in CommandTool.allCases { result[tool] = await Shell.which(tool.rawValue) != nil }
            let done = result
            DispatchQueue.main.async { self.found = done; self.checking = false }
        }
    }
}

/// Runs command-line programs without a shell, so arguments are never re-read as code.
enum Shell {
    struct Output {
        var status: Int32
        var out: String
        var err: String
        var timedOut = false
        var ok: Bool { status == 0 && !timedOut }
        var json: Any? { try? JSONSerialization.jsonObject(with: Data(out.utf8)) }
    }

    /// Runs `tool` (a name looked up on the user's PATH, or a full path). nil if it isn't installed.
    /// At most `limit` bytes of each stream are kept: the first ones, or the last with `keepEnd` (logs).
    static func run(_ tool: String, _ args: [String] = [], cwd: URL? = nil, env extra: [String: String] = [:],
                    input: Data? = nil, timeout: TimeInterval = 20, limit: Int = 4 << 20, keepEnd: Bool = false) async -> Output? {
        guard let path = await which(tool) else { return nil }
        let searchPath = await PathCache.shared.path()
        return await withCheckedContinuation { done in
            queue.addOperation {
                done.resume(returning: launch(path, args, cwd: cwd, searchPath: searchPath, extra: extra,
                                              input: input, timeout: timeout, limit: limit, keepEnd: keepEnd))
            }
        }
    }

    /// Runs text the user typed themselves, in their own shell. Never pass anything built from
    /// file names, web replies or other data.
    static func runUserCommand(_ command: String, cwd: URL? = nil, timeout: TimeInterval = 30, limit: Int = 256 << 10) async -> Output? {
        let shell = ProcessInfo.processInfo.environment["SHELL"] ?? "/bin/zsh"
        return await run(shell, ["-lc", command], cwd: cwd, timeout: timeout, limit: limit)
    }

    /// The full path of a program, searching the PATH the user's terminal has (an app opened from
    /// Finder doesn't get it, so tools under Homebrew or nvm would be missed).
    static func which(_ name: String) async -> String? {
        if name.hasPrefix("/") { return FileManager.default.isExecutableFile(atPath: name) ? name : nil }
        for dir in await PathCache.shared.path().split(separator: ":") {
            let path = "\(dir)/\(name)"
            var isDir: ObjCBool = false
            if FileManager.default.fileExists(atPath: path, isDirectory: &isDir), !isDir.boolValue,
               FileManager.default.isExecutableFile(atPath: path) { return path }
        }
        return nil
    }

    /// One argument quoted for a shell, for commands that are shown, copied or put in a script.
    static func quote(_ s: String) -> String {
        if !s.isEmpty, s.allSatisfy({ $0.isASCII && ($0.isLetter || $0.isNumber || "-_./:=@%+,".contains($0)) }) { return s }
        return "'" + s.replacingOccurrences(of: "'", with: "'\\''") + "'"
    }

    private static let queue: OperationQueue = {
        let q = OperationQueue()
        q.maxConcurrentOperationCount = 6
        q.qualityOfService = .utility
        return q
    }()

    private final class Collector {
        private let lock = NSLock()
        private var data = Data()
        private let limit: Int, keepEnd: Bool
        let finished = DispatchSemaphore(value: 0)
        init(limit: Int, keepEnd: Bool) { self.limit = limit; self.keepEnd = keepEnd }

        func follow(_ handle: FileHandle) {
            handle.readabilityHandler = { [self] h in
                let chunk = h.availableData
                if chunk.isEmpty { h.readabilityHandler = nil; finished.signal(); return }
                lock.lock()
                if keepEnd {
                    data.append(chunk)
                    if data.count > limit * 2 { data = Data(data.suffix(limit)) }
                } else if data.count < limit { data.append(chunk.prefix(limit - data.count)) }
                lock.unlock()
            }
        }

        var text: String { lock.lock(); defer { lock.unlock() }; return String(decoding: keepEnd ? data.suffix(limit) : data, as: UTF8.self) }
    }

    fileprivate static func launch(_ path: String, _ args: [String], cwd: URL?, searchPath: String?, extra: [String: String],
                                   input: Data?, timeout: TimeInterval, limit: Int, keepEnd: Bool = false) -> Output? {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: path)
        p.arguments = args
        if let cwd { p.currentDirectoryURL = cwd }
        var env = ProcessInfo.processInfo.environment
        if let searchPath { env["PATH"] = searchPath }
        env["TERM"] = "dumb"
        env["NO_COLOR"] = "1"
        // Reading a repo must never take the lock an agent's own git command needs.
        env["GIT_OPTIONAL_LOCKS"] = "0"
        env["GIT_TERMINAL_PROMPT"] = "0"
        for (k, v) in extra { env[k] = v }
        p.environment = env

        let outPipe = Pipe(), errPipe = Pipe()
        p.standardOutput = outPipe
        p.standardError = errPipe
        let inPipe = input == nil ? nil : Pipe()
        if let inPipe { p.standardInput = inPipe } else { p.standardInput = FileHandle.nullDevice }

        let exited = DispatchSemaphore(value: 0)
        p.terminationHandler = { _ in exited.signal() }
        let out = Collector(limit: limit, keepEnd: keepEnd), err = Collector(limit: limit, keepEnd: keepEnd)
        out.follow(outPipe.fileHandleForReading)
        err.follow(errPipe.fileHandleForReading)
        do { try p.run() } catch {
            outPipe.fileHandleForReading.readabilityHandler = nil
            errPipe.fileHandleForReading.readabilityHandler = nil
            return nil
        }
        if let input, let handle = inPipe?.fileHandleForWriting {
            // A child that quits early would otherwise kill this app with SIGPIPE.
            _ = fcntl(handle.fileDescriptor, F_SETNOSIGPIPE, 1)
            DispatchQueue.global(qos: .utility).async {
                try? handle.write(contentsOf: input)
                try? handle.close()
            }
        }
        var timedOut = false
        if exited.wait(timeout: .now() + timeout) == .timedOut {
            timedOut = true
            let pid = p.processIdentifier, ownGroup = getpgid(pid) == pid
            p.terminate()
            let gone = exited.wait(timeout: .now() + 2) == .success
            if ownGroup {
                // Programs the command started can outlive it, so give the whole group the same time.
                if gone { for _ in 0..<20 where kill(-pid, 0) == 0 { usleep(100_000) } }
                kill(-pid, SIGKILL)
            } else if !gone { kill(pid, SIGKILL) }
            if !gone { _ = exited.wait(timeout: .now() + 2) }
        }
        // A background child can keep the pipes open after the program itself is done.
        _ = out.finished.wait(timeout: .now() + 1)
        _ = err.finished.wait(timeout: .now() + 0.2)
        outPipe.fileHandleForReading.readabilityHandler = nil
        errPipe.fileHandleForReading.readabilityHandler = nil
        let status = p.isRunning ? -1 : p.terminationStatus
        return Output(status: status, out: out.text, err: err.text, timedOut: timedOut)
    }

    fileprivate static func forgetPath() async { await PathCache.shared.forget() }

    /// The PATH from the user's own shell set-up, read once and kept.
    private actor PathCache {
        static let shared = PathCache()
        private var task: Task<(path: String, complete: Bool), Never>?
        private var readAt = Date.distantPast

        /// Reads it again next time, but at most once a minute.
        func forget() { if Date().timeIntervalSince(readAt) > 60 { task = nil } }

        func path() async -> String {
            if let task {
                let known = await task.value
                // The shell was too slow to answer, such as right after login: try again in a while.
                if !known.complete { forget() }
                return known.path
            }
            readAt = Date()
            let t = Task.detached(priority: .utility) { () -> (path: String, complete: Bool) in
                let home = NSHomeDirectory()
                let usual = ["/opt/homebrew/bin", "/usr/local/bin", "\(home)/.local/bin", "/usr/bin", "/bin", "/usr/sbin", "/sbin"]
                let shell = ProcessInfo.processInfo.environment["SHELL"] ?? "/bin/zsh"
                let mark = "__GLASS__"
                let reply: Output? = await withCheckedContinuation { done in
                    queue.addOperation {
                        done.resume(returning: launch(shell, ["-lic", "printf '\(mark)%s\(mark)' \"$PATH\""], cwd: nil, searchPath: nil,
                                                      extra: [:], input: nil, timeout: 15, limit: 256 << 10))
                    }
                }
                let parts = (reply?.out ?? "").components(separatedBy: mark)
                var dirs = parts.count >= 3 ? parts[1].split(separator: ":").map(String.init) : []
                for d in usual where !dirs.contains(d) { dirs.append(d) }
                return (dirs.filter { $0.hasPrefix("/") }.joined(separator: ":"), parts.count >= 3)
            }
            task = t
            return await t.value.path
        }
    }
}

/// Opening things elsewhere on the Mac. Main thread.
enum OpenIn {
    static func url(_ url: URL?) {
        // Links come from web replies too, so only ever open web pages here.
        guard let url, let scheme = url.scheme?.lowercased(), scheme == "https" || scheme == "http" else { return }
        NSWorkspace.shared.open(url)
    }

    static func finder(_ path: String) { NSWorkspace.shared.activateFileViewerSelecting([URL(fileURLWithPath: path)]) }

    private static let editors = ["com.todesktop.230313mzl4w4u92", "com.microsoft.VSCode", "dev.zed.Zed", "com.exafunction.windsurf",
                                  "com.sublimetext.4", "com.jetbrains.intellij", "com.apple.dt.Xcode"]
    private static let terminals = ["com.mitchellh.ghostty", "com.googlecode.iterm2", "dev.warp.Warp-Stable", "com.apple.Terminal"]

    /// The first of `ids` that's running, else the first that's installed.
    private static func app(_ ids: [String]) -> URL? {
        let running = Set(NSWorkspace.shared.runningApplications.compactMap(\.bundleIdentifier))
        let id = ids.first(where: running.contains) ?? ids.first { NSWorkspace.shared.urlForApplication(withBundleIdentifier: $0) != nil }
        return id.flatMap { NSWorkspace.shared.urlForApplication(withBundleIdentifier: $0) }
    }

    /// Opens a folder or file in the user's code editor, or Finder without one.
    static func editor(_ path: String) {
        guard let app = app(editors) else { finder(path); return }
        NSWorkspace.shared.open([URL(fileURLWithPath: path)], withApplicationAt: app, configuration: NSWorkspace.OpenConfiguration())
    }

    static func terminal(at folder: String) {
        guard let app = app(terminals) else { return }
        NSWorkspace.shared.open([URL(fileURLWithPath: folder)], withApplicationAt: app, configuration: NSWorkspace.OpenConfiguration())
    }

    /// Runs a program in a new terminal window, in `folder`. The arguments are quoted here.
    static func terminal(run command: [String], at folder: String) {
        let script = AppEnv.supportDirectory.appendingPathComponent("open-\(UUID().uuidString.prefix(8)).command")
        let text = "#!/bin/zsh -il\nrm -f -- \"$0\"\ncd -- \(Shell.quote(folder)) || exit 1\nclear\n\(command.map(Shell.quote).joined(separator: " "))\nexec \"$SHELL\" -il\n"
        guard FileManager.default.createFile(atPath: script.path, contents: Data(text.utf8), attributes: [.posixPermissions: 0o700]) else { return }
        NSWorkspace.shared.open(script)
    }

    /// Brings forward the app a process runs in (its terminal, editor, or the Claude app).
    @discardableResult
    static func focusApp(ofPID pid: Int32) -> Bool {
        var current = pid
        for _ in 0..<12 where current > 1 {
            if let app = NSRunningApplication(processIdentifier: current), app.activationPolicy == .regular {
                return app.activate()
            }
            guard let parent = parentPID(current) else { return false }
            current = parent
        }
        return false
    }

    static func parentPID(_ pid: Int32) -> Int32? {
        var info = proc_bsdshortinfo()
        let size = Int32(MemoryLayout<proc_bsdshortinfo>.size)
        guard proc_pidinfo(pid, PROC_PIDT_SHORTBSDINFO, 0, &info, size) == size else { return nil }
        return Int32(info.pbsi_ppid)
    }
}

/// Copies text the way ⌘C would.
enum Clip {
    static func copy(_ text: String) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(text, forType: .string)
    }
}
