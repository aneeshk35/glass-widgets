import AppKit
import EventKit
import SwiftUI

// Pieces the Day widgets share. Everything here is main thread only, apart from `DayEventKit`.

/// Times written the way this Mac writes them: 12 or 24 hour follows System Settings.
enum DayClock {
    private static var formatters: [String: DateFormatter] = [:]
    private static var pattern: String?
    private static var watching = false

    /// "14:05", or "2:05" on a 12-hour Mac (see `suffix`).
    static func time(_ date: Date, in zone: TimeZone = .autoupdatingCurrent) -> String {
        formatter(digits(), zone).string(from: date)
    }

    /// "PM" on a 12-hour Mac, empty on a 24-hour one.
    static func suffix(_ date: Date, in zone: TimeZone = .autoupdatingCurrent) -> String {
        systemPattern().contains { "abB".contains($0) } ? formatter("a", zone).string(from: date) : ""
    }

    static func full(_ date: Date, in zone: TimeZone = .autoupdatingCurrent) -> String {
        formatter(systemPattern(), zone).string(from: date)
    }

    /// A date from a template such as "EEEdMMM", in the order this Mac's region uses.
    static func date(_ date: Date, _ template: String, in zone: TimeZone = .autoupdatingCurrent) -> String {
        formatter(DateFormatter.dateFormat(fromTemplate: template, options: 0, locale: .autoupdatingCurrent) ?? template, zone).string(from: date)
    }

    /// "14:05" today, "Tue 14:05" on another day this week.
    static func when(_ date: Date, from now: Date) -> String {
        Calendar.autoupdatingCurrent.isDate(date, inSameDayAs: now) ? full(date) : self.date(date, "EEE") + " " + full(date)
    }

    private static func systemPattern() -> String {
        if let pattern { return pattern }
        if !watching {
            watching = true
            for name in [NSLocale.currentLocaleDidChangeNotification, .NSSystemTimeZoneDidChange] {
                NotificationCenter.default.addObserver(forName: name, object: nil, queue: .main) { _ in
                    formatters = [:]
                    pattern = nil
                }
            }
        }
        let p = DateFormatter.dateFormat(fromTemplate: "jmm", options: 0, locale: .autoupdatingCurrent) ?? "HH:mm"
        pattern = p
        return p
    }

    private static func digits() -> String { withoutSuffix(systemPattern()) }

    /// "h:mm a" to "h:mm". The space can be a narrow one.
    static func withoutSuffix(_ pattern: String) -> String {
        String(pattern.filter { !"abB".contains($0) }).trimmingCharacters(in: .whitespaces)
    }

    private static func formatter(_ format: String, _ zone: TimeZone) -> DateFormatter {
        let key = format + "|" + zone.identifier
        if let f = formatters[key] { return f }
        let f = DateFormatter()
        f.locale = .autoupdatingCurrent
        f.timeZone = TimeZone(identifier: zone.identifier) ?? zone
        f.dateFormat = format
        formatters[key] = f
        return f
    }
}

/// The hero time of a simple look. It keeps its own minute, because a glance is only redrawn every
/// so often and a clock that turns over late looks broken.
struct DayHeroTime: View {
    var zone: TimeZone = .autoupdatingCurrent
    @ObservedObject private var settings = Settings.shared

    var body: some View {
        TimelineView(.everyMinute) { context in
            HStack(alignment: .firstTextBaseline, spacing: 3) {
                Text(DayClock.time(context.date, in: zone)).font(settings.simpleFont.hero(52))
                let suffix = DayClock.suffix(context.date, in: zone)
                if !suffix.isEmpty { Text(suffix).font(settings.simpleFont.hero(14)).foregroundStyle(G.secondary) }
            }
            .lineLimit(1)
            .minimumScaleFactor(0.5)
            .frame(width: 138)
        }
    }
}

