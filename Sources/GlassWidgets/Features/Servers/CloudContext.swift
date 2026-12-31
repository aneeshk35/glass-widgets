import SwiftUI

/// Which cloud accounts a new Terminal window would use. Reads the config files the AWS, Google Cloud
/// and Kubernetes tools keep in the home folder, and only again when one of them changed. The person's shell
/// is asked for the three settings that override those files, since a new window gets them too.
final class CloudContextStore: FeatureStore {
    static let shared = CloudContextStore(.cloudContext)
    static let sample = CloudContextStore(.cloudContext, sample: true)

    @Published private(set) var info: CloudContextInfo?
    /// The AWS profile to show. "default" follows the shell's AWS_PROFILE when it sets one.
    @Published var awsProfile = "default" {
        didSet {
            guard awsProfile != oldValue, !isSample else { return }
            save(awsProfile, "awsProfile")
            forceRead = true
            refreshNow()
        }
    }
    private var forceRead = false
    private var stamp: [String] = []
    private var shell = CloudContextShell()
    private var shellStamp: [String] = []
    private var shellAsked = Date.distantPast
    private var shellAnswered = false

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        if !sample, let saved: String = load("awsProfile") { awsProfile = saved }
    }

    override var interval: TimeInterval { 30 }

    override func refresh() async {
        let (profile, force) = await MainActor.run { () -> (String, Bool) in
            defer { self.forceRead = false }
            return (self.awsProfile, self.forceRead)
        }
        let home = NSHomeDirectory()
        let startUp = CloudContextFiles.stamp(CloudContextShell.files.map { "\(home)/\($0)" })
        // A shell too slow to answer, such as right after login, is asked again in a while.
        if startUp != shellStamp || !shellAnswered && Date().timeIntervalSince(shellAsked) > 600 {
            let answer = await CloudContextShell.ask()
            shell = answer ?? shell
            (shellStamp, shellAsked, shellAnswered) = (startUp, Date(), answer != nil)
        }
        let now = CloudContextFiles.stamp(home: home, shell: shell) + startUp
        guard force || now != stamp || stamp.isEmpty else { return }
        let read = CloudContextFiles.read(home: home, awsProfile: profile, shell: shell)
        stamp = now
        publish { if self.info != read { self.info = read } }
    }

    override func loadSample() {
        info = CloudContextInfo(
            aws: .init(profile: "acme-staging", profiles: ["default", "acme-staging"], session: .until(Date().addingTimeInterval(5.4 * 3600))),
            gcloud: .init(configuration: "work", project: "acme-analytics"),
            kube: .init(context: "prod-us-east"))
    }

    override func glance(at now: Date) -> Glance {
        guard let info else { return Glance(value: "", caption: "looking", art: .symbol("cloud")) }
        let lines = info.lines(at: now)
        if let hot = lines.first(where: \.production) {
            return Glance(value: "", caption: hot.name, art: .symbol("exclamationmark.icloud"), alert: true)
        }
        if let line = lines.first(where: { $0.id == "kube" && $0.isSet }) ?? lines.first(where: \.isSet) ?? lines.first {
            // Only when AWS is the one shown: many people have an old sign-in they no longer use.
            let out = line.id == "aws" && line.detailAlert
            return Glance(value: "", caption: out ? line.detail.lowercased() : line.name, art: .symbol("cloud"), alert: out)
        }
        return Glance(value: "", caption: "no cloud tools", art: .symbol("cloud"))
    }
}

struct CloudContextInfo: Equatable {
    enum Session: Equatable {
        case none                   // this profile doesn't use single sign-on
        case signedOut
        case until(Date)
        case renewing(Date)         // the AWS tools fetch a new one by themselves when it's used
    }
    struct AWS: Equatable {
        var profile: String?
        var profiles: [String]
        var session: Session
        /// The one the shell's start-up files choose.
        var shellProfile: String?
    }
    struct GCloud: Equatable { var configuration: String; var project: String? }
    struct Kube: Equatable { var context: String? }

