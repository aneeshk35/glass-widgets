import AppKit
import Combine
import SwiftUI

/// Base of the widgets that list running agent sessions. Follows `AgentSessions`, so it needs no
/// timer of its own, and only while its widget is on.
class AgentFeedStore: FeatureStore {
    @Published var details: [AgentDetail] = []
    /// False until the first look at this Mac's sessions is in, so "none" is never shown too early.
    @Published fileprivate(set) var loaded = false
    private var following: AnyCancellable?
    /// What the last update said, or nil right after the widget came on.
    private var previous: [AgentDetail]?

    override var interval: TimeInterval { .infinity }

    /// New session details, on the main thread. `old` is nil the first time after the widget came on,
    /// when nothing can be said about what changed.
    func changed(from old: [AgentDetail]?, to new: [AgentDetail]) {}

    override func activeChanged(_ active: Bool) {
        following = nil
        previous = nil
        guard active else { return }
        following = AgentSessions.shared.$details.sink { [weak self] new in self?.take(new) }
        // The shared store stays silent when there's nothing running.
        DispatchQueue.main.asyncAfter(deadline: .now() + 5) { [weak self] in
            guard let self, self.active, !self.loaded else { return }
            self.loaded = true
        }
    }

    private func take(_ new: [AgentDetail]) {
        // An empty first value only means the shared store hasn't looked yet.
        guard loaded || !new.isEmpty else { return }
        if !loaded { loaded = true }
        let old = previous
        previous = new
        if new != details { details = new }
        changed(from: old, to: new)
    }

    override func loadSample() {
        details = AgentSessions.sample.details
        loaded = true
    }

    var working: [AgentDetail] { details.filter { $0.session.state == .working } }
}

/// When each session's current turn began. A long turn's start scrolls out of the part of the log
/// that's read, so the last known one is kept until the session goes idle.
struct AgentTurnClock {
    private var starts: [String: Date] = [:]

    mutating func update(_ details: [AgentDetail], now: Date = Date()) {
        var next: [String: Date] = [:]
        for d in details where d.session.state != .idle {
            next[d.id] = d.turnStarted ?? starts[d.id] ?? now
        }
        if next != starts { starts = next }
    }

    func start(_ id: String) -> Date? { starts[id] }
}

/// How a session's latest turn stands, by the end of its log. A session that has only gone quiet looks
/// idle too, so this is what tells a finished turn from one that's still open.
enum AgentTurnEnd: Equatable {
    enum Failure: String, Codable {
        case limit, error
        var words: String { self == .limit ? "Stopped by a usage limit" : "Stopped by an error" }
    }
    case open, finished, stopped, failed(Failure)

    /// Reads the log once more, with the details as they are now. nil when there's no log to go by.
    static func read(_ d: AgentDetail) -> (AgentTurnEnd, AgentDetail)? {
        guard let log = d.session.log else { return nil }
        let lines = AgentSessions.tail(log)
        guard let end = d.session.site == .claude ? claude(lines) : codex(lines) else { return nil }
        var now = d.session.site == .claude ? AgentSessions.claude(log, d.session) : AgentSessions.codex(log, d.session)
        // A long turn's title and beginning can be further back than what was read.
        now.title = now.title ?? d.title
        now.lastMessage = now.lastMessage ?? d.lastMessage
        if now.turnStarted == nil { now.turnOutput = max(now.turnOutput, d.turnOutput) }
        return (end, now)
    }

    static func claude(_ lines: [Data]) -> AgentTurnEnd? {
        for line in lines.reversed() {
            guard let e = AgentLogCursor.object(line), e["isSidechain"] as? Bool != true else { continue }
            // Being tried again after an error.
            if e["type"] as? String == "system", e["subtype"] as? String == "api_error" { return .open }
            guard e["type"] as? String == "assistant", e["isApiErrorMessage"] as? Bool == true else {
                guard let state = AISessionLogs.parseClaude([line]) else { continue }
                if state.state != .idle { return .open }
                return e["type"] as? String == "user" ? .stopped : .finished
            }
            return .failed(e["error"] as? String == "rate_limit" ? .limit : .error)
        }
        return nil
    }

    static func codex(_ lines: [Data]) -> AgentTurnEnd? {
        for line in lines.reversed() {
            guard let e = AgentLogCursor.object(line), e["type"] as? String == "event_msg" else { continue }
            switch (e["payload"] as? [String: Any])?["type"] as? String {
            case "task_started": return .open
            case "task_complete": return .finished
            case "turn_aborted": return .stopped
            default: continue
            }
        }
        return nil
    }
}

enum AgentOpen {
    /// Brings forward the app a session runs in, or shows its folder when there's no window to find.
    static func focus(_ session: CodeSession) {
        if let pid = session.pid, OpenIn.focusApp(ofPID: pid) { return }
        let ids = session.site == .chatgpt ? ["com.openai.codex", "com.openai.chat"] : ["com.anthropic.claudefordesktop"]
        if session.inApp || session.pid == nil,
           let app = NSWorkspace.shared.runningApplications.first(where: { ids.contains($0.bundleIdentifier ?? "") }), app.activate() { return }
        if !session.cwd.isEmpty { OpenIn.finder(session.cwd) }
    }
}

/// A calm "nothing to do" for the medium agent widgets.
struct AgentQuiet: View {
    let symbol: String
    let title: String
    var detail: String?

