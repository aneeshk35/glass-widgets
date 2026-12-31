import AppKit
import SwiftUI

/// Runs queued prompts with `claude -p`, one at a time. Nothing runs until the person presses
/// Start, and after a relaunch the queue is always paused.
final class PromptQueueStore: FeatureStore {
    static let shared = PromptQueueStore(.promptQueue)
    static let sample = PromptQueueStore(.promptQueue, sample: true)

    struct Item: Identifiable, Codable, Equatable {
        /// `needsOK` answered, but steps were turned down, so what it was asked for may not be done.
        enum State: String, Codable { case waiting, running, done, needsOK, failed }
        var id = UUID()
        var prompt: String
        var folder: String
        var state = State.waiting
        /// The first line of the answer, or what went wrong.
        var result: String?
        var started: Date?
        var ended: Date?
        /// Tool calls Claude Code turned down because nobody was there to allow them.
        var refused = 0
        var session: String?
        /// The Claude Code process, so one that outlives this app is recognized after a relaunch.
        var child: AgentToolsProc.ID?

        var finished: Bool { state != .waiting && state != .running }
        var attention: Bool { state == .failed || state == .needsOK }
        var line: String { prompt.split(whereSeparator: \.isNewline).first.map(String.init) ?? prompt }
    }

    /// Why the next prompt can't start yet, and what the person can do about it.
    struct Hold: Equatable {
        enum Why { case trust, access }
        var why: Why
        var folder: String

        var text: String {
            why == .trust ? "Open \(OpsText.clip(AgentToolsFolder.name(folder), 16)) in Claude Code first" : "Needs access to \(AgentToolsFolder.guardedName(folder))"
        }
    }