/// A ring with a countdown inside that ticks by itself while `end` is set.
struct DayHeroRing: View {
    let end: Date?
    let left: TimeInterval
    let length: TimeInterval
    @ObservedObject private var settings = Settings.shared

    var body: some View {
        if end != nil {
            TimelineView(.periodic(from: .now, by: 1)) { ring(at: $0.date) }
        } else {
            ring(at: .now)
        }
    }

    private func ring(at now: Date) -> some View {
        let s = end.map { max(0, $0.timeIntervalSince(now)) } ?? left
        return ZStack {
            RingGauge(value: length > 0 ? s / length : 0, lineWidth: 3)
            Text(DayCountdown.text(s)).font(settings.simpleFont.hero(28)).lineLimit(1).minimumScaleFactor(0.5).padding(13)
        }
        .frame(width: 96, height: 96)
    }
}

enum DayCountdown {
    /// "4:05", "1:20:00". Rounded up, so it reads 0:00 only when time is up.
    static func text(_ seconds: TimeInterval) -> String {
        let s = max(0, Int(seconds.rounded(.up)))
        let rest = String(format: "%02d", s % 60)
        return s >= 3600 ? "\(s / 3600):\(String(format: "%02d", (s % 3600) / 60)):\(rest)" : "\(s / 60):\(rest)"
    }
}

/// One wake-up at a wall-clock time. It counts time asleep and follows clock changes, which a
/// `Timer` doesn't, and isn't put off while the widgets are covered.
final class DayAlarm {
    private var source: DispatchSourceTimer?
    private var date: Date?

    func set(_ date: Date?, _ work: @escaping () -> Void) {
        guard date != self.date || source == nil else { return }
        source?.cancel()
        source = nil
        self.date = date
        guard let date else { return }
        let s = DispatchSource.makeTimerSource(flags: .strict, queue: .main)
        let t = date.timeIntervalSince1970
        s.schedule(wallDeadline: DispatchWallTime(timespec: timespec(tv_sec: Int(t), tv_nsec: Int((t - t.rounded(.down)) * 1e9))),
                   leeway: .milliseconds(50))
        s.setEventHandler { [weak self] in
            self?.source?.cancel()
            self?.source = nil
            self?.date = nil
            work()
        }
        s.resume()
        source = s
    }

    deinit { source?.cancel() }
}

enum DaySound {
    private static var watching = false, asleep = false, owed = false

    /// A sleeping Mac wakes by itself now and then with the screen and sound off, and a timer can end
    /// just then. Its ring waits for the person.
    static func watchSleep() {
        guard !watching else { return }
        watching = true
        let center = NSWorkspace.shared.notificationCenter
        center.addObserver(forName: NSWorkspace.willSleepNotification, object: nil, queue: .main) { _ in asleep = true }
        center.addObserver(forName: NSWorkspace.didWakeNotification, object: nil, queue: .main) { _ in
            asleep = false
            if owed { owed = false; play() }
        }
    }

    static func play() {
        if asleep { owed = true; return }
        guard let sound = NSSound(named: "Glass") else { NSSound.beep(); return }
        sound.stop()
        sound.play()
    }

    /// Whether a finish is worth a sound. One that came while the Mac slept is, for a few hours. One from
    /// before the widget was running (`since`) only if it has just happened.
    static func isFresh(_ end: Date, at now: Date, since: Date) -> Bool {
        let age = now.timeIntervalSince(end)
        return age < 120 || (end > since && age < 4 * 3600)
    }
}

/// Calendar and Reminders access. All reading and saving goes through one queue, since the two
/// widgets share a store.
enum DayEventKit {
    enum Access { case ready, notAsked, off }

    static let queue = DispatchQueue(label: "app.glasswidgets.day.eventkit", qos: .userInitiated)
    private static var granted: [EKEntityType: Bool] = [:]     // only touched on `queue`

