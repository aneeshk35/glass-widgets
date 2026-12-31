#if DEBUG
import AppKit
import CoreAudio

/// Checks the Desk widgets' logic with made-up data. Touches no real clipboard, screenshots or
/// settings, and asks for no permission.
enum DeskSelfTest {
    private(set) static var checks = 0

    static func run() -> [String] {
        checks = 0
        var failures: [String] = []
        func check(_ name: String, _ ok: Bool) { checks += 1; if !ok { failures.append(name) } }
        func same(_ name: String, _ got: String?, _ want: String?) { checks += 1; if got != want { failures.append("\(name): got \(got ?? "nil"), want \(want ?? "nil")") } }

        colors(same, check)
        weather(same, check)
        clipboard(same, check)
        screenshots(same, check)
        sound(same, check)
        return failures
    }

    private typealias Same = (String, String?, String?) -> Void
    private typealias Check = (String, Bool) -> Void

    private static func colors(_ same: Same, _ check: Check) {
        typealias S = ColorPickerStore
        let red = S.Swatch(red: 1, green: 0, blue: 0), white = S.Swatch(red: 1, green: 1, blue: 1), blue = S.Swatch(red: 0x33 / 255.0, green: 0x66 / 255.0, blue: 0xCC / 255.0)
        same("hex", S.text(blue, as: .hex), "#3366CC")
        same("rgb", S.text(blue, as: .rgb), "rgb(51, 102, 204)")
        same("hsl", S.text(blue, as: .hsl), "hsl(220, 60%, 50%)")
        same("oklch red", S.text(red, as: .oklch), "oklch(62.8% 0.258 29.2)")
        same("oklch white", S.text(white, as: .oklch), "oklch(100.0% 0.000 0.0)")
        same("swiftui", S.text(blue, as: .swiftUI), "Color(red: 0.200, green: 0.400, blue: 0.800)")
        same("hsl red wraps", S.text(S.Swatch(red: 1, green: 0, blue: 0.001), as: .hsl), "hsl(0, 100%, 50%)")
        same("out of range", S.text(S.Swatch(red: 1.09, green: -0.2, blue: 0), as: .hex), "#FF0000")
        check("contrast white on white", abs(S.contrast(white).white - 1) < 0.001 && abs(S.contrast(white).black - 21) < 0.001)
        // #767676 is the well-known lightest gray that passes on white.
        let gray = S.Swatch(red: 0x76 / 255.0, green: 0x76 / 255.0, blue: 0x76 / 255.0)
        check("contrast gray", abs(S.contrast(gray).white - 4.54) < 0.01)
        same("ratio rounds down", S.ratio(4.49), "4.4")
    }