    @Published private(set) var items: [Item] = []
    /// Start was pressed: the next one begins when this one ends.
    @Published private(set) var going = false
    @Published private(set) var folder: String?
    @Published private(set) var recents: [String] = []
    @Published private(set) var installed: Bool?
    @Published private(set) var mode: String?
    @Published private(set) var problem: String?
    @Published private(set) var hold: Hold?
    @Published var draft = ""
    private var process: Process?
    private var stopping = false
    private var watcher: DispatchSourceProcess?
    #if DEBUG
    /// The self-test runs a small script instead of Claude Code, with a made-up list of trusted folders.
    var standIn: String?
    var trustFile: URL?
    #endif
    private static let keepFinished = 12

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        guard !sample else { return }
        folder = load("folder")
        items = Self.afterRelaunch(load("items") ?? [], alive: AgentToolsProc.isAlive)
        if let child = running?.child { follow(child) }
        NotificationCenter.default.addObserver(forName: NSApplication.willTerminateNotification, object: nil, queue: .main) { [weak self] _ in
            // Our own child: without this app nobody would read its answer.
            self?.process?.terminate()
        }
    }

    private static let unanswered = "Glass Widgets quit before it answered"

    /// Whatever ran when the app quit was cut off, unless the app crashed and its agent works on.
    static func afterRelaunch(_ items: [Item], alive: (AgentToolsProc.ID) -> Bool) -> [Item] {
        items.map { item in
            guard item.state == .running, !(item.child.map(alive) ?? false) else { return item }
            var i = item
            i.state = .failed
            i.result = unanswered
            i.ended = nil
            i.child = nil
            return i
        }
    }

    /// Left over from before a crash: still working, but its answer can't be read any more.
    var outside: Bool { process == nil && running?.child != nil }

    private func follow(_ child: AgentToolsProc.ID) {
        let end = { [weak self] in
            guard let self, let item = self.running, item.child == child, self.outside else { return }
            self.watcher?.cancel()
            self.watcher = nil
            self.ended(item, Outcome(ok: false, line: Self.unanswered))
        }
        let w = DispatchSource.makeProcessSource(identifier: child.pid, eventMask: .exit, queue: .main)
        w.setEventHandler(handler: end)
        w.resume()
        watcher = w
        // It may have ended just before.
        DispatchQueue.main.async { if !AgentToolsProc.isAlive(child) { end() } }
    }

    override var interval: TimeInterval { 120 }
    override var runsWhenCovered: Bool { going || running != nil }

    override func refresh() async {
        let found = await Shell.which("claude") != nil
        let folders = await AgentToolsIndex.shared.recentFolders()
        let (next, held) = await MainActor.run { (self.waiting.first?.folder ?? self.folder ?? folders.first, self.hold) }
        let mode = AgentToolsCLI.claudeMode(in: next)
        let solved = held.map { Self.obstacle([$0.folder], trusted: self.trusted()) == nil } ?? false
        publish {
            if solved, self.hold == held { self.hold = nil }
            if found != self.installed { self.installed = found }
            if folders != self.recents { self.recents = folders }
            if mode != self.mode { self.mode = mode }
            if self.folder == nil, let f = folders.first { self.folder = f }
        }
    }

    override func activeChanged(_ active: Bool) {
        // Removed from the desktop: finish what's running, start nothing new.
        if !active, !enabled { pause() }
    }

    override func loadSample() {
        installed = true
        going = true
        folder = "/Users/you/code/storefront"
        let now = Date()
        items = [
            Item(prompt: "Add tests for the cart totals", folder: folder!, state: .running, started: now.addingTimeInterval(-260)),
            Item(prompt: "Tidy up the README", folder: folder!),
            Item(prompt: "Find unused CSS", folder: folder!),
            Item(prompt: "List slow database queries", folder: folder!, state: .done, result: "Three queries take over 200 ms.",
                 started: now.addingTimeInterval(-900), ended: now.addingTimeInterval(-300)),
        ]
    }

    override func glance(at now: Date) -> Glance {
        let waiting = waiting.count, done = items.filter { $0.state == .done }.count, failed = items.filter { $0.state == .failed }.count
        let skipped = items.filter { $0.state == .needsOK }.count
        if running != nil {
            return Glance(value: "\(waiting + 1)", caption: "\(done) done, 1 running", art: .dots(on: done, of: done + waiting + 1))
        }
        if let hold, waiting > 0 {
            return Glance(value: "", caption: hold.why == .trust ? "folder not trusted yet" : "needs folder access", art: .symbol("hand.raised"), alert: true)
        }
        if failed > 0 { return Glance(value: "", caption: failed == 1 ? "a prompt failed" : "\(failed) prompts failed", art: .symbol("exclamationmark"), alert: true) }
        if skipped > 0 { return Glance(value: "", caption: skipped == 1 ? "a prompt needs you" : "\(skipped) prompts need you", art: .symbol("hand.raised"), alert: true) }
        if waiting > 0 { return Glance(value: "\(waiting)", caption: "ready to start", art: .dots(on: 0, of: waiting)) }
        if done > 0 { return Glance(value: "", caption: done == 1 ? "1 prompt done" : "\(done) prompts done", art: .symbol("checkmark")) }
        return Glance(value: "", caption: "queue is empty", art: .symbol("text.line.first.and.arrowtriangle.forward"))
    }

    var running: Item? { items.first { $0.state == .running } }
    var waiting: [Item] { items.filter { $0.state == .waiting } }
    var finished: [Item] { items.filter(\.finished).sorted { ($0.ended ?? .distantPast) > ($1.ended ?? .distantPast) } }
    /// The ones that need the person first: they're why the queue stopped.
    var listed: [Item] {
        [running].compactMap { $0 } + finished.filter(\.attention) + waiting + finished.filter { $0.state == .done }
    }

    // MARK: Editing

    func pick(folder: String) {
        self.folder = folder
        save(folder, "folder")
        hold = nil
        mode = AgentToolsCLI.unknownMode
        refreshNow()
        // Say so now, not once Start is pressed. Access is only asked for then.
        Task.detached(priority: .userInitiated) {
            guard AgentToolsFolder.exists(folder), !AgentToolsCLI.isTrusted(folder, self.trusted()) else { return }
            self.publish { if self.folder == folder { self.hold = Hold(why: .trust, folder: folder) } }
        }
    }

    func add() {
        let text = draft.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !isSample, !text.isEmpty, let folder else { return }
        items.append(Item(prompt: text, folder: folder))
        draft = ""
        changed()
        // Added to a running queue: macOS should ask now, not later with nobody here.
        if going, let blocked = Self.unread([folder]) { ask(blocked) }
        runNext()
    }

    func remove(_ item: Item) {
        guard item.state != .running else { return }
        items.removeAll { $0.id == item.id }
        changed()
    }

    func clearFinished() {
        items.removeAll(where: \.finished)
        changed()
    }

    /// Back into the line, at the front.
    func retry(_ item: Item) {
        guard item.state == .failed, let i = items.firstIndex(where: { $0.id == item.id }) else { return }
        let fresh = Item(prompt: items[i].prompt, folder: items[i].folder)
        items.remove(at: i)
        items.insert(fresh, at: items.firstIndex { $0.state == .waiting } ?? items.endIndex)
        changed()
    }

    func move(_ item: Item, by step: Int) {
        items = Self.moved(items, item.id, by: step)
        changed()
    }

    /// Swaps a waiting prompt with the next waiting one in that direction.
    static func moved(_ items: [Item], _ id: UUID, by step: Int) -> [Item] {
        var out = items
        let waiting = items.indices.filter { items[$0].state == .waiting }
        guard let at = waiting.firstIndex(where: { items[$0].id == id }), waiting.indices.contains(at + step) else { return items }
        out.swapAt(waiting[at], waiting[at + step])
        return out
    }

    private func changed() {
        if problem != nil, !items.contains(where: \.attention) { problem = nil }
        if let hold, hold.folder != folder, !waiting.contains(where: { $0.folder == hold.folder }) { self.hold = nil }
        let done = finished
        if done.count > Self.keepFinished {
            let drop = Set(done.dropFirst(Self.keepFinished).map(\.id))
            items.removeAll { drop.contains($0.id) }
        }
        save(items, "items")
    }

    // MARK: Running

    func begin() {
        guard !isSample, !waiting.isEmpty, running == nil else { return }
        problem = nil
        hold = nil
        // Every macOS question comes now, while the person is here, not in the middle of the night.
        if let blocked = Self.unread(waiting.map(\.folder)) { ask(blocked) { self.begin() }; return }
        going = true
        updateActive()
        runNext(checkingAll: true)
    }

    /// Takes back a pause while the running one is still at it.
    func resume() {
        guard !isSample, !going, running != nil, !outside, !stopping else { return }
        going = true
        updateActive()
    }

    /// The first folder macOS would ask about.
    private static func unread(_ folders: [String]) -> String? { folders.first { !AgentToolsFolder.canRead($0) && AgentToolsFolder.exists($0) } }

    private func ask(_ folder: String, then done: @escaping () -> Void = {}) {
        AgentToolsFolder.ask(for: folder) { ok in
            if ok { done() } else { self.hold = Hold(why: .access, folder: folder) }
        }
    }

    /// `claude -p` never asks whether a folder is trusted, and an untrusted project's own hooks could
    /// run with nobody watching. So nothing starts in a folder the person hasn't trusted themselves.
    static func obstacle(_ folders: [String], trusted: Set<String>) -> Hold? {
        for folder in folders where AgentToolsFolder.exists(folder) {
            if !AgentToolsFolder.canRead(folder) { return Hold(why: .access, folder: folder) }
            if !AgentToolsCLI.isTrusted(folder, trusted) { return Hold(why: .trust, folder: folder) }
        }
        return nil
    }

    private func trusted() -> Set<String> {
        #if DEBUG
        if let trustFile { return AgentToolsCLI.trustedFolders(trustFile) }
        #endif
        return AgentToolsCLI.trustedFolders()
    }

    /// The button beside what's in the way.
    func solve(_ hold: Hold) {
        guard !isSample else { return }
        guard hold.why == .trust else { ask(hold.folder) { self.hold = nil }; return }
        Task.detached(priority: .userInitiated) {
            guard let tool = await Shell.which("claude") else { return }
            // Claude Code asks its own question there.
            DispatchQueue.main.async { OpenIn.terminal(run: [tool], at: hold.folder) }
        }
    }

    /// The one that's running finishes; nothing new starts.
    func pause() {
        guard going else { return }
        going = false
        updateActive()
    }

    /// Ends the running prompt now. Claude Code stops its own commands when asked this way.
    func stopNow() {
        going = false
        if outside, let child = running?.child {
            stopping = AgentToolsProc.quit(child, path: AgentToolsProc.path(child.pid))
            return
        }
        guard let process, process.isRunning else { updateActive(); return }
        stopping = true
        process.terminate()
    }

    private func runNext(checkingAll: Bool = false) {
        guard going, running == nil, process == nil else { return }
        guard let i = items.firstIndex(where: { $0.state == .waiting }) else {
            going = false
            updateActive()
            return
        }
        items[i].state = .running
        items[i].started = Date()
        let item = items[i], folders = [item.folder] + (checkingAll ? waiting.map(\.folder) : [])
        changed()
        Task.detached(priority: .userInitiated) {
            var found = await Shell.which("claude")
            #if DEBUG
            if let stand = self.standIn { found = stand }
            #endif
            guard let tool = found else { self.fail(item, "Claude Code isn't installed"); return }
            guard AgentToolsFolder.exists(item.folder) else { self.fail(item, "The folder \(AgentToolsFolder.name(item.folder)) is gone"); return }
            // Fixed text: only asks what PATH the user's terminal has.
            let path = await Shell.run("/bin/sh", ["-c", "printf %s \"$PATH\""])?.out
            let arguments = Self.arguments(mode: AgentToolsCLI.claudeMode(in: item.folder))
            // Last, so it's true at the moment the agent starts.
            if let hold = Self.obstacle(folders, trusted: self.trusted()) {
                self.publish { self.going = false; self.hold = hold; self.putBack(item) }
                return
            }
            self.publish { self.launch(tool, arguments, path, item) }
        }
    }

    /// The prompt goes in through standard input, so it can't be taken for an option or a command.
    static func arguments(mode: String?) -> [String] { ["-p", "--output-format", "json"] + AgentToolsCLI.permissionArguments(mode) }

    private func putBack(_ item: Item) {
        if let i = items.firstIndex(where: { $0.id == item.id }) { items[i].state = .waiting; items[i].started = nil; changed() }
        updateActive()
    }

    private func launch(_ tool: String, _ arguments: [String], _ path: String?, _ item: Item) {
        // Stopped while it was being prepared.
        guard going, items.contains(where: { $0.id == item.id && $0.state == .running }) else {
            putBack(item)
            return
        }
        let p = Process()
        p.executableURL = URL(fileURLWithPath: tool)
        p.arguments = arguments
        p.currentDirectoryURL = URL(fileURLWithPath: item.folder)
        var env = ProcessInfo.processInfo.environment
        // Left over when this app itself was started from inside an agent.
        for key in env.keys where key == "CLAUDECODE" || key == "CLAUDE_CODE_ENTRYPOINT" || key == "CLAUDE_CODE_SESSION_ID" { env[key] = nil }
        if let path, !path.isEmpty { env["PATH"] = path }
        env["NO_COLOR"] = "1"
        p.environment = env
        let input = Pipe(), out = PromptQueueOutput(limit: 8 << 20), err = PromptQueueOutput(limit: 32 << 10)
        p.standardInput = input
        p.standardOutput = out.pipe
        p.standardError = err.pipe
        p.terminationHandler = { p in
            let status = p.terminationStatus
            DispatchQueue.global(qos: .utility).async {
                let outcome = Self.outcome(status: status, out: out.finish(), err: err.finish())
                DispatchQueue.main.async { self.ended(item, outcome) }
            }
        }
        do { try p.run() } catch {
            out.cancel()
            err.cancel()
            fail(item, "Claude Code didn't start")
            return
        }
        process = p
        if let i = items.firstIndex(where: { $0.id == item.id }) { items[i].child = AgentToolsProc.info(p.processIdentifier)?.id; changed() }
        let handle = input.fileHandleForWriting
        _ = fcntl(handle.fileDescriptor, F_SETNOSIGPIPE, 1)
        let text = Data(item.prompt.utf8)
        DispatchQueue.global(qos: .utility).async {
            try? handle.write(contentsOf: text)
            try? handle.close()
        }
    }

    struct Outcome: Equatable { var ok: Bool; var line: String?; var refused = 0; var session: String? }

    /// `--output-format json` prints one result object, or a list ending in one when "verbose" is on.
    static func outcome(status: Int32, out: Data, err: Data) -> Outcome {
        let json = try? JSONSerialization.jsonObject(with: out)
        let result = json as? [String: Any] ?? (json as? [[String: Any]])?.last { $0["type"] as? String == "result" }
        let text = (result?["result"] as? String).flatMap { AgentSessions.firstLine($0, max: 200) }
        let session = result?["session_id"] as? String
        let refused = (result?["permission_denials"] as? [Any])?.count ?? 0
        if status == 0, let result, result["is_error"] as? Bool != true, result["subtype"] as? String ?? "success" == "success" {
            return Outcome(ok: true, line: text ?? "Done", refused: refused, session: session)
        }
        let why = text ?? AgentSessions.firstLine(String(decoding: err, as: UTF8.self), max: 200)
            ?? (result == nil ? AgentSessions.firstLine(String(decoding: out.prefix(400), as: UTF8.self), max: 200) : nil)
        return Outcome(ok: false, line: why ?? (status == 0 ? "No answer came back" : "Claude Code stopped with an error"), refused: refused, session: session)
    }

    private func ended(_ item: Item, _ outcome: Outcome) {
        process = nil
        if let i = items.firstIndex(where: { $0.id == item.id }) {
            items[i].state = !outcome.ok ? .failed : outcome.refused > 0 ? .needsOK : .done
            items[i].child = nil
            items[i].result = stopping && !outcome.ok ? "You stopped it" : outcome.line
            items[i].refused = outcome.refused
            items[i].session = outcome.session
            items[i].ended = Date()
        }
        if !outcome.ok || outcome.refused > 0 {
            // The next prompt may build on work that wasn't done, so the person decides.
            going = false
            if !stopping { problem = outcome.ok ? "A step needs your OK" : "Stopped: a prompt failed" }
        }
        stopping = false
        changed()
        runNext()
        updateActive()
    }

    private func fail(_ item: Item, _ why: String) {
        publish { self.ended(item, Outcome(ok: false, line: why)) }
    }

    /// Opens the finished chat in a terminal.
    func open(_ item: Item) {
        guard let session = item.session else { return }
        AgentToolsCLI.open(AgentToolsSession(id: session, codex: false, title: "", folder: item.folder, updated: Date())) { [weak self] why in
            guard let self else { return }
            if let why { self.problem = why; return }
            // It's in the person's hands now.
            if let i = self.items.firstIndex(where: { $0.id == item.id && $0.state == .needsOK }) { self.items[i].state = .done; self.changed() }
        }
    }
}