    var aws: AWS?
    var gcloud: GCloud?
    var kube: Kube?

    struct Line: Identifiable, Equatable {
        var id: String
        var name: String
        var full: String? = nil
        var detail: String
        var isSet = true
        var production = false
        /// The detail, not the name, needs the person.
        var detailAlert = false
    }

    func lines(at now: Date) -> [Line] {
        var result: [Line] = []
        if let kube {
            result.append(Line(id: "kube", name: kube.context.map(Self.shortContext) ?? "No context", full: kube.context, detail: "Kubernetes", isSet: kube.context != nil,
                               production: kube.context.map(Self.isProduction) ?? false))
        }
        if let aws {
            var detail = "AWS", alert = false
            switch aws.session {
            case .none: break
            case .signedOut: detail = "AWS, signed out"; alert = true
            case .until(let end):
                let left = end.timeIntervalSince(now)
                if left <= 0 { detail = "AWS, signed out"; alert = true }
                else { detail = left < 60 ? "AWS, ends soon" : "AWS, \(DateText.short(end, from: now)) left"; alert = left < 600 }
            case .renewing(let end): detail = end > now ? "AWS, signed in" : "AWS, renews on use"
            }
            result.append(Line(id: "aws", name: aws.profile ?? "No default profile", detail: detail, isSet: aws.profile != nil,
                               production: aws.profile.map(Self.isProduction) ?? false, detailAlert: alert))
        }
        if let gcloud {
            result.append(Line(id: "gcloud", name: gcloud.project ?? "No project",
                               detail: gcloud.configuration == "default" ? "Google Cloud" : "Google, \(gcloud.configuration)", isSet: gcloud.project != nil,
                               production: gcloud.project.map(Self.isProduction) ?? false || Self.isProduction(gcloud.configuration)))
        }
        return result
    }

    /// The cluster's own name from the long ones Amazon and Google make up, which start with account numbers.
    static func shortContext(_ context: String) -> String {
        if context.hasPrefix("arn:"), let slash = context.lastIndex(of: "/") { return String(context[context.index(after: slash)...]) }
        let parts = context.split(separator: "_")
        if parts.count >= 4, parts[0] == "gke" { return parts[3...].joined(separator: "_") }
        return context
    }

    /// "prod-eu" and "acme_production" are; "nonprod", "preprod" and "products-dev" aren't.
    static func isProduction(_ name: String) -> Bool {
        var s = name.lowercased()
        for harmless in ["non-prod", "non_prod", "nonprod", "not-prod", "notprod", "pre-prod", "pre_prod", "preprod"] {
            s = s.replacingOccurrences(of: harmless, with: " ")
        }
        s = s.replacingOccurrences(of: "production", with: "prod")
        s = s.replacingOccurrences(of: "product", with: " ")
        if s.contains("prod") { return true }
        return s.split { !$0.isLetter }.contains("prd")
    }
}

/// The settings in someone's shell start-up files that decide which account a new Terminal window uses.
struct CloudContextShell: Equatable {
    var awsProfile: String?
    var kubeConfig: String?
    var gcloudConfiguration: String?

    /// Asked again when one of these changes.
    static let files = [".zshenv", ".zprofile", ".zshrc", ".zlogin", ".bash_profile", ".bashrc", ".profile", ".config/fish/config.fish"]
    private static let mark = "__GLASS__"

    /// Starts the person's shell the way a new window does. nil when it didn't answer.
    static func ask() async -> CloudContextShell? {
        let path = ProcessInfo.processInfo.environment["SHELL"] ?? "/bin/zsh"
        let print = "printf '\(mark)%s\(mark)%s\(mark)%s\(mark)' \"$AWS_PROFILE\" \"$KUBECONFIG\" \"$CLOUDSDK_ACTIVE_CONFIG_NAME\""
        return await Shell.run(path, ["-lic", print], timeout: 15).flatMap { parse($0.out) }
    }

