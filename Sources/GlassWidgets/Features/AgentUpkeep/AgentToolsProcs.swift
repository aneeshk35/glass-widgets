import AppKit
import Darwin

/// Processes on this Mac, told apart by pid and start time, since macOS reuses pids.
struct AgentToolsProc: Equatable {
    struct ID: Hashable, Codable { var pid: Int32; var start: UInt64 }

    var id: ID
    var parent: Int32
    var user: UInt32
    var name: String

    var mine: Bool { user == getuid() }
    var started: Date { Date(timeIntervalSince1970: Double(id.start) / 1_000_000) }

    static func info(_ pid: Int32) -> AgentToolsProc? {
        var b = proc_bsdinfo()
        let size = Int32(MemoryLayout<proc_bsdinfo>.size)
        guard proc_pidinfo(pid, PROC_PIDTBSDINFO, 0, &b, size) == size else { return nil }
        let long = text(&b.pbi_name)
        return AgentToolsProc(id: ID(pid: pid, start: b.pbi_start_tvsec * 1_000_000 + b.pbi_start_tvusec), parent: Int32(b.pbi_ppid), user: b.pbi_uid,
                              name: long.isEmpty ? text(&b.pbi_comm) : long)
    }

    /// Every process of this user. Other people's and most of the system's aren't readable anyway.
    static func all() -> [AgentToolsProc] {
        let count = proc_listallpids(nil, 0)
        guard count > 0 else { return [] }
        var pids = [Int32](repeating: 0, count: Int(count) + 64)
        let n = proc_listallpids(&pids, Int32(pids.count * MemoryLayout<Int32>.size))
        guard n > 0 else { return [] }
        return pids.prefix(Int(n)).compactMap { $0 > 1 ? info($0) : nil }.filter(\.mine)
    }

    static func path(_ pid: Int32) -> String {
        var buffer = [CChar](repeating: 0, count: 4 * Int(MAXPATHLEN))
        return proc_pidpath(pid, &buffer, UInt32(buffer.count)) > 0 ? String(cString: buffer) : ""
    }

    /// CPU time so far in nanoseconds, and memory the way Activity Monitor counts it.
    static func usage(_ pid: Int32) -> (cpu: UInt64, memory: UInt64)? {
        var r = rusage_info_v4()
        let ok = withUnsafeMutablePointer(to: &r) {
            $0.withMemoryRebound(to: rusage_info_t?.self, capacity: 1) { proc_pid_rusage(pid, RUSAGE_INFO_V4, $0) }
        }
        guard ok == 0 else { return nil }
        let ticks = r.ri_user_time &+ r.ri_system_time
        return (ticks / UInt64(timebase.denom) * UInt64(timebase.numer) + ticks % UInt64(timebase.denom) * UInt64(timebase.numer) / UInt64(timebase.denom),
                r.ri_phys_footprint)
    }

    /// What the whole Mac uses: processor time so far in core seconds, and memory the way Activity Monitor counts it.
    static func everything() -> (cpu: Double, memory: UInt64)? {
        var load = host_cpu_load_info(), vm = vm_statistics64(), page = vm_size_t()
        let host = mach_host_self()
        defer { mach_port_deallocate(mach_task_self_, host) }
        func ask<T>(_ value: inout T, _ call: (host_info64_t, UnsafeMutablePointer<mach_msg_type_number_t>) -> kern_return_t) -> Bool {
            let words = MemoryLayout<T>.size / MemoryLayout<integer_t>.size
            var count = mach_msg_type_number_t(words)
            return withUnsafeMutablePointer(to: &value) { $0.withMemoryRebound(to: integer_t.self, capacity: words) { call($0, &count) } } == KERN_SUCCESS
        }
        guard ask(&load, { host_statistics(host, HOST_CPU_LOAD_INFO, $0, $1) }), ask(&vm, { host_statistics64(host, HOST_VM_INFO64, $0, $1) }),
              host_page_size(host, &page) == KERN_SUCCESS else { return nil }
        // user, system, idle, nice, in hundredths of a second
        let ticks = load.cpu_ticks
        let pages = Int64(vm.internal_page_count) - Int64(vm.purgeable_count) + Int64(vm.wire_count) + Int64(vm.compressor_page_count)
        return ((Double(ticks.0) + Double(ticks.1) + Double(ticks.3)) / Double(sysconf(_SC_CLK_TCK)), UInt64(max(pages, 0)) * UInt64(page))
    }

    private static let timebase: mach_timebase_info_data_t = {
        var t = mach_timebase_info_data_t()
        mach_timebase_info(&t)
        return t
    }()

