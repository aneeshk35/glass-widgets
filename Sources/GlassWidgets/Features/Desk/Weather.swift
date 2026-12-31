import CoreLocation
import SwiftUI

/// The forecast service. This free address is for non-commercial use only: a paid or ad-supported
/// release needs an Open-Meteo plan, whose address is https://customer-api.open-meteo.com with an
/// `apikey` parameter (https://open-meteo.com/en/pricing). Data is CC BY 4.0, credited in options.
private enum WeatherService {
    static let forecast = "https://api.open-meteo.com/v1/forecast"
    static let cities = "https://geocoding-api.open-meteo.com/v1/search"
    static let website = URL(string: "https://open-meteo.com/")!
}

final class WeatherStore: FeatureStore, @unchecked Sendable {
    static let shared = WeatherStore(.weather)
    static let sample = WeatherStore(.weather, sample: true)

    /// Coordinates are kept, and sent, to two decimals (about 1 km).
    struct Place: Codable, Equatable {
        var name: String
        var region: String
        var latitude: Double
        var longitude: Double

        init(name: String, region: String = "", latitude: Double, longitude: Double) {
            self.name = name; self.region = region
            self.latitude = (latitude * 100).rounded() / 100
            self.longitude = (longitude * 100).rounded() / 100
        }

        func kilometers(to other: Place) -> Double {
            CLLocation(latitude: latitude, longitude: longitude).distance(from: CLLocation(latitude: other.latitude, longitude: other.longitude)) / 1000
        }
    }

    struct Forecast: Codable, Equatable {
        struct Hour: Codable, Equatable { var time: Date; var celsius: Double }
        /// Rain or snow in the 15 minutes that end at `end`.
        struct Quarter: Codable, Equatable { var end: Date; var millimeters: Double; var code: Int }
        var fetched: Date
        var celsius: Double
        var code: Int
        var day: Bool
        var high: Double?
        var low: Double?
        var hours: [Hour]
        var quarters: [Quarter]
        var utcOffset: Int
    }

    enum Unit: String, Codable, CaseIterable {
        case auto, celsius, fahrenheit
        var title: String {
            switch self {
            case .auto: return "Same as this Mac"
            case .celsius: return "Celsius"
            case .fahrenheit: return "Fahrenheit"
            }
        }
    }

    enum Search: Equatable { case idle, searching, none, failed, found([Place]) }

    @Published private(set) var place: Place?
    @Published private(set) var forecast: Forecast?
    /// The last check didn't get through.
    @Published private(set) var failed = false
    @Published private(set) var usesLocation = false
    @Published private(set) var locationAccess: LocationAccess = .notAsked
    /// The last try to find this Mac didn't work.
    @Published private(set) var lost = false
    @Published private(set) var search: Search = .idle
    @Published private(set) var unit: Unit = .auto

    enum LocationAccess { case notAsked, denied, allowed }

