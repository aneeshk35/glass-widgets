import Foundation

/// Guesses how many tokens a text is without any model's tokenizer.
///
/// It counts what tokenizers split on (words, long words, digits, runs of punctuation, line breaks,
/// other scripts) and weighs each. The weights were fitted against a real tokenizer (Qwen 3.5's) on 96
/// files: Swift, C#, JavaScript, JSON, English documentation and articles in ten languages. On files
/// it wasn't fitted on it was off by about 2% for code, 3% for English, 4% for data and 13% for other
/// languages. Other makers split text differently, so what people are told is wider than that.
/// Rarer scripts, emoji, drawn lines and scrambled text (base64, hashes) are weighed by length, and
/// makers differ so much on those that no margin is given.
struct TokenEstimate: Equatable {
    private(set) var words = 0
    private(set) var longLetters = 0      // letters past the fifth in a word
    private(set) var humps = 0            // the capitals in camelCase
    private(set) var digits = 0
    private(set) var digitGroups = 0      // digits taken three at a time
    private(set) var marks = 0            // runs of punctuation
    private(set) var lines = 0            // line breaks, together with the indent after them
    private(set) var accents = 0
    private(set) var otherWords = 0       // words in Cyrillic, Arabic, Devanagari…
    private(set) var ideographs = 0       // Chinese, Japanese, Korean
    private(set) var rare = 0             // letters of scripts split into small pieces, in tenths of a token
    private(set) var emoji = 0            // and letters from the math alphabets, used as fancy text
    private(set) var symbols = 0          // arrows, box lines and the like, past the first in a run
    private(set) var scrambled = 0        // characters of base64, hashes and other codes
    private(set) var scalars = 0

    private enum Kind { case none, space, digit, letter, mark, ideograph, other, rare, emoji }

    /// A stretch of letters, digits and "+/=-_" that may turn out to be a code rather than words.
    private struct Stretch {
        var before: TokenEstimate
        var length = 0, switches = 0
        var last = Class.lower
        enum Class { case lower, upper, digit }

        mutating func add(_ v: UInt32) {
            length += 1
            let new: Class
            switch v {
            case 0x30...0x39: new = .digit
            case 0x41...0x5A: new = .upper
            case 0x61...0x7A: new = .lower
            default: return
            }
            // A capital before small letters is how words start.
            if length > 1, new != last, !(last == .upper && new == .lower) { switches += 1 }
            last = new
        }

        var isCode: Bool { length >= 16 && switches * 10 >= length * 3 }

        static func holds(_ v: UInt32) -> Bool {
            switch v {
            case 0x30...0x39, 0x41...0x5A, 0x61...0x7A, 0x2B, 0x2F, 0x3D, 0x2D, 0x5F: return true
            default: return false
            }
        }
    }

    init() {}

