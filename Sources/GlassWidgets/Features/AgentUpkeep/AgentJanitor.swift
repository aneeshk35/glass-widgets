import AppKit
import CSystem
import SwiftUI

/// Finds what closed agent sessions left running. It keeps track of the processes under each live
/// agent, so one only counts as left over when it was seen there and its agent has since quit.
final class AgentJanitorStore: FeatureStore {
    static let shared = AgentJanitorStore(.agentJanitor)
    static let sample = AgentJanitorStore(.agentJanitor, sample: true)

    struct Seen: Codable, Equatable {
        var id: AgentToolsProc.ID
        /// Every agent above it.
        var agents: [AgentToolsProc.ID]
        /// When it was first found without them.
        var alone: Date?
    }
    struct Leftover: Identifiable, Equatable {
        var id: AgentToolsProc.ID
        var name: String
        var folder: String
        var path: String
        var memory: UInt64
        var started: Date
        /// Why "Clean up" leaves it alone: it may have been started on purpose. It can still be quit by itself.
        var kept: Kept?
    }
    enum Kept: String { case service, busy }

    @Published private(set) var leftovers: [Leftover] = []
    @Published private(set) var looked = false
    @Published private(set) var cleaning = false
    @Published private(set) var note: String?
    /// Only touched inside `refresh`, which never overlaps.
    private var seen: [AgentToolsProc.ID: Seen] = [:]
    private var saved: Set<AgentToolsProc.ID> = []
    private var restored = false
    private var used: [AgentToolsProc.ID: (cpu: UInt64, at: Date)] = [:]
    /// The ones the note is about. Main thread.
    private var stuck: [AgentToolsProc.ID] = []

    override var interval: TimeInterval { 12 }
    /// Has to watch while agents run, or it couldn't know later whose process was whose.
    override var runsWhenCovered: Bool { true }

    override func refresh() async {
        if !restored {
            restored = true
            let old: [Seen] = load("seen") ?? []
            seen = Dictionary(old.map { ($0.id, $0) }, uniquingKeysWith: { a, _ in a })
            saved = Set(seen.keys)
        }
        var buffer = [ai_proc_t](repeating: ai_proc_t(), count: 128)
        let count = Int(ai_scan(&buffer, 128))
        let agents = Set(buffer.prefix(count).map(\.pid))
        if !agents.isEmpty || !seen.isEmpty {
            seen = Self.track(seen, processes: AgentToolsProc.all(), agents: agents, now: Date())
        }
        // Survives a restart of this app. Short-lived commands aren't worth writing down.
        let keep = seen.values.filter { $0.alone != nil || Date().timeIntervalSince1970 - Double($0.id.start) / 1_000_000 > 60 }
        if Set(keep.map(\.id)) != saved {
            saved = Set(keep.map(\.id))
            save(Array(keep.prefix(400)), "seen")
        }
        let apps = await MainActor.run {
            Set(NSWorkspace.shared.runningApplications.filter { $0.activationPolicy == .regular }.map(\.processIdentifier))
        }
        let list = seen.values.filter { ($0.alone.map { Date().timeIntervalSince($0) } ?? 0) >= 10 && !apps.contains($0.id.pid) }
            .compactMap { describe($0.id) }.sorted { ($0.kept == nil ? 1 : 0, $0.memory, $0.id.pid) > ($1.kept == nil ? 1 : 0, $1.memory, $1.id.pid) }
        used = used.filter { u in list.contains { $0.id == u.key } }
        publish {
            if self.note != nil, !self.cleaning, !self.stuck.contains(where: AgentToolsProc.isAlive) { self.note = nil }
            // Memory wobbles all the time; only a visible change counts.
            let rough: ([Leftover]) -> [String] = { $0.map { "\($0.id.pid) \($0.id.start) \($0.memory >> 22) \($0.kept?.rawValue ?? "")" } }
            if rough(list) != rough(self.leftovers) { self.leftovers = list }
            if !self.looked { self.looked = true }
        }
    }

    /// Updates what's known from one look at the process table.
    static func track(_ seen: [AgentToolsProc.ID: Seen], processes: [AgentToolsProc], agents: Set<Int32>, now: Date) -> [AgentToolsProc.ID: Seen] {
        let byPID = Dictionary(processes.map { ($0.id.pid, $0) }, uniquingKeysWith: { a, _ in a })
        var next: [AgentToolsProc.ID: Seen] = [:]
        for p in processes where !agents.contains(p.id.pid) {
            var above: [AgentToolsProc.ID] = [], at = p.parent, steps = 0
            while at > 1, steps < 40, let parent = byPID[at] {
                if agents.contains(at) { above.append(parent.id) }
                at = parent.parent
                steps += 1
            }
            if !above.isEmpty {
                next[p.id] = Seen(id: p.id, agents: above, alone: nil)
            } else if var old = seen[p.id] {
                let gone = old.agents.allSatisfy { a in byPID[a.pid]?.id != a }
                old.alone = p.parent == 1 && gone ? old.alone ?? now : nil
                next[p.id] = old
            }
        }
        return next
    }

