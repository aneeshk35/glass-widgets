import AppKit
import SwiftUI

final class ClockCalendarStore: FeatureStore {
    static let shared = ClockCalendarStore(.clock)
    static let sample = ClockCalendarStore(.clock, sample: true)

    enum Style: String, Codable, CaseIterable {
        case digital, analog, words
        var title: String { rawValue.capitalized }
    }

    @Published var style = Style.digital { didSet { if style != oldValue { save(style, "style") } } }
    @Published var seconds = false { didSet { if seconds != oldValue { save(seconds, "seconds") } } }
    /// Bumped when the clock itself changes (waking up, a new time zone, 12 or 24 hour), so the views start over.
    @Published private(set) var epoch = 0

    private var observers: [(NotificationCenter, NSObjectProtocol)] = []

    override init(_ kind: WidgetKind, sample: Bool = false) {
        super.init(kind, sample: sample)
        guard !sample else { return }
        // Set this way so restoring a choice doesn't count as changing it.
        _style = Published(initialValue: load("style") ?? .digital)
        _seconds = Published(initialValue: load("seconds") ?? false)
    }

    override var interval: TimeInterval { .infinity }

    override func activeChanged(_ active: Bool) {
        observers.forEach { $0.0.removeObserver($0.1) }
        observers = []
        guard active else { return }
        let names: [(NotificationCenter, Notification.Name)] = [
            (NSWorkspace.shared.notificationCenter, NSWorkspace.didWakeNotification),
            (.default, .NSSystemClockDidChange), (.default, .NSSystemTimeZoneDidChange), (.default, NSLocale.currentLocaleDidChangeNotification),
        ]
        observers = names.map { center, name in
            (center, center.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in self?.epoch += 1 })
        }
        epoch += 1
    }

    // MARK: Words

    /// To the nearest five minutes, the way people say it: ("ten past", "four"). The first part is
    /// empty on the hour.
    static func words(_ date: Date, calendar: Calendar = .autoupdatingCurrent) -> (lead: String, hour: String) {
        let numbers = ["twelve", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven"]
        let c = calendar.dateComponents([.hour, .minute], from: date)
        let five = Int((Double(c.minute ?? 0) / 5).rounded())
        let hour = (c.hour ?? 0) + (five > 6 ? 1 : 0)
        if five == 0 || five == 12 {
            if hour % 24 == 0 { return ("", "midnight") }
            return hour == 12 ? ("", "noon") : ("", "\(numbers[hour % 12]) o'clock")
        }
        let names = ["", "five", "ten", "quarter", "twenty", "twenty five", "half"]
        return (five > 6 ? "\(names[12 - five]) to" : "\(names[five]) past", numbers[hour % 12])
    }

    // MARK: Month

    struct Month: Equatable {
        /// One letter a day, from the region's first day of the week.
        var letters: [String]
        /// Weeks of seven, nil outside the month.
        var weeks: [[Int?]]
        var today: Int
    }

    static func month(_ date: Date, calendar: Calendar = .autoupdatingCurrent) -> Month {
        let all = calendar.veryShortStandaloneWeekdaySymbols, first = calendar.firstWeekday - 1
        let letters = Array(all[first...] + all[..<first])
        guard let days = calendar.range(of: .day, in: .month, for: date), let start = calendar.dateInterval(of: .month, for: date)?.start else {
            return Month(letters: letters, weeks: [], today: 0)
        }
        let blanks = (calendar.component(.weekday, from: start) - calendar.firstWeekday + 7) % 7
        var cells: [Int?] = Array(repeating: nil, count: blanks) + days.map { $0 }
        while cells.count % 7 != 0 { cells.append(nil) }
        return Month(letters: letters, weeks: stride(from: 0, to: cells.count, by: 7).map { Array(cells[$0..<$0 + 7]) }, today: calendar.component(.day, from: date))
    }

    override func glance(at now: Date) -> Glance {
        let art: AnyView
        switch style {
        case .digital: art = AnyView(DayHeroTime().id(epoch))
        case .analog: art = AnyView(ClockFace(seconds: seconds).frame(width: 106, height: 106).id(epoch))
        case .words: art = AnyView(HeroWords().id(epoch))
        }
        // The hands and words show the time themselves; this is for VoiceOver.
        return Glance(value: DayClock.full(now), caption: DayClock.date(now, "EEEEdMMM"), art: .view(art))
    }

    override func loadSample() {}
}