    private static func weather(_ same: Same, _ check: Check) {
        let now = Date(timeIntervalSince1970: 1_798_436_700 + 300)
        func reply(_ rain: [Double], codes: [Int]? = nil) -> [String: Any] {
            let start = 1_798_436_700
            return [
                "utc_offset_seconds": -21600,
                "current": ["time": start, "temperature_2m": 5.2, "weather_code": 0, "is_day": 0],
                "daily": ["time": [1_798_351_200, 1_798_437_600], "temperature_2m_max": [17.7, 18.2], "temperature_2m_min": [5.1, 1.1]],
                "hourly": ["time": (0..<13).map { 1_798_434_000 + $0 * 3600 }, "temperature_2m": (0..<13).map { Double($0) }],
                "minutely_15": ["time": rain.indices.map { start + $0 * 900 }, "precipitation": rain, "weather_code": codes ?? rain.map { $0 > 0 ? 61 : 0 }],
            ]
        }
        func outlook(_ rain: [Double], codes: [Int]? = nil) -> String? {
            WeatherStore.parse(reply(rain, codes: codes), now: now).flatMap { WeatherStore.outlook($0, at: now) }
        }
        let f = WeatherStore.parse(reply([0, 0]), now: now)
        check("weather today", f?.high == 17.7 && f?.low == 5.1 && f?.celsius == 5.2 && f?.day == false && f?.hours.count == 13)
        let tomorrow = WeatherStore.parse(reply([0]), now: Date(timeIntervalSince1970: 1_798_437_700))
        check("weather after midnight", tomorrow?.high == 18.2)
        check("weather error reply", WeatherStore.parse(["error": true, "reason": "x"], now: now) == nil)
        // The amount at 900 s covers the 15 minutes before it, and "now" is 300 s in.
        same("dry", outlook([0, 0, 0, 0]), nil)
        same("rain in 25", outlook([0, 0, 0, 0.5, 0.5]), "Rain in 25 min")
        same("rain any minute", outlook([0, 0, 0.3]), "Rain in 10 min")
        same("drizzle ignored", outlook([0, 0, 0.05, 0.05]), nil)
        same("raining, stops", outlook([0.4, 0.4, 0.4, 0.4, 0, 0, 0]), "Rain stops in 40 min")
        same("raining, short gap", outlook([0.4, 0.4, 0, 0.4, 0, 0]), "Rain stops in 40 min")
        same("raining on", outlook([Double](repeating: 0.5, count: 49)), "Rain for hours")
        same("snow", outlook([0, 0, 0, 0.5], codes: [0, 0, 0, 73]), "Snow in 25 min")
        // Amounts start at 23:45 where the weather is, so the first one covers 23:30 to 23:45.
        func digits(_ s: String?) -> String? { s.map { $0.filter { $0.isNumber || $0 == ":" } } }
        let later = outlook([Double](repeating: 0, count: 20) + [1, 0, 0]), until = outlook([Double](repeating: 1, count: 20) + [0, 0, 0])
        check("rain later keeps its minutes, \(later ?? "nil")", later?.hasPrefix("Rain at ") == true && later?.contains(":") == true)
        check("rain ends with its minutes, \(until ?? "nil")", until?.hasPrefix("Rain until ") == true && digits(until) == digits(later))
        let whole = outlook([Double](repeating: 0, count: 18) + [1])
        check("rain on the hour has none, \(whole ?? "nil")", whole?.hasPrefix("Rain at ") == true && whole?.contains(":") == false)
        same("freezing rain", outlook([0, 0, 0, 0.5], codes: [0, 0, 0, 66]), "Icy rain in 25 min")
        same("storm", outlook([0, 0, 0, 0.5], codes: [0, 0, 0, 95]), "Storm in 25 min")
        same("hail", outlook([0.4, 0.4, 0.4, 0.4, 0, 0, 0], codes: [99, 99, 99, 99, 0, 0, 0]), "Hail stops in 40 min")
        check("nothing past the data", outlook([0]) == nil)
        let places = WeatherStore.places(["results": [["name": "Austin", "latitude": 30.26715, "longitude": -97.74306, "admin1": "Texas", "country": "United States"], ["name": "x"]]])
        check("places", places.count == 1 && places.first?.latitude == 30.27 && places.first?.longitude == -97.74 && places.first?.region == "Texas, United States")
        check("no places", WeatherStore.places(["generationtime_ms": 0.04]).isEmpty)
        // The sample store saves nothing and asks nobody.
        let store = WeatherStore(.weather, sample: true)
        func go(_ latitude: Double) { store.moved(to: .init(name: "My location", latitude: latitude, longitude: -122.68)) }
        go(45.52)
        same("typed city gives way", store.place?.name, "My location")
        check("near a typed city", store.forecast != nil)
        go(45.53)
        check("a step away changes nothing", store.place?.latitude == 45.52)
        go(45.60)
        check("a few kilometers keep the forecast", store.place?.latitude == 45.6 && store.forecast != nil)
        go(47.60)
        check("far away starts over", store.place?.latitude == 47.6 && store.forecast == nil)
        for code in [0, 1, 2, 3, 45, 48, 51, 53, 55, 56, 57, 61, 63, 65, 66, 67, 71, 73, 75, 77, 80, 81, 82, 85, 86, 95, 96, 99] {
            for day in [true, false] {
                let c = WeatherStore.condition(code, day: day)
                check("weather code \(code)", !c.name.isEmpty && NSImage(systemSymbolName: c.symbol, accessibilityDescription: nil) != nil)
            }
        }
    }

