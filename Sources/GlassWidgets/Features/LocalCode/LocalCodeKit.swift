import Darwin
import Foundation
import SwiftUI

// Shared by the widgets in this folder: what runs on this Mac, folder names, and a paged list.

/// The user's own processes, read with libproc. Never prompts.
enum LocalCodeProcs {
    struct Proc: Equatable {
        var pid: Int32
        var ppid: Int32
        /// Microseconds since 1970. With the pid, it names one process for good.
        var start: UInt64
        var path: String
        var cwd: String

        var name: String { (path as NSString).lastPathComponent }
        var started: Date { Date(timeIntervalSince1970: Double(start) / 1e6) }
    }

    struct Socket: Equatable, Hashable {
        var port: Int
        /// nil when http://localhost reaches it, otherwise the one address it listens on.
        var address: String?
        /// As the system has it: "127.0.0.1", "0.0.0.0", "::1", "::"…
        var bound = ""
    }

    static func pids() -> [Int32] {
        let uid = getuid()
        let needed = proc_listpids(UInt32(PROC_UID_ONLY), uid, nil, 0)
        guard needed > 0 else { return [] }
        var list = [Int32](repeating: 0, count: Int(needed) / MemoryLayout<Int32>.size + 64)
        let got = proc_listpids(UInt32(PROC_UID_ONLY), uid, &list, Int32(list.count * MemoryLayout<Int32>.size))
        guard got > 0 else { return [] }
        return list.prefix(Int(got) / MemoryLayout<Int32>.size).filter { $0 > 0 }
    }

    /// Parent and start time, or nil when it has quit or belongs to someone else.
    static func identity(_ pid: Int32) -> (ppid: Int32, start: UInt64)? {
        var info = proc_bsdinfo()
        let size = Int32(MemoryLayout<proc_bsdinfo>.size)
        guard proc_pidinfo(pid, PROC_PIDTBSDINFO, 0, &info, size) == size, info.pbi_uid == getuid() else { return nil }
        return (Int32(bitPattern: info.pbi_ppid), info.pbi_start_tvsec * 1_000_000 + info.pbi_start_tvusec)
    }

    static func path(_ pid: Int32) -> String {
        var buffer = [CChar](repeating: 0, count: 4096)
        return proc_pidpath(pid, &buffer, UInt32(buffer.count)) > 0 ? String(cString: buffer) : ""
    }

    static func cwd(_ pid: Int32) -> String {
        var info = proc_vnodepathinfo()
        let size = Int32(MemoryLayout<proc_vnodepathinfo>.size)
        guard proc_pidinfo(pid, PROC_PIDVNODEPATHINFO, 0, &info, size) == size else { return "" }
        return withUnsafeBytes(of: &info.pvi_cdir.vip_path) { raw in
            String(decoding: raw.prefix { $0 != 0 }, as: UTF8.self)
        }
    }

    static func proc(_ pid: Int32) -> Proc? {
        guard let id = identity(pid) else { return nil }
        return Proc(pid: pid, ppid: id.ppid, start: id.start, path: path(pid), cwd: cwd(pid))
    }

    /// Everything running, leaving out this app and the commands it starts itself.
    static func others() -> [Proc] {
        let me = getpid()
        return pids().compactMap { pid in
            guard pid != me, let p = proc(pid), p.ppid != me else { return nil }
            return p
        }
    }

    /// TCP ports a process accepts connections on.
    static func listening(_ pid: Int32) -> [Socket] {
        var found: [Socket] = []
        for info in sockets(pid) where info.soi_kind == Int32(SOCKINFO_TCP) && info.soi_proto.pri_tcp.tcpsi_state == Int32(TSI_S_LISTEN) {
            let ini = info.soi_proto.pri_tcp.tcpsi_ini
            let port = Int(UInt16(truncatingIfNeeded: ini.insi_lport).byteSwapped)
            guard port > 0 else { continue }
            let (reach, bound) = address(ini)
            let socket = Socket(port: port, address: reach, bound: bound)
            if !found.contains(socket) { found.append(socket) }
        }
        return found
    }