    private lazy var locator = WeatherLocator(self)

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        guard !sample else { return }
        place = load("place")
        forecast = load("forecast")
        usesLocation = load("usesLocation") ?? false
        unit = load("unit") ?? .auto
    }

    override var interval: TimeInterval { failed || (lost && place == nil) ? 180 : 900 }
    override var glanceInterval: TimeInterval { 60 }

    override func activeChanged(_ active: Bool) {
        guard active else { return }
        if usesLocation { locator.follow() }
        // A place chosen while the widget was covered shouldn't wait for the timer.
        if place != nil, forecast == nil { refreshNow() }
    }

    override func refresh() async {
        if await MainActor.run(body: { self.usesLocation }) { publish { self.locator.follow() } }
        guard let place = await MainActor.run(body: { self.place }) else { return }
        var url = URLComponents(string: WeatherService.forecast)!
        url.queryItems = [
            URLQueryItem(name: "latitude", value: String(format: "%.2f", place.latitude)),
            URLQueryItem(name: "longitude", value: String(format: "%.2f", place.longitude)),
            URLQueryItem(name: "current", value: "temperature_2m,weather_code,is_day"),
            URLQueryItem(name: "daily", value: "temperature_2m_max,temperature_2m_min"),
            URLQueryItem(name: "hourly", value: "temperature_2m"),
            URLQueryItem(name: "minutely_15", value: "precipitation,weather_code"),
            URLQueryItem(name: "forecast_days", value: "2"),
            URLQueryItem(name: "forecast_hours", value: "13"),
            URLQueryItem(name: "forecast_minutely_15", value: "49"),
            URLQueryItem(name: "timeformat", value: "unixtime"),
            URLQueryItem(name: "timezone", value: "auto"),
        ]
        let reply = await Net.send(url.url!)
        let new = reply.flatMap { $0.ok ? $0.object : nil }.flatMap { Self.parse($0, now: Date()) }
        publish {
            guard self.place == place else { return }
            if let new {
                self.forecast = new
                self.save(new, "forecast")
            }
            if self.failed != (new == nil) {
                self.failed = new == nil
                self.updateActive()
            }
        }
    }

    // MARK: Settings (main thread)

    func choose(_ new: Place, located: Bool = false) {
        search = .idle
        if usesLocation != located { usesLocation = located; save(located, "usesLocation") }
        guard new != place else { return }
        // A few kilometers on, the last forecast still beats none until the new one is here.
        let near = located && place.map { $0.kilometers(to: new) < 25 } == true
        place = new
        save(new, "place")
        if !near {
            forecast = nil
            failed = false
            save(Forecast?.none, "forecast")
        }
        if active { refreshNow() }
    }

    /// From a button only: macOS may ask for permission here.
    func useLocation() {
        search = .idle
        usesLocation = true
        save(true, "usesLocation")
        locator.follow()
        if locationAccess != .allowed { PermissionWatcher.shared.requestLocation() }
    }

    func forgetPlace() {
        place = nil; forecast = nil; usesLocation = false; failed = false; search = .idle
        save(Place?.none, "place")
        save(Forecast?.none, "forecast")
        save(false, "usesLocation")
    }

    func setUnit(_ new: Unit) { unit = new; save(new, "unit") }

    fileprivate func located(_ access: LocationAccess, _ here: CLLocationCoordinate2D?, lost: Bool = false) {
        if access != locationAccess { locationAccess = access }
        if lost != self.lost { self.lost = lost; updateActive() }
        guard usesLocation, let here else { return }
        moved(to: Place(name: Self.here, latitude: here.latitude, longitude: here.longitude))
    }

    private static let here = "My location"

    /// The weather is the same a street further, and positions wobble by themselves.
    func moved(to new: Place) {
        if let place, place.name == Self.here, place.kilometers(to: new) < 2 { return }
        choose(new, located: true)
    }

    func find(_ city: String) {
        let name = city.trimmingCharacters(in: .whitespacesAndNewlines)
        guard name.count >= 2 else { search = .idle; return }
        search = .searching
        var url = URLComponents(string: WeatherService.cities)!
        url.queryItems = [
            URLQueryItem(name: "name", value: name),
            URLQueryItem(name: "count", value: "3"),
            URLQueryItem(name: "language", value: Locale.current.language.languageCode?.identifier ?? "en"),
            URLQueryItem(name: "format", value: "json"),
        ]
        let address = url.url!
        Task.detached(priority: .userInitiated) {
            let reply = await Net.send(address)
            let result: Search
            if let object = reply?.object, reply?.ok == true {
                let places = Self.places(object)
                result = places.isEmpty ? .none : .found(places)
            } else {
                result = .failed
            }
            self.publish { if self.search == .searching { self.search = result } }
        }
    }

    func clearSearch() { search = .idle }

    // MARK: Reading replies

    static func places(_ reply: [String: Any]) -> [Place] {
        (reply["results"] as? [[String: Any]] ?? []).compactMap { r in
            guard let name = r["name"] as? String, let lat = number(r["latitude"]), let lon = number(r["longitude"]) else { return nil }
            let region = [r["admin1"] as? String, r["country"] as? String].compactMap { $0 }.filter { $0 != name && !$0.isEmpty }
            return Place(name: name, region: region.joined(separator: ", "), latitude: lat, longitude: lon)
        }
    }

    static func parse(_ reply: [String: Any], now: Date) -> Forecast? {
        guard let current = reply["current"] as? [String: Any],
              let celsius = number(current["temperature_2m"]), let code = number(current["weather_code"]) else { return nil }
        func column(_ block: String, _ name: String) -> [Double?] {
            ((reply[block] as? [String: Any])?[name] as? [Any] ?? []).map(number)
        }
        let days = column("daily", "time"), highs = column("daily", "temperature_2m_max"), lows = column("daily", "temperature_2m_min")
        let today = days.lastIndex { ($0 ?? .infinity) <= now.timeIntervalSince1970 } ?? 0
        let hours = zip(column("hourly", "time"), column("hourly", "temperature_2m")).compactMap { t, c in
            t.flatMap { t in c.map { Forecast.Hour(time: Date(timeIntervalSince1970: t), celsius: $0) } }
        }
        let rain = column("minutely_15", "precipitation"), codes = column("minutely_15", "weather_code")
        let quarters = column("minutely_15", "time").enumerated().compactMap { i, t -> Forecast.Quarter? in
            guard let t, i < rain.count, let mm = rain[i] else { return nil }
            return Forecast.Quarter(end: Date(timeIntervalSince1970: t), millimeters: mm, code: Int((i < codes.count ? codes[i] : nil) ?? 0))
        }
        return Forecast(fetched: now, celsius: celsius, code: Int(code), day: number(current["is_day"]) != 0,
                        high: today < highs.count ? highs[today] : nil, low: today < lows.count ? lows[today] : nil,
                        hours: hours, quarters: quarters, utcOffset: Int(number(reply["utc_offset_seconds"]) ?? 0))
    }

    private static func number(_ any: Any?) -> Double? { (any as? NSNumber)?.doubleValue }

    // MARK: Words

    /// Past this age a reading says nothing about now.
    static let longestAge: TimeInterval = 6 * 3600

    /// The last good reading, while it still means something.
    func current(at now: Date) -> Forecast? {
        forecast.flatMap { now.timeIntervalSince($0.fetched) < Self.longestAge ? $0 : nil }
    }

    /// "2h old", once the reading is noticeably old.
    static func age(_ f: Forecast, at now: Date) -> String? {
        now.timeIntervalSince(f.fetched) > 45 * 60 ? "\(DateText.short(f.fetched, from: now)) old" : nil
    }

    func degrees(_ celsius: Double) -> String {
        let to: UnitTemperature
        switch unit {
        case .auto: to = UnitTemperature(forLocale: .current)
        case .celsius: to = .celsius
        case .fahrenheit: to = .fahrenheit
        }
        let v = Measurement(value: celsius, unit: UnitTemperature.celsius).converted(to: to).value
        let whole = Int(v.rounded())
        return "\(whole < 0 ? "\u{2212}" : "")\(abs(whole))°"
    }

    /// "Rain in 25 min", "Rain stops in 40 min", "Snow at 4 PM", or nil when it stays dry (or can't be told).
    static func outlook(_ f: Forecast, at now: Date) -> String? {
        let ahead = f.quarters.filter { $0.end > now }
        guard let first = ahead.first else { return nil }
        // Less than this in 15 minutes is a few drops.
        func wet(_ q: Forecast.Quarter) -> Bool { q.millimeters >= 0.1 }
        // Short enough for a small widget with a time after it.
        func word(_ code: Int) -> String {
            switch code {
            case 56, 57, 66, 67: return "Icy rain"
            case 71...77, 85, 86: return "Snow"
            case 95: return "Storm"
            case 96, 99: return "Hail"
            default: return "Rain"
            }
        }
        if wet(first) {
            // One dry quarter is a gap, not the end.
            guard let stop = ahead.indices.first(where: { !wet(ahead[$0]) && ($0 + 1 >= ahead.count || !wet(ahead[$0 + 1])) }) else {
                return "\(word(first.code)) for hours"
            }
            let minutes = ahead[stop].end.addingTimeInterval(-900).timeIntervalSince(now) / 60
            return minutes > 120 ? "\(word(first.code)) until \(hour(ahead[stop].end.addingTimeInterval(-900), f))"
                : "\(word(first.code)) stops in \(rounded(minutes)) min"
        }
        guard let next = ahead.first(where: wet) else { return nil }
        let start = next.end.addingTimeInterval(-900), minutes = start.timeIntervalSince(now) / 60
        if minutes < 5 { return "\(word(next.code)) any minute" }
        if minutes <= 120 { return "\(word(next.code)) in \(rounded(minutes)) min" }
        return "\(word(next.code)) at \(hour(start, f))"
    }

    private static func rounded(_ minutes: Double) -> Int { max(5, Int((minutes / 5).rounded()) * 5) }

    /// The time where the weather is, which may not be this Mac's time zone.
    private static func hour(_ date: Date, _ f: Forecast) -> String {
        let whole = Int(date.timeIntervalSince1970 + Double(f.utcOffset)) % 3600 == 0
        var style = whole ? Date.FormatStyle.dateTime.hour() : Date.FormatStyle.dateTime.hour().minute()
        style.timeZone = TimeZone(secondsFromGMT: f.utcOffset) ?? .current
        return date.formatted(style)
    }

    /// WMO weather codes, as listed at open-meteo.com/en/docs.
    static func condition(_ code: Int, day: Bool) -> (name: String, symbol: String) {
        switch code {
        case 0: return ("Clear", day ? "sun.max" : "moon.stars")
        case 1: return ("Mostly clear", day ? "sun.max" : "moon.stars")
        case 2: return ("Partly cloudy", day ? "cloud.sun" : "cloud.moon")
        case 3: return ("Cloudy", "cloud")
        case 45, 48: return ("Fog", "cloud.fog")
        case 51, 53, 55: return ("Drizzle", "cloud.drizzle")
        case 56, 57, 66, 67: return ("Freezing rain", "cloud.sleet")
        case 61, 63: return ("Rain", "cloud.rain")
        case 65: return ("Heavy rain", "cloud.heavyrain")
        case 71, 73, 75, 77: return ("Snow", "cloud.snow")
        case 80, 81: return ("Showers", day ? "cloud.sun.rain" : "cloud.moon.rain")
        case 82: return ("Heavy showers", "cloud.heavyrain")
        case 85, 86: return ("Snow showers", "cloud.snow")
        case 95: return ("Thunderstorm", "cloud.bolt.rain")
        case 96, 99: return ("Hail", "cloud.hail")
        default: return ("", "cloud")
        }
    }

    /// The next hours' temperatures, moved to sit just above the bottom of a line that starts at zero.
    static func line(_ f: Forecast, at now: Date) -> [Double] {
        let t = f.hours.filter { $0.time > now.addingTimeInterval(-3600) }.map(\.celsius)
        guard let low = t.min(), let high = t.max(), t.count > 2 else { return [] }
        let span = max(high - low, 4)
        return t.map { $0 - low + span * 0.25 }
    }

    // MARK: Simple look

    override func glance(at now: Date) -> Glance {
        guard place != nil else {
            if usesLocation { return Glance(value: "", caption: locationAccess != .allowed ? "location is off" : lost ? "couldn't find you" : "finding you", art: .symbol("location")) }
            return Glance(value: "", caption: "add your city", art: .symbol("cloud.sun"))
        }
        guard let f = current(at: now) else {
            return Glance(value: "", caption: failed ? "no connection" : "one moment", art: .symbol(failed ? "icloud.slash" : "cloud"))
        }
        let sky = Self.condition(f.code, day: f.day).name.lowercased()
        let caption = Self.age(f, at: now) ?? Self.outlook(f, at: now)?.lowercasedFirst ?? sky
        return Glance(value: degrees(f.celsius), caption: caption, art: .line(Self.line(f, at: now)))
    }

    override func loadSample() {
        let now = Date()
        place = Place(name: "Portland", region: "Oregon, United States", latitude: 45.52, longitude: -122.68)
        let hours = [11.0, 12, 13.5, 14.2, 14, 13, 11.8, 10.5, 9.6, 9, 8.6, 8.4]
        forecast = Forecast(
            fetched: now, celsius: 11.4, code: 2, day: true, high: 14.2, low: 6.8,
            hours: hours.enumerated().map { .init(time: now.addingTimeInterval(Double($0) * 3600), celsius: $1) },
            quarters: (0..<48).map { i in
                .init(end: now.addingTimeInterval(Double(i) * 900 + 600), millimeters: (2...9).contains(i) ? 0.4 : 0, code: 61)
            },
            utcOffset: TimeZone.current.secondsFromGMT())
    }
}

