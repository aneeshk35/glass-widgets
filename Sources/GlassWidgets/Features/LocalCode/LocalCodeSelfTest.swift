#if DEBUG
import AppKit
import Foundation

/// Checks the parsing and the safety rules of this folder's widgets against made-up samples. Returns what failed.
enum LocalCodeSelfTest {
    private(set) nonisolated(unsafe) static var count = 0

    static func run() -> [String] {
        var failures: [String] = []
        count = 0
        func check(_ ok: Bool, _ what: String) { count += 1; if !ok { failures.append("LocalCode: \(what)") } }
        localhost(check)
        paths(check)
        git(check)
        worktrees(check)
        ignored(check)
        unpushed(check)
        containers(check)
        commands(check)
        buttons(check)
        return failures
    }

    private typealias Check = (Bool, String) -> Void

    private static func localhost(_ check: Check) {
        typealias S = LocalhostStore
        check(S.isHelper(path: "/System/Library/CoreServices/ControlCenter.app/Contents/MacOS/ControlCenter"), "AirPlay is hidden")
        check(S.isHelper(path: "/Applications/Spotify.app/Contents/MacOS/Spotify"), "Spotify is hidden")
        check(S.isHelper(path: "/Users/me/x/node_modules/electron/dist/Electron.app/Contents/MacOS/Electron"), "Electron is hidden")
        check(S.isHelper(path: "/Users/me/.local/share/claude/versions/2.1.90"), "Claude Code is hidden")
        check(S.isHelper(path: "/Applications/Tool.app/Contents/Frameworks/Python.framework/Versions/3.12/Resources/Python.app/Contents/MacOS/Python"), "an app's own Python is hidden")
        check(!S.isHelper(path: "/Library/Developer/CommandLineTools/Library/Frameworks/Python3.framework/Versions/3.9/Resources/Python.app/Contents/MacOS/Python"), "Apple's Python shows")
        check(!S.isHelper(path: "/Applications/Xcode.app/Contents/Developer/Library/Frameworks/Python3.framework/Versions/3.9/Resources/Python.app/Contents/MacOS/Python"), "Xcode's Python shows")
        check(!S.isHelper(path: "/Users/me/.nvm/versions/node/v24/bin/node"), "Node shows")

        func what(_ path: String, _ args: [String]) -> String? { S.describe(path: path, args: args)?.what }
        check(what("/bin/node", ["node", "/x/node_modules/.bin/vite", "--port", "5173"]) == "Vite", "Vite")
        check(what("/bin/node", ["next-server (v15.1.0)"]) == "Next.js", "Next.js names itself")
        check(what("/bin/node", ["node", "/x/node_modules/react-scripts/scripts/start.js"]) == "React", "react-scripts")
        check(what("/bin/node", ["node", "server.js"]) == "Node", "plain Node")
        check(what("/x/Python", ["Python", "manage.py", "runserver"]) == "Django", "Django")
        check(what("/x/python3.13", ["python3", "-m", "http.server", "8000"]) == "Python", "http.server")
        check(what("/x/python3.13", ["python3", "-m", "uvicorn", "app:app"]) == "Uvicorn", "Uvicorn")
        check(what("/x/ruby", ["puma 6.4.2 (tcp://localhost:3000) [shop]"]) == "Puma", "Puma")
        check(what("/bin/node", ["node", "/x/@anthropic-ai/claude-code/cli.js"]) == nil, "Claude Code from npm is hidden")
        check(S.describe(path: "/opt/homebrew/bin/postgres", args: [])?.service == true, "Postgres is a service")
        check(what("/private/var/folders/x/go-build12/b001/exe/shop", ["shop"]) == "Go", "go run")

        func c(_ pid: Int32, _ ppid: Int32, _ start: UInt64, _ ports: [Int], address: String? = nil) -> S.Candidate {
            S.Candidate(pid: pid, ppid: ppid, start: start, path: "/bin/node", args: ["node", "x.js"], cwd: "/Users/me/code/shop",
                        sockets: ports.map { .init(port: $0, address: address) })
        }
        let shared = S.servers(from: [c(11, 10, 200, [3000]), c(10, 1, 100, [3000]), c(12, 10, 201, [3000])])
        check(shared.count == 1 && shared.first?.pid == 10, "workers fold into their parent")
        let debug = S.servers(from: [c(10, 1, 100, [3000, 9229])])
        check(debug.map(\.port) == [3000], "Node's debugger is left out")
        check(S.servers(from: [c(10, 1, 100, [3000], address: "192.168.1.4")]).first?.url == "http://192.168.1.4:3000", "one address only")
        check(S.servers(from: [c(10, 1, 100, [3000])]).first?.url == "http://localhost:3000", "localhost address")

        // The same port on two addresses is two servers.
        func at(_ pid: Int32, _ bound: String, path: String = "/bin/node", args: [String] = ["node", "x.js"], ports: [Int] = [3000]) -> S.Candidate {
            S.Candidate(pid: pid, ppid: 1, start: UInt64(pid), path: path, args: args, cwd: "/Users/me/code/shop", sockets: ports.map { .init(port: $0, address: nil, bound: bound) })
        }
        func urls(_ list: [S.Candidate]) -> [String] { S.servers(from: list).sorted { $0.pid < $1.pid }.map(\.url) }
        check(urls([at(1, "127.0.0.1"), at(2, "::1")]) == ["http://127.0.0.1:3000", "http://[::1]:3000"], "one port on two addresses")
        check(urls([at(1, "::"), at(2, "127.0.0.1")]) == ["http://[::1]:3000", "http://127.0.0.1:3000"], "everywhere, and one address")
        check(urls([at(1, "::"), at(2, "::")]) == ["http://localhost:3000"], "a shared socket is one server")

        func tunnel(_ line: String) -> String { let t = S.tunnel(line.split(separator: " ").map(String.init)); return "\(t.host ?? "-") \(t.only)" }
        check(tunnel("ssh -fN -L 5433:db:5432 me@bastion") == "bastion true" && tunnel("ssh -L5433:db:5432 -o SessionType=none box") == "box true", "tunnels")
        check(tunnel("ssh -p 22 box") == "box false" && tunnel("ssh -N box uptime") == "box false" && tunnel("ssh -i N box") == "box false", "sessions")
        func ssh(_ line: String, _ ports: [Int] = [5433]) -> S.Server? {
            S.servers(from: [at(1, "127.0.0.1", path: "/usr/bin/ssh", args: line.split(separator: " ").map(String.init), ports: ports)]).first
        }
        check(ssh("ssh -N -L 5433:db:5432 box")?.shared == false && ssh("ssh -N -L 5433:db:5432 box")?.what == "SSH to box", "a tunnel can be stopped")
        check(ssh("ssh box")?.shared == true && ssh("ssh -N box", [5433, 5434])?.shared == true && ssh("ssh: /Users/me/.ssh/cm-box [mux]")?.shared == true, "a session can't")
        check(ssh("ssh: /Users/me/.colima/_lima/colima/ssh.sock [mux]") == nil, "Colima's connection is hidden")

        let labels = S.labels("PID\tStatus\tLabel\n71\t0\thomebrew.mxcl.postgresql@16\n-\t0\tcom.example.off\n72\t0\tapplication.com.example.app.1.2\n")
        check(labels == [71: "homebrew.mxcl.postgresql@16"], "what launchd runs")
        check(S.stopCommand("homebrew.mxcl.postgresql@16") == "brew services stop postgresql@16" && S.stopCommand("com.example.db").hasSuffix("/com.example.db"), "how to stop it")

        var raw: [UInt8] = [2, 0, 0, 0] + Array("/bin/node".utf8) + [0, 0, 0, 0] + Array("node".utf8) + [0] + Array("a b.js".utf8) + [0]
        raw += Array("SECRET=1".utf8) + [0]
        check(LocalCodeProcs.parseArguments(raw) == ["node", "a b.js"], "arguments stop before the environment")
        check(LocalCodeProcs.parseArguments([1]) == [], "short argument block")
        check(LocalCodeProcs.others().allSatisfy { $0.pid != getpid() }, "own process left out")
        check(LocalCodeProcs.cwd(getpid()) == FileManager.default.currentDirectoryPath, "reads a working folder")
    }