    /// Whether other programs can connect to it through a file, as SSH sessions do that share one connection.
    static func listensOnFile(_ pid: Int32) -> Bool {
        sockets(pid).contains { $0.soi_kind == Int32(SOCKINFO_UN) && Int32($0.soi_options) & SO_ACCEPTCONN != 0 }
    }

    private static func sockets(_ pid: Int32) -> [socket_info] {
        let needed = proc_pidinfo(pid, PROC_PIDLISTFDS, 0, nil, 0)
        guard needed > 0 else { return [] }
        let each = MemoryLayout<proc_fdinfo>.stride
        var fds = [proc_fdinfo](repeating: proc_fdinfo(), count: Int(needed) / each + 8)
        let got = proc_pidinfo(pid, PROC_PIDLISTFDS, 0, &fds, Int32(fds.count * each))
        guard got > 0 else { return [] }
        return fds.prefix(Int(got) / each).compactMap { fd in
            guard fd.proc_fdtype == UInt32(PROX_FDTYPE_SOCKET) else { return nil }
            var info = socket_fdinfo()
            let size = Int32(MemoryLayout<socket_fdinfo>.size)
            return proc_pidfdinfo(pid, fd.proc_fd, PROC_PIDFDSOCKETINFO, &info, size) == size ? info.psi : nil
        }
    }

    private static func address(_ ini: in_sockinfo) -> (reach: String?, bound: String) {
        if ini.insi_vflag & UInt8(INI_IPV4) != 0, ini.insi_vflag & UInt8(INI_IPV6) == 0 {
            var a = ini.insi_laddr.ina_46.i46a_addr4
            let host = UInt32(bigEndian: a.s_addr)
            var text = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
            guard inet_ntop(AF_INET, &a, &text, socklen_t(text.count)) != nil else { return (nil, "") }
            let bound = String(cString: text)
            return (host == 0 || host >> 24 == 127 ? nil : bound, bound)
        }
        var a = ini.insi_laddr.ina_6
        let bytes = withUnsafeBytes(of: &a) { Array($0) }
        var text = [CChar](repeating: 0, count: Int(INET6_ADDRSTRLEN))
        guard inet_ntop(AF_INET6, &a, &text, socklen_t(text.count)) != nil else { return (nil, "") }
        let bound = String(cString: text)
        return (bytes.dropLast().allSatisfy({ $0 == 0 }) && bytes[15] <= 1 ? nil : "[\(bound)]", bound)
    }

    /// The words a process was started with. Only used to tell Vite from Django and to name the server a tunnel leads to; never kept.
    static func arguments(_ pid: Int32) -> [String] {
        var mib = [CTL_KERN, KERN_PROCARGS2, pid]
        var size = 0
        guard sysctl(&mib, 3, nil, &size, nil, 0) == 0, size > 4 else { return [] }
        var buffer = [UInt8](repeating: 0, count: size)
        guard sysctl(&mib, 3, &buffer, &size, nil, 0) == 0, size > 4 else { return [] }
        return parseArguments(Array(buffer.prefix(size)))
    }

    /// argc, the program's path, padding, then argc strings. The environment after them is not read.
    static func parseArguments(_ bytes: [UInt8]) -> [String] {
        guard bytes.count > 4 else { return [] }
        let argc = Int(bytes[0]) | Int(bytes[1]) << 8 | Int(bytes[2]) << 16 | Int(bytes[3]) << 24
        var i = 4
        while i < bytes.count, bytes[i] != 0 { i += 1 }
        while i < bytes.count, bytes[i] == 0 { i += 1 }
        var args: [String] = []
        while args.count < min(argc, 24), i < bytes.count {
            let end = bytes[i...].firstIndex(of: 0) ?? bytes.count
            args.append(String(decoding: bytes[i..<end], as: UTF8.self))
            i = end + 1
        }
        return args
    }
}

enum LocalCodePath {
    static let home = NSHomeDirectory()

    /// Whether `path` is `folder` or inside it. macOS disks usually ignore case, so this does too.
    static func isInside(_ path: String, _ folder: String) -> Bool {
        guard !folder.isEmpty, !path.isEmpty else { return false }
        let p = path.lowercased(), f = folder.lowercased()
        return p == f || f == "/" || p.hasPrefix(f.hasSuffix("/") ? f : f + "/")
    }

