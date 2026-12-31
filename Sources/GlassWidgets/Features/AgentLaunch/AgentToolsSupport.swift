import AppKit
import CSystem
import SwiftUI

/// A past Claude Code or Codex chat found in the logs on this Mac. Kept in memory only.
struct AgentToolsSession: Identifiable, Equatable {
    var id: String
    var codex: Bool
    var title: String
    /// Where it ran, or "" when the log doesn't say.
    var folder: String
    var updated: Date

    var project: String { AgentToolsFolder.name(folder) }
}

/// Lists past chats without reading whole logs, which can be hundreds of megabytes: the start of a
/// file gives its folder and first prompt (and never changes), the end gives its latest title.
actor AgentToolsIndex {
    static let shared = AgentToolsIndex()

    static let limit = 250
    private static let headBytes = 64 << 10
    private static let wideHeadBytes = 768 << 10
    private static let tailBytes = 64 << 10

    struct Head: Equatable { var folder = ""; var prompt: String?; var id: String?; var helper = false }
    struct Tail: Equatable { var title: String?; var generated: String?; var folder: String? }
    private struct Known { var mtime: Date; var size: Int; var head: Head; var headDone: Bool; var tail: Tail }

    private var known: [String: Known] = [:]
    private var last: (at: Date, sessions: [AgentToolsSession])?
    private var codexNames: (mtime: Date, names: [String: String])?
    private let fm = FileManager.default

    /// Newest first. A list younger than `maxAge` is reused, so several widgets share one look.
    func sessions(maxAge: TimeInterval = 20) -> [AgentToolsSession] {
        if let last, Date().timeIntervalSince(last.at) < maxAge { return last.sessions }
        let files = (claudeFiles() + codexFiles()).sorted { $0.mtime > $1.mtime }.prefix(Self.limit)
        var keep: [String: Known] = [:]
        var out: [AgentToolsSession] = []
        var seen = Set<String>()
        for f in files {
            guard let session = read(f, into: &keep), seen.insert(session.id).inserted else { continue }
            out.append(session)
        }
        known = keep
        last = (Date(), out)
        return out
    }

    /// Project folders of recent chats, newest first.
    func recentFolders(maxAge: TimeInterval = 60) -> [String] { Self.folders(sessions(maxAge: maxAge)) }

    static func folders(_ sessions: [AgentToolsSession], max: Int = 10) -> [String] {
        var out: [String] = []
        for s in sessions {
            let path = AgentToolsFolder.projectRoot(s.folder)
            guard AgentToolsFolder.isProject(path), !out.contains(path), !AgentToolsFolder.isGone(path) else { continue }
            out.append(path)
            if out.count == max { break }
        }
        return out
    }

    // MARK: Files

    private struct Log { var path: String; var mtime: Date; var size: Int; var codex: Bool }

    static func home(_ variable: String, _ fallback: String) -> URL {
        let set = ProcessInfo.processInfo.environment[variable].flatMap { $0.isEmpty ? nil : $0 }
        return URL(fileURLWithPath: ((set ?? fallback) as NSString).expandingTildeInPath)
    }

    private func list(_ dir: URL) -> [URL] {
        (try? fm.contentsOfDirectory(at: dir, includingPropertiesForKeys: [.contentModificationDateKey, .fileSizeKey], options: .skipsHiddenFiles)) ?? []
    }

    private func log(_ url: URL, codex: Bool) -> Log? {
        guard let v = try? url.resourceValues(forKeys: [.contentModificationDateKey, .fileSizeKey]),
              let mtime = v.contentModificationDate, let size = v.fileSize, size > 0 else { return nil }
        return Log(path: url.path, mtime: mtime, size: size, codex: codex)
    }

    private func claudeFiles() -> [Log] {
        list(Self.home("CLAUDE_CONFIG_DIR", "~/.claude").appendingPathComponent("projects")).flatMap { dir in
            list(dir).filter { $0.pathExtension == "jsonl" }.compactMap { log($0, codex: false) }
        }
    }

    /// `sessions/2026/12/27/rollout-….jsonl`, newest days first. Codex compresses old ones to `.zst`.
    private func codexFiles() -> [Log] {
        let root = Self.home("CODEX_HOME", "~/.codex").appendingPathComponent("sessions")
        func newest(_ dir: URL) -> [URL] {
            list(dir).filter { Int($0.lastPathComponent) != nil }.sorted { $0.lastPathComponent > $1.lastPathComponent }
        }
        var out: [Log] = []
        for year in newest(root) {
            for month in newest(year) {
                for day in newest(month) {
                    out += list(day).filter { ["jsonl", "zst"].contains($0.pathExtension) }.compactMap { log($0, codex: true) }
                    if out.count >= Self.limit { return out }
                }
            }
        }
        return out
    }

    // MARK: Reading

    private func read(_ f: Log, into keep: inout [String: Known]) -> AgentToolsSession? {
        if f.codex, f.path.hasSuffix(".zst") {
            // Compressed, so only its name in Codex's own list is readable.
            guard let id = Self.codexID(f.path), let title = codexTitle(id) else { return nil }
            return AgentToolsSession(id: id, codex: true, title: title, folder: "", updated: f.mtime)
        }
        var k = known[f.path] ?? Known(mtime: .distantPast, size: -1, head: Head(), headDone: false, tail: Tail())
        if k.mtime != f.mtime || k.size != f.size {
            if !k.headDone {
                for bytes in [Self.headBytes, Self.wideHeadBytes] {
                    let lines = Self.lines(f.path, from: 0, count: bytes)
                    k.head = f.codex ? Self.codexHead(lines) : Self.claudeHead(lines)
                    k.headDone = !k.head.folder.isEmpty && k.head.prompt != nil
                    if k.headDone || k.head.helper || bytes >= f.size { break }
                }
                // A long log whose start holds no prompt won't grow one.
                if f.size > Self.wideHeadBytes { k.headDone = true }
            }
            if !f.codex {
                let from = max(0, f.size - Self.tailBytes)
                let t = Self.claudeTail(Self.lines(f.path, from: from, count: Self.tailBytes))
                k.tail = Tail(title: t.title ?? k.tail.title, generated: t.generated ?? k.tail.generated, folder: t.folder ?? k.tail.folder)
            }
            k.mtime = f.mtime
            k.size = f.size
        }
        keep[f.path] = k
        guard !k.head.helper else { return nil }
        if f.codex {
            guard let id = k.head.id ?? Self.codexID(f.path) else { return nil }
            return AgentToolsSession(id: id, codex: true, title: codexTitle(id) ?? k.head.prompt ?? "Codex chat", folder: k.head.folder, updated: f.mtime)
        }
        let url = URL(fileURLWithPath: f.path)
        let folder = Self.resumeFolder(head: k.head.folder, tail: k.tail.folder, logFolder: url.deletingLastPathComponent().lastPathComponent)
        // Opened and closed without a word: nothing to resume.
        guard let title = k.tail.title ?? k.tail.generated ?? k.head.prompt else { return nil }
        return AgentToolsSession(id: url.deletingPathExtension().lastPathComponent, codex: false, title: title, folder: folder, updated: f.mtime)
    }

    /// Whole lines of a part of a file. A line cut off at either end is dropped.
    static func lines(_ path: String, from: Int, count: Int) -> [Data] {
        guard let h = FileHandle(forReadingAtPath: path) else { return [] }
        defer { try? h.close() }
        guard (try? h.seek(toOffset: UInt64(from))) != nil, var data = try? h.read(upToCount: count) else { return [] }
        if from > 0 { data = data.firstIndex(of: 0x0A).map { data[data.index(after: $0)...] } ?? Data() }
        if data.count == count || from > 0, data.last != 0x0A { data = data.lastIndex(of: 0x0A).map { data[..<$0] } ?? Data() }
        return data.split(separator: 0x0A).map { Data($0) }
    }

    private static func object(_ line: Data) -> [String: Any]? { (try? JSONSerialization.jsonObject(with: line)) as? [String: Any] }
    private static func has(_ line: Data, _ text: String) -> Bool { line.range(of: Data(text.utf8)) != nil }

    static func claudeHead(_ lines: [Data]) -> Head {
        var h = Head()
        for line in lines {
            guard has(line, "\"cwd\"") || has(line, "\"type\":\"user\""), let e = object(line) else { continue }
            if h.folder.isEmpty, let cwd = e["cwd"] as? String { h.folder = cwd }
            if h.prompt == nil, e["type"] as? String == "user", e["isMeta"] as? Bool != true, e["isSidechain"] as? Bool != true,
               e["isCompactSummary"] as? Bool != true, let m = e["message"] as? [String: Any] {
                let texts = (m["content"] as? String).map { [$0] }
                    ?? (m["content"] as? [[String: Any]] ?? []).compactMap { $0["type"] as? String == "text" ? $0["text"] as? String : nil }
                h.prompt = texts.lazy.compactMap(typed).first
            }
            if h.prompt != nil, !h.folder.isEmpty { break }
        }
        return h
    }

    static func claudeTail(_ lines: [Data]) -> Tail {
        var t = Tail()
        for line in lines.reversed() {
            if t.title == nil, has(line, "\"type\":\"custom-title\""), let e = object(line), e["type"] as? String == "custom-title" {
                t.title = (e["customTitle"] as? String).flatMap(clean)
            } else if t.generated == nil, has(line, "\"type\":\"ai-title\""), let e = object(line), e["type"] as? String == "ai-title" {
                t.generated = ((e["aiTitle"] ?? e["title"]) as? String).flatMap(clean)
            } else if t.folder == nil, has(line, "\"cwd\""), let e = object(line) {
                t.folder = e["cwd"] as? String
            }
            if t.title != nil, t.folder != nil { break }
        }
        return t
    }

    static func codexHead(_ lines: [Data]) -> Head {
        var h = Head()
        for line in lines {
            if has(line, "\"session_meta\""), let p = object(line)?["payload"] as? [String: Any], p["cwd"] != nil {
                if h.id == nil {
                    h.id = p["id"] as? String
                    h.folder = p["cwd"] as? String ?? ""
                    h.helper = p["source"] is [String: Any]      // started by another chat
                }
            } else if h.prompt == nil, has(line, "\"user_message\"") || has(line, "\"UserMessage\""),
                      let p = object(line)?["payload"] as? [String: Any] {
                if p["type"] as? String == "user_message" {
                    h.prompt = (p["message"] as? String).flatMap(typed)
                } else if let item = p["item"] as? [String: Any], item["type"] as? String == "UserMessage" {
                    h.prompt = (item["content"] as? [[String: Any]] ?? []).lazy.compactMap { ($0["text"] as? String).flatMap(typed) }.first
                }
            }
            if h.helper || (h.prompt != nil && h.id != nil) { break }
        }
        return h
    }

    /// The first line of something the person typed; nil for text the tools put in themselves.
    static func typed(_ text: String) -> String? {
        let t = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !t.hasPrefix("<"), !t.hasPrefix("Caveat:"), !t.hasPrefix("[Request interrupted"), !t.hasPrefix("# AGENTS.md") else { return nil }
        return clean(t)
    }

    static func clean(_ text: String) -> String? { AgentSessions.firstLine(text, max: 90) }

    /// Claude Code looks a chat up from the folder its log is filed under, which is the path with
    /// everything but letters and digits turned into "-". A chat can move, so pick the one that matches.
    static func resumeFolder(head: String, tail: String?, logFolder: String) -> String {
        for folder in [head, tail ?? ""] where !folder.isEmpty {
            let filed = String(folder.utf16.map { u -> Character in
                (48...57).contains(u) || (65...90).contains(u) || (97...122).contains(u) ? Character(Unicode.Scalar(UInt8(u))) : "-"
            })
            if filed == logFolder || (filed.count > 200 && logFolder.hasPrefix(filed.prefix(200))) { return folder }
        }
        return tail ?? head
    }

    /// `rollout-2026-12-27T17-33-26-<id>.jsonl`
    static func codexID(_ path: String) -> String? {
        let name = (path as NSString).lastPathComponent.replacingOccurrences(of: ".zst", with: "").replacingOccurrences(of: ".jsonl", with: "")
        let id = String(name.suffix(36))
        return UUID(uuidString: id) == nil ? nil : id
    }

    private func codexTitle(_ id: String) -> String? {
        let url = Self.home("CODEX_HOME", "~/.codex").appendingPathComponent("session_index.jsonl")
        guard let v = try? url.resourceValues(forKeys: [.contentModificationDateKey, .fileSizeKey]),
              let mtime = v.contentModificationDate, let size = v.fileSize else { return nil }
        if codexNames?.mtime != mtime {
            var names: [String: String] = [:]
            for line in Self.lines(url.path, from: max(0, size - (1 << 20)), count: 1 << 20) {
                guard let e = Self.object(line), let id = e["id"] as? String, let n = (e["thread_name"] as? String).flatMap(Self.clean) else { continue }
                names[id] = n
            }
            codexNames = (mtime, names)
        }
        return codexNames?.names[id]
    }
}