    static func parse(_ text: String) -> CloudContextShell? {
        let parts = text.components(separatedBy: mark)
        guard parts.count >= 5 else { return nil }
        let values = parts.suffix(4).prefix(3).map { $0.isEmpty ? nil : $0 }
        return CloudContextShell(awsProfile: values[0], kubeConfig: values[1], gcloudConfiguration: values[2])
    }

    /// The files KUBECONFIG names. Ones in folders macOS guards are left out, since reading them would make it ask.
    func kubeFiles(home: String) -> [String] {
        guard let kubeConfig else { return ["\(home)/.kube/config"] }
        let access = LocalCodeAccess(saved: .init(), home: home)
        return kubeConfig.split(separator: ":").map { $0.hasPrefix("~/") ? home + $0.dropFirst() : String($0) }.filter { $0.hasPrefix("/") && access.check($0) == .yes }
    }
}

/// Reads names out of the tools' files. Those files can hold keys and tokens too, so nothing but the
/// fields below ever leaves these functions, and ~/.aws/credentials is never opened.
enum CloudContextFiles {
    private static let small = 1 << 20

    /// Changes whenever a file worth reading does.
    static func stamp(home: String, shell: CloudContextShell = .init()) -> [String] {
        let fm = FileManager.default
        var paths = [".aws/config", ".aws/credentials", ".config/gcloud/active_config", ".config/gcloud/configurations"].map { "\(home)/\($0)" } + shell.kubeFiles(home: home)
        for dir in [".aws/sso/cache", ".config/gcloud/configurations"] {
            paths += ((try? fm.contentsOfDirectory(atPath: "\(home)/\(dir)")) ?? []).sorted().map { "\(home)/\(dir)/\($0)" }
        }
        return stamp(paths)
    }

    static func stamp(_ paths: [String]) -> [String] {
        paths.map { path in
            var s = stat()
            guard stat(path, &s) == 0 else { return "\(path) -" }
            return "\(path) \(s.st_ino) \(s.st_size) \(s.st_mtimespec.tv_sec).\(s.st_mtimespec.tv_nsec)"
        }
    }

    static func read(home: String, awsProfile: String, shell: CloudContextShell = .init()) -> CloudContextInfo {
        CloudContextInfo(aws: aws(home: home, wanted: awsProfile, shell: shell.awsProfile), gcloud: gcloud(home: home, shell: shell.gcloudConfiguration),
                         kube: kube(shell.kubeFiles(home: home), chosen: shell.kubeConfig != nil))
    }

    // MARK: AWS

    private static func aws(home: String, wanted: String, shell: String?) -> CloudContextInfo.AWS? {
        let fm = FileManager.default
        let config = ini(at: "\(home)/.aws/config")
        let hasKeys = fm.fileExists(atPath: "\(home)/.aws/credentials")
        guard config != nil || hasKeys else { return nil }
        let sections = config ?? [:]

        var profiles = sections.keys.compactMap { name -> String? in
            if name == "default" { return name }
            return name.hasPrefix("profile ") ? String(name.dropFirst(8)).trimmingCharacters(in: .whitespaces) : nil
        }
        if hasKeys, !profiles.contains("default") { profiles.append("default") }
        // It may only be in the credentials file, which is never opened.
        if let shell, !profiles.contains(shell) { profiles.append(shell) }
        let wanted = wanted == "default" ? shell ?? wanted : wanted
        profiles.sort { ($0 == "default" ? "" : $0) < ($1 == "default" ? "" : $1) }
        guard !profiles.isEmpty else { return nil }
        guard let name = profiles.contains(wanted) ? wanted : profiles.contains("default") ? "default" : nil else {
            return .init(profile: nil, profiles: profiles, session: .none, shellProfile: shell)
        }

        let section = sections[name == "default" ? "default" : "profile \(name)"] ?? [:]
        var startURL = section["sso_start_url"]
        if let session = section["sso_session"] { startURL = sections["sso-session \(session)"]?["sso_start_url"] ?? startURL }
        let session: CloudContextInfo.Session = startURL.map { sso(home: home, startURL: $0) } ?? .none
        return .init(profile: name, profiles: profiles, session: session, shellProfile: shell)
    }