    private static let vague: Set<String> = ["src", "app", "apps", "server", "backend", "frontend", "client", "api", "web", "www", "public",
                                             "dist", "site", "docs", "packages", "service", "services", "ui"]

    /// What to call a project folder: its name, with its parent when the name alone says little.
    static func project(_ folder: String) -> String? {
        let outside = ["/opt/", "/usr/", "/private/var/", "/var/", "/Library/", "/System/", "/Applications/", "\(home)/Library/"]
        guard folder.hasPrefix("/"), folder != "/", folder != home, !outside.contains(where: { (folder + "/").hasPrefix($0) }) else { return nil }
        let parts = folder.split(separator: "/").map(String.init)
        guard let last = parts.last else { return nil }
        // <repo>/.claude/worktrees/<name>
        if let i = parts.firstIndex(of: "worktrees"), i >= 2, i + 1 < parts.count, parts[i - 1].hasPrefix(".") {
            return "\(parts[i - 2])/\(parts[i + 1])"
        }
        let parent = parts.dropLast().last
        if vague.contains(last.lowercased()), let parent, folder != "\(home)/\(last)" { return "\(parent)/\(last)" }
        return last
    }

    /// Cut in the middle, since agents' branch names differ at the end.
    static func short(_ name: String, _ most: Int) -> String {
        name.count <= most ? name : "\(name.prefix(most / 2))…\(name.suffix(most - most / 2 - 1))"
    }

    /// "~/code/shop" for a path in the home folder.
    static func tidy(_ path: String) -> String {
        isInside(path, home) ? "~" + path.dropFirst(home.count) : path
    }
}

/// Rows that page instead of scrolling, with one quiet line under them.
struct LocalCodeRows<Item: Identifiable, Row: View>: View {
    var items: [Item]
    var perPage = 4
    var note: String?
    var noteAlert = false
    var noteAction: (() -> Void)?
    @ViewBuilder var row: (Item) -> Row
    @State private var page = 0

    var body: some View {
        let pages = max(1, (items.count + perPage - 1) / perPage)
        let current = min(page, pages - 1)
        let shown = Array(items.dropFirst(current * perPage).prefix(perPage))
        let after = items.count - current * perPage - shown.count
        VStack(alignment: .leading, spacing: 3) {
            ForEach(shown) { row($0) }
            Spacer(minLength: 0)
            HStack(spacing: 6) {
                if let note {
                    if let noteAction {
                        Button(action: noteAction) { noteText(note).contentShape(Rectangle()) }.buttonStyle(.plain)
                    } else {
                        noteText(note)
                    }
                }
                Spacer(minLength: 0)
                if pages > 1 {
                    Button { page = after > 0 ? current + 1 : 0 } label: {
                        Text(after > 0 ? "+\(after) more" : "Back to first").font(G.caption).foregroundStyle(G.secondary).contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                }
            }
            .frame(height: 14)
        }
    }

    private func noteText(_ text: String) -> some View {
        Text(text).font(G.caption).foregroundStyle(noteAlert ? G.alert : G.tertiary).lineLimit(1).truncationMode(.tail).help(text)
    }
}

/// A centered, calm "nothing to do" or "looking".
struct LocalCodeCalm: View {
    var symbol: String?
    let text: String
    var detail: String?

    var body: some View {
        VStack(spacing: 6) {
            if let symbol { Image(systemName: symbol).font(.system(size: 20, weight: .light)).foregroundStyle(G.secondary) }
            Text(text).font(G.body).foregroundStyle(G.secondary).multilineTextAlignment(.center)
            if let detail { Text(detail).font(G.caption).foregroundStyle(G.tertiary).multilineTextAlignment(.center).lineLimit(2) }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}

/// A copy icon that turns into a tick for a moment.
struct LocalCodeCopyIcon: View {
    let help: String
    let text: () -> String
    @State private var copied = false

    init(_ help: String, text: @escaping @autoclosure () -> String) { self.help = help; self.text = text }

    var body: some View {
        IconButton(copied ? "checkmark" : "doc.on.doc", copied ? "Copied" : help, size: 10) {
            Clip.copy(text())
            copied = true
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { copied = false }
        }
    }
}
