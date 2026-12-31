import Foundation

struct TrackedTask: Identifiable, Equatable {
    enum Source: String { case shell, download }

    var id: String
    var title: String
    var source: Source
    var started: Date
    var ended: Date?
    var exitCode: Int?
    var progress: Double?
    /// The shell that runs a terminal command, so a closed terminal doesn't leave it running forever.
    var shellPID: Int32?
    /// The last report about it. Downloads report every 2 seconds while they run.
    var lastReport: Date

    var running: Bool { ended == nil }
    var failed: Bool { (exitCode ?? 0) != 0 }
}

/// Long-running work: terminal commands (via the zsh hook) and browser downloads (via the extension).
final class TaskStore: ObservableObject {
    @Published private(set) var tasks: [String: TrackedTask] = [:]
    private var timer: Timer?

    /// Commands that finish faster than this never show up, so `ls` and `cd` stay invisible.
    static let minimumShellDuration: TimeInterval = 3
    static let keepFinished: TimeInterval = 120
    /// A download with no report for this long stopped without saying so (the browser quit).
    static let downloadSilence: TimeInterval = 30
    /// Caps, so a stream of made-up reports can't grow memory or the widget's list without end.
    static let maxTasks = 50
    static let maxPerSource = 30

    /// The prune timer only runs while there's something to prune.
    private func updateTimer() {
        if tasks.isEmpty {
            timer?.invalidate()
            timer = nil
        } else if timer == nil {
            timer = Timer.scheduledTimer(withTimeInterval: 5, repeats: true) { [weak self] _ in self?.prune() }
            timer?.tolerance = 2
        }
    }

    func handle(_ json: [String: Any]) -> Bool {
        defer { updateTimer() }
        guard let id = json["id"] as? String, let state = json["state"] as? String else { return false }
        let source = TrackedTask.Source(rawValue: json["source"] as? String ?? "shell") ?? .shell
        let title = (json["title"] as? String).map { String($0.prefix(120)) }

        let now = Date()
        switch state {
        case "start", "progress":
            if tasks[id] == nil { makeRoom(for: source) }
            var task = tasks[id] ?? TrackedTask(id: id, title: title ?? "Task", source: source, started: now, lastReport: now)
            if let title { task.title = title }
            if let p = json["progress"] as? Double { task.progress = min(max(p, 0), 1) }
            if let pid = (json["pid"] as? NSNumber)?.int32Value, pid > 0 { task.shellPID = pid }
            task.lastReport = now
            tasks[id] = task
        case "end":
            guard var task = tasks[id] else { return true }
            task.ended = Date()
            task.exitCode = json["code"] as? Int
            if task.source == .download, task.exitCode == 0 { task.progress = 1 }
            // A quick shell command that already finished isn't worth showing.
            if task.source == .shell, task.ended!.timeIntervalSince(task.started) < Self.minimumShellDuration {
                tasks.removeValue(forKey: id)
            } else {
                tasks[id] = task
            }
        default:
            return false
        }
        return true
    }

    /// Drops the oldest finished task, or else the oldest task of this source, when full.
    private func makeRoom(for source: TrackedTask.Source) {
        func oldest(_ list: [TrackedTask]) -> String? {
            list.min { ($0.ended ?? $0.started) < ($1.ended ?? $1.started) }?.id
        }
        let mine = tasks.values.filter { $0.source == source }
        if mine.count >= Self.maxPerSource, let id = oldest(mine.filter { !$0.running }) ?? oldest(mine) {
            tasks.removeValue(forKey: id)
        }
        if tasks.count >= Self.maxTasks, let id = oldest(tasks.values.filter { !$0.running }) ?? oldest(Array(tasks.values)) {
            tasks.removeValue(forKey: id)
        }
    }

    func visible(at now: Date = Date()) -> [TrackedTask] {
        tasks.values
            .filter { t in
                if t.running { return t.source == .download || now.timeIntervalSince(t.started) >= Self.minimumShellDuration }
                return true
            }
            .sorted { a, b in
                if a.running != b.running { return a.running }
                return (a.ended ?? a.started) > (b.ended ?? b.started)
            }
    }

    func dismissFinished() {
        tasks = tasks.filter { $0.value.running }
        updateTimer()
    }

    /// Finished tasks go after a couple of minutes. Running ones go when nothing will ever end them:
    /// a command whose terminal was closed (its shell is gone), a download the browser stopped
    /// reporting, or anything still "running" after a day.
    private func prune() {
        let now = Date()
        let keep = tasks.filter { _, t in
            if let ended = t.ended { return now.timeIntervalSince(ended) < Self.keepFinished }
            if let pid = t.shellPID, kill(pid, 0) != 0, errno == ESRCH { return false }
            if t.source == .download, now.timeIntervalSince(t.lastReport) > Self.downloadSilence { return false }
            return now.timeIntervalSince(t.started) < 24 * 3600
        }
        if keep.count != tasks.count { tasks = keep }
        updateTimer()
    }
}
