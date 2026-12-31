import Foundation

/// Reads a timer typed as text: "tea 4m", "10:30", "1h 20m deploy", "eggs 7".
enum TimerText {
    struct Result: Equatable {
        var name: String
        var seconds: Int
    }

    static let longest = 100 * 3600 - 1

    /// nil when there's no length in it.
    static func parse(_ text: String) -> Result? {
        let text = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let (range, seconds) = units(text) ?? colons(text) ?? bare(text), seconds >= 1, seconds <= Double(longest),
              !isSomethingElse(text, range) else { return nil }
        // What's left on either side is the name.
        var words = (text[..<range.lowerBound] + " " + text[range.upperBound...]).split(whereSeparator: \.isWhitespace).map(String.init)
        while let last = words.last, ["for", "in", "-", ":", ","].contains(last.lowercased()) { words.removeLast() }
        while let first = words.first, ["for", "in", "-", ":", ","].contains(first.lowercased()) { words.removeFirst() }
        let name = words.joined(separator: " ").trimmingCharacters(in: CharacterSet(charactersIn: " ,:-"))
        return Result(name: name, seconds: Int(seconds.rounded()))
    }

    private static let unit = "(?:hours?|hrs?|h|minutes?|mins?|m|seconds?|secs?|s)"
    private static let days = "(?:days?|d|weeks?|w|months?|years?)"
    private static let number = "\\d{1,5}(?:[.,]\\d{1,2})?"

    /// Whether the number at `range` is a clock time, a fraction or a count of days: "3 pm", "at 10:30",
    /// "1 1/2 hours", "2 days". Better to ask again than to start a timer that rings at the wrong time.
    private static func isSomethingElse(_ text: String, _ range: Range<String.Index>) -> Bool {
        func has(_ part: Substring, _ pattern: String) -> Bool { part.range(of: pattern, options: [.regularExpression, .caseInsensitive]) != nil }
        let before = text[..<range.lowerBound], after = text[range.upperBound...]
        if has(before, "(?<![\\p{L}\\p{N}])\\d+\\s*\(days)\\s*(?:,|and)?\\s*$") { return true }
        // After a unit, the same words are the name: "10m PM sync".
        guard text[range].last?.isNumber == true else { return false }
        return has(before, "(?:^|\\s)(?:at|by|until|till|@)\\s*$")
            || has(after, "^\\s*(?:(?:[ap]\\.?\\s?m|o['’]?clock|\(days))(?!\\p{L})|\(unit)(?!\\p{L})|\\d+/\\d)")
    }

    /// "1h 20m", "1h20", "90s", "1.5 hours", "5 min 30", "1h 20 deploy".
    private static func units(_ text: String) -> (Range<String.Index>, Double)? {
        let piece = "\(number)\\s*\(unit)(?!\\p{L})"
        guard let whole = text.range(of: "(?<![\\p{L}\\p{N}.,:/])\(piece)(?:\\s*(?:and\\s+)?\(piece))*",
                                     options: [.regularExpression, .caseInsensitive]) else { return nil }
        var total = 0.0, last = 0.0
        var rest = text[whole]
        while let r = rest.range(of: number, options: .regularExpression) {
            guard let n = Double(rest[r].replacingOccurrences(of: ",", with: ".")) else { return nil }
            let letters = rest[r.upperBound...].drop(while: \.isWhitespace).prefix(while: \.isLetter).lowercased()
            last = letters.hasPrefix("h") ? 3600 : (letters.hasPrefix("m") ? 60 : 1)
            total += n * last
            rest = rest[r.upperBound...]
        }
        // A bare number after it is the next unit down: 1h20 is an hour and twenty minutes. With a space
        // it can also start the name, so "5m 3 eggs" is left alone, but after hours two digits are minutes.
        let after = text[whole.upperBound...], ends = "(?![\\p{L}\\p{N}/]|[.,:]\\d)"
        let bare = "^(?:\\d{1,2}\(ends)|\\s+\\d{1,2}$" + (last == 3600 ? "|\\s+[0-5]\\d\(ends)" : "") + ")"
        if last > 1, let r = after.range(of: bare, options: .regularExpression), let n = Double(after[r].trimmingCharacters(in: .whitespaces)) {
            return (whole.lowerBound..<r.upperBound, total + n * last / 60)
        }
        return after.first?.isNumber == true ? nil : (whole, total)
    }

    /// "10:30" is minutes and seconds, "1:10:30" has hours.
    private static func colons(_ text: String) -> (Range<String.Index>, Double)? {
        guard let r = text.range(of: "(?<![\\p{L}\\p{N}.,:/])\\d{1,3}(?::[0-5]\\d){1,2}(?![\\p{L}\\p{N}:/])", options: .regularExpression) else { return nil }
        return (r, text[r].split(separator: ":").reduce(0) { $0 * 60 + (Double($1) ?? 0) })
    }

    /// A lone number at the start or end is minutes.
    private static func bare(_ text: String) -> (Range<String.Index>, Double)? {
        for pattern in ["(?<![^\\s])\(number)$", "^\(number)(?![^\\s])"] {
            if let r = text.range(of: pattern, options: .regularExpression), let n = Double(text[r].replacingOccurrences(of: ",", with: ".")) { return (r, n * 60) }
        }
        return nil
    }

    /// "4 min", "1 h 20 min", for a timer without a name.
    static func describe(_ seconds: Int) -> String {
        let h = seconds / 3600, m = seconds % 3600 / 60, s = seconds % 60
        return [h > 0 ? "\(h) h" : "", m > 0 ? "\(m) min" : "", s > 0 ? "\(s) s" : ""].filter { !$0.isEmpty }.joined(separator: " ")
    }
}