    /// Tools that detach on purpose and are shared with other work, so an agent only happened to start them.
    private static let sharedTools: Set<String> = ["tmux", "screen", "zellij", "ssh-agent", "gpg-agent", "dirmngr", "scdaemon", "watchman", "docker", "dockerd",
                                              "colima", "limactl", "qemu-system-aarch64", "adb", "mosh-server", "ssh"]

    /// Databases and the like are usually meant to go on after the agent that started them.
    private static let services = ["postgres", "redis-server", "valkey-server", "mongod", "mysqld", "mariadbd", "memcached", "ollama", "gradle", "elasticsearch",
                                   "rabbitmq", "caddy", "nginx", "httpd"]

    static func isService(_ name: String) -> Bool { services.contains { name.lowercased().hasPrefix($0) } }

    /// Working hard: more than a quarter of a core since the last look, or over its whole life when there wasn't one.
    static func isBusy(_ cpu: UInt64, started: Date, before: (cpu: UInt64, at: Date)?, now: Date) -> Bool {
        let past = now.timeIntervalSince(before?.at ?? started), used = cpu > before?.cpu ?? 0 ? cpu - (before?.cpu ?? 0) : 0
        return Double(used) / 1e9 / max(past, 1) > 0.25
    }

    private func describe(_ id: AgentToolsProc.ID) -> Leftover? {
        guard let p = AgentToolsProc.info(id.pid), p.id == id, p.parent == 1 else { return nil }
        let path = AgentToolsProc.path(id.pid)
        guard !AgentToolsProc.isProtected(pid: id.pid, name: p.name, path: path), !Self.isShared(p.name) else { return nil }
        let label = AgentToolsProc.label(id.pid, name: p.name), usage = AgentToolsProc.usage(id.pid), now = Date()
        let busy = usage.map { Self.isBusy($0.cpu, started: p.started, before: used[id], now: now) } ?? false
        used[id] = usage.map { ($0.cpu, now) }
        return Leftover(id: id, name: label, folder: AgentToolsFolder.name(AgentToolsProc.folder(id.pid)), path: path,
                        memory: usage?.memory ?? 0, started: p.started,
                        kept: Self.isService(p.name) || Self.isService(label) ? .service : busy ? .busy : nil)
    }

    static func isShared(_ name: String) -> Bool { sharedTools.contains(name) || name.hasPrefix("tmux") || name.hasPrefix("com.docker") || name.hasPrefix("OrbStack") }

    /// Only from the confirmed button. Each one is checked again right before it's asked to quit.
    func cleanUp(_ list: [Leftover]) {
        guard !isSample, !cleaning, !list.isEmpty else { return }
        cleaning = true
        note = nil
        DispatchQueue.global(qos: .userInitiated).async {
            let asked = list.filter { AgentToolsProc.quit($0.id, path: $0.path, parent: 1) }
            for _ in 0..<10 where asked.contains(where: { AgentToolsProc.isAlive($0.id) }) { Thread.sleep(forTimeInterval: 0.5) }
            let left = list.map(\.id).filter(AgentToolsProc.isAlive)
            self.publish {
                self.cleaning = false
                self.leftovers.removeAll { l in list.contains { $0.id == l.id } && !AgentToolsProc.isAlive(l.id) }
                self.stuck = left
                self.note = left.isEmpty ? nil : left.count == 1 ? "1 didn't quit" : "\(left.count) didn't quit"
                self.refreshNow()
            }
        }
    }

    override func loadSample() {
        looked = true
        let now = Date()
        leftovers = [
            Leftover(id: .init(pid: 501, start: 1), name: "vite", folder: "storefront", path: "/opt/homebrew/bin/node", memory: 412_000_000, started: now.addingTimeInterval(-9000)),
            Leftover(id: .init(pid: 502, start: 1), name: "Chromium", folder: "storefront", path: "/Users/you/Library/Caches/chromium", memory: 318_000_000, started: now.addingTimeInterval(-8000)),
            Leftover(id: .init(pid: 503, start: 1), name: "mcp-server", folder: "api-server", path: "/opt/homebrew/bin/node", memory: 96_000_000, started: now.addingTimeInterval(-20_000)),
        ]
    }

    var memory: UInt64 { leftovers.reduce(0) { $0 + $1.memory } }

