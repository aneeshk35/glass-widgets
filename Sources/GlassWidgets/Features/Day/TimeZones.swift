import SwiftUI

final class TimeZonesStore: FeatureStore {
    static let shared = TimeZonesStore(.timeZones)
    static let sample = TimeZonesStore(.timeZones, sample: true)

    struct Person: Codable, Identifiable, Equatable {
        var id = UUID()
        /// Empty for just a city.
        var name: String
        var city: String
        var zone: String

        var title: String { name.isEmpty ? city : name }
        var timeZone: TimeZone { TimeZone(identifier: zone) ?? .autoupdatingCurrent }
    }

    /// Working hours, by the clock where each person is.
    struct Hours: Codable, Equatable {
        var from = 9
        var to = 17
        func contains(_ hour: Int) -> Bool { from < to ? (from..<to).contains(hour) : (hour >= from || hour < to) }
    }

    @Published var people: [Person] = [] { didSet { if people != oldValue { save(people, "people") } } }
    @Published var hours = Hours() { didSet { if hours != oldValue { save(hours, "hours") } } }
    /// Where on today's strip the person has dragged to, 0 to 1. nil is now.
    @Published private(set) var scrub: Double?
    private var release: DispatchWorkItem?

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        guard !sample else { return }
        // Set this way so restoring a choice doesn't count as changing it.
        _people = Published(initialValue: load("people") ?? [])
        _hours = Published(initialValue: load("hours") ?? Hours())
    }

    override var interval: TimeInterval { .infinity }

    /// Another hour stays up for a minute, then the widget goes back to now: old times left on a
    /// desktop would be read as the real ones.
    func scrub(to value: Double?) {
        release?.cancel()
        release = nil
        if scrub != value { scrub = value }
        guard value != nil else { return }
        let work = DispatchWorkItem { [weak self] in self?.scrub = nil }
        release = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 60, execute: work)
    }

    func add(_ city: CitySearch.City, name: String) {
        people.append(Person(name: name.trimmingCharacters(in: .whitespacesAndNewlines), city: city.name, zone: city.zone))
    }

    func move(_ id: UUID, by step: Int) {
        guard let i = people.firstIndex(where: { $0.id == id }), people.indices.contains(i + step) else { return }
        people.swapAt(i, i + step)
    }

    // MARK: Time

    /// Your own day around `now`. 23 or 25 hours long when the clocks change.
    static func day(_ now: Date, in zone: TimeZone = .autoupdatingCurrent) -> DateInterval {
        var c = Calendar(identifier: .gregorian)
        c.timeZone = zone
        return c.dateInterval(of: .day, for: now) ?? DateInterval(start: now, duration: 86_400)
    }

    /// A place on the strip as a time, to the quarter hour.
    static func date(at fraction: Double, in day: DateInterval) -> Date {
        let quarters = (day.duration * fraction / 900).rounded()
        return day.start.addingTimeInterval(min(max(quarters * 900, 0), day.duration - 900))
    }

    /// When it's `hour` o'clock that day, also on a day the clocks change.
    static func moment(_ hour: Int, in day: DateInterval, zone: TimeZone = .autoupdatingCurrent) -> Date {
        var c = Calendar(identifier: .gregorian)
        c.timeZone = zone
        return c.date(bySettingHour: hour, minute: 0, second: 0, of: day.start) ?? day.start
    }

    static func hour(_ date: Date, in zone: TimeZone) -> Int {
        var c = Calendar(identifier: .gregorian)
        c.timeZone = zone
        return c.component(.hour, from: date)
    }

    func working(_ date: Date, in zone: TimeZone) -> Bool {
        var c = Calendar(identifier: .gregorian)
        c.timeZone = zone
        if let region = Self.otherWeekends[zone.identifier] { c.locale = Locale(identifier: "en_" + region) }
        return hours.contains(c.component(.hour, from: date)) && !c.isDateInWeekend(date)
    }

    /// Where the weekend isn't Saturday and Sunday. The system knows it by region, not by time zone.
    /// It has Algeria wrong, so that borrows Egypt's.
    private static let otherWeekends = [
        "Asia/Riyadh": "SA", "Asia/Kuwait": "KW", "Asia/Qatar": "QA", "Asia/Bahrain": "BH", "Asia/Muscat": "OM", "Asia/Aden": "YE", "Asia/Baghdad": "IQ",
        "Asia/Amman": "JO", "Asia/Damascus": "SY", "Asia/Jerusalem": "IL", "Asia/Tehran": "IR", "Asia/Kabul": "AF", "Africa/Cairo": "EG",
        "Africa/Khartoum": "SD", "Africa/Tripoli": "LY", "Africa/Algiers": "EG", "Asia/Dhaka": "BD",
    ]

    /// -1, 0 or 1 (or more, across the date line): their date against yours.
    static func dayOffset(_ date: Date, in zone: TimeZone, from home: TimeZone = .autoupdatingCurrent) -> Int {
        Int((dayNumber(date, zone) - dayNumber(date, home)).rounded())
    }

    private static func dayNumber(_ date: Date, _ zone: TimeZone) -> Double {
        ((date.timeIntervalSince1970 + Double(zone.secondsFromGMT(for: date))) / 86_400).rounded(.down)
    }

    struct Overlap: Equatable {
        var start: Date
        var end: Date
        var count: Int
        var total: Int
    }

    /// How many are inside working hours at each quarter hour of the day. By the clock only, so the
    /// strip is just as useful for planning on a weekend.
    static func counts(_ zones: [TimeZone], hours: Hours, in day: DateInterval) -> [Int] {
        (0..<Int(day.duration / 900)).map { i in
            let t = day.start.addingTimeInterval(Double(i) * 900)
            return zones.filter { hours.contains(hour(t, in: $0)) }.count
        }
    }

    /// The longest stretch of your own working hours (you're the first of `zones`) with the most people
    /// in it. nil when nobody shares any with you.
    static func overlap(_ zones: [TimeZone], hours: Hours, in day: DateInterval) -> Overlap? {
        guard let home = zones.first else { return nil }
        let you = counts([home], hours: hours, in: day)
        let counts = zip(counts(zones, hours: hours, in: day), you).map { $0 * $1 }
        guard let most = counts.max(), most >= 2 else { return nil }
        var best = 0..<0, i = 0
        while i < counts.count {
            guard counts[i] == most else { i += 1; continue }
            var j = i
            while j < counts.count, counts[j] == most { j += 1 }
            if j - i > best.count { best = i..<j }
            i = j
        }
        return Overlap(start: day.start.addingTimeInterval(Double(best.lowerBound) * 900), end: day.start.addingTimeInterval(Double(best.upperBound) * 900),
                       count: most, total: zones.count)
    }

    override func glance(at now: Date) -> Glance {
        guard let p = people.first else { return Glance(value: "", caption: "add a city", art: .symbol("globe")) }
        let zone = p.timeZone, off = Self.dayOffset(now, in: zone)
        let place = p.name.isEmpty ? p.city : "\(p.name), \(p.city)"
        return Glance(value: DayClock.full(now, in: zone), caption: off == 0 ? place : "\(p.title), \(Self.dayWord(off))",
                      art: .view(AnyView(DayHeroTime(zone: zone))))
    }

    static func dayWord(_ offset: Int) -> String {
        offset == 0 ? "" : (offset == 1 ? "tomorrow" : (offset == -1 ? "yesterday" : (offset > 0 ? "+\(offset) days" : "\(offset) days")))
    }

    override func loadSample() {
        people = [
            Person(name: "Maya", city: "London", zone: "Europe/London"),
            Person(name: "Kenji", city: "Tokyo", zone: "Asia/Tokyo"),
            Person(name: "Sofia", city: "New York", zone: "America/New_York"),
            Person(name: "", city: "Sydney", zone: "Australia/Sydney"),
        ]
    }
}