/// Runs its content every minute, on the minute, or every second when seconds are shown.
private struct ClockTicker<Content: View>: View {
    let seconds: Bool
    @ViewBuilder let content: (Date) -> Content

    var body: some View {
        if seconds {
            TimelineView(.periodic(from: Date(timeIntervalSinceReferenceDate: Date.now.timeIntervalSinceReferenceDate.rounded(.down)), by: 1)) { content($0.date) }
        } else {
            TimelineView(.everyMinute) { content($0.date) }
        }
    }
}

private struct HeroWords: View {
    @ObservedObject private var settings = Settings.shared

    var body: some View {
        TimelineView(.everyMinute) { context in
            let w = ClockCalendarStore.words(context.date)
            VStack(spacing: -2) {
                if !w.lead.isEmpty { Text(w.lead).font(settings.simpleFont.hero(21)).foregroundStyle(G.secondary) }
                Text(w.hour).font(settings.simpleFont.hero(33))
            }
            .lineLimit(1)
            .minimumScaleFactor(0.5)
            .frame(width: 138)
        }
    }
}

/// A plain dial: twelve marks and two hands, and a thin third one when seconds are on.
private struct ClockFace: View {
    var seconds = false

    var body: some View {
        ClockTicker(seconds: seconds) { date in
            Canvas { ctx, size in
                let r = min(size.width, size.height) / 2, center = CGPoint(x: size.width / 2, y: size.height / 2)
                let small = r < 30
                let c = Calendar.autoupdatingCurrent.dateComponents([.hour, .minute, .second], from: date)
                let minute = Double(c.minute ?? 0), hour = Double((c.hour ?? 0) % 12) + minute / 60

                func point(_ turn: Double, _ distance: CGFloat) -> CGPoint {
                    let a = turn * 2 * .pi - .pi / 2
                    return CGPoint(x: center.x + cos(a) * distance, y: center.y + sin(a) * distance)
                }
                func hand(_ turn: Double, from: CGFloat, to: CGFloat, width: CGFloat, _ opacity: Double) {
                    var p = Path()
                    p.move(to: point(turn, from))
                    p.addLine(to: point(turn, to))
                    ctx.stroke(p, with: .color(.white.opacity(opacity)), style: StrokeStyle(lineWidth: width, lineCap: .round))
                }

                ctx.fill(Path(ellipseIn: CGRect(x: center.x - r, y: center.y - r, width: r * 2, height: r * 2)), with: .color(.white.opacity(0.05)))
                if !small {
                    for i in 0..<60 where i % 5 != 0 { hand(Double(i) / 60, from: r * 0.93, to: r * 0.95, width: 0.8, 0.22) }
                }
                for i in 0..<12 {
                    let quarter = i % 3 == 0
                    hand(Double(i) / 12, from: r * (quarter ? 0.82 : 0.87), to: r * 0.94, width: small ? 1 : (quarter ? 1.8 : 1.2), quarter ? 0.85 : 0.4)
                }
                hand(hour / 12, from: 0, to: r * 0.5, width: small ? 2.4 : 4, 0.95)
                hand(minute / 60, from: 0, to: r * 0.76, width: small ? 1.6 : 2.6, 0.95)
                if seconds {
                    let s = Double(c.second ?? 0) / 60
                    hand(s, from: -r * 0.14, to: r * 0.84, width: small ? 0.6 : 0.9, 0.6)
                }
                let hub: CGFloat = small ? 1.8 : 3.4
                ctx.fill(Path(ellipseIn: CGRect(x: center.x - hub, y: center.y - hub, width: hub * 2, height: hub * 2)), with: .color(.white))
                if !small { ctx.fill(Path(ellipseIn: CGRect(x: center.x - 1.2, y: center.y - 1.2, width: 2.4, height: 2.4)), with: .color(.black.opacity(0.7))) }
            }
        }
        .accessibilityHidden(true)
    }
}