/// Folder names, and care around the ones macOS asks about.
enum AgentToolsFolder {
    static func name(_ path: String) -> String {
        guard !path.isEmpty else { return "" }
        return path == NSHomeDirectory() ? "Home" : (projectRoot(path) as NSString).lastPathComponent
    }

    static func short(_ path: String) -> String { (path as NSString).abbreviatingWithTildeInPath }

    /// Claude Code's own worktrees live inside the project they belong to.
    static func projectRoot(_ path: String) -> String {
        path.range(of: "/.claude/worktrees/").map { String(path[..<$0.lowerBound]) } ?? path
    }

    static func isProject(_ path: String) -> Bool {
        guard path.hasPrefix("/"), path != "/", path != NSHomeDirectory() else { return false }
        return !["/tmp/", "/private/tmp/", "/var/folders/", "/private/var/folders/"].contains { (path + "/").hasPrefix($0) }
    }

    /// Desktop, Documents, Downloads, iCloud and other drives: reading one makes macOS ask, so that
    /// waits for a click. nil for anywhere else.
    static func guardedRoot(_ path: String) -> String? {
        let home = NSHomeDirectory()
        for root in ["\(home)/Desktop", "\(home)/Documents", "\(home)/Downloads", "\(home)/Library/Mobile Documents", "\(home)/Library/CloudStorage"]
        where path == root || path.hasPrefix(root + "/") { return root }
        if path.hasPrefix("/Volumes/") { return path.split(separator: "/").prefix(2).reduce("") { $0 + "/" + $1 } }
        return nil
    }