private extension String {
    var lowercasedFirst: String { prefix(1).lowercased() + dropFirst() }
}

/// Finds this Mac, roughly, once the person has asked for that. Main thread. Never prompts by itself.
private final class WeatherLocator: NSObject, CLLocationManagerDelegate {
    private unowned let store: WeatherStore
    private let manager = CLLocationManager()
    private var last = Date.distantPast

    init(_ store: WeatherStore) {
        self.store = store
        super.init()
        manager.desiredAccuracy = kCLLocationAccuracyThreeKilometers
        manager.delegate = self
    }

    func follow() {
        let access = access
        store.located(access, nil)
        // Asking for a position while the choice is still open would show the system's question.
        guard access == .allowed, store.usesLocation, Date().timeIntervalSince(last) > 1800 else { return }
        last = Date()
        manager.requestLocation()
    }

    private var access: WeatherStore.LocationAccess {
        switch manager.authorizationStatus {
        case .notDetermined: return .notAsked
        case .denied, .restricted: return .denied
        default: return .allowed
        }
    }

    func locationManagerDidChangeAuthorization(_ manager: CLLocationManager) { follow() }

    func locationManager(_ manager: CLLocationManager, didUpdateLocations locations: [CLLocation]) {
        if let here = locations.last { store.located(.allowed, here.coordinate) }
    }