struct TimeZonesWidget: FeatureWidget {
    static let shared = TimeZonesStore.shared
    static let sample = TimeZonesStore.sample
    static var options: AnyView? { AnyView(TimeZonesOptions(store: shared)) }
    @ObservedObject var store: TimeZonesStore

    /// One column has room for the city; more people go in two.
    private static let oneColumn = 4, most = 8

    var body: some View {
        if store.people.isEmpty {
            VStack(alignment: .leading, spacing: 0) {
                WidgetHeader("Team Time Zones", "globe")
                SetupHint("See what time it is for the people you work with, and when you're all awake.", button: "Add someone") {
                    if !store.isSample { WidgetOptions.show(.timeZones) }
                }
            }
        } else {
            TimelineView(.everyMinute) { context in content(now: max(context.date, .now)) }
        }
    }

    private func content(now: Date) -> some View {
        let day = TimeZonesStore.day(now)
        let shown = store.scrub.map { TimeZonesStore.date(at: $0, in: day) } ?? now
        let zones = [TimeZone.autoupdatingCurrent] + store.people.map(\.timeZone)
        let best = TimeZonesStore.overlap(zones, hours: store.hours, in: day)
        let people = Array(store.people.prefix(Self.most))
        return VStack(alignment: .leading, spacing: 0) {
            WidgetHeader("Team Time Zones", "globe") {
                if store.scrub != nil {
                    Text("At \(DayClock.full(shown)) your time").font(G.caption).foregroundStyle(G.primary)
                    IconButton("arrow.uturn.backward", "Back to now", size: 9.5) { store.scrub(to: nil) }
                } else {
                    Text(headline(best)).font(G.caption).foregroundStyle(G.secondary).lineLimit(1)
                        .help(best.map { "\($0.count) of \($0.total) are in working hours then, counting you" } ?? "")
                }
            }
            Group {
                if people.count <= Self.oneColumn {
                    VStack(spacing: 0) { ForEach(people) { PersonLine(person: $0, date: shown, working: store.working(shown, in: $0.timeZone), wide: true) } }
                } else {
                    let half = (people.count + 1) / 2
                    HStack(alignment: .top, spacing: 18) {
                        VStack(spacing: 0) { ForEach(people[..<half]) { PersonLine(person: $0, date: shown, working: store.working(shown, in: $0.timeZone), wide: false) } }
                        VStack(spacing: 0) { ForEach(people[half...]) { PersonLine(person: $0, date: shown, working: store.working(shown, in: $0.timeZone), wide: false) } }
                    }
                }
            }
            .padding(.top, 4)
            Spacer(minLength: 2)
            DayStrip(counts: TimeZonesStore.counts(zones, hours: store.hours, in: day), day: day, shown: shown) { store.scrub(to: $0) }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
    }

    private func headline(_ best: TimeZonesStore.Overlap?) -> String {
        let more = store.people.count - Self.most
        let hours = best.map { "Best \(DayClock.full($0.start)) to \(DayClock.full($0.end))" } ?? "No shared hours"
        return more > 0 ? "+\(more) more · " + hours : hours
    }
}

private struct PersonLine: View {
    let person: TimeZonesStore.Person
    let date: Date
    let working: Bool
    let wide: Bool