    /// "Documents" for anything inside it.
    static func guardedName(_ path: String) -> String {
        switch guardedRoot(path).map({ ($0 as NSString).lastPathComponent }) {
        case "Mobile Documents": return "iCloud Drive"
        case "CloudStorage": return "a cloud drive"
        case let name: return name ?? AgentToolsFolder.name(path)
        }
    }

    /// Never says so for a guarded folder: that's checked when it's used.
    static func isGone(_ path: String) -> Bool { guardedRoot(path) == nil && !exists(path) }

    static func exists(_ path: String) -> Bool {
        var dir: ObjCBool = false
        return FileManager.default.fileExists(atPath: path, isDirectory: &dir) && dir.boolValue
    }

    private static let key = "feature.agentTools.openedFolders"

    /// Whether files in `path` can be read without macOS asking.
    static func canRead(_ path: String) -> Bool {
        guard let root = guardedRoot(path) else { return true }
        return (AppEnv.defaults.stringArray(forKey: key) ?? []).contains(root)
    }

    /// Looks into the guarded folder around `path`, which makes macOS ask the first time. Only from a click.
    static func ask(for path: String, then done: @escaping (Bool) -> Void) {
        guard let root = guardedRoot(path) else { done(true); return }
        NSApp.activate(ignoringOtherApps: true)
        DispatchQueue.global(qos: .userInitiated).async {
            let ok = (try? FileManager.default.contentsOfDirectory(atPath: root)) != nil
            DispatchQueue.main.async {
                var opened = AppEnv.defaults.stringArray(forKey: key) ?? []
                opened.removeAll { $0 == root }
                if ok { opened.append(root) }
                AppEnv.defaults.set(opened, forKey: key)
                if !ok { PrivacyPane.open("Privacy_FilesAndFolders") }
                done(ok)
            }
        }
    }