    /// Never prompts.
    static func access(_ type: EKEntityType) -> Access {
        switch EKEventStore.authorizationStatus(for: type) {
        case .fullAccess: return .ready
        case .notDetermined: return .notAsked
        default: return .off
        }
    }

    static func run<T>(_ type: EKEntityType, _ work: @escaping (EKEventStore) -> T) async -> T {
        await withCheckedContinuation { done in
            queue.async { done.resume(returning: work(ready(type))) }
        }
    }

    /// The shared store. Call on `queue`. One made before access was given has to start over to see anything.
    static func ready(_ type: EKEntityType) -> EKEventStore {
        let store = PermissionWatcher.shared.events
        let now = access(type) == .ready
        if now, granted[type] == false { store.reset() }
        granted[type] = now
        return store
    }

    /// Remembers that access was missing, so `ready` knows when it arrives.
    static func noteMissing(_ type: EKEntityType) { queue.async { granted[type] = false } }

    static func openInternetAccounts() {
        if let url = URL(string: "x-apple.systempreferences:com.apple.Internet-Accounts-Settings.extension") { NSWorkspace.shared.open(url) }
    }
}

/// A calendar or reminder list, for the options.
struct DayCalendar: Identifiable, Equatable {
    var id: String
    var title: String
    var account: String
    var color: Color

    init(id: String, title: String, account: String, color: Color) {
        self.id = id; self.title = title; self.account = account; self.color = color
    }

    init(_ c: EKCalendar) {
        self.init(id: c.calendarIdentifier, title: c.title, account: c.source?.title ?? "", color: Color(cgColor: c.cgColor ?? .white))
    }

    static func sorted(_ list: [EKCalendar]) -> [DayCalendar] {
        list.map(DayCalendar.init).sorted {
            $0.account == $1.account ? $0.title.localizedStandardCompare($1.title) == .orderedAscending
                : $0.account.localizedStandardCompare($1.account) == .orderedAscending
        }
    }
}

// MARK: Options

struct DayToggle: View {
    let title: String
    var detail: String?
    @Binding var isOn: Bool

    init(_ title: String, _ detail: String? = nil, isOn: Binding<Bool>) { self.title = title; self.detail = detail; _isOn = isOn }

    var body: some View {
        DayOption(title, detail) {
            Toggle(title, isOn: $isOn).toggleStyle(.switch).labelsHidden().controlSize(.small)
        }
    }
}

struct DayOption<Trailing: View>: View {
    let title: String
    var detail: String?
    let trailing: Trailing

    init(_ title: String, _ detail: String? = nil, @ViewBuilder trailing: () -> Trailing) {
        self.title = title; self.detail = detail; self.trailing = trailing()
    }

    var body: some View {
        HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(.system(size: 12.5, weight: .medium))
                if let detail {
                    Text(detail).font(.system(size: 11.5)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                }
            }
            Spacer(minLength: 8)
            trailing
        }
    }
}

/// Which calendars or lists to show. Hidden ones are kept, so a new one shows up by itself.
struct DayCalendarPicker: View {
    let all: [DayCalendar]
    let hidden: Set<String>
    let set: (String, Bool) -> Void

    var body: some View {
        let rows = VStack(alignment: .leading, spacing: 7) {
            ForEach(Array(all.enumerated()), id: \.element.id) { i, c in
                if i == 0 || all[i - 1].account != c.account {
                    Text(c.account).font(.system(size: 11)).foregroundStyle(.secondary).padding(.top, i == 0 ? 0 : 5)
                }
                Toggle(isOn: Binding(get: { !hidden.contains(c.id) }, set: { set(c.id, $0) })) {
                    HStack(spacing: 7) {
                        Circle().fill(c.color).frame(width: 8, height: 8)
                        Text(c.title).font(.system(size: 12.5)).lineLimit(1)
                    }
                    .padding(.leading, 4)
                }
                .toggleStyle(.checkbox)
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        if all.count > 9 { ScrollView { rows }.frame(height: 230) } else { rows }
    }
}
