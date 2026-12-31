#if DEBUG
import Foundation

/// Checks this folder's parsers and rules on made-up data. Files are only written, and only deleted,
/// in a new temporary folder.
enum ServersSelfTest {
    private(set) static var checks = 0

    static func run() -> [String] {
        var failures: [String] = []
        checks = 0
        func expect(_ ok: Bool, _ name: String) { checks += 1; if !ok { failures.append(name) } }
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("glass-servers-\(UUID().uuidString)").resolvingSymlinksInPath()
        defer { try? FileManager.default.removeItem(at: root) }
        func write(_ path: String, _ text: String) {
            let url = root.appendingPathComponent(path)
            try? FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try? Data(text.utf8).write(to: url)
        }
        cloud(root.path, write, expect)
        remote(root.path, write, expect)
        connection(expect)
        disk(root, write, expect)
        return failures
    }

    // MARK: Cloud

    private static func cloud(_ home: String, _ write: (String, String) -> Void, _ expect: (Bool, String) -> Void) {
        let empty = CloudContextFiles.read(home: home, awsProfile: "default")
        expect(empty == CloudContextInfo(), "cloud: nothing installed")

        write(".aws/config", "[default]\nregion = us-east-1\nsso_session = corp\naws_secret_access_key = NOPE\n[profile old-prod]\nsso_start_url=https://old.example/start\n[profile plain]\nregion=eu-west-1\n[sso-session corp]\nsso_start_url = https://corp.example/start#/\n")
        write(".aws/credentials", "[default]\naws_secret_access_key = NOPE\n")
        write(".aws/sso/cache/a.json", #"{"startUrl":"https://corp.example/start","accessToken":"NOPE","expiresAt":"2030-01-01T10:00:00Z","refreshToken":"NOPE"}"#)
        write(".aws/sso/cache/b.json", #"{"startUrl":"https://old.example/start","accessToken":"NOPE","expiresAt":"2020-01-01T10:00:00UTC"}"#)
        write(".aws/sso/cache/botocore-client-id.json", #"{"clientId":"x","clientSecret":"NOPE","expiresAt":"2031-01-01T10:00:00Z"}"#)
        write(".config/gcloud/active_config", "work\n")
        write(".config/gcloud/configurations/config_work", "[core]\naccount = someone@example.com\nproject = acme-prod\n\n[compute]\nzone = a\n")
        write(".kube/config", "apiVersion: v1\nclusters: []\ncontexts:\n- context:\n    cluster: x\n  name: current-context: no\ncurrent-context: \"staging-eu\"\nusers:\n- name: a\n  user:\n    token: NOPE\n")
        let end = DateText.parse("2030-01-01T10:00:00Z")!
        var info = CloudContextFiles.read(home: home, awsProfile: "default")
        expect(info.aws?.session == .renewing(end), "cloud: session of the default profile")
        expect(info.aws?.profiles == ["default", "old-prod", "plain"], "cloud: profiles")
        expect(info.gcloud == .init(configuration: "work", project: "acme-prod"), "cloud: gcloud")
        expect(info.kube?.context == "staging-eu", "cloud: kube")
        expect(!"\(info)".contains("NOPE"), "cloud: a secret got through")
        let lines = info.lines(at: Date())
        expect(lines.map(\.id) == ["kube", "aws", "gcloud"] && lines.map(\.production) == [false, false, true], "cloud: which line is production")

        info = CloudContextFiles.read(home: home, awsProfile: "old-prod")
        expect(info.aws?.profile == "old-prod" && info.lines(at: Date())[1].detail == "AWS, signed out", "cloud: ended session")
        info = CloudContextFiles.read(home: home, awsProfile: "plain")
        expect(info.aws?.session == CloudContextInfo.Session.none, "cloud: profile without sign-on")
        info = CloudContextFiles.read(home: home, awsProfile: "gone")
        expect(info.aws?.profile == "default", "cloud: missing profile falls back")
        let soon = CloudContextInfo(aws: .init(profile: "a", profiles: ["a"], session: .until(Date().addingTimeInterval(300)))).lines(at: Date())
        expect(soon.first?.detailAlert == true, "cloud: ends soon")

        // Settings in the shell's start-up files win.
        write("other/kube.yaml", "current-context: prod\n")
        let shell = CloudContextShell.parse("hello\n__GLASS__acme-prod__GLASS__\(home)/none:\(home)/other/kube.yaml__GLASS____GLASS__\nbye")
        expect(shell == .init(awsProfile: "acme-prod", kubeConfig: "\(home)/none:\(home)/other/kube.yaml"), "cloud: shell settings")
        expect(CloudContextShell.parse("no answer") == nil, "cloud: silent shell")
        info = CloudContextFiles.read(home: home, awsProfile: "default", shell: shell ?? .init())
        expect(info.aws?.profile == "acme-prod" && info.kube?.context == "prod" && info.gcloud?.configuration == "work", "cloud: the shell's choice")
        expect(CloudContextFiles.read(home: home, awsProfile: "plain", shell: shell ?? .init()).aws?.profile == "plain", "cloud: a picked profile stays")
        expect(CloudContextShell(kubeConfig: "~/Documents/k:/Volumes/x/k:relative:~/k").kubeFiles(home: "/Users/nobody-here") == ["/Users/nobody-here/k"], "cloud: guarded folders")

        let before = CloudContextFiles.stamp(home: home)
        expect(before == CloudContextFiles.stamp(home: home), "cloud: stamp is steady")
        write(".kube/config", "current-context: other\n")
        expect(before != CloudContextFiles.stamp(home: home), "cloud: stamp notices a change")
        expect(CloudContextFiles.context(inLine: "current-context: a # b\n") == "a", "cloud: kube comment")
        expect(CloudContextFiles.context(inLine: "current-context: \"\"\n") == "", "cloud: kube empty")
        expect(CloudContextFiles.context(inLine: "  current-context: a\n") == nil, "cloud: kube nested")
        for name in ["prod", "acme-prod-eu", "PRODUCTION", "acmeprod", "acme-prd"] { expect(CloudContextInfo.isProduction(name), "cloud: \(name) is production") }
        for name in ["dev", "nonprod", "pre-prod", "products-dev", "staging"] { expect(!CloudContextInfo.isProduction(name), "cloud: \(name) isn't production") }
        expect(CloudContextInfo.shortContext("arn:aws:eks:us-east-1:123456789012:cluster/web") == "web", "cloud: Amazon context")
        expect(CloudContextInfo.shortContext("gke_acme_us-east1-b_main_1") == "main_1", "cloud: Google context")
    }

    // MARK: Remote box

    private static func remote(_ home: String, _ write: (String, String) -> Void, _ expect: (Bool, String) -> Void) {
        for host in ["gpu", "me@gpu", "gpu.lab.edu", "10.0.0.2", "me@gpu:2222", "fe80::1", "a_b-c"] { expect(RemoteBoxSSH.isValid(host), "ssh: \(host) is fine") }
        for host in ["", "-oProxyCommand=x", "me@-x", "-me@x", "a b", "a;b", "$(x)", "a@b@c", "@a", "a@", "a:", "a:99999", ":22", "a/b", "a\nb", "ssh://a", "é"] {
            expect(!RemoteBoxSSH.isValid(host), "ssh: \(host.debugDescription) must be refused")
        }
        expect(RemoteBoxSSH.address("me@gpu:2222") == ["-p", "2222", "--", "me@gpu"], "ssh: port")
        expect(RemoteBoxSSH.address("fe80::1") == ["--", "fe80::1"], "ssh: IPv6")
        expect(RemoteBoxSSH.shortName("me@gpu1.lab.edu:22") == "gpu1" && RemoteBoxSSH.shortName("10.0.0.2") == "10.0.0.2", "ssh: short names")
        expect(RemoteBoxSSH.options("gpu").contains("BatchMode=yes") && RemoteBoxSSH.options("gpu").contains("ConnectTimeout=5"), "ssh: options")
        expect(!RemoteBoxSSH.options("gpu").contains { $0.contains("StrictHostKeyChecking") }, "ssh: host key checking stays as it is")

        write(".ssh/config", "# mine\nHost gpu lab-*  # note\n  HostName 10.0.0.2\nHost=\"two\"\nMatch host x\nInclude more/*.conf\nHOST * !no\nHost gpu -bad\n")
        write(".ssh/more/a.conf", "Host three\nInclude ../config\n")
        expect(RemoteBoxSSH.configHosts(home: home) == ["gpu", "two", "three"], "ssh: names in the config")

        let full = """
        Welcome to gpu
        @@glass gpu
        NVIDIA A100-SXM4-80GB, 97, 61440, 81920, 64
        NVIDIA A100-SXM4-80GB, 3, 1024, 81920, 41
        @@glass load
        6.42 5.10 4.00 3/1200 9999
        @@glass cores
        64
        @@glass memory
                       total        used        free      shared  buff/cache   available
        Mem:     270000000000 90000000000 10000000000 1000000 170000000000 170000000000
        Swap:    0 0 0
        @@glass disk
        Filesystem     1024-blocks      Used Available Capacity Mounted on
        /dev/nvme0n1p2   100000000  40000000  60000000      40% /
        /dev/md0        1000000000 930000000  70000000      93% /home dir
        @@glass end
        """
        let now = Date(), putOff = RemoteBoxStore.Box(nextTry: now + 300)
        expect(!RemoteBoxStore.isDue(putOff, clicked: false, now: now) && RemoteBoxStore.isDue(nil, clicked: false, now: now), "ssh: waits after a failure")
        expect(RemoteBoxStore.isDue(putOff, clicked: true, now: now), "ssh: Try again always tries")
        let r = RemoteBoxReading(output: full)
        expect(r?.gpus.count == 2 && r?.gpuLoad == 0.5 && r?.gpus.first?.temperature == 64, "ssh: GPUs")
        expect(r?.gpuMemory?.used == 62464 && r?.gpuMemory?.total == 163840, "ssh: GPU memory")
        expect(r?.load == 6.42 && r?.cores == 64, "ssh: load")
        expect(r?.memoryUsed == 100_000_000_000, "ssh: memory leaves out caches")
        expect(r.map { abs(($0.disk ?? 0) - 0.93) < 0.0001 } ?? false, "ssh: fullest disk")
        let shared = RemoteBoxReading(output: "@@glass gpu\nNVIDIA GH200, [N/A], [N/A], [N/A], 40\n@@glass end")
        expect(shared?.gpus.count == 1 && shared?.gpuLoad == nil && shared?.gpuMemory == nil, "ssh: GPU without numbers")
        let mac = RemoteBoxReading(output: "@@glass gpu\nnone\n@@glass load\n10:31  up 3 days, 2 users, load averages: 1.52 1.61 1.70\n@@glass cores\n10\n@@glass memory\n@@glass disk\n@@glass end")
        expect(mac?.gpus.isEmpty == true && mac?.load == 1.52 && mac?.memory == nil && mac?.disk == nil, "ssh: no GPU")
        expect(RemoteBoxReading(output: "@@glass gpu\nfailed\n@@glass end")?.gpuSilent == true, "ssh: silent GPU driver")
        expect(RemoteBoxReading(output: "This account is currently not available.") == nil, "ssh: no shell")
        expect(RemoteBoxReading(output: "@@glass gpu\nnone\n") == nil, "ssh: cut off")

        func asks(_ settings: String, agent: String? = "/private/tmp/com.apple.launchd.x/Listeners") -> Bool {
            RemoteBoxSSH.asking(settings: settings, agent: agent, home: home).asks
        }
        write(".ssh/id_ed25519_sk", "x")
        expect(!asks("host gpu\nidentityfile ~/.ssh/id_ed25519\nidentityfile ~/.ssh/id_ecdsa_sk\nproxycommand none"), "ssh: plain keys don't ask")
        expect(!asks("host gpu", agent: nil), "ssh: no agent")
        expect(asks("proxycommand cloudflared access ssh --hostname gpu") && asks("identityagent ~/agent.sock") && asks("identityfile ~/.ssh/id_ed25519_sk"), "ssh: these may ask")
        expect(asks("host gpu", agent: "/Users/me/agent.sock") && !asks("identityagent none", agent: "/Users/me/agent.sock"), "ssh: which agent")
        expect(RemoteBoxSSH.asking(settings: "proxyjump a,me@b:22", agent: nil, home: home).jumps == ["a", "me@b:22"], "ssh: servers on the way")

        let messages: [(String, RemoteBoxTrouble)] = [
            ("me@gpu: Permission denied (publickey,password).", .keyNeeded), ("Host key verification failed.", .newServer),
            ("@ WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED! @\nHost key verification failed.", .changedServer),
            ("ssh: Could not resolve hostname gpu: nodename nor servname provided", .unknownName),
            ("ssh: connect to host 10.0.0.2 port 22: Connection refused", .unreachable), ("ssh: connect to host x port 22: Operation timed out", .unreachable),
        ]
        for (text, trouble) in messages { expect(RemoteBoxSSH.trouble(text) == trouble, "ssh: \(trouble)") }
    }

    // MARK: Connection

    private static func connection(_ expect: (Bool, String) -> Void) {
        func round(_ a: ConnectionRound.Result, _ b: ConnectionRound.Result, dns: ConnectionRound.Result = .ms(12), page: Bool = false) -> ConnectionRound {
            ConnectionRound(cloudflare: a, apple: b, dns: dns, signInPage: page)
        }
        func word(_ rounds: [ConnectionRound], router: Bool? = true) -> ConnectionState.Word { ConnectionState.judge(rounds, routerUp: router, vpn: false).word }
        let good = round(.ms(14), .ms(18))
        expect(word([]) == .checking, "net: nothing checked yet")
        expect(word([good]) == .good, "net: good")
        expect(word([good, round(.lost, .lost)]) == .routerOnly, "net: router only")
        expect(word([good, round(.lost, .lost)], router: false) == .offline, "net: offline")
        expect(word([round(.lost, .skipped, dns: .lost)], router: nil) == .offline, "net: offline without a router")
        expect(word([round(.ms(14), .skipped, dns: .lost)]) == .noDNS, "net: no DNS")
        expect(word([round(.ms(14), .ms(14), dns: .ms(450))]) == .slowDNS, "net: slow DNS")
        expect(word([round(.lost, .ms(5), page: true)]) == .signIn, "net: sign-in page")
        expect(word(Array(repeating: round(.ms(300), .ms(280)), count: 3)) == .slow, "net: slow")
        // One host blocked by the network isn't packet loss.
        expect(word(Array(repeating: round(.lost, .ms(20)), count: 10)) == .good, "net: 1.1.1.1 blocked")
        let patchy = Array(repeating: good, count: 8) + [round(.lost, .lost), round(.ms(1040), .ms(1090)), good]
        let s = ConnectionState.judge(patchy, routerUp: true, vpn: false)
        expect(s.word == .patchy && abs((s.loss ?? 0) - 2.0 / 11) < 0.001, "net: patchy")
        let remembered = [round(.ms(9), .ms(9), dns: .ms(40)), round(.ms(9), .ms(9), dns: .ms(0.3))]
        expect(ConnectionState.judge(remembered, routerUp: true, vpn: false).dns == 40, "net: remembered lookups don't count")

        expect(!ConnectionProbe.isSignInPage("HTTP/1.1 200 OK\r\n\r\n<HTML><BODY>Success</BODY></HTML>"), "net: Apple's page")
        expect(ConnectionProbe.isSignInPage("HTTP/1.1 302 Found\r\nLocation: http://login.example\r\n\r\n"), "net: redirect")
        expect(ConnectionProbe.isSignInPage("HTTP/1.1 200 OK\r\n\r\n<html>Welcome to Hotel Wi-Fi"), "net: other page")
        expect(!ConnectionProbe.isSignInPage("HTTP/1.1 503 Service Unavailable\r\n\r\n") && !ConnectionProbe.isSignInPage(""), "net: no proof")
        expect(ConnectionProbe.isTunnel("utun4") && !ConnectionProbe.isTunnel("en0") && !ConnectionProbe.isTunnel(nil), "net: VPN")
        let ping = ConnectionProbe.ping(id: 0x4757)
        expect(ping == [8, 0, 0xb0, 0xa7, 0x47, 0x57, 0, 1], "net: ping")
        let ip: [UInt8] = [0x45] + Array(repeating: 0, count: 19)
        let returned = ip + [11, 0, 0, 0, 0, 0, 0, 0] + ip + ping
        expect(ConnectionProbe.isReturned(returned, id: 0x4757) && !ConnectionProbe.isReturned(returned, id: 1), "net: router answered")
        expect(!ConnectionProbe.isReturned(ip + [0, 0, 0, 0, 0x47, 0x57, 0, 1], id: 0x4757) && !ConnectionProbe.isReturned([], id: 1)
               && !ConnectionProbe.isReturned(Array(returned.prefix(40)), id: 0x4757), "net: other replies")
        let json = Data(#"{"dl_throughput":312000000,"ul_throughput":24000000.5,"dl_bytes_transferred":500000000,"ul_bytes_transferred":40000000}"#.utf8)
        let speed = ConnectionStore.speed(from: json, at: Date())
        expect(speed?.down == 312_000_000 && speed?.bytes == 540_000_000, "net: speed test")
        expect(ConnectionStore.speed(from: Data("{}".utf8), at: Date()) == nil, "net: failed speed test")
    }

    // MARK: Disk

    private static func disk(_ root: URL, _ write: (String, String) -> Void, _ expect: (Bool, String) -> Void) {
        let fm = FileManager.default, home = root.path, text = String(repeating: "x", count: 100_000)
        func exists(_ path: String) -> Bool { (try? fm.attributesOfItem(atPath: "\(home)/\(path)")) != nil }
        let cache = "Library/Caches/pip"
        write("\(cache)/a/b/one", text)
        write("\(cache)/two", text)
        write("precious/keep", text)
        try? fm.linkItem(atPath: "\(home)/\(cache)/two", toPath: "\(home)/\(cache)/twin")
        try? fm.linkItem(atPath: "\(home)/precious/keep", toPath: "\(home)/\(cache)/shared")
        try? fm.createSymbolicLink(atPath: "\(home)/\(cache)/out", withDestinationPath: "\(home)/precious")
        try? fm.createSymbolicLink(atPath: "\(home)/\(cache)/a/file-out", withDestinationPath: "\(home)/precious/keep")
        write("\(cache)/locked/three", text)
        try? fm.setAttributes([.posixPermissions: 0o500], ofItemAtPath: "\(home)/\(cache)/locked")

        // Four files of 102,400 bytes on disk; the hard link is counted once.
        let size = DiskRescueFiles.size(cache, home: home, cancel: DiskRescueCancel()) ?? 0
        expect(size >= 400_000 && size < 450_000, "disk: size \(size)")
        let stopped = DiskRescueCancel()
        stopped.set()
        expect(DiskRescueFiles.size(cache, home: home, cancel: stopped) == nil, "disk: stopping")
        expect(DiskRescueFiles.size("Library/Caches/none", home: home, cancel: DiskRescueCancel()) == nil, "disk: missing folder")

        if case .done(let removed, let left) = DiskRescueFiles.empty(cache, home: home) {
            expect(left == 0 && removed == size, "disk: removed \(removed) of \(size), left \(left)")
        } else { expect(false, "disk: clearing refused") }
        expect(exists(cache) && (try? fm.contentsOfDirectory(atPath: "\(home)/\(cache)"))?.isEmpty == true, "disk: folder kept, contents gone")
        expect((try? Data(contentsOf: root.appendingPathComponent("precious/keep")).count) == 100_000, "disk: linked files must survive")

        // The folder itself, or one above it, is a link.
        write("elsewhere/pip/keep", "x")
        write("elsewhere/hub/keep", "x")
        try? fm.removeItem(atPath: "\(home)/\(cache)")
        try? fm.createSymbolicLink(atPath: "\(home)/\(cache)", withDestinationPath: "\(home)/elsewhere/pip")
        try? fm.createSymbolicLink(atPath: "\(home)/linked", withDestinationPath: "\(home)/elsewhere")
        for path in [cache, "linked/hub", "../\(root.lastPathComponent)/elsewhere/pip", "elsewhere//pip", "", "."] {
            if case .refused = DiskRescueFiles.empty(path, home: home) { expect(true, "") } else { expect(false, "disk: \(path) must be refused") }
        }
        expect(exists("elsewhere/pip/keep") && exists("elsewhere/hub/keep"), "disk: nothing behind a link was touched")

        // An immutable file can't be removed: say so.
        write("Library/Caches/Yarn/stuck", "x")
        chflags("\(home)/Library/Caches/Yarn/stuck", UInt32(UF_IMMUTABLE))
        expect({ if case .done(_, 1) = DiskRescueFiles.empty("Library/Caches/Yarn", home: home) { return true }; return false }(), "disk: reports what's left")
        chflags("\(home)/Library/Caches/Yarn/stuck", 0)

        // The list.
        for t in DiskRescueTarget.known { expect(DiskRescueFiles.isAllowed(t) == t.isClearable, "disk: \(t.id) on the list") }
        var forged = DiskRescueTarget.known[0]
        forged.path = "Documents"
        expect(!DiskRescueFiles.isAllowed(forged), "disk: a changed path is off the list")
        forged = .project("code/app")
        expect(DiskRescueFiles.isAllowed(forged), "disk: a project is on the list")
        forged.path = "code/app"
        expect(!DiskRescueFiles.isAllowed(forged), "disk: only node_modules of a project")
        expect(Set(DiskRescueTarget.known.map(\.id)).count == DiskRescueTarget.known.count, "disk: ids are unique")

        write("code/app/package.json", "{}")
        write("code/app/node_modules/left-pad/index.js", "x")
        write("code/bare/node_modules/a", "x")
        func add(_ path: String) -> String? { try? DiskRescueFiles.project(at: root.appendingPathComponent(path), home: home).get() }
        expect(add("code/app") == "code/app", "disk: adding a project")
        expect(add("code/bare") == nil && add("code") == nil, "disk: not a project")
        expect((try? DiskRescueFiles.project(at: URL(fileURLWithPath: "/usr"), home: home).get()) == nil, "disk: outside home")
        expect(DiskRescueTarget.project("Desktop/app").isInProtectedFolder && !DiskRescueTarget.project("code/app").isInProtectedFolder, "disk: guarded folders")

        // Running tools.
        func running(_ id: String, _ command: String) -> Bool {
            guard case .folder(let tools) = DiskRescueTarget.known.first(where: { $0.id == id })!.kind else { return false }
            return tools.contains { DiskRescueFiles.runs($0, in: ["/sbin/launchd", command]) }
        }
        for (id, command) in [("xcode", "/Applications/Xcode-beta 2.app/Contents/MacOS/Xcode"), ("xcode", "/usr/bin/xcodebuild build"), ("npm", "npm install left-pad"),
                              ("gradle", "/usr/bin/java -Xmx2g org.gradle.launcher.daemon.bootstrap.GradleDaemon 8.5"), ("go", "/opt/homebrew/bin/go build ./..."),
                              ("pip", "/usr/bin/python3 -m pip install x"), ("brew", "/opt/homebrew/Library/Homebrew/brew.rb install x"), ("cargo", "/x/bin/cargo build")] {
            expect(running(id, command), "disk: \(command) blocks \(id)")
        }
        for (id, command) in [("go", "/usr/bin/google go"), ("npm", "npm exec some-server"), ("xcode", "/usr/libexec/xcodefoo"), ("cargo", "vim cargo")] {
            expect(!running(id, command), "disk: \(command) doesn't block \(id)")
        }
        let id = "5E6B2B4C-3B1E-4C61-9F0E-0C1F6B8E2A11"
        let list = Data(#"{"devices":{"r1":[{"udid":"\#(id)","isAvailable":false},{"udid":"../../x","isAvailable":false}],"r2":[{"udid":"\#(id)","isAvailable":true}]}}"#.utf8)
        expect(DiskRescueFiles.unavailable(in: list) == [id], "disk: old simulators")
        expect(DiskRescueFiles.toRemove(shown: ["a", "b"], now: ["b", "c"]) == ["b"], "disk: only the simulators that were shown")
    }
}
#endif