    /// The only parts of a cached sign-in this app decodes. The tokens beside them are skipped over.
    private struct CachedSignIn: Decodable {
        var startUrl: String
        var expiresAt: String
        var renews: Bool
        private enum Key: String, CodingKey { case startUrl, expiresAt, refreshToken }
        init(from decoder: Decoder) throws {
            let c = try decoder.container(keyedBy: Key.self)
            startUrl = try c.decode(String.self, forKey: .startUrl)
            expiresAt = try c.decode(String.self, forKey: .expiresAt)
            renews = c.contains(.refreshToken)      // whether it's there, never what it is
        }
    }

    private static func sso(home: String, startURL: String) -> CloudContextInfo.Session {
        let dir = "\(home)/.aws/sso/cache"
        var best: (end: Date, renews: Bool)?
        for file in (try? FileManager.default.contentsOfDirectory(atPath: dir)) ?? [] where file.hasSuffix(".json") {
            guard var data = contents("\(dir)/\(file)", limit: small) else { continue }
            defer { data.resetBytes(in: 0..<data.count) }
            // Files that register the app with AWS have no start address, so they fail here.
            guard let entry = try? JSONDecoder().decode(CachedSignIn.self, from: data), same(entry.startUrl, startURL),
                  let end = date(entry.expiresAt) else { continue }
            if best == nil || end > best!.end { best = (end, entry.renews) }
        }
        guard let best else { return .signedOut }
        return best.renews ? .renewing(best.end) : .until(best.end)
    }

    private static func same(_ a: String, _ b: String) -> Bool {
        func plain(_ s: String) -> String { s.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: "#/ ")) }
        return plain(a) == plain(b)
    }

    /// Older AWS tools write "2026-01-31T10:00:00UTC".
    static func date(_ text: String) -> Date? {
        DateText.parse(text.hasSuffix("UTC") ? String(text.dropLast(3)) + "Z" : text)
    }

    // MARK: Google Cloud

    private static func gcloud(home: String, shell: String?) -> CloudContextInfo.GCloud? {
        let dir = "\(home)/.config/gcloud"
        guard let name = shell ?? contents("\(dir)/active_config", limit: 4096)
            .map({ String(decoding: $0, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines) }) else { return nil }
        guard !name.isEmpty, !name.contains("/") else { return nil }
        let project = ini(at: "\(dir)/configurations/config_\(name)")?["core"]?["project"]
        return .init(configuration: name, project: project.flatMap { $0.isEmpty ? nil : $0 })
    }

    // MARK: Kubernetes

    /// The first file that names a current context decides, as in kubectl. `chosen` when the shell picked the files.
    private static func kube(_ files: [String], chosen: Bool) -> CloudContextInfo.Kube? {
        let found = files.compactMap(kube(file:))
        return found.first { $0.context != nil } ?? found.first ?? (chosen ? .init(context: nil) : nil)
    }

    /// Reads line by line and stops at the current context: kubectl writes it before the users' keys.
    private static func kube(file path: String) -> CloudContextInfo.Kube? {
        guard let file = fopen(path, "r") else { return nil }
        defer { fclose(file) }
        var line: UnsafeMutablePointer<CChar>?
        var capacity = 0
        defer { free(line) }
        while getline(&line, &capacity, file) > 0, let line {
            if let context = context(inLine: String(cString: line)) { return .init(context: context.isEmpty ? nil : context) }
        }
        return .init(context: nil)
    }

    /// The value of a top-level `current-context:` line, or nil for any other line.
    static func context(inLine line: String) -> String? {
        guard line.hasPrefix("current-context:") else { return nil }
        var value = line.dropFirst("current-context:".count).trimmingCharacters(in: .whitespacesAndNewlines)
        if let quote = value.first, quote == "\"" || quote == "'" {
            value = String(value.dropFirst().prefix { $0 != quote })
        } else if let comment = value.range(of: " #") {
            value = value[..<comment.lowerBound].trimmingCharacters(in: .whitespaces)
        }
        return value
    }

    // MARK: Files

    /// Only the settings named here are kept, so an access key someone put in a config file isn't.
    private static let wantedKeys: Set<String> = ["sso_start_url", "sso_session", "project"]

    static func ini(_ text: String) -> [String: [String: String]] {
        var result: [String: [String: String]] = [:], section = ""
        for raw in text.split(whereSeparator: \.isNewline) {
            let line = raw.trimmingCharacters(in: .whitespaces)
            if line.isEmpty || line.hasPrefix("#") || line.hasPrefix(";") { continue }
            if line.hasPrefix("["), let end = line.firstIndex(of: "]") {
                section = line[line.index(after: line.startIndex)..<end].split(separator: " ").joined(separator: " ")
                    .replacingOccurrences(of: "\"", with: "")
                result[section] = result[section] ?? [:]
            } else if let eq = line.firstIndex(of: "="), raw.first?.isWhitespace != true {
                let key = line[..<eq].trimmingCharacters(in: .whitespaces)
                if wantedKeys.contains(key) { result[section, default: [:]][key] = line[line.index(after: eq)...].trimmingCharacters(in: .whitespaces) }
            }
        }
        return result
    }

    private static func ini(at path: String) -> [String: [String: String]]? {
        contents(path, limit: small).map { ini(String(decoding: $0, as: UTF8.self)) }
    }

    private static func contents(_ path: String, limit: Int) -> Data? {
        guard let handle = FileHandle(forReadingAtPath: path) else { return nil }
        defer { try? handle.close() }
        return try? handle.read(upToCount: limit) ?? Data()
    }
}