/// Collects what a program prints, up to a limit.
private final class PromptQueueOutput: @unchecked Sendable {
    let pipe = Pipe()
    private let lock = NSLock()
    private var data = Data()
    private let closed = DispatchSemaphore(value: 0)

    init(limit: Int) {
        pipe.fileHandleForReading.readabilityHandler = { [self] h in
            let chunk = h.availableData
            if chunk.isEmpty { h.readabilityHandler = nil; closed.signal(); return }
            lock.withLock { if data.count < limit { data.append(chunk.prefix(limit - data.count)) } }
        }
    }

    /// Everything printed. A command left running in the background can hold the pipe, so don't wait long.
    func finish() -> Data {
        _ = closed.wait(timeout: .now() + 2)
        cancel()
        return lock.withLock { data }
    }

    func cancel() { pipe.fileHandleForReading.readabilityHandler = nil }
}

struct PromptQueueWidget: FeatureWidget {
    static let shared = PromptQueueStore.shared
    static let sample = PromptQueueStore.sample
    static var options: AnyView? { AnyView(PromptQueueOptions(store: .shared)) }
    @ObservedObject var store: PromptQueueStore
    @FocusState private var focused: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Prompt Queue", "text.line.first.and.arrowtriangle.forward") { controls }
            if store.installed == false {
                SetupHint("Line up prompts for Claude Code to work through while you're away.", button: "Get Claude Code") {
                    OpenIn.url(CommandTool.claude.website)
                }
            } else {
                HStack(spacing: 10) {
                    TextField("", text: $store.draft, prompt: Text("Add a prompt").foregroundStyle(G.tertiary))
                        .widgetField(focused: focused).focused($focused).onSubmit { store.add() }
                    AgentToolsFolderMenu(folder: store.folder, recents: store.recents) { store.pick(folder: $0) }
                        .frame(maxWidth: 104, alignment: .trailing).fixedSize(horizontal: false, vertical: true)
                }
                .padding(.top, 4)
                .padding(.bottom, 5)
                if let hold = store.hold { obstacle(hold) }
                if store.items.isEmpty {
                    if store.hold == nil {
                        EmptyHint(text: "They run one after another in the folder you choose, once you press Start. Steps that need your OK are skipped.")
                            .padding(.top, 6)
                    }
                } else {
                    TimelineView(.periodic(from: .now, by: 30)) { context in rows(context.date) }
                }
                Spacer(minLength: 0)
            }
        }
    }

    @ViewBuilder private var controls: some View {
        if store.running != nil {
            if store.outside {
                Text("Still running from before").font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
                    .help("Glass Widgets quit unexpectedly while this ran. Nothing new starts until it ends.")
                ConfirmChip("Stop") { store.stopNow() }
            } else if store.going { ActionChip("Pause", symbol: "pause.fill") { store.pause() } } else {
                Text("Pausing").font(G.caption).foregroundStyle(G.secondary)
                ActionChip("Resume", symbol: "play.fill") { store.resume() }
                ConfirmChip("Stop now") { store.stopNow() }
            }
        } else if let problem = store.problem {
            Text(problem).font(G.caption).foregroundStyle(G.alert).lineLimit(1)
        } else if !store.waiting.isEmpty {
            Text(AgentToolsCLI.permissionText(store.mode, unattended: true)).font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
        }
        if store.running == nil, !store.waiting.isEmpty {
            ActionChip("Start", symbol: "play.fill", prominent: true) { store.begin() }
        }
    }

    private func obstacle(_ hold: PromptQueueStore.Hold) -> some View {
        HStack(spacing: 7) {
            Image(systemName: "hand.raised").font(.system(size: 9.5, weight: .semibold)).foregroundStyle(G.alert).frame(width: 11)
            Text(hold.text).font(G.caption).foregroundStyle(G.alert).lineLimit(1)
            Spacer(minLength: 0)
            ActionChip(hold.why == .trust ? "Open" : "Allow") { store.solve(hold) }
        }
        .frame(height: 20)
        .help(hold.why == .trust ? "Claude Code asks once whether you trust a folder. Answer it there, then press Start here."
              : "\(AgentToolsFolder.short(hold.folder))\nmacOS asks before an agent started here can use this folder.")
    }

    private func rows(_ now: Date) -> some View {
        let all = store.listed, room = store.hold == nil ? 4 : 3, cut = all.count > room
        return VStack(alignment: .leading, spacing: 0) {
            ForEach(all.prefix(cut ? room - 1 : room)) { PromptQueueRow(store: store, item: $0, now: now) }
            if cut {
                Button("+\(all.count - room + 1) more") { WidgetOptions.show(.promptQueue) }
                    .buttonStyle(.plain).font(G.caption).foregroundStyle(G.tertiary).frame(height: 16)
            }
        }
    }
}