    var body: some View {
        let zone = person.timeZone, offset = TimeZonesStore.dayOffset(date, in: zone)
        let day = wide ? TimeZonesStore.dayWord(offset) : (offset == 0 ? "" : (offset > 0 ? "+\(offset)d" : "\(offset)d"))
        HStack(spacing: 7) {
            Circle().fill(working ? AnyShapeStyle(Color.white) : AnyShapeStyle(G.track)).frame(width: 5, height: 5)
            Text(person.title).font(G.bodyStrong).lineLimit(1).layoutPriority(1)
            let detail = [wide && !person.name.isEmpty ? person.city : "", day].filter { !$0.isEmpty }.joined(separator: ", ")
            if !detail.isEmpty { Text(detail).font(G.caption).foregroundStyle(G.tertiary).lineLimit(1).fixedSize(horizontal: !wide, vertical: false) }
            Spacer(minLength: 0)
            Text(DayClock.full(date, in: zone)).font(G.number(12.5, weight: .medium)).fixedSize().layoutPriority(2)
        }
        .foregroundStyle(working ? G.primary : G.secondary)
        .frame(height: 20)
        .accessibilityElement(children: .combine)
        .accessibilityValue(working ? "working hours" : "")
    }
}

/// Today, midnight to midnight where you are. Brighter means more people at work. Drag to look ahead.
private struct DayStrip: View {
    let counts: [Int]
    let day: DateInterval
    let shown: Date
    let scrub: (Double) -> Void

    var body: some View {
        GeometryReader { geo in
            let w = geo.size.width
            let x = w * min(max(shown.timeIntervalSince(day.start) / day.duration, 0), 1)
            ZStack(alignment: .topLeading) {
                Canvas { ctx, size in
                    // One bar an hour; a clock change day has 23 or 25.
                    let hours = max(counts.count / 4, 1), step = size.width / CGFloat(hours), most = max(counts.max() ?? 0, 1)
                    for h in 0..<hours {
                        let part = counts[(h * 4)..<min(h * 4 + 4, counts.count)]
                        let share = Double(part.reduce(0, +)) / Double(max(part.count, 1) * most)
                        let r = CGRect(x: CGFloat(h) * step + 1, y: 3, width: step - 2, height: 9)
                        ctx.fill(Path(roundedRect: r, cornerRadius: 2.5), with: .color(.white.opacity(0.09 + 0.6 * share * share)))
                    }
                }
                .frame(height: 15)
                ForEach([0, 6, 12, 18], id: \.self) { h in
                    let at = TimeZonesStore.moment(h, in: day)
                    Text(label(h, at)).font(.system(size: 8.5, weight: .medium).monospacedDigit()).foregroundStyle(G.tertiary)
                        .offset(x: w * at.timeIntervalSince(day.start) / day.duration + 1, y: 14)
                }
                Capsule().fill(.white).frame(width: 2.5, height: 15).offset(x: min(max(x - 1.25, 0), w - 2.5))
                    .shadow(color: .black.opacity(0.5), radius: 1.5)
            }
            .contentShape(Rectangle())
            .gesture(DragGesture(minimumDistance: 0).onChanged { scrub(min(max($0.location.x / max(w, 1), 0), 1)) })
        }
        .frame(height: 25)
        .help("Drag to see another hour")
        .accessibilityElement()
        .accessibilityLabel("Hour of the day")
        .accessibilityValue(DayClock.full(shown))
        .accessibilityAdjustableAction { direction in
            let now = shown.timeIntervalSince(day.start) / day.duration
            scrub(min(max(now + (direction == .increment ? 1 : -1) / 24, 0), 1))
        }
    }

