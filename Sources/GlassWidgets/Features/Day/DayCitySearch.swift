import Foundation

/// Finds a time zone by city. The system's list has one or two cities per zone, so the big ones it
/// leaves out are added here.
enum CitySearch {
    struct City: Hashable, Identifiable {
        var name: String
        var zone: String
        var id: String { name + "|" + zone }

        /// "Asia", "America".
        var region: String { zone.contains("/") ? String(zone.prefix { $0 != "/" }) : "" }
    }

    static let all: [City] = {
        let known = TimeZone.knownTimeZoneIdentifiers
        let system = known.map { City(name: city($0), zone: $0) }
        let zones = Set(known), names = Set(system.map(\.name))
        return system + extra.filter { zones.contains($0.zone) && !names.contains($0.name) }
    }()

    /// "America/Argentina/Buenos_Aires" to "Buenos Aires".
    static func city(_ zone: String) -> String {
        (zone.split(separator: "/").last.map(String.init) ?? zone).replacingOccurrences(of: "_", with: " ")
    }

    /// Names that start with the text come first, then ones with a word that does, then zone letters such as CET.
    static func find(_ text: String, limit: Int = 6) -> [City] {
        let q = plain(text)
        guard !q.isEmpty else { return [] }
        var starts: [City] = [], inside: [City] = []
        for c in all {
            let name = plain(c.name)
            if name.hasPrefix(q) { starts.append(c) } else if name.contains(" " + q) || name.contains("-" + q) { inside.append(c) }
        }
        // An exact match first, then shorter names.
        starts.sort { ($0.name.count, $0.name) < ($1.name.count, $1.name) }
        var out = starts + inside
        if let zone = TimeZone.abbreviationDictionary[text.trimmingCharacters(in: .whitespaces).uppercased()] {
            let c = City(name: city(zone), zone: zone)
            out.removeAll { $0 == c }
            out.insert(c, at: min(out.count, out.first.map { plain($0.name) == q } == true ? 1 : 0))
        }
        return Array(out.prefix(limit))
    }

    private static func plain(_ s: String) -> String {
        s.folding(options: [.caseInsensitive, .diacriticInsensitive], locale: Locale(identifier: "en")).trimmingCharacters(in: .whitespaces)
    }

    private static let extra: [City] = [
        ("America/Los_Angeles", ["San Francisco", "San Diego", "San Jose", "Seattle", "Portland", "Las Vegas", "Sacramento"]),
        ("America/Denver", ["Salt Lake City", "Albuquerque"]),
        ("America/Chicago", ["Austin", "Dallas", "Houston", "San Antonio", "Minneapolis", "Nashville", "New Orleans", "St. Louis", "Kansas City", "Milwaukee"]),
        ("America/New_York", ["Boston", "Washington", "Philadelphia", "Miami", "Atlanta", "Orlando", "Tampa", "Charlotte", "Raleigh", "Pittsburgh", "Cleveland", "Columbus", "Baltimore"]),
        ("America/Toronto", ["Ottawa", "Montreal", "Quebec City"]), ("America/Edmonton", ["Calgary"]),
        ("America/Mexico_City", ["Guadalajara"]), ("America/Sao_Paulo", ["Rio de Janeiro", "Brasilia"]), ("America/Bogota", ["Medellin"]),
        ("America/Guayaquil", ["Quito"]),
        ("Europe/London", ["Manchester", "Edinburgh", "Birmingham", "Bristol", "Glasgow", "Cambridge", "Oxford"]),
        ("Europe/Berlin", ["Munich", "Hamburg", "Frankfurt", "Cologne", "Stuttgart"]), ("Europe/Madrid", ["Barcelona", "Valencia", "Seville"]),
        ("Europe/Paris", ["Lyon", "Marseille", "Toulouse"]), ("Europe/Rome", ["Milan", "Turin", "Naples", "Florence"]),
        ("Europe/Amsterdam", ["Rotterdam", "The Hague"]), ("Europe/Zurich", ["Geneva", "Basel"]), ("Europe/Stockholm", ["Gothenburg"]),
        ("Europe/Warsaw", ["Krakow", "Wroclaw", "Gdansk"]), ("Europe/Lisbon", ["Porto"]), ("Europe/Istanbul", ["Ankara"]),
        ("Europe/Moscow", ["Saint Petersburg"]), ("Europe/Kyiv", ["Lviv"]), ("Europe/Kiev", ["Kyiv", "Lviv"]),
        ("Asia/Jerusalem", ["Tel Aviv", "Haifa"]), ("Asia/Dubai", ["Abu Dhabi"]), ("Asia/Riyadh", ["Jeddah"]), ("Asia/Karachi", ["Lahore", "Islamabad"]),
        ("Asia/Kolkata", ["Mumbai", "Delhi", "New Delhi", "Bangalore", "Bengaluru", "Hyderabad", "Chennai", "Pune", "Kolkata"]),
        ("Asia/Calcutta", ["Mumbai", "Delhi", "New Delhi", "Bangalore", "Bengaluru", "Hyderabad", "Chennai", "Pune", "Kolkata"]),
        ("Asia/Shanghai", ["Beijing", "Shenzhen", "Guangzhou", "Hangzhou", "Chengdu"]), ("Asia/Tokyo", ["Osaka", "Kyoto"]), ("Asia/Seoul", ["Busan"]),
        ("Asia/Ho_Chi_Minh", ["Hanoi", "Da Nang"]), ("Asia/Saigon", ["Hanoi", "Da Nang", "Ho Chi Minh City"]), ("Asia/Makassar", ["Bali", "Denpasar"]), ("Asia/Manila", ["Cebu"]),
        ("Asia/Kathmandu", ["Pokhara"]),
        ("Africa/Lagos", ["Abuja"]), ("Africa/Johannesburg", ["Cape Town", "Durban"]),
        ("Australia/Sydney", ["Canberra"]), ("Pacific/Auckland", ["Wellington", "Christchurch"]), ("Pacific/Honolulu", ["Hawaii"]),
    ].flatMap { zone, names in names.map { City(name: $0, zone: zone) } }
}