private struct PromptQueueRow: View {
    @ObservedObject var store: PromptQueueStore
    let item: PromptQueueStore.Item
    let now: Date
    @State private var hovering = false

    var body: some View {
        HStack(spacing: 7) {
            Group {
                switch item.state {
                case .running: PulsingDot(active: true)
                case .waiting: Circle().strokeBorder(G.tertiary, lineWidth: 1.2).frame(width: 7, height: 7)
                case .done: Image(systemName: "checkmark").font(.system(size: 8.5, weight: .bold)).foregroundStyle(G.secondary)
                case .needsOK: Image(systemName: "hand.raised").font(.system(size: 9.5, weight: .semibold)).foregroundStyle(G.alert)
                case .failed: Image(systemName: "exclamationmark").font(.system(size: 9, weight: .bold)).foregroundStyle(G.alert)
                }
            }
            .frame(width: 11)
            Text(title).font(item.state == .running ? G.bodyStrong : G.body).lineLimit(1)
                .foregroundStyle(item.state == .done ? G.secondary : G.primary).layoutPriority(1)
            Text(detail).font(G.caption).foregroundStyle(item.attention ? G.alert : G.secondary).lineLimit(1)
            Spacer(minLength: 0)
            buttons.layoutPriority(2)
        }
        .frame(height: 20)
        .contentShape(Rectangle())
        .onHover { hovering = $0 }
        .onTapGesture { if item.session != nil { store.open(item) } }
        .help(help)
    }