    private static func paths(_ check: Check) {
        check(LocalCodePath.project("/Users/me/code/shop") == "shop", "project name")
        check(LocalCodePath.project("/Users/me/code/shop/api") == "shop/api", "vague name gets its parent")
        check(LocalCodePath.project("/Users/me/code/shop/.claude/worktrees/fix-cart") == "shop/fix-cart", "worktree name")
        check(LocalCodePath.project("/") == nil && LocalCodePath.project(LocalCodePath.home) == nil, "no project at the root or home")
        check(LocalCodePath.project("/opt/homebrew/var/postgres") == nil, "no project under Homebrew")
        check(LocalCodePath.isInside("/a/b/c", "/a/b") && LocalCodePath.isInside("/a/b", "/a/b") && !LocalCodePath.isInside("/a/bc", "/a/b"), "inside a folder")

        check(LocalCodePath.short("claude/fix-the-cart-total-12", 15) == "claude/…otal-12" && LocalCodePath.short("fix", 15) == "fix", "long names")

        var saved = LocalCodeFolders.Saved()
        let access = { LocalCodeAccess(saved: saved, home: "/Users/nobody-here") }
        check(access().check("/Users/nobody-here/code/x") == .yes, "home folders are fine")
        check(access().check("/Users/nobody-here/Desktop/x") == .ask && access().check("/Users/nobody-here/documents/x") == .ask, "Desktop needs a yes")
        check(access().check("/Volumes/Disk/x") == .no, "other disks only when added")
        check(access().check("/Users/nobody-here/code/../Desktop/x") == .ask, "no way round with ..")
        saved.added = ["/Users/nobody-here/Desktop/x"]
        check(access().check("/Users/nobody-here/Desktop/x/y") == .yes && access().check("/Users/nobody-here/Desktop/z") == .ask, "only the added folder opens up")
        saved = .init(includeProtected: true)
        check(access().check("/Users/nobody-here/Downloads/x") == .yes && access().check("/Volumes/Disk/x") == .no, "the button covers the three folders")
    }