    func locationManager(_ manager: CLLocationManager, didFailWithError error: Error) {
        // Tried again at the next refresh.
        last = .distantPast
        store.located(access, nil, lost: true)
    }
}

struct WeatherWidget: FeatureWidget {
    static let shared = WeatherStore.shared
    static let sample = WeatherStore.sample
    static var options: AnyView? { AnyView(WeatherOptions(store: .shared)) }
    @ObservedObject var store: WeatherStore

    var body: some View {
        if store.place == nil {
            setup
        } else {
            TimelineView(.periodic(from: .now, by: 60)) { context in weather(at: context.date) }
        }
    }

    @ViewBuilder private func weather(at now: Date) -> some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader(store.place?.name ?? "Weather", store.usesLocation ? "location.fill" : "mappin")
            if let f = store.current(at: now) {
                let sky = WeatherStore.condition(f.code, day: f.day)
                HStack(alignment: .center) {
                    Text(store.degrees(f.celsius)).font(G.number(36, weight: .medium)).lineLimit(1).minimumScaleFactor(0.7)
                    Spacer(minLength: 4)
                    Image(systemName: sky.symbol).font(.system(size: 24, weight: .light)).accessibilityLabel(sky.name)
                }
                .frame(height: 44)
                .padding(.top, 3)
                Text(WeatherStore.outlook(f, at: now) ?? sky.name).font(G.bodyStrong).lineLimit(1).minimumScaleFactor(0.85)
                Text(detail(f, at: now)).font(G.caption).foregroundStyle(G.secondary).lineLimit(1).minimumScaleFactor(0.85).padding(.top, 2)
                Spacer(minLength: 4)
                SparkLine(values: WeatherStore.line(f, at: now), lineWidth: 1.3).frame(height: 24)
            } else if store.failed {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Couldn't get the weather. Check your connection.").font(G.body).foregroundStyle(G.secondary).lineLimit(3)
                        .fixedSize(horizontal: false, vertical: true)
                    ActionChip("Try again") { store.refreshNow() }
                }
                .frame(maxHeight: .infinity, alignment: .center)
            } else {
                Text("Getting the weather…").font(G.body).foregroundStyle(G.secondary).frame(maxHeight: .infinity, alignment: .center)
            }
        }
    }

    private func detail(_ f: WeatherStore.Forecast, at now: Date) -> String {
        let range = [f.high.map { "High \(store.degrees($0))" }, f.low.map { "low \(store.degrees($0))" }].compactMap { $0 }.joined(separator: ", ")
        guard let age = WeatherStore.age(f, at: now) else { return range }
        return store.failed ? "No connection, \(age)" : age
    }

    @ViewBuilder private var setup: some View {
        VStack(alignment: .leading, spacing: 8) {
            WidgetHeader("Weather", "cloud.sun")
            if store.usesLocation, store.locationAccess == .allowed {
                Text(store.lost ? "Couldn't find where you are." : "Finding where you are…").font(G.body).foregroundStyle(G.secondary).lineLimit(2)
                Spacer(minLength: 0)
                if store.lost { ActionChip("Try again", prominent: true) { store.useLocation() } }
                ActionChip("Type a city instead") { store.forgetPlace() }
            } else {
                WeatherCityField(store: store, compact: true)
                Spacer(minLength: 0)
                if store.search == .idle {
                    if store.usesLocation, store.locationAccess == .denied {
                        Text("Location is off for this app.").font(G.caption).foregroundStyle(G.secondary)
                    }
                    ActionChip(store.usesLocation && store.locationAccess == .denied ? "Open Settings" : "Use my location", symbol: "location.fill") {
                        store.useLocation()
                    }
                }
            }
        }
    }
}