struct ClockCalendarWidget: FeatureWidget {
    static let shared = ClockCalendarStore.shared
    static let sample = ClockCalendarStore.sample
    static var options: AnyView? { AnyView(ClockCalendarOptions(store: shared)) }
    @ObservedObject var store: ClockCalendarStore

    var body: some View {
        VStack(spacing: 0) {
            HStack(alignment: .center, spacing: 6) {
                switch store.style {
                case .digital:
                    ClockTicker(seconds: store.seconds) { digits($0) }
                case .analog:
                    ClockFace(seconds: store.seconds).frame(width: 38, height: 38)
                case .words:
                    TimelineView(.everyMinute) { context in
                        let w = ClockCalendarStore.words(context.date)
                        VStack(alignment: .leading, spacing: -1) {
                            if !w.lead.isEmpty { Text(w.lead).font(.system(size: 13, weight: .light)).foregroundStyle(G.secondary) }
                            Text(w.hour).font(.system(size: 17, weight: .light))
                        }
                        .lineLimit(1)
                        .minimumScaleFactor(0.7)
                    }
                }
                Spacer(minLength: 0)
                TimelineView(.everyMinute) { context in date(context.date) }
                    .fixedSize().layoutPriority(1)
            }
            .frame(height: 36)
            Spacer(minLength: 0)
            TimelineView(.everyMinute) { context in MonthGrid(month: ClockCalendarStore.month(context.date)) }
        }
        .id(store.epoch)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    private func digits(_ now: Date) -> some View {
        let suffix = DayClock.suffix(now)
        return HStack(alignment: .center, spacing: 3) {
            Text(DayClock.time(now)).font(.system(size: 33, weight: .thin).monospacedDigit())
            VStack(alignment: .leading, spacing: 0) {
                if !suffix.isEmpty { Text(suffix) }
                if store.seconds { Text(DayClock.date(now, "ss")) }
            }
            .font(.system(size: 9, weight: .medium).monospacedDigit())
            .foregroundStyle(G.secondary)
        }
        .lineLimit(1)
        .fixedSize()
    }

    private func date(_ now: Date) -> some View {
        VStack(alignment: .trailing, spacing: 0) {
            Text(DayClock.date(now, "EEE")).foregroundStyle(G.secondary)
            Text(DayClock.date(now, store.style == .analog ? "dMMMM" : "MMM")).foregroundStyle(G.primary)
        }
        .font(.system(size: 10.5, weight: .medium))
        .lineLimit(1)
        .minimumScaleFactor(0.7)
    }
}

private struct MonthGrid: View {
    let month: ClockCalendarStore.Month

    var body: some View {
        let tall = month.weeks.count > 5
        VStack(spacing: 0) {
            HStack(spacing: 0) {
                ForEach(Array(month.letters.enumerated()), id: \.offset) { _, s in
                    Text(s).font(.system(size: 7.5, weight: .semibold)).foregroundStyle(G.tertiary).frame(maxWidth: .infinity)
                }
            }
            .frame(height: 11)
            ForEach(Array(month.weeks.enumerated()), id: \.offset) { _, week in
                HStack(spacing: 0) {
                    ForEach(Array(week.enumerated()), id: \.offset) { _, day in
                        let today = day == month.today
                        Text(day.map(String.init) ?? "")
                            .font(.system(size: 9, weight: today ? .bold : .regular).monospacedDigit())
                            .foregroundStyle(today ? Color.black.opacity(0.85) : Color.white.opacity(0.75))
                            .frame(maxWidth: .infinity)
                            .background { if today { Circle().fill(.white.opacity(0.92)).frame(width: 14, height: 14) } }
                    }
                }
                .frame(height: tall ? 13.5 : 15)
            }
        }
        .accessibilityHidden(true)
    }
}

private struct ClockCalendarOptions: View {
    @ObservedObject var store: ClockCalendarStore

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Picker("Style", selection: $store.style) {
                ForEach(ClockCalendarStore.Style.allCases, id: \.self) { Text($0.title).tag($0) }
            }
            .pickerStyle(.segmented)
            .labelsHidden()
            DayToggle("Show seconds", "On the analog dial and the detailed clock", isOn: $store.seconds)
                .disabled(store.style == .words)
            NoteLine("clock", "12 or 24 hour time follows System Settings.")
        }
    }
}