    /// Shortened when there's an outcome to read next to it.
    private var title: String {
        guard item.finished, item.line.count > 26 else { return item.line }
        return item.line.prefix(25).trimmingCharacters(in: .whitespaces) + "…"
    }

    private var detail: String {
        switch item.state {
        case .running: return item.started.map { DateText.short($0, from: now) } ?? ""
        case .waiting: return item.folder == store.folder ? "" : AgentToolsFolder.name(item.folder)
        case .done: return (item.refused > 0 ? "\(item.refused) skipped · " : "") + (item.result ?? "")
        case .needsOK: return item.refused == 1 ? "1 step skipped" : "\(item.refused) steps skipped"
        case .failed: return item.result ?? "Failed"
        }
    }

    private var help: String {
        let extra = item.refused > 0 ? "\n\(item.refused == 1 ? "1 step" : "\(item.refused) steps") needed your OK and \(item.refused == 1 ? "was" : "were") skipped." : ""
        return "\(item.line)\n\(AgentToolsFolder.short(item.folder))\(item.result.map { "\n\($0)" } ?? "")\(extra)"
    }

    @ViewBuilder private var buttons: some View {
        if item.state == .failed { ActionChip("Retry") { store.retry(item) } }
        if item.state == .needsOK, item.session != nil { ActionChip("Open") { store.open(item) } }
        if hovering, item.state != .running {
            if item.state == .waiting, store.waiting.first?.id != item.id { IconButton("arrow.up", "Move up", size: 9.5) { store.move(item, by: -1) } }
            IconButton("xmark", "Remove", size: 9) { store.remove(item) }
        }
    }
}