    /// The folder it runs in.
    static func folder(_ pid: Int32) -> String {
        var v = proc_vnodepathinfo()
        let size = Int32(MemoryLayout<proc_vnodepathinfo>.size)
        guard proc_pidinfo(pid, PROC_PIDVNODEPATHINFO, 0, &v, size) == size else { return "" }
        return text(&v.pvi_cdir.vip_path)
    }

    private static func text<T>(_ tuple: inout T) -> String {
        withUnsafeBytes(of: &tuple) { String(decoding: $0.prefix { $0 != 0 }, as: UTF8.self) }
    }

    private static let runners: Set<String> = ["node", "bun", "deno", "python", "python3", "Python", "ruby", "java", "uv", "npm", "npx"]

    /// "vite" rather than "node": the script a runner was given. Only file names are used, never
    /// other arguments, which can hold keys.
    static func label(_ pid: Int32, name: String) -> String {
        guard runners.contains(name) || name.hasPrefix("python3.") else { return name }
        return script(arguments(pid)) ?? name
    }

    static func script(_ arguments: [String]) -> String? {
        var i = 1
        while i < arguments.count {
            let a = arguments[i]
            if a == "-m", i + 1 < arguments.count { return arguments[i + 1] }
            let file = (a as NSString).lastPathComponent
            let isScript = ["js", "mjs", "cjs", "ts", "py", "rb", "jar"].contains((file as NSString).pathExtension)
            if !a.hasPrefix("-"), !a.contains("://"), isScript || a.contains("/bin/") || a.contains("/.bin/") {
                let base = (file as NSString).deletingPathExtension
                guard ["index", "cli", "main", "server", "app", "__main__", "start"].contains(base) else { return isScript ? base : file }
                // "…/some-package/dist/index.js" says more as "some-package".
                let parts = a.split(separator: "/").dropLast().map(String.init)
                return parts.last { !["dist", "bin", "build", "lib", "src", "out", "cli"].contains($0) } ?? file
            }
            i += 1
        }
        return nil
    }

    private static func arguments(_ pid: Int32) -> [String] {
        var mib = [CTL_KERN, KERN_PROCARGS2, pid]
        var size = 0
        guard sysctl(&mib, 3, nil, &size, nil, 0) == 0, size > 4 else { return [] }
        var buffer = [UInt8](repeating: 0, count: size)
        guard sysctl(&mib, 3, &buffer, &size, nil, 0) == 0, size > 4 else { return [] }
        let count = Int(buffer.withUnsafeBytes { $0.loadUnaligned(as: Int32.self) })
        // The program's path, padding, then the arguments. What follows (the environment) isn't touched.
        var i = 4
        while i < size, buffer[i] != 0 { i += 1 }
        while i < size, buffer[i] == 0 { i += 1 }
        var out: [String] = []
        while i < size, out.count < min(count, 12) {
            let end = buffer[i..<size].firstIndex(of: 0) ?? size
            out.append(String(decoding: buffer[i..<end], as: UTF8.self))
            i = end + 1
        }
        return out
    }

    // MARK: Safety

    private static let systemPaths = ["/System/", "/usr/libexec/", "/usr/sbin/", "/sbin/", "/Library/Apple/"]
    private static let systemNames: Set<String> = ["launchd", "kernel_task", "WindowServer", "loginwindow", "Finder", "Dock", "SystemUIServer", "ControlCenter",
                                                   "WindowManager", "Spotlight", "NotificationCenter", "cfprefsd", "coreaudiod", "UserEventAgent"]

    /// Part of macOS, or this app: never offered for quitting.
    static func isProtected(pid: Int32, name: String, path: String) -> Bool {
        if pid <= 1 || pid == getpid() || path.isEmpty || systemNames.contains(name) { return true }
        if let own = Bundle.main.executablePath, path == own { return true }
        // Apps that come with macOS, like Safari and Mail, are fine to quit.
        if path.contains("/System/Applications/") { return false }
        return systemPaths.contains { path.hasPrefix($0) }
    }

    /// Asks a process to quit (SIGTERM), only if it's still exactly the one that was shown.
    static func quit(_ id: ID, path: String, parent: Int32? = nil) -> Bool {
        guard let now = info(id.pid), now.id == id, now.mine, !path.isEmpty, self.path(id.pid) == path,
              !isProtected(pid: id.pid, name: now.name, path: path), parent == nil || now.parent == parent else { return false }
        return kill(id.pid, SIGTERM) == 0
    }

    static func isAlive(_ id: ID) -> Bool { info(id.pid)?.id == id }
}