    static func choose(_ done: @escaping (String) -> Void) {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.allowsMultipleSelection = false
        panel.prompt = "Use this folder"
        NSApp.activate(ignoringOtherApps: true)
        panel.begin { if $0 == .OK, let path = panel.url?.path { done(path) } }
    }
}

/// What it takes to start Claude Code or Codex safely.
enum AgentToolsCLI {
    /// A prompt as one argument. "update" or "purge" alone would run that command of the tool, and
    /// a leading dash would be read as an option, so those get a space in front.
    static func argument(_ prompt: String) -> String {
        let p = prompt.trimmingCharacters(in: .whitespacesAndNewlines)
        return p.hasPrefix("-") || !p.contains(where: \.isWhitespace) ? " " + p : p
    }

    /// The project may have a mode of its own, but its files can't be read without macOS asking.
    static let unknownMode = "unknown"

    /// The permission mode Claude Code starts with in `folder`, or nil when no settings file names one.
    /// In its own order: the organization's settings, the project's (yours, then the shared ones), then the person's.
    static func claudeMode(in folder: String?, home: URL = AgentToolsIndex.home("CLAUDE_CONFIG_DIR", "~/.claude"),
                           managed: URL = URL(fileURLWithPath: "/Library/Application Support/ClaudeCode")) -> String? {
        func mode(_ dir: URL, _ file: String) -> String? {
            ((object(dir.appendingPathComponent(file))?["permissions"] as? [String: Any])?["defaultMode"] as? String).flatMap { $0.isEmpty ? nil : $0 }
        }
        if let m = mode(managed, "managed-settings.json") { return m }
        let own = mode(home, "settings.json")
        if let folder {
            // Skipping checks is overruled when an agent starts from here, so what the project says doesn't matter then.
            guard AgentToolsFolder.canRead(folder) else { return own == "bypassPermissions" ? own : unknownMode }
            let project = URL(fileURLWithPath: folder).appendingPathComponent(".claude")
            for file in ["settings.local.json", "settings.json"] {
                // Claude Code doesn't take these two from a project.
                if let m = mode(project, file), m != "auto", m != "bypassPermissions" { return m }
            }
        }
        return own
    }