/// A city field with up to three matches to choose from.
private struct WeatherCityField: View {
    @ObservedObject var store: WeatherStore
    var compact: Bool
    @State private var city = ""
    @FocusState private var focused: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: compact ? 4 : 8) {
            if compact {
                TextField("", text: $city, prompt: Text("Your city").foregroundStyle(G.tertiary))
                    .focused($focused).widgetField(focused: focused).onSubmit { store.find(city) }
            } else {
                TextField("City", text: $city, prompt: Text("Type a city, press return")).textFieldStyle(.roundedBorder).onSubmit { store.find(city) }
            }
            switch store.search {
            case .idle: EmptyView()
            case .searching: hint("Looking…")
            case .none: hint("No city by that name.")
            case .failed: hint("Couldn't search. Check your connection.")
            case .found(let places):
                ForEach(Array(places.enumerated()), id: \.offset) { _, p in
                    Button { store.choose(p); city = "" } label: {
                        HStack(spacing: 5) {
                            Text(p.name).font(G.bodyStrong).lineLimit(1).layoutPriority(1)
                            Text(p.region).font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
                            Spacer(minLength: 0)
                        }
                        .frame(height: 20)
                        .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .help([p.name, p.region].joined(separator: ", "))
                }
            }
        }
        .onChange(of: city) { if store.search != .idle, store.search != .searching { store.clearSearch() } }
    }

    private func hint(_ text: String) -> some View {
        Text(text).font(G.caption).foregroundStyle(G.secondary).lineLimit(2).fixedSize(horizontal: false, vertical: true)
    }
}

private struct WeatherOptions: View {
    @ObservedObject var store: WeatherStore

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            LabeledContent("Showing") {
                Text(store.place.map { $0.region.isEmpty ? $0.name : "\($0.name), \($0.region)" } ?? "Nothing yet").lineLimit(1)
            }
            WeatherCityField(store: store, compact: false)
            Button(store.usesLocation && store.locationAccess == .denied ? "Location is off. Open Settings" : "Use my location") { store.useLocation() }
                .disabled(store.usesLocation && store.locationAccess == .allowed && !store.lost)
            Picker("Temperature", selection: Binding(get: { store.unit }, set: { store.setUnit($0) })) {
                ForEach(WeatherStore.Unit.allCases, id: \.self) { Text($0.title).tag($0) }
            }
            DeskNote("The city you type goes to Open-Meteo to find it. For the forecast, only a position rounded to about 1 km is sent. Rain times are most precise in North America and Central Europe, and estimated from the hourly forecast elsewhere.")
            Button("Weather data by Open-Meteo.com") { OpenIn.url(WeatherService.website) }.buttonStyle(.link).font(.system(size: 11.5))
        }
        .font(.system(size: 12.5))
    }
}
