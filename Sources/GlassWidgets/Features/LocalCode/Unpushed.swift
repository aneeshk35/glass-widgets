import SwiftUI

final class UnpushedStore: FeatureStore {
    static let shared = UnpushedStore(.unpushed)
    static let sample = UnpushedStore(.unpushed, sample: true)

    struct Row: Identifiable, Equatable {
        var path: String
        var title: String
        /// "4 changed · 2 to push"
        var detail: String
        /// When the oldest of this work was left there.
        var since: Date?
        var id: String { path }
    }

    @Published private(set) var rows: [Row] = []
    @Published private(set) var scan: LocalCodeScan?

    override var interval: TimeInterval { 120 }

    override func refresh() async {
        let (saved, live) = await MainActor.run {
            (LocalCodeFolders.shared.saved, Services.shared.ai.sessions.map(\.cwd).filter { $0.hasPrefix("/") })
        }
        let scan = await LocalCodeGit.shared.scan(saved, live: live)
        let next = Self.rows(from: scan.repos.filter { !saved.hidden.contains($0.main) })
        publish {
            if next != self.rows { self.rows = next }
            if scan != self.scan { self.scan = scan }
            LocalCodeFolders.shared.found(scan.repos)
        }
    }

    static func rows(from repos: [LocalCodeRepo]) -> [Row] {
        var rows: [Row] = []
        for repo in repos {
            for tree in repo.trees where tree.checked {
                var parts: [String] = [], dates: [Date?] = []
                if tree.changed > 0 { parts.append("\(tree.changed) changed"); dates.append(tree.changedSince) }
                if !tree.pullMerged, let ahead = tree.ahead, ahead > 0 { parts.append("\(ahead) to push"); dates.append(tree.aheadSince) }
                if tree.isMain, repo.strayCommits > 0 {
                    parts.append("\(repo.strayCommits) on \(repo.strayBranches == 1 ? "another branch" : "\(repo.strayBranches) other branches")")
                    dates.append(repo.straySince)
                }
                if !tree.hasCommits {
                    if tree.isMain { parts.append("no commits yet") }
                } else if !repo.hasRemote {
                    if tree.isMain { parts.append("only on this Mac") }
                } else if tree.isMain, let branch = tree.branch, !tree.hasUpstream, !tree.pullMerged, (tree.ahead ?? 0) == 0, !tree.inDefault || branch == repo.defaultBranch {
                    parts.append("no upstream")
                }
                guard !parts.isEmpty else { continue }
                let title = tree.isMain ? repo.name : "\(repo.name)/\(tree.branch ?? (tree.path as NSString).lastPathComponent)"
                rows.append(Row(path: tree.path, title: title, detail: parts.joined(separator: " · "), since: dates.compactMap { $0 }.min()))
            }
        }
        // Oldest first. Projects with no date (only the upstream is missing) are the least pressing.
        return rows.sorted { a, b in
            if a.since != b.since { return (a.since ?? .distantFuture) < (b.since ?? .distantFuture) }
            return a.title.localizedStandardCompare(b.title) == .orderedAscending
        }
    }

    override func loadSample() {
        func ago(_ hours: Double) -> Date { Date(timeIntervalSinceNow: -hours * 3600) }
        rows = [
            Row(path: "/Users/me/code/portfolio", title: "portfolio", detail: "only on this Mac", since: ago(24 * 12)),
            Row(path: "/Users/me/code/orders", title: "orders", detail: "2 to push", since: ago(75)),
            Row(path: "/Users/me/code/storefront", title: "storefront", detail: "6 changed · 1 to push", since: ago(27)),
            Row(path: "/Users/me/code/notes-cli", title: "notes-cli", detail: "1 changed", since: ago(3)),
        ]
        scan = LocalCodeScan(repos: [LocalCodeRepo(gitDir: "", main: "/Users/me/code/orders")])
    }

    override func glance(at now: Date) -> Glance {
        guard let scan else { return Glance(value: "", caption: "Looking…", art: .symbol("icloud.and.arrow.up")) }
        switch scan.missing {
        case .git: return Glance(value: "", caption: "Git isn't installed", art: .symbol("icloud.slash"))
        case .ask, .blocked, Optional.some(.none): return Glance(value: "", caption: "Choose your projects", art: .symbol("folder.badge.plus"))
        case nil: break
        }
        if rows.isEmpty {
            if scan.caveat != nil { return Glance(value: "", caption: "Couldn't check", art: .symbol("questionmark.folder")) }
            // A tick is only for when everything was looked at.
            return scan.unseen > 0 ? Glance(value: "", caption: "\(scan.unseen) not checked", art: .symbol("folder"))
                : Glance(value: "", caption: "All pushed", art: .symbol("checkmark"))
        }
        let oldest = rows.first?.since.map { "oldest \(DateText.short($0, from: now))" }
        return Glance(value: "\(rows.count)", caption: oldest.map { $0 == "oldest now" ? "to push" : "to push · \($0)" } ?? "to push")
    }
}

struct UnpushedWidget: FeatureWidget {
    static let shared = UnpushedStore.shared
    static let sample = UnpushedStore.sample
    static var options: AnyView? { AnyView(LocalCodeFolderOptions()) }
    @ObservedObject var store: UnpushedStore

    var body: some View {
        VStack(alignment: .leading, spacing: 7) {
            WidgetHeader("Unpushed work", "icloud.and.arrow.up") {
                if !store.rows.isEmpty, let scan = store.scan, scan.missing == nil {
                    Text(store.rows.count == 1 ? "1 to look at" : "\(store.rows.count) to look at").font(G.caption).foregroundStyle(G.secondary)
                }
            }
            if let scan = store.scan {
                if let missing = scan.missing {
                    LocalCodeMissingView(missing: missing, scan: scan)
                } else if store.rows.isEmpty {
                    LocalCodeCalm(symbol: scan.caveat != nil ? "questionmark.folder" : scan.unseen > 0 ? "folder" : "checkmark",
                                  text: scan.caveat ?? (scan.unseen > 0 ? "Nothing to push in \(scan.projects)" : "Everything is pushed"),
                                  detail: scan.leftOut.map { $0 + "." } ?? (scan.caveat == nil ? "Looked in \(scan.projects)." : scan.repos.isEmpty ? nil : "The rest is pushed."))
                } else {
                    let note = scan.caveat ?? scan.leftOut
                    LocalCodeRows(items: store.rows, note: note, noteAction: note == nil ? nil : { WidgetOptions.show(.unpushed) }) { row($0) }
                }
            } else {
                LocalCodeCalm(text: "Looking through your projects…")
            }
        }
    }

    private func row(_ r: UnpushedStore.Row) -> some View {
        WidgetRow(LocalCodePath.short(r.title, 24), detail: r.detail, action: { if !store.isSample { OpenIn.editor(r.path) } }) {
            if let since = r.since {
                TimelineView(.periodic(from: .now, by: 60)) { context in
                    Text(DateText.short(since, from: context.date)).font(G.number(10.5, weight: .medium)).foregroundStyle(G.secondary)
                }
            }
            LocalCodeCopyIcon("Copy the folder's path", text: r.path)
        }
        .help("\(r.title)\n\(LocalCodePath.tidy(r.path))\n\(r.detail)")
    }
}