struct CloudContextWidget: FeatureWidget {
    static let shared = CloudContextStore.shared
    static let sample = CloudContextStore.sample
    static var options: AnyView? { AnyView(CloudContextOptions(store: .shared)) }
    @ObservedObject var store: CloudContextStore

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Cloud Context", "cloud")
            if let info = store.info {
                if info.aws == nil && info.gcloud == nil && info.kube == nil {
                    SetupHint("No AWS, Google Cloud or Kubernetes on this Mac yet.")
                } else {
                    TimelineView(.periodic(from: .now, by: 30)) { context in
                        let lines = info.lines(at: context.date)
                        VStack(alignment: .leading, spacing: lines.count > 2 ? 6 : 12) {
                            ForEach(lines) { line($0) }
                        }
                        .frame(maxHeight: .infinity, alignment: .bottomLeading)
                    }
                }
            } else {
                EmptyHint(text: "Looking").frame(maxHeight: .infinity, alignment: .leading)
            }
        }
    }

    private func line(_ line: CloudContextInfo.Line) -> some View {
        VStack(alignment: .leading, spacing: 1) {
            Text(line.name).font(G.bodyStrong).foregroundStyle(line.production ? G.alert : line.isSet ? G.primary : G.secondary)
                .truncationMode(.middle)
            Text(line.detail).font(G.caption).foregroundStyle(line.detailAlert ? G.alert : G.secondary)
        }
        .lineLimit(1)
        .help(line.production ? "\(line.full ?? line.name) looks like production" : line.full ?? line.name)
        .accessibilityElement(children: .combine)
    }
}

private struct CloudContextOptions: View {
    @ObservedObject var store: CloudContextStore

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            if let profiles = store.info?.aws?.profiles, profiles.count > 1 {
                Picker("AWS profile", selection: $store.awsProfile) {
                    ForEach(profiles.contains(store.awsProfile) ? profiles : [store.awsProfile] + profiles, id: \.self) { name in
                        let shell = name == "default" ? store.info?.aws?.shellProfile : nil
                        Text(shell.map { "Same as Terminal (\($0))" } ?? name).tag(name)
                    }
                }
            }
            Text("Shows what a new Terminal window would use, with the AWS_PROFILE and KUBECONFIG your shell's start-up files set. A window where you set them yourself can differ, and widgets can't see that. Names that look like production are highlighted. Keys and tokens are never kept.")
                .font(.system(size: 11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        }
    }
}