    var body: some View {
        HStack(spacing: 14) {
            Image(systemName: symbol).font(.system(size: 30, weight: .light)).foregroundStyle(G.primary).frame(width: 40)
            VStack(alignment: .leading, spacing: 3) {
                Text(title).font(.system(size: 14, weight: .semibold)).lineLimit(2)
                if let detail { Text(detail).font(G.caption).foregroundStyle(G.secondary).lineLimit(2).fixedSize(horizontal: false, vertical: true) }
            }
            Spacer(minLength: 0)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}

enum AgentWords {
    /// Leaves room beside a long name.
    static func cut(_ s: String, _ max: Int) -> String { s.count > max ? s.prefix(max - 1).trimmingCharacters(in: .whitespaces) + "…" : s }

    static func count(_ n: Int, _ one: String, _ many: String) -> String { "\(n) \(n == 1 ? one : many)" }

    /// "9m", "1h 20m": how long something has been going on.
    static func elapsed(_ since: Date, _ now: Date) -> String {
        let s = max(0, Int(now.timeIntervalSince(since)))
        if s < 60 { return "\(s)s" }
        if s < 3600 { return "\(s / 60)m" }
        return s % 3600 < 60 ? "\(s / 3600)h" : "\(s / 3600)h \(s % 3600 / 60)m"
    }
}

/// Reads what was added to a log since last time, whole lines only, a few megabytes at a time.
struct AgentLogCursor: Codable, Equatable {
    var offset: UInt64 = 0
    var inode: UInt64 = 0

    /// Starts at most `tail` bytes from the end the first time. Returns false if the file can't be read.
    @discardableResult
    mutating func read(_ path: String, tail: UInt64? = nil, _ line: (UnsafeRawBufferPointer) -> Void) -> Bool {
        let fd = open(path, O_RDONLY | O_CLOEXEC)
        guard fd >= 0 else { return false }
        defer { close(fd) }
        var st = stat()
        guard fstat(fd, &st) == 0 else { return false }
        let size = UInt64(max(st.st_size, 0)), node = UInt64(st.st_ino)
        var skipFirst = false
        if inode != node || size < offset {
            // New to us, or replaced by another file.
            inode = node
            offset = 0
            if let tail, size > tail { offset = size - tail; skipFirst = true }
        }
        let step = 4 << 20
        var buffer = [UInt8]()
        while offset < size {
            let start = buffer.count
            // Never past the size seen above, so a busy writer can't keep this going forever.
            let want = min(step, Int(size - offset) - start)
            guard want > 0 else { break }
            buffer.append(contentsOf: repeatElement(0, count: want))
            let got = buffer.withUnsafeMutableBytes { pread(fd, $0.baseAddress! + start, want, off_t(offset) + off_t(start)) }
            guard got > 0 else { return got == 0 }
            if got < want { buffer.removeLast(want - got) }
            var used = 0
            buffer.withUnsafeBytes { raw in
                let base = raw.baseAddress!
                while used < raw.count, let nl = memchr(base + used, 0x0A, raw.count - used) {
                    let end = base.distance(to: UnsafeRawPointer(nl))
                    if skipFirst { skipFirst = false } else if end > used {
                        autoreleasepool { line(UnsafeRawBufferPointer(start: base + used, count: end - used)) }
                    }
                    used = end + 1
                }
            }
            offset += UInt64(used)
            buffer.removeFirst(used)
        }
        return true
    }

    static func contains(_ line: UnsafeRawBufferPointer, _ needle: StaticString) -> Bool {
        memmem(line.baseAddress!, line.count, needle.utf8Start, needle.utf8CodeUnitCount) != nil
    }

    static func object(_ line: UnsafeRawBufferPointer) -> [String: Any]? {
        object(Data(bytesNoCopy: UnsafeMutableRawPointer(mutating: line.baseAddress!), count: line.count, deallocator: .none))
    }

    /// One line of a log. Tools that cut text can leave half an emoji ("\ud83d") in it, and one of those
    /// would make the whole line unreadable, so it's replaced and the line read again.
    static func object(_ line: Data) -> [String: Any]? {
        if let found = try? JSONSerialization.jsonObject(with: line) { return found as? [String: Any] }
        return mended(line).flatMap { (try? JSONSerialization.jsonObject(with: $0)) as? [String: Any] }
    }

    /// The line with every half of a surrogate pair written as U+FFFD, or nil when there is none.
    private static func mended(_ line: Data) -> Data? {
        let b = [UInt8](line)
        func unit(_ i: Int) -> UInt16? {
            guard i + 5 < b.count, b[i] == UInt8(ascii: "\\"), b[i + 1] == UInt8(ascii: "u") else { return nil }
            return UInt16(String(decoding: b[(i + 2)...(i + 5)], as: UTF8.self), radix: 16)
        }
        var out: [UInt8] = [], i = 0, kept = 0
        while i < b.count {
            guard b[i] == UInt8(ascii: "\\") else { i += 1; continue }
            guard let u = unit(i), (0xD800...0xDFFF).contains(u) else { i += 2; continue }
            if u < 0xDC00, let low = unit(i + 6), (0xDC00...0xDFFF).contains(low) { i += 12; continue }
            out += b[kept..<i] + Array("\\ufffd".utf8)
            i += 6
            kept = i
        }
        return kept == 0 ? nil : Data(out + b[kept...])
    }
}
