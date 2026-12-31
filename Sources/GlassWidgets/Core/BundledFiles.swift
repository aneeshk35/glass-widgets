import Foundation

/// The terminal hook and the browser extension, copied out of the app to a folder that stays put.
///
/// `~/.zshrc` and Chrome's "Load unpacked" point at these copies rather than inside the app, so
/// moving the app, updating it, running it from Downloads (where macOS runs it from a temporary
/// copy that disappears) or deleting it never leaves every new terminal printing an error or Chrome
/// with a missing extension. They're refreshed on every launch, so they follow app updates.
enum BundledFiles {
    static let names = ["shell", "extension"]

    static var shellHook: URL { AppEnv.supportDirectory.appendingPathComponent("shell/glass-tasks.zsh") }
    static var extensionFolder: URL { AppEnv.supportDirectory.appendingPathComponent("extension", isDirectory: true) }

    /// Run from a quarantined download, macOS runs the app from a temporary copy that disappears.
    static var isTranslocated: Bool { Bundle.main.bundlePath.contains("/AppTranslocation/") }

    /// Copies files that are missing or differ. Files are replaced one by one, never the whole folder,
    /// so a browser using the extension never sees it vanish.
    static func install() {
        guard let resources = Bundle.main.resourceURL else { return }
        let fm = FileManager.default
        for name in names {
            let source = resources.appendingPathComponent(name, isDirectory: true)
            guard let walker = fm.enumerator(at: source, includingPropertiesForKeys: [.isRegularFileKey]) else { continue }
            let target = AppEnv.supportDirectory.appendingPathComponent(name, isDirectory: true)
            for case let file as URL in walker {
                guard (try? file.resourceValues(forKeys: [.isRegularFileKey]))?.isRegularFile == true,
                      let data = try? Data(contentsOf: file) else { continue }
                let relative = String(file.standardizedFileURL.path.dropFirst(source.standardizedFileURL.path.count + 1))
                let dest = target.appendingPathComponent(relative)
                if (try? Data(contentsOf: dest)) == data { continue }
                try? fm.createDirectory(at: dest.deletingLastPathComponent(), withIntermediateDirectories: true)
                try? data.write(to: dest, options: .atomic)
            }
        }
    }

    /// The line for ~/.zshrc. It does nothing if the hook isn't there (the app was removed), so a
    /// new terminal never prints an error.
    static var shellLine: String? {
        guard FileManager.default.fileExists(atPath: shellHook.path) else { return nil }
        let quoted = shellQuoted(shellHook.path)
        return "if [[ -r \(quoted) ]]; then source \(quoted); fi"
    }

    /// `"$HOME/…"` for paths in the home folder (readable, and still right if the home folder is
    /// renamed), otherwise single quotes.
    static func shellQuoted(_ path: String) -> String {
        let home = NSHomeDirectory()
        if path.hasPrefix(home + "/") {
            let rest = String(path.dropFirst(home.count))
            if !rest.contains(where: { "\"$`\\!".contains($0) }) { return "\"$HOME\(rest)\"" }
        }
        return "'" + path.replacingOccurrences(of: "'", with: "'\\''") + "'"
    }
}
