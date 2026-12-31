#if DEBUG
import Foundation

/// Checks of the code every widget shares, on made-up data. Run with `--selftest`.
enum SharedSelfTest {
    static func run() -> [String] {
        var failures: [String] = []
        func expect(_ ok: Bool, _ what: String) { if !ok { failures.append(what) } }

        // A key must only ever go to the server that was typed.
        let servers: [(String?, String?)] = [
            (nil, "https://cloud.example.com"), ("  ", "https://cloud.example.com"),
            ("my.example.com", "https://my.example.com"), ("my.example.com:3000", "https://my.example.com:3000"),
            ("https://My.Example.com/path", "https://my.example.com"), ("localhost:3000", "http://localhost:3000"),
            ("http://127.0.0.1:3000", "http://127.0.0.1:3000"), ("http://my.example.com", nil),
            ("my.example.com, prod", nil), ("my example.com", nil), ("ftp://my.example.com", nil), ("https://user:pw@my.example.com", nil),
        ]
        for (typed, wanted) in servers { expect(Secrets.server(typed, fallback: "cloud.example.com") == wanted, "server: \(typed ?? "nothing")") }

        expect(ConfirmChip.pause >= 0.6, "confirm: a double-click can't answer")

        // Commands: exit codes, both ends of long output, and nothing left running after a timeout.
        func sh(_ script: String, timeout: TimeInterval = 10, limit: Int = 1 << 20, keepEnd: Bool = false) -> Shell.Output? {
            let done = DispatchSemaphore(value: 0)
            var result: Shell.Output?
            Task.detached { result = await Shell.run("/bin/sh", ["-c", script], timeout: timeout, limit: limit, keepEnd: keepEnd); done.signal() }
            done.wait()
            return result
        }
        expect(sh("echo hi; exit 3").map { $0.status == 3 && $0.out == "hi\n" } == true, "shell: status and output")
        let first = sh("seq 1 5000 >&2", limit: 1000), last = sh("seq 1 5000 >&2", limit: 1000, keepEnd: true)
        expect(first?.err.hasPrefix("1\n2\n") == true && first?.err.utf8.count == 1000, "shell: keeps the start")
        expect(last?.err.hasSuffix("4999\n5000\n") == true && last?.err.utf8.count == 1000, "shell: keeps the end")
        // The child ignores the polite signal, so only the group's end stops it.
        // This run's own number, so two runs at once don't find each other's.
        let nap = "31.\(getpid())"
        let stuck = sh("(trap '' TERM; exec sleep \(nap)) | cat", timeout: 1)
        expect(stuck?.timedOut == true, "shell: timed out")
        let left = sh("pgrep -f '[s]leep \(nap)$' | wc -l")
        expect(left?.out.trimmingCharacters(in: .whitespacesAndNewlines) == "0", "shell: nothing left running")
        return failures
    }
}
#endif