    override func glance(at now: Date) -> Glance {
        guard looked else { return Glance(value: "", caption: "looking", art: .symbol("trash.slash")) }
        guard !leftovers.isEmpty else { return Glance(value: "", caption: "nothing left over", art: .symbol("checkmark")) }
        return Glance(value: "\(leftovers.count)", caption: "left over, \(Format.size(Int64(memory)))", art: .dots(on: leftovers.count, of: leftovers.count))
    }
}

struct AgentJanitorWidget: FeatureWidget {
    static let shared = AgentJanitorStore.shared
    static let sample = AgentJanitorStore.sample
    static var options: AnyView? { AnyView(AgentJanitorOptions(store: .shared)) }
    @ObservedObject var store: AgentJanitorStore

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Agent Janitor", "trash.slash")
            if !store.looked {
                EmptyHint(text: "Looking").frame(maxHeight: .infinity)
            } else if store.leftovers.isEmpty {
                VStack(alignment: .leading, spacing: 5) {
                    Image(systemName: "checkmark").font(.system(size: 20, weight: .light))
                    Text(store.note ?? "Nothing left over from closed agents").font(G.caption).foregroundStyle(G.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
                .frame(maxHeight: .infinity)
            } else {
                let cut = store.leftovers.count > (store.note == nil ? 3 : 2), shown = Array(store.leftovers.prefix(cut ? 2 : 3)), quits = shown.filter { $0.kept == nil }
                VStack(spacing: 0) {
                    ForEach(shown) { l in
                        WidgetRow(l.name, strong: false, value: l.kept?.rawValue ?? Format.size(Int64(l.memory))).frame(height: 19)
                            .help("\(l.name)\(l.folder.isEmpty ? "" : " in \(l.folder)")\n\(l.path)\(l.kept == nil ? "" : "\nMay be running on purpose, so Clean up leaves it alone")")
                    }
                }
                .padding(.top, 7)
                if let note = store.note {
                    Text(note).font(G.caption).foregroundStyle(G.alert).lineLimit(1).frame(height: 16)
                } else if cut { Text("+\(store.leftovers.count - 2) more").font(G.caption).foregroundStyle(G.tertiary).frame(height: 16) }
                Spacer(minLength: 0)
                HStack(spacing: 4) {
                    if store.cleaning { Text("Asking them to quit").font(G.caption).foregroundStyle(G.secondary) } else {
                        // Only ones whose names are on show. The next ones move up for another look.
                        if quits.isEmpty { ActionChip("Review") { WidgetOptions.show(.agentJanitor) } } else {
                            ConfirmChip("Clean up", confirm: quits.count == shown.count && !cut ? "Quit \(quits.count)?" : "Quit these \(quits.count)?") { store.cleanUp(quits) }
                                // Another list is another question.
                                .id(quits.map(\.id))
                        }
                    }
                    Spacer(minLength: 0)
                    if !quits.isEmpty, !store.cleaning { IconButton("list.bullet", "See them all") { WidgetOptions.show(.agentJanitor) } }
                }
                .frame(height: 20)
            }
        }
    }
}

private struct AgentJanitorOptions: View {
    @ObservedObject var store: AgentJanitorStore

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("Dev servers, tool servers and hidden browsers that an agent started and left running after it closed. Only processes this widget saw under a Claude Code, Codex or Gemini session that has since quit are listed.")
            if store.leftovers.isEmpty {
                Text("Nothing is left over right now.").foregroundStyle(G.secondary)
            } else {
                Divider()
                ScrollView {
                    VStack(spacing: 2) {
                        ForEach(store.leftovers) { l in
                            HStack(spacing: 6) {
                                VStack(alignment: .leading, spacing: 1) {
                                    Text(l.name).font(G.bodyStrong).lineLimit(1)
                                    Text("\(l.folder.isEmpty ? "" : "\(l.folder) · ")\(l.kept.map { "\($0.rawValue) · " } ?? "")\(Format.size(Int64(l.memory))) · running \(DateText.short(l.started))")
                                        .font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
                                }
                                Spacer(minLength: 6)
                                ConfirmChip("Quit") { store.cleanUp([l]) }
                            }
                            .frame(height: 34)
                            .help(l.path)
                        }
                    }
                }
                .frame(height: min(CGFloat(store.leftovers.count) * 36, 220))
            }
            Text("Clean up only quits what's named in the widget, and leaves databases, other services and anything busy alone. Quit those here one by one.")
                .font(G.caption).foregroundStyle(G.secondary)
            Text("Each one is asked to quit the normal way, never forced. Leftovers from before this widget was turned on aren't listed.")
                .font(G.caption).foregroundStyle(G.secondary)
        }
        .font(G.body)
        .fixedSize(horizontal: false, vertical: true)
    }
}