    private static func object(_ file: URL) -> [String: Any]? {
        (try? Data(contentsOf: file)).flatMap { (try? JSONSerialization.jsonObject(with: $0)) as? [String: Any] }
    }

    /// The folders the person has told Claude Code to trust. `claude -p` skips that question, so
    /// whoever runs it has to know the answer first.
    static func trustedFolders(_ file: URL? = nil) -> Set<String> {
        let home = AgentToolsIndex.home("CLAUDE_CONFIG_DIR", "~/.claude")
        let files = file.map { [$0] } ?? [home.appendingPathComponent(".config.json"), AgentToolsIndex.home("CLAUDE_CONFIG_DIR", "~").appendingPathComponent(".claude.json")]
        guard let found = files.first(where: { FileManager.default.fileExists(atPath: $0.path) }),
              let projects = object(found)?["projects"] as? [String: Any] else { return [] }
        return Set(projects.filter { ($0.value as? [String: Any])?["hasTrustDialogAccepted"] as? Bool == true }.keys)
    }

    /// Trust in a folder covers everything inside it.
    static func isTrusted(_ folder: String, _ trusted: Set<String>) -> Bool {
        // Claude Code files it under the real path, not the one through a link.
        let real = realpath(folder, nil).map { p in defer { free(p) }; return String(cString: p) } ?? folder
        var at = real
        while true {
            if trusted.contains(at) { return true }
            guard at != "/", !at.isEmpty else { return false }
            at = (at as NSString).deletingLastPathComponent
        }
    }

    /// Nothing is added to the usual mode, except that agents started here never skip permission checks.
    static func permissionArguments(_ mode: String?) -> [String] { mode == "bypassPermissions" ? ["--permission-mode", "default"] : [] }

    static func permissionText(_ mode: String?, unattended: Bool = false) -> String {
        switch mode {
        case "acceptEdits": return "Edits without asking"
        case "plan": return "Plans only"
        case "auto": return "Auto mode"
        case "dontAsk": return "Skips what needs your OK"
        case unknownMode: return "This project's permissions"
        case "default", "manual", "bypassPermissions": return unattended ? "Skips what needs your OK" : "Asks before changes"
        default: return unattended ? "Skips what needs your OK" : "Default permissions"
        }
    }

    /// Whether this Claude Code can start a chat in the background (`--bg`). Asked once per version.
    static func hasBackground(_ claude: String) async -> Bool {
        let version = (claude as NSString).resolvingSymlinksInPath
        if let c = lock.withLock({ cached }), c.version == version { return c.yes }
        guard let help = await Shell.run(claude, ["--help"], timeout: 15), help.ok else { return false }
        let yes = help.out.contains("--bg")
        lock.withLock { cached = (version, yes) }
        return yes
    }
    private static let lock = NSLock()
    nonisolated(unsafe) private static var cached: (version: String, yes: Bool)?