    private static func git(_ check: Check) {
        typealias Git = LocalCodeGit
        check(Git.commonDir(fromLink: "gitdir: /r/.git/worktrees/a\n", at: "/w") == "/r/.git", "worktree link")
        check(Git.commonDir(fromLink: "gitdir: ../r/.git/worktrees/a\n", at: "/x/w") == "/x/r/.git", "relative worktree link")
        check(Git.commonDir(fromLink: "gitdir: ../.git/modules/a\n", at: "/x/w") == nil, "submodule")
        check(Git.workingFolder(in: Data(#"{"type":"x","text":"say \"cwd\":\"/no\" ok"},{"cwd":"/Users/me/a \"b\"","x":1}"#.utf8)) == "/Users/me/a \"b\"", "folder in a log, not in a chat")
        check(Git.workingFolder(in: Data(#"{"cwd":"/Users/me/cut"#.utf8)) == nil, "half a line")

        let list = "worktree /r\0HEAD aa\0branch refs/heads/main\0\0worktree /w 1\0HEAD bb\0branch refs/heads/fix/cart\0locked busy\0\0worktree /w2\0HEAD cc\0detached\0prunable gone\0\0"
        let trees = Git.parseWorktrees(list, separator: "\0")
        check(trees.map(\.path) == ["/r", "/w 1", "/w2"] && trees.map(\.isMain) == [true, false, false], "worktree paths")
        check(trees[1].branch == "fix/cart" && trees[1].isLocked && trees[2].branch == nil && trees[2].isGone, "worktree notes")

        let status = "# branch.oid aa\0# branch.head main\01 .M N... 100644 100644 100644 a b my file.txt\02 R. N... 100644 100644 100644 a b R100 new name\0old name\0u UU N... 1 2 3 4 a b c both.txt\0? dir/\0"
        let s = Git.parseStatus(status)
        check(s.paths == ["my file.txt", "new name", "both.txt", "dir/"] && s.branch == "main", "status entries")
        let stamps = Git.parseStamps("200 aa\n100 bb\n")
        check(stamps.count == 2 && stamps.oldest == Date(timeIntervalSince1970: 100), "commit dates")
        let pulls = Git.parsePulls(#"[{"headRefName":"fix","headRefOid":"bb","number":7,"state":"MERGED"}]"#)
        check(pulls == [LocalCodePull(number: 7, state: "MERGED", branch: "fix", head: "bb")] && Git.parsePulls("not json") == nil, "pull requests")
    }

    private static func worktrees(_ check: Check) {
        typealias S = WorktreesStore
        let repo = LocalCodeRepo(gitDir: "/r/.git", main: "/r", defaultBranch: "main", hasRemote: true)
        var tree = LocalCodeTree(path: "/w", head: "bb", branch: "fix", checked: true, ahead: 0, inDefault: true)
        let nobody = S.Presence()
        func safe(_ t: LocalCodeTree, _ who: S.Presence? = nil) -> Bool { S.verdict(t, repo: repo, who: who ?? nobody).isSafe }
        check(safe(tree), "clean and merged is safe")
        tree.inDefault = false
        check(safe(tree), "clean and pushed is safe")
        tree.ahead = 2
        check(!safe(tree), "unpushed is not safe")
        tree.pull = LocalCodePull(number: 7, state: "MERGED", branch: "fix", head: "bb")
        check(safe(tree), "squash merged is safe")
        tree.pull?.head = "aa"
        check(!safe(tree), "commits after the merge are not safe")
        tree.pull = LocalCodePull(number: 7, state: "CLOSED", branch: "fix", head: "bb")
        check(!safe(tree), "a closed pull request is not safe")
        tree.ahead = nil
        check(!safe(tree), "no remote and not merged is not safe")
        tree.ahead = 0
        for (name, edit) in [("main folder", { $0.isMain = true }), ("locked", { $0.isLocked = true }), ("changed", { $0.changed = 1 }), ("gone", { $0.isGone = true }),
                             ("unchecked", { $0.checked = false }), ("half a rebase", { $0.operation = "rebase" }), ("no commits", { $0.head = "0000" })]
            as [(String, (inout LocalCodeTree) -> Void)] {
            var t = tree
            edit(&t)
            check(!safe(t), "\(name) is not safe")
        }
        check(!safe(tree, .init(agents: ["/w/src"])), "an agent inside is not safe")
        check(!safe(tree, .init(others: [("/w", "zsh")])), "a terminal inside is not safe")
        check(safe(tree, .init(agents: ["/r"], others: [("/w2", "zsh")])), "others elsewhere don't matter")
        func kept(_ branch: String?, _ why: String) -> String {
            S.kept(.init(path: "/w", repo: "r", main: "/r", gitDir: "", name: "w", branch: branch, head: "bb", isMain: false, agent: false, verdict: .safe(why)))
        }
        check(kept("fix", "#7 merged") == "Its branch is still there." && kept(nil, "in main") == "Its commits are in main."
              && kept(nil, "pushed, not merged") == "Its commits are on the remote.", "where the work is afterwards")
        check(S.isRemade("node_modules/") && S.isRemade("app/dist/x.js") && S.isRemade("a/b.pyc") && S.isRemade(".claude/settings.local.json"), "remade files")
        check(!S.isRemade(".env") && !S.isRemade("data/") && !S.isRemade("config/settings.local.json"), "files that matter")
        check(["out/results.csv", "logs/", "logs/train.log", "build/", "vendor/", "coverage/", ".vercel/"].allSatisfy { !S.isRemade($0) }, "folders that may hold results")
    }

    /// `onlyHere` on a throwaway repository, since what git lists decides what gets deleted.
    private static func ignored(_ check: Check) {
        let fm = FileManager.default, root = fm.temporaryDirectory.appendingPathComponent("glass-localcode-\(UUID().uuidString)").path
        defer { try? fm.removeItem(atPath: root) }
        func write(_ path: String, _ text: String = "x") {
            try? fm.createDirectory(atPath: ("\(root)/\(path)" as NSString).deletingLastPathComponent, withIntermediateDirectories: true)
            try? Data(text.utf8).write(to: URL(fileURLWithPath: "\(root)/\(path)"))
        }
        func wait<T>(_ work: @escaping () async -> T) -> T? {
            nonisolated(unsafe) let work = work
            nonisolated(unsafe) var result: T?
            let done = DispatchSemaphore(value: 0)
            Task.detached { result = await work(); done.signal() }
            done.wait()
            return result
        }
        write("w/.gitignore", ".env*\nout/\nlogs/\nnode_modules/\ntarget/\ndist/\n")
        guard let git = wait({ await LocalCodeGit.git() }) ?? nil, wait({ await Shell.run(git, ["init", "-q", "\(root)/w"]) })??.ok == true else { return }
        func kept(_ path: String) -> String? {
            write("w/\(path)")
            defer { try? fm.removeItem(atPath: "\(root)/w/\(path)") }
            return wait { await WorktreesStore.onlyHere(git, tree: "\(root)/w", main: "\(root)/main") } ?? "no answer"
        }
        write("main/.env")
        write("w/target/CACHEDIR.TAG")
        for path in ["node_modules/a/index.js", "target/debug/app", "dist/app.js", ".env"] { check(kept(path) == nil, "\(path) is made again or a copy") }
        check(kept("out/results.csv") == "own files in out" && kept("logs/train.jsonl") == "own files in logs", "results are kept")
        check(kept("node_modules/.env.local") == "has its own .env.local" && kept(".env.local") == "has its own .env.local", "keys are kept")
        // Changes in files git was told to overlook. `git status` says nothing about them.
        func ran(_ args: String...) -> Bool { wait { await Shell.run(git, ["-C", "\(root)/w"] + args) }??.ok == true }
        func overlooked() -> String? { wait { await WorktreesStore.onlyHere(git, tree: "\(root)/w", main: "\(root)/main") } ?? "no answer" }
        for (mark, file) in [("skip-worktree", "app.config"), ("assume-unchanged", "app.config"), ("skip-worktree", "\u{301}odd")] {
            write("main/\(file)")
            write("w/\(file)")
            check(ran("add", file) && ran("update-index", "--\(mark)", file), "\(mark) is set")
            check(overlooked() == nil, "\(mark): the same as in the main folder")
            write("w/\(file)", "mine")
            check(overlooked() == "has its own \(file)", "\(mark): a hidden change in \(file) is kept")
            try? fm.removeItem(atPath: "\(root)/w/\(file)")
            check(overlooked() == nil, "\(mark): a file that isn't here isn't lost")
            check(ran("update-index", "--no-\(mark)", file), "\(mark) is cleared")
        }
    }

    private static func unpushed(_ check: Check) {
        let old = Date(timeIntervalSince1970: 100), new = Date(timeIntervalSince1970: 900)
        func repo(_ name: String, remote: Bool = true, _ trees: [LocalCodeTree]) -> LocalCodeRepo {
            LocalCodeRepo(gitDir: "/\(name)/.git", main: "/\(name)", defaultBranch: "main", hasRemote: remote, trees: trees)
        }
        func tree(_ name: String) -> LocalCodeTree { LocalCodeTree(path: "/\(name)", head: "aa", branch: "main", isMain: true, checked: true, ahead: 0, hasUpstream: true, inDefault: true) }
        var changed = tree("a"), ahead = tree("b"), local = tree("d"), unchecked = tree("e"), loose = tree("f"), empty = tree("g")
        changed.changed = 3; changed.changedSince = new
        ahead.ahead = 2; ahead.aheadSince = old
        local.ahead = nil; local.hasUpstream = false
        unchecked.checked = false; unchecked.changed = 1
        loose.branch = "idea"; loose.hasUpstream = false; loose.inDefault = false
        empty.head = "0000"
        let rows = UnpushedStore.rows(from: [repo("a", [changed]), repo("b", [ahead]), repo("c", [tree("c")]), repo("d", remote: false, [local]), repo("e", [unchecked]),
                                             repo("f", [loose]), repo("g", remote: false, [empty])])
        check(rows.map(\.title) == ["b", "a", "d", "f", "g"], "oldest first, pushed and unchecked left out")
        check(rows.map(\.detail) == ["2 to push", "3 changed", "only on this Mac", "no upstream", "no commits yet"], "reasons")
        var stray = repo("h", [tree("h")])
        stray.strayCommits = 4; stray.strayBranches = 2; stray.straySince = old
        check(UnpushedStore.rows(from: [stray]).first?.detail == "4 on 2 other branches", "other branches")
        check(LocalCodeScan(repos: [], failed: ["x"]).missing == nil && LocalCodeScan(repos: [], failed: ["x"]).caveat != nil, "a failure is said, not hidden")
        check(LocalCodeScan().unseen == 0 && LocalCodeScan(repos: [repo("a", [])], skipped: 2, elsewhere: 1).unseen == 3, "folders not looked at")
        check(LocalCodeScan(repos: [repo("a", [])], elsewhere: 1).leftOut == "1 folder on other disks or in iCloud not checked", "and where they are")
        check(LocalCodeScan(skipped: 2).missing == .ask && LocalCodeScan(gitMissing: true).missing == .git, "what's missing")
    }

    private static func containers(_ check: Check) {
        typealias S = ContainersStore
        let ps = """
        {"Command":"\\"/docker-entrypoint.…\\"","CreatedAt":"2026-03-10 00:15:05 +0100 CET","ID":"a762a2b37a1d","Image":"nginx","Labels":"maintainer=NGINX,com.docker.compose.project=shop","LocalVolumes":"0","Mounts":"","Names":"shop-web-1","Networks":"bridge","Ports":"0.0.0.0:8080-\\u003e80/tcp, [::]:8080-\\u003e80/tcp, 443/tcp","RunningFor":"4 seconds ago","Size":"0B","State":"running","Status":"Up 3 hours (healthy)"}
        {"ID":"b1","Image":"worker","Labels":"","Names":"worker","Ports":"","State":"running","HealthStatus":"unhealthy","Status":"Up About a minute (unhealthy)"}
        {"ID":"c1","Image":"job","Labels":"","Names":"job","Ports":"","State":"exited","HealthStatus":"","Status":"Exited (1) 2 weeks ago"}
        {"ID":"d1","Image":"db","Labels":"","Names":"db","Ports":"","State":"exited","HealthStatus":"","Status":"Exited (137) 5 minutes ago"}
        garbage
        """
        var list = S.parse(ps)
        check(list.count == 4 && list[0].ports == [.init(host: 8080, inside: 80)] && list[0].health == "healthy" && list[0].project == "shop", "container fields")
        check(list.map(\.summary) == ["up 3h", "unhealthy", "failed (1) 2w ago", "stopped 5m ago"], "container words")
        check(S.sorted(list).map(\.name) == ["worker", "shop-web-1", "job", "db"], "trouble first")
        check(S.Container.age("Up About an hour") == "1h" && S.Container.age("Up Less than a second") == "1s" && S.Container.age("Created") == nil, "ages")
        check(S.ports("0.0.0.0:9000-9002->9000-9002/tcp, :::53->53/udp, 127.0.0.1:15432->5432/tcp").map(\.host) == [9000, 9001, 9002, 15432], "port ranges, pages first")
        S.add(stats: #"{"BlockIO":"0B / 13.3kB","CPUPerc":"0.03%","Container":"nginx","ID":"a762a2b37a1d","MemPerc":"0.24%","MemUsage":"2.352MiB / 982.5MiB","Name":"nginx","NetIO":"539kB / 606kB","PIDs":"2"}"#, to: &list)
        check(list[0].cpu == "0.03%" && list[0].memory == "2.352MiB" && list[1].cpu == nil, "container stats")
        func problem(_ err: String) -> S.State { S.problem(.init(status: 1, out: "", err: err)) }
        check(problem("Cannot connect to the Docker daemon at unix:///var/run/docker.sock. Is the docker daemon running?") == .notRunning, "daemon off")
        check(problem("failed to connect to the docker API at unix:///x.sock; check if the path is correct and if the daemon is running: dial unix") == .notRunning, "daemon off, newer words")
        check(problem("permission denied while trying to connect") != .notRunning && problem("odd") == .failed("odd"), "other problems")
        func context(_ host: String) -> String? { S.parseContext(#"[{"Name":"x","Endpoints":{"docker":{"Host":"\#(host)","SkipTLSVerify":false}}}]"#)?.host }
        check(context("unix:///var/run/docker.sock") == nil && context("ssh://me@box.example") == "box.example" && context("tcp://127.0.0.1:2375") == nil, "where Docker runs")
        check(S.on("prod") == ["--context", "prod"] && S.on(nil).isEmpty, "commands name the context")
    }

    private static func commands(_ check: Check) {
        typealias S = MyCommandStore
        let now = Date()
        func read(_ status: Int32, _ out: String, _ err: String = "", timedOut: Bool = false, alert: String = "") -> S.Result {
            S.read(.init(status: status, out: out, err: err, timedOut: timedOut), alert: alert, at: now)
        }
        check(read(0, "\n 42 \na\nb\nc\nd\n") == S.Result(hero: "42", rest: ["b", "c", "d"], at: now), "first line and last lines")
        check(read(2, "x", "a\nbad flag") == S.Result(hero: "", rest: ["a", "bad flag"], problem: "Exit 2", at: now), "exit code")
        check(read(15, "", timedOut: true).problem == "Stopped after 30 s", "timeout")
        check(read(0, "").problem == nil && read(0, "").hero.isEmpty, "no output")
        check(read(0, "All DOWN", alert: "down").alert && !read(0, "up", alert: "down").alert && !read(0, "x", alert: " ").alert, "alert text")
        check(S.lines("\u{1B}[1;32mok\u{1B}[0m\n10%\r55%\r100%\n\u{1B}]0;title\u{07}x\r\n") == ["ok", "100%", "x"], "terminal codes")
        check(S.read(nil, alert: "", at: now).problem != nil, "no shell")
        let good = read(0, "4"), failed = read(1, "")
        check(S.stillShown(good, after: failed) == good && S.stillShown(good, after: good) == nil && S.stillShown(nil, after: failed) == nil, "a failure keeps the last value")
        check(S.stillShown(good, after: read(1, "down", alert: "down")) == nil, "unless it's the news")
        check(S.sample.interval == 300 && MyCommandWidget.sample.setup.isEmpty == false, "sample command")
        check(MyCommandPresets.count == 5, "five presets")
    }

    private static func buttons(_ check: Check) {
        typealias S = ActionButtonsStore
        check(S.address("example.com/a")?.absoluteString == "https://example.com/a", "address without https")
        check(S.address("localhost:3000")?.absoluteString == "http://localhost:3000", "local address")
        check(S.address("raycast://x/y") != nil && S.address("mailto:a@example.com") != nil, "app links")
        check(["file:///etc/hosts", "javascript:alert(1)", "data:text/html,x", "two words", "word", ""].allSatisfy { S.address($0) == nil }, "refused addresses")
        let now = Date()
        check(!S.isAnswer(asked: now, at: now.addingTimeInterval(0.2)) && S.isAnswer(asked: now, at: now.addingTimeInterval(2)) && !S.isAnswer(asked: nil, at: now), "a double-click isn't a yes")
        let list = S.parseShortcuts("Morning (light) (0A1B2C3D-0000-4000-8000-00000000000A)\nNo id\n")
        check(list == [.init(name: "Morning (light)", id: "0A1B2C3D-0000-4000-8000-00000000000A")], "shortcut list")
        check(S.problem(.init(status: 0, out: "", err: "")) == nil && S.problem(.init(status: 1, out: "", err: "a\nb\n")) == "Exit 1: b", "button result")
        check(ActionButtonsSymbols.list.count == 24 && ActionButtonsSymbols.list.allSatisfy { NSImage(systemSymbolName: $0, accessibilityDescription: nil) != nil }, "every symbol exists")
    }
}
#endif
