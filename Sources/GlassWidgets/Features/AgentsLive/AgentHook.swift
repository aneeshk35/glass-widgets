import Foundation

/// The one-time hook that lets the Approval Inbox answer Claude Code's permission questions: a small
/// script in the app's support folder, and one entry in Claude Code's settings that runs it.
enum AgentHook {
    static let event = "PermissionRequest"
    static let path = "/v1/agent/permission"
    /// How long the script waits at most, and when Claude Code would give up on it.
    static let scriptLimit = 300, hookTimeout = 600

    static var script: URL { AppEnv.supportDirectory.appendingPathComponent("agent-permission.zsh") }

    static var settings: URL {
        let dir = ProcessInfo.processInfo.environment["CLAUDE_CONFIG_DIR"].flatMap { $0.isEmpty ? nil : ($0 as NSString).expandingTildeInPath }
            ?? NSHomeDirectory() + "/.claude"
        // Often a link into a dotfiles folder. Writing goes to the real file, so the link survives.
        return URL(fileURLWithPath: dir).appendingPathComponent("settings.json").resolvingSymlinksInPath()
    }

    /// What Claude Code runs. Does nothing, quietly, once the script is gone.
    static func command(script: String) -> String {
        let q = Shell.quote(script)
        return "test ! -r \(q) || /bin/zsh -f \(q)"
    }

    static var command: String { command(script: script.path) }

    /// Whether Claude Code's settings run this app's script. Only reads.
    static func isInstalled() -> Bool {
        guard let text = try? Data(contentsOf: settings) else { return false }
        return AgentHookEdit.contains(text, command: command)
    }

    enum Failure: Error { case unreadable, notValid, changed, cantWrite
        var words: String {
            switch self {
            case .unreadable: return "Claude Code's settings file couldn't be read. Nothing was changed."
            case .notValid: return "Claude Code's settings file isn't valid JSON, so it was left alone. Fix it, then try again."
            case .changed: return "The settings file changed a moment ago. Nothing was written. Try again."
            case .cantWrite: return "The settings file couldn't be written. Nothing was changed."
            }
        }
    }

    /// Writes the script, then adds the entry. Returns what was added, for `uninstall`, and the backup's name.
    static func install(to file: URL = settings, script: URL = script, command: String = command) -> Result<(AgentHookEdit.Added, String?), Failure> {
        guard writeScript(to: script) else { return .failure(.cantWrite) }
        return edit(file) { AgentHookEdit.install(in: $0, command: command) }
    }

    static func uninstall(from file: URL = settings, script: URL = script, command: String = command, added: AgentHookEdit.Added) -> Result<(AgentHookEdit.Added, String?), Failure> {
        let result = edit(file) { AgentHookEdit.uninstall(from: $0, command: command, added: added).map { ($0, added) } }
        if case .success = result { try? FileManager.default.removeItem(at: script) }
        return result
    }

    /// Changes the file through a copy that's renamed into place, after saving a dated backup beside it.
    private static func edit(_ file: URL, _ change: (Data) -> (Data, AgentHookEdit.Added)?) -> Result<(AgentHookEdit.Added, String?), Failure> {
        let fm = FileManager.default
        let exists = fm.fileExists(atPath: file.path)
        var before = Data()
        if exists {
            guard let d = try? Data(contentsOf: file) else { return .failure(.unreadable) }
            before = d
        }
        guard let (after, added) = change(before) else { return .failure(.notValid) }
        if after == before { return .success((added, nil)) }
        let dir = file.deletingLastPathComponent()
        do {
            try fm.createDirectory(at: dir, withIntermediateDirectories: true)
            var backup: URL?
            if exists {
                let f = DateFormatter()
                f.locale = Locale(identifier: "en_US_POSIX")
                f.dateFormat = "yyyyMMdd-HHmmss-SSS"
                let name = "\(file.lastPathComponent).glasswidgets-\(f.string(from: Date()))"
                var free = dir.appendingPathComponent(name), n = 2
                while fm.fileExists(atPath: free.path) { free = dir.appendingPathComponent("\(name)-\(n)"); n += 1 }
                backup = free
                try fm.copyItem(at: file, to: backup!)
            }
            let temp = dir.appendingPathComponent(".\(file.lastPathComponent).glasswidgets-\(getpid()).tmp")
            try? fm.removeItem(at: temp)
            let mode = (try? fm.attributesOfItem(atPath: file.path))?[.posixPermissions] as? NSNumber ?? 0o600
            guard fm.createFile(atPath: temp.path, contents: after, attributes: [.posixPermissions: mode]) else { return .failure(.cantWrite) }
            // Claude Code writes this file too. If it did since it was read, start over.
            if exists, (try? Data(contentsOf: file)) != before {
                try? fm.removeItem(at: temp)
                if let backup { try? fm.removeItem(at: backup) }
                return .failure(.changed)
            }
            guard rename(temp.path, file.path) == 0 else {
                try? fm.removeItem(at: temp)
                return .failure(.cantWrite)
            }
            return .success((added, backup?.lastPathComponent))
        } catch { return .failure(.cantWrite) }
    }