    /// "backgrounded · 7c5dcf5d · name"
    static func backgroundID(_ output: String) -> String? {
        for line in output.split(whereSeparator: \.isNewline) where line.lowercased().hasPrefix("backgrounded") {
            let parts = line.components(separatedBy: "·").map { $0.trimmingCharacters(in: .whitespaces) }
            if parts.count > 1, parts[1].range(of: "^[0-9A-Za-z-]{4,40}$", options: .regularExpression) != nil { return parts[1] }
        }
        return nil
    }

    static func open(_ session: AgentToolsSession, then done: @escaping (String?) -> Void) {
        Task.detached(priority: .userInitiated) {
            let tool = await Shell.which(session.codex ? "codex" : "claude")
            let live = running(session)
            await MainActor.run {
                if let live {
                    // Never a second agent on a chat that's still open, even when its window can't be found.
                    let shown = live.pid.map { OpenIn.focusApp(ofPID: $0) } ?? false
                    done(shown ? nil : live.pid == nil ? "Already open in the Codex app" : "Already open in another terminal")
                    return
                }
                guard let tool else { done(session.codex ? "Codex isn't installed" : "Claude Code isn't installed"); return }
                let folder = session.folder.isEmpty ? NSHomeDirectory() : session.folder
                guard AgentToolsFolder.exists(folder) else { done("That folder is gone"); return }
                // The full path, so an alias with other options can't step in.
                OpenIn.terminal(run: session.codex ? [tool, "resume", session.id] : [tool, "--resume", session.id], at: folder)
                done(nil)
            }
        }
    }

    /// The live agent that has this chat open now. Matched by the log it writes to, since most are
    /// started without an id, and one that was can have moved on to another chat.
    private static func running(_ session: AgentToolsSession) -> CodeSession? {
        var buffer = [ai_proc_t](repeating: ai_proc_t(), count: 64)
        let n = Int(ai_scan(&buffer, 64))
        guard n > 0 else { return nil }
        // Its own reader: the shared one belongs to another queue and only runs for some widgets.
        let logs = AISessionLogs()
        return match(session, logs.read(logs.processes(from: Array(buffer.prefix(n)))).sessions)
    }

    static func match(_ session: AgentToolsSession, _ live: [CodeSession]) -> CodeSession? {
        live.first { s in
            guard let log = s.log, (s.site == .chatgpt) == session.codex else { return false }
            return (session.codex ? AgentToolsIndex.codexID(log.path) : log.deletingPathExtension().lastPathComponent) == session.id
        }
    }
}

/// A quiet pop-up: what's chosen, with a small chevron.
struct AgentToolsMenu<Items: View>: View {
    let title: String
    var symbol: String?
    @ViewBuilder var items: () -> Items

    var body: some View {
        Menu(content: items) {
            HStack(spacing: 4) {
                if let symbol { Image(systemName: symbol).font(.system(size: 10, weight: .medium)).foregroundStyle(G.secondary) }
                Text(title).font(.system(size: 11, weight: .medium)).foregroundStyle(G.primary).lineLimit(1)
                Image(systemName: "chevron.down").font(.system(size: 7.5, weight: .bold)).foregroundStyle(G.tertiary)
            }
            .contentShape(Rectangle())
        }
        .menuStyle(.button)
        .buttonStyle(.plain)
        .menuIndicator(.hidden)
    }
}

/// Recent project folders, plus any other.
struct AgentToolsFolderMenu: View {
    let folder: String?
    let recents: [String]
    let choose: (String) -> Void

    var body: some View {
        AgentToolsMenu(title: folder.map(AgentToolsFolder.name) ?? "Choose a folder", symbol: "folder") {
            ForEach(recents, id: \.self) { path in Button(AgentToolsFolder.name(path)) { choose(path) } }
            if !recents.isEmpty { Divider() }
            Button("Other folder…") { AgentToolsFolder.choose(choose) }
        }
        .help(folder.map(AgentToolsFolder.short) ?? "Where the agent works")
    }
}