    private func label(_ hour: Int, _ date: Date) -> String {
        let suffix = DayClock.suffix(date)
        return suffix.isEmpty ? "\(hour)" : "\(hour % 12 == 0 ? 12 : hour % 12) \(suffix.lowercased())"
    }
}

private struct TimeZonesOptions: View {
    @ObservedObject var store: TimeZonesStore
    @State private var name = ""
    @State private var search = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            VStack(alignment: .leading, spacing: 8) {
                HStack(spacing: 8) {
                    TextField("Name (optional)", text: $name).frame(width: 120)
                    TextField("City", text: $search).onSubmit { if let first = matches.first { add(first) } }
                }
                .textFieldStyle(.roundedBorder)
                ForEach(matches) { c in
                    Button { add(c) } label: {
                        HStack(spacing: 6) {
                            Image(systemName: "plus.circle").foregroundStyle(.secondary)
                            Text(c.name)
                            Text(c.region).foregroundStyle(.secondary)
                            Spacer()
                            if let zone = TimeZone(identifier: c.zone) { Text(DayClock.full(.now, in: zone)).foregroundStyle(.secondary).monospacedDigit() }
                        }
                        .font(.system(size: 12.5))
                        .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                }
                if matches.isEmpty, !search.trimmingCharacters(in: .whitespaces).isEmpty {
                    Text("No city by that name. Try a bigger one nearby.").font(.system(size: 11.5)).foregroundStyle(.secondary)
                }
            }
            if !store.people.isEmpty {
                Divider()
                let list = VStack(spacing: 7) {
                    ForEach(Array(store.people.enumerated()), id: \.element.id) { i, p in row(p, first: i == 0, last: i == store.people.count - 1) }
                }
                if store.people.count > 7 { ScrollView { list }.frame(height: 210) } else { list }
            }
            Divider()
            DayOption("Working hours", "In each person's own time") {
                HStack(spacing: 4) {
                    hourPicker("Working hours start", $store.hours.from)
                    Text("to").font(.system(size: 12)).foregroundStyle(.secondary).fixedSize()
                    hourPicker("Working hours end", $store.hours.to)
                }
            }
            NoteLine("hand.draw", "Drag along the strip in the widget to see everyone's time at another hour. The simple look shows the first in the list.")
        }
    }

    private var matches: [CitySearch.City] { CitySearch.find(search, limit: 5) }

    private func add(_ c: CitySearch.City) {
        store.add(c, name: name)
        name = ""
        search = ""
    }

    private func row(_ p: TimeZonesStore.Person, first: Bool, last: Bool) -> some View {
        HStack(spacing: 6) {
            TextField(p.city, text: Binding(get: { p.name }, set: { new in
                if let i = store.people.firstIndex(where: { $0.id == p.id }) { store.people[i].name = new }
            }))
            .textFieldStyle(.roundedBorder)
            .frame(width: 130)
            Text(p.city).font(.system(size: 12)).foregroundStyle(.secondary).lineLimit(1)
            Spacer(minLength: 0)
            IconButton("chevron.up", "Move \(p.title) up", size: 9.5) { store.move(p.id, by: -1) }.disabled(first).opacity(first ? 0.3 : 1)
            IconButton("chevron.down", "Move \(p.title) down", size: 9.5) { store.move(p.id, by: 1) }.disabled(last).opacity(last ? 0.3 : 1)
            IconButton("xmark", "Remove \(p.title)", size: 9.5) { store.people.removeAll { $0.id == p.id } }
        }
    }

    private func hourPicker(_ title: String, _ value: Binding<Int>) -> some View {
        Picker(title, selection: value) {
            ForEach(0..<24, id: \.self) { h in
                Text(DayClock.full(Calendar.current.startOfDay(for: Date(timeIntervalSince1970: 1_750_000_000)).addingTimeInterval(Double(h) * 3600))).tag(h)
            }
        }
        .labelsHidden()
        .fixedSize()
    }
}