    private static func clipboard(_ same: Same, _ check: Check) {
        typealias S = ClipHistoryStore
        let text = ["public.utf8-plain-text"]
        check("keeps text", S.mayKeep(types: text, from: ["com.apple.TextEdit"]))
        check("keeps marked source", S.mayKeep(types: text + ["org.nspasteboard.source"], from: []))
        for t in ["org.nspasteboard.ConcealedType", "org.nspasteboard.TransientType", "org.nspasteboard.AutoGeneratedType", "com.agilebits.onepassword", "com.apple.is-remote-clipboard"] {
            check("skips \(t)", !S.mayKeep(types: text + [t], from: []))
        }
        for app in ["com.1password.1password", "com.agilebits.onepassword7", "com.bitwarden.desktop", "com.apple.Passwords", "org.keepassxc.keepassxc", "com.apple.keychainaccess", "com.keepersecurity.passwordmanager"] {
            check("skips \(app)", !S.mayKeep(types: text, from: [app]))
        }
        check("keeps Beekeeper Studio", S.mayKeep(types: text, from: ["io.beekeeperstudio.desktop"]))
        check("skips an app that was just left", !S.mayKeep(types: text, from: ["com.apple.Safari", "com.bitwarden.desktop"]))
        check("link", S.isLink("https://example.com/a?b=1") && !S.isLink("see https://example.com") && !S.isLink("file:///etc") && !S.isLink("https://"))

        // A pasteboard of its own, never the one people copy to.
        let board = NSPasteboard.withUniqueName()
        defer { board.releaseGlobally() }
        let store = S(testing: board)
        func put(_ s: String, extra: [String] = []) {
            board.clearContents()
            board.setString(s, forType: .string)
            for e in extra { board.setData(Data([1]), forType: .init(e)) }
            store.check(from: ["com.apple.TextEdit"])
        }
        put("one"); put("https://example.com/x"); put("secret", extra: ["org.nspasteboard.ConcealedType"]); put("   \n"); put("one")
        same("history", store.items.map(\.title).joined(separator: "|"), "one|example.com/x")
        store.check(from: [])
        check("no change, no item", store.items.count == 2)
        board.clearContents(); board.setString("from a vault", forType: .string); store.check(from: ["com.bitwarden.desktop"])
        check("password app skipped", store.items.count == 2)
        board.clearContents(); board.setString("from a vault", forType: .string); board.setString("com.bitwarden.desktop", forType: .init("org.nspasteboard.source")); store.check(from: [])
        check("named password app skipped", store.items.count == 2)
        store.togglePin(store.items[1])
        for i in 0..<40 { put("item \(i)") }
        check("limit keeps pins", store.items.count == S.Limit.items && store.items.contains { $0.pinned && $0.kind == .link })
        if let old = store.items.last(where: { !$0.pinned }) {
            store.copy(old)
            check("copy writes", board.string(forType: .string) == old.text)
            store.check(from: [])
            check("own copy not added twice", store.items.count == S.Limit.items && store.items.first?.id == old.id)
        }
        let files = [URL(fileURLWithPath: "/usr/bin/true"), URL(fileURLWithPath: "/usr/bin/false")]
        board.clearContents(); board.writeObjects(files.map { $0 as NSURL }); store.check(from: ["com.apple.finder"])
        same("files", store.items.first?.title, "true and 1 more")
        if let f = store.items.first { store.copy(f); check("files written back", (board.readObjects(forClasses: [NSURL.self]) as? [URL])?.map(\.path) == files.map(\.path)) }
        if let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: 40, pixelsHigh: 20, bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0),
           let png = rep.representation(using: .png, properties: [:]) {
            board.clearContents(); board.setData(png, forType: .png); store.check(from: [])
            same("picture", store.items.first?.title, "Picture, 40 × 20")
            check("picture small copy", store.items.first.flatMap(store.picture) != nil)
            if let p = store.items.first { store.copy(p); check("picture written back", board.data(forType: .png) == png) }
        }
        if let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: 1800, pixelsHigh: 1500, bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0),
           let tiff = rep.tiffRepresentation {
            same("large uncompressed picture", tiff.count > S.Limit.picture ? S.packed(tiff).flatMap { S.picture(png: $0) }?.title : "too small to test", "Picture, 1800 × 1500")
        }
        let now = Date(), old = S.Item(kind: .text, text: "a", date: now.addingTimeInterval(-7200)), pinned = S.Item(kind: .text, text: "b", date: now.addingTimeInterval(-7200), pinned: true)
        check("forgets", S.kept([old, pinned], forget: .hour, at: now) == [pinned] && S.kept([old], forget: .never, at: now).count == 1)

        let file = FileManager.default.temporaryDirectory.appendingPathComponent("desk-selftest-\(UUID().uuidString).json")
        defer { try? FileManager.default.removeItem(at: file) }
        S.write([old, S.Item(kind: .picture, text: "", date: now, data: Data([1]))], to: file)
        S.write([pinned, S.Item(kind: .picture, text: "", date: now, data: Data([1]))], to: file)
        let mode = (try? FileManager.default.attributesOfItem(atPath: file.path))?[.posixPermissions] as? Int
        check("file is private", mode == 0o600)
        check("file stays out of backups", (try? URL(fileURLWithPath: file.path).resourceValues(forKeys: [.isExcludedFromBackupKey]))?.isExcludedFromBackup == true)
        same("file has no pictures", S.read(from: file).map(\.text).joined(separator: "|"), "b")
    }

    private static func screenshots(_ same: Same, _ check: Check) {
        typealias S = ScreenshotsStore
        let fm = FileManager.default, dir = fm.temporaryDirectory.appendingPathComponent("desk-selftest-\(UUID().uuidString)", isDirectory: true)
        defer { try? fm.removeItem(at: dir) }
        try? fm.createDirectory(at: dir, withIntermediateDirectories: true)
        func file(_ name: String, marked: Bool = false, age: TimeInterval) {
            let url = dir.appendingPathComponent(name)
            fm.createFile(atPath: url.path, contents: Data([0]), attributes: [.creationDate: Date().addingTimeInterval(-age)])
            if marked, let yes = try? PropertyListSerialization.data(fromPropertyList: true, format: .binary, options: 0) {
                _ = yes.withUnsafeBytes { setxattr(url.path, "com.apple.metadata:kMDItemIsScreenCapture", $0.baseAddress, yes.count, 0, 0) }
            }
        }
        file("Screenshot 2026-01-01 at 9.00.00.png", age: 50)
        file("renamed.png", marked: true, age: 10)
        file("holiday.jpg", age: 5)
        file("Screenshot notes.txt", age: 1)
        file("Bildschirmfoto 2026.png", age: 100)
        let shots = (try? S.find(in: dir, limit: 10)) ?? []
        same("screenshots", shots.map(\.url.lastPathComponent).joined(separator: "|"), "renamed.png|Screenshot 2026-01-01 at 9.00.00.png|Bildschirmfoto 2026.png")
        check("screenshots limit", (try? S.find(in: dir, limit: 1))?.count == 1)
        check("missing folder throws", (try? S.find(in: dir.appendingPathComponent("no"), limit: 1)) == nil)
        if let first = shots.first {
            // A different file that took the name must not be thrown away.
            try? fm.removeItem(at: first.url)
            file("renamed.png", age: 3)
            check("changed file is kept", !S.moveToTrash(first) && fm.fileExists(atPath: first.url.path))
        }
        check("pages", DeskPager.pages(0, per: 4) == 1 && DeskPager.pages(5, per: 4) == 2 && DeskPager.slice([1, 2, 3, 4, 5], page: 9, per: 4) == [5])
    }

    private static func sound(_ same: Same, _ check: Check) {
        typealias S = AudioSwitcherStore
        same("airpods", S.symbol("Sam's AirPods Pro", transport: kAudioDeviceTransportTypeBluetooth, side: .output), "airpodspro")
        same("built in", S.symbol("MacBook Pro Speakers", transport: kAudioDeviceTransportTypeBuiltIn, side: .output), "laptopcomputer")
        let state = S.State(devices: (1...6).map { S.Device(id: AudioObjectID($0), name: "\($0)", symbol: "mic") }, current: 6)
        same("current on first page", S.ordered(state, first: 4).map(\.name).joined(), "123645")
        for name in ["airpodsmax", "airpodspro", "airpods", "homepod", "iphone", "headphones", "laptopcomputer", "mic", "display", "airplayaudio", "waveform", "hifispeaker"] {
            check("symbol \(name)", NSImage(systemSymbolName: name, accessibilityDescription: nil) != nil)
        }
        same("helper", OnAirStore.mainBundleID("com.google.Chrome.helper.Renderer"), "com.google.Chrome")
        same("names", OnAirStore.joined(["Zoom", "Zoom", "Chrome"]), "Zoom +1")
        let now = Date()
        same("elapsed", OnAirStore.elapsed(now.addingTimeInterval(-3720), at: now), "1h 2m")
        same("elapsed unknown", OnAirStore.elapsed(nil, at: now), nil)
    }
}
#endif