    init(_ text: String) {
        var kind = Kind.none, run = 0, newline = false, wasLower = false, stretch: Stretch?
        func close(_ e: inout TokenEstimate) {
            switch kind {
            case .letter: e.words += 1; e.longLetters += max(0, run - 5)
            case .digit: e.digitGroups += (run + 2) / 3
            case .mark: e.marks += 1
            case .space: if newline { e.lines += 1 }
            default: break
            }
        }
        /// Takes back what a code was counted as, and counts its length instead.
        func endStretch(_ e: inout TokenEstimate) {
            guard let s = stretch else { return }
            stretch = nil
            guard s.isCode else { return }
            let scalars = e.scalars
            e = s.before
            e.scalars = scalars
            e.scrambled += s.length
            kind = .none
        }
        for u in text.unicodeScalars {
            let v = u.value
            if stretch != nil, !Stretch.holds(v) { endStretch(&self) }
            scalars += 1
            let k: Kind
            switch v {
            case 0x20, 0x09, 0x0A, 0x0D: k = .space
            case 0x30...0x39: k = .digit
            case 0x41...0x5A, 0x61...0x7A: k = .letter
            case 0..<0x80: k = .mark
            case 0x3040..<0x3100, 0x3400..<0xA000, 0xAC00..<0xD7B0, 0x20000..<0x30000: k = .ideograph
            case 0x0E00..<0x0E80: k = .rare; rare += 3                                              // Thai
            case 0x0530..<0x0590, 0x0980..<0x0E00, 0x10A0..<0x1100: k = .rare; rare += 6            // Armenian, Bengali to Sinhala, Georgian
            case 0x0E80..<0x10A0, 0x1780..<0x1800: k = .rare; rare += 9                             // Lao, Tibetan, Burmese, Khmer
            case 0x1200..<0x13A0: k = .rare; rare += 17                                             // Ethiopic
            case 0x1F000..<0x20000, 0x2600..<0x27C0, 0x1D400..<0x1D800: k = .emoji
            case 0xFE0F, 0x200D: k = kind == .emoji ? .emoji : .mark
            default:
                if u.properties.isAlphabetic { k = v < 0x250 ? .letter : .other } else { k = kind == .other && Self.joins(u) ? .other : .mark }
            }
            if k != kind {
                close(&self); kind = k; run = 0; newline = false; wasLower = false
                if stretch == nil, v < 0x80, k == .letter || k == .digit { stretch = Stretch(before: self) }
            }
            stretch?.add(v)
            run += 1
            switch k {
            case .letter:
                if v >= 0x80 { accents += 1 }
                if v <= 0x5A, wasLower { humps += 1 }
                wasLower = v >= 0x61 && v <= 0x7A
            case .digit: digits += 1
            case .ideograph: ideographs += 1
            case .emoji: emoji += 1
            case .mark: if v >= 0x80, run > 1 { symbols += 1 }
            case .other: if run == 1 { otherWords += 1 }
            case .space: if v == 0x0A { newline = true }
            default: break
            }
        }
        endStretch(&self)
        close(&self)
    }

    /// Vowel signs and the like, which belong to the word they sit in.
    private static func joins(_ u: Unicode.Scalar) -> Bool {
        switch u.properties.generalCategory {
        case .nonspacingMark, .spacingMark, .enclosingMark: return true
        default: return false
        }
    }

    static func + (a: TokenEstimate, b: TokenEstimate) -> TokenEstimate {
        var c = a
        c.words += b.words; c.longLetters += b.longLetters; c.humps += b.humps; c.digits += b.digits; c.digitGroups += b.digitGroups
        c.marks += b.marks; c.lines += b.lines; c.accents += b.accents; c.otherWords += b.otherWords
        c.ideographs += b.ideographs; c.scalars += b.scalars
        c.rare += b.rare; c.emoji += b.emoji; c.symbols += b.symbols; c.scrambled += b.scrambled
        return c
    }

    /// The part where makers' tokenizers differ the most.
    private var wild: Double { 0.1 * Double(rare) + 2.2 * Double(emoji) + 0.5 * Double(symbols) + 0.77 * Double(scrambled) }

    /// The estimate for one maker's models.
    func tokens(maker: String) -> Int {
        let numbers = maker == "OpenAI" ? Double(digitGroups) : Double(digits)
        let latin = 0.943 * Double(words) + 0.159 * Double(longLetters) + 0.13 * Double(humps) + 0.965 * Double(accents)
        let sum = wild + latin + 1.08 * numbers + 0.924 * Double(marks) + 1.6 * Double(lines) + 1.8 * Double(otherWords) + 0.63 * Double(ideographs)
        // Anthropic says other tokenizers count 15 to 20% too few for Claude.
        let scaled = maker == "Anthropic" ? sum * 1.2 : sum
        return scalars == 0 ? 0 : max(1, Int(scaled.rounded()))
    }

    /// How far off to expect it to be, in percent, as people are told. nil when there's no telling.
    func margin(maker: String) -> Int? {
        if wild > 0.2 * Double(tokens(maker: maker)) { return nil }
        let foreign = Double(ideographs + otherWords * 5) > Double(scalars) * 0.3
        return maker == "Anthropic" || foreign ? 25 : 15
    }

    /// 1,240 or 12.4k: no more digits than the guess deserves.
    static func rounded(_ n: Int) -> String {
        guard n >= 1000 else { return "\(n)" }
        return n < 10_000 ? ((n + 5) / 10 * 10).formatted(.number.locale(Locale(identifier: "en_US"))) : Format.compact(n)
    }
}