    /// Writes the script if it's missing or from another version of the app.
    @discardableResult
    static func writeScript(to url: URL = script) -> Bool {
        let data = Data(source.utf8)
        if (try? Data(contentsOf: url)) == data { return true }
        guard (try? data.write(to: url, options: .atomic)) != nil else { return false }
        return (try? FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: url.path)) != nil
    }

    /// Prints a decision only when the person clicked one. In every other case it says nothing, and
    /// Claude Code asks as it always does.
    static let source = #"""
    #!/bin/zsh -f
    # Glass Widgets: lets the Approval Inbox widget answer Claude Code's permission questions.
    # Claude Code runs this when it's about to ask for permission, with the request on stdin. It goes
    # to the app on 127.0.0.1 only. If the app is off, or nobody answers there, this prints nothing
    # and Claude Code asks as usual. The token goes to curl through a pipe, never its arguments, so
    # other users on this Mac can't see it in `ps`.
    emulate -R zsh
    setopt extended_glob
    api=${0:A:h}/api.json
    [[ -r $api && -O $api ]] || exit 0
    line=
    IFS= read -r line < $api 2>/dev/null
    port=${${line#*\"port\":}%%[^0-9]*}
    pid=${${line#*\"pid\":}%%[^0-9]*}
    token=${${line#*\"token\":\"}%%\"*}
    [[ $port == <1-65535> && $pid == <2-> && $token == [0-9a-f](#c64) ]] || exit 0
    # After a crash another program may be listening on that port.
    kill -0 $pid 2>/dev/null || exit 0
    # A `claude -p` run has nobody to ask, so Claude Code refuses at once. Waiting would only slow it down.
    [[ $CLAUDE_CODE_ENTRYPOINT == sdk-cli ]] && exit 0
    config="url = \"http://127.0.0.1:$port\#(path)\"
    header = \"content-type: application/json\"
    header = \"x-glass-token: $token\"
    header = \"expect:\"
    noproxy = \"*\""
    reply=$(/usr/bin/curl -q -s -f --connect-timeout 2 -m \#(scriptLimit) -K <(print -r -- "$config") --data-binary @- 2>/dev/null) || exit 0
    [[ $reply == \{*\"hookSpecificOutput\"*\"\#(event)\"*\} || $reply == \{*\"\#(event)\"*\"hookSpecificOutput\"*\} ]] && print -r -- "$reply"
    exit 0

    """#
}

/// Adds and removes the hook's entry in Claude Code's settings text. Only the new characters are put
/// in or taken out, so the rest of the file keeps its order, spacing and numbers exactly. Pure
/// functions: nothing here touches a file.
enum AgentHookEdit {
    /// How much had to be created, so removing takes out no more than that.
    enum Added: String, Codable { case entry, event, hooks }

    static func contains(_ text: Data, command: String) -> Bool {
        guard let root = Parser.parse(text) else { return false }
        return !matches(root, command: command).isEmpty
    }

    /// nil when the text isn't valid JSON, or isn't shaped like a settings file.
    static func install(in text: Data, command: String) -> (Data, Added)? {
        var bytes = [UInt8](text)
        if bytes.allSatisfy({ [0x20, 0x09, 0x0A, 0x0D].contains($0) }) { bytes = Array("{}\n".utf8) }
        guard let root = Parser.parse(Data(bytes)), case .object(let members) = root.kind else { return nil }
        if !matches(root, command: command).isEmpty { return (text, .entry) }

        let added: Added
        let out: [UInt8]
        let entry = entryLines(command)
        // A repeated key makes it unclear which one Claude Code reads.
        let hooks = members.filter { $0.key == "hooks" }
        if hooks.isEmpty {
            added = .hooks
            out = insert(["\"hooks\": {", "  \"\(AgentHook.event)\": ["] + entry.map { "    " + $0 } + ["  ]", "}"], last: members.last?.value.end, in: root, bytes, depth: 1)
        } else {
            guard hooks.count == 1, case .object(let events) = hooks[0].value.kind else { return nil }
            let ours = events.filter { $0.key == AgentHook.event }
            if ours.isEmpty {
                added = .event
                out = insert(["\"\(AgentHook.event)\": ["] + entry.map { "  " + $0 } + ["]"], last: events.last?.value.end, in: hooks[0].value, bytes, depth: 2)
            } else {
                guard ours.count == 1, case .array(let groups) = ours[0].value.kind else { return nil }
                added = .entry
                out = insert(entry, last: groups.last?.end, in: ours[0].value, bytes, depth: 3)
            }
        }
        // The change has to undo to exactly what was there, or it isn't made.
        guard let check = uninstall(from: Data(out), command: command, added: added), check == Data(bytes),
              (try? JSONSerialization.jsonObject(with: Data(out))) != nil else { return nil }
        return (Data(out), added)
    }

    /// Takes out this app's entry and whatever `install` had to create around it. Anything else, even
    /// something added next to it later, stays. nil when the text isn't valid JSON.
    static func uninstall(from text: Data, command: String, added: Added) -> Data? {
        var bytes = [UInt8](text)
        // One at a time: positions move with every cut.
        for _ in 0..<50 {
            guard let root = Parser.parse(Data(bytes)) else { return nil }
            guard let m = matches(root, command: command).last else { return Data(bytes) }
            bytes = cut(m, from: bytes, added: added)
        }
        return nil
    }

    /// What will be added, for the person to read before agreeing.
    static func preview(command: String) -> String {
        guard let (data, _) = install(in: Data("{}\n".utf8), command: command) else { return "" }
        return String(decoding: data, as: UTF8.self)
    }

    private static func entryLines(_ command: String) -> [String] {
        let quoted = String(decoding: (try? JSONSerialization.data(withJSONObject: command, options: [.fragmentsAllowed, .withoutEscapingSlashes])) ?? Data(), as: UTF8.self)
        return ["{", "  \"hooks\": [", "    {", "      \"type\": \"command\",", "      \"command\": \(quoted),",
                "      \"timeout\": \(AgentHook.hookTimeout),", "      \"statusMessage\": \"Waiting for you in Glass Widgets\"", "    }", "  ]", "}"]
    }

    /// Puts lines in as the last item of an object or array.
    private static func insert(_ lines: [String], last: Int?, in container: Node, _ bytes: [UInt8], depth: Int) -> [UInt8] {
        let pad = String(repeating: "  ", count: depth)
        let body = lines.map { pad + $0 }.joined(separator: "\n")
        var out = bytes
        if let last {
            out.insert(contentsOf: Array((",\n" + body).utf8), at: last)
        } else {
            // Kept in front of any space inside the empty brackets, so taking it out restores them.
            out.insert(contentsOf: Array(("\n" + body + "\n" + String(pad.dropLast(2))).utf8), at: container.start + 1)
        }
        return out
    }

    private struct Match { var hooks: Node; var event: Node; var group: Node; var list: Node; var handler: Node
        var path: [(container: Node, index: Int)] }

    /// Every place this app's command is run from.
    private static func matches(_ root: Node, command: String) -> [Match] {
        guard case .object(let top) = root.kind, let h = top.lastIndex(where: { $0.key == "hooks" }),
              case .object(let events) = top[h].value.kind, let e = events.lastIndex(where: { $0.key == AgentHook.event }),
              case .array(let groups) = events[e].value.kind else { return [] }
        var found: [Match] = []
        for (g, group) in groups.enumerated() {
            guard case .object(let members) = group.kind, let l = members.lastIndex(where: { $0.key == "hooks" }),
                  case .array(let handlers) = members[l].value.kind else { continue }
            for (i, handler) in handlers.enumerated() {
                guard case .object(let fields) = handler.kind,
                      case .string(let c)? = fields.last(where: { $0.key == "command" })?.value.kind, c == command else { continue }
                found.append(Match(hooks: top[h].value, event: events[e].value, group: group, list: members[l].value, handler: handler,
                                   path: [(root, h), (top[h].value, e), (events[e].value, g), (members[l].value, i)]))
            }
        }
        return found
    }

    private static func cut(_ m: Match, from bytes: [UInt8], added: Added) -> [UInt8] {
        // From the inside out: drop the handler, then each thing around it that would be left empty.
        var level = 3
        if m.list.count == 1 {
            level = 2
            if m.event.count == 1, added != .entry {
                level = 1
                if m.hooks.count == 1, added == .hooks { level = 0 }
            }
        }
        let (container, index) = m.path[level]
        let spans = container.spans
        let from: Int, to: Int
        if index > 0 { from = spans[index - 1].1; to = spans[index].1 }
        else if spans.count > 1 { from = spans[0].0; to = spans[1].0 }
        else {
            from = container.start + 1
            // Our own closing line break and indent, and no more than that.
            var end = spans[0].1
            if end < bytes.count, bytes[end] == 0x0A {
                end += 1
                let pad = level * 2
                var n = 0
                while n < pad, end < container.end - 1, bytes[end] == 0x20 { end += 1; n += 1 }
            }
            to = end
        }
        var out = bytes
        out.removeSubrange(from..<to)
        return out
    }

    // MARK: A small strict JSON reader that remembers where everything is

    struct Node {
        indirect enum Kind { case object([Member]), array([Node]), string(String), other }
        struct Member { var key: String; var keyStart: Int; var value: Node }
        var kind: Kind
        var start: Int
        var end: Int

        var count: Int { spans.count }
        /// Where each item begins and ends.
        var spans: [(Int, Int)] {
            switch kind {
            case .object(let m): return m.map { ($0.keyStart, $0.value.end) }
            case .array(let a): return a.map { ($0.start, $0.end) }
            default: return []
            }
        }
    }

    struct Parser {
        private let b: [UInt8]
        private var i = 0

        static func parse(_ data: Data) -> Node? {
            // Foundation checks the details (numbers, escapes); this only finds positions.
            guard (try? JSONSerialization.jsonObject(with: data)) != nil else { return nil }
            var p = Parser(b: [UInt8](data))
            guard let node = p.value(depth: 0) else { return nil }
            p.space()
            return p.i == p.b.count ? node : nil
        }

        private init(b: [UInt8]) { self.b = b }

        private mutating func space() { while i < b.count, [0x20, 0x09, 0x0A, 0x0D].contains(b[i]) { i += 1 } }

        private mutating func value(depth: Int) -> Node? {
            space()
            guard i < b.count, depth < 200 else { return nil }
            let start = i
            switch b[i] {
            case UInt8(ascii: "{"):
                i += 1
                var members: [Node.Member] = []
                space()
                if i < b.count, b[i] == UInt8(ascii: "}") { i += 1; return Node(kind: .object([]), start: start, end: i) }
                while true {
                    space()
                    let keyStart = i
                    guard let key = string() else { return nil }
                    space()
                    guard i < b.count, b[i] == UInt8(ascii: ":") else { return nil }
                    i += 1
                    guard let v = value(depth: depth + 1) else { return nil }
                    members.append(.init(key: key, keyStart: keyStart, value: v))
                    space()
                    guard i < b.count else { return nil }
                    if b[i] == UInt8(ascii: ",") { i += 1; continue }
                    guard b[i] == UInt8(ascii: "}") else { return nil }
                    i += 1
                    return Node(kind: .object(members), start: start, end: i)
                }
            case UInt8(ascii: "["):
                i += 1
                var items: [Node] = []
                space()
                if i < b.count, b[i] == UInt8(ascii: "]") { i += 1; return Node(kind: .array([]), start: start, end: i) }
                while true {
                    guard let v = value(depth: depth + 1) else { return nil }
                    items.append(v)
                    space()
                    guard i < b.count else { return nil }
                    if b[i] == UInt8(ascii: ",") { i += 1; continue }
                    guard b[i] == UInt8(ascii: "]") else { return nil }
                    i += 1
                    return Node(kind: .array(items), start: start, end: i)
                }
            case UInt8(ascii: "\""):
                guard let s = string() else { return nil }
                return Node(kind: .string(s), start: start, end: i)
            default:
                while i < b.count, !",]} \t\r\n".utf8.contains(b[i]) { i += 1 }
                return i > start ? Node(kind: .other, start: start, end: i) : nil
            }
        }

        private mutating func string() -> String? {
            guard i < b.count, b[i] == UInt8(ascii: "\"") else { return nil }
            let start = i
            i += 1
            while i < b.count, b[i] != UInt8(ascii: "\"") { i += b[i] == UInt8(ascii: "\\") ? 2 : 1 }
            guard i < b.count else { return nil }
            i += 1
            return (try? JSONSerialization.jsonObject(with: Data(b[start..<i]), options: .fragmentsAllowed)) as? String
        }
    }
}