private struct PromptQueueOptions: View {
    @ObservedObject var store: PromptQueueStore

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("Each prompt is its own Claude Code run and uses your plan or credits. The queue stops if one fails or has to skip a step, and it's paused whenever Glass Widgets starts.")
            Text("Nobody is there to answer questions, so steps that need your OK are skipped. Your own Claude Code permission rules still apply, and permission checks are never turned off. Prompts only run in folders you've told Claude Code to trust.")
                .foregroundStyle(G.secondary)
            HStack {
                Text("New prompts run in").foregroundStyle(G.secondary)
                AgentToolsFolderMenu(folder: store.folder, recents: store.recents) { store.pick(folder: $0) }
            }
            if !store.items.isEmpty {
                Divider()
                ScrollView {
                    VStack(spacing: 2) { ForEach(store.listed) { row($0) } }
                }
                .frame(height: min(CGFloat(store.items.count) * 36, 220))
                if !store.finished.isEmpty { ActionChip("Clear finished") { store.clearFinished() } }
            }
        }
        .font(G.body)
        .fixedSize(horizontal: false, vertical: true)
    }

    private func row(_ item: PromptQueueStore.Item) -> some View {
        HStack(spacing: 4) {
            VStack(alignment: .leading, spacing: 1) {
                Text(item.line).font(G.body).lineLimit(1)
                Text(item.result ?? "\(item.state == .running ? "Running" : "Waiting") in \(AgentToolsFolder.name(item.folder))")
                    .font(G.caption).foregroundStyle(item.attention ? G.alert : G.secondary).lineLimit(1)
            }
            Spacer(minLength: 6)
            if item.state == .waiting {
                IconButton("arrow.up", "Move up") { store.move(item, by: -1) }
                IconButton("arrow.down", "Move down") { store.move(item, by: 1) }
            }
            if item.state == .failed { ActionChip("Retry") { store.retry(item) } }
            if item.state == .needsOK, item.session != nil { ActionChip("Open") { store.open(item) } }
            if item.state != .running { IconButton("xmark", "Remove") { store.remove(item) } }
        }
        .frame(height: 34)
    }
}
