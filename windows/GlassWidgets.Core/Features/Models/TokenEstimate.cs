using System.Globalization;
using System.Text;

namespace GlassWidgets.Features.Models;

/// <summary>
/// Guesses how many tokens a text is without any model's tokenizer.
///
/// It counts what tokenizers split on (words, long words, digits, runs of punctuation, line breaks, other scripts) and
/// weighs each. The weights were fitted against a real tokenizer (Qwen 3.5's) on 96 files: Swift, C#, JavaScript, JSON,
/// English documentation and articles in ten languages. On files it wasn't fitted on it was off by about 2% for code, 3%
/// for English, 4% for data and 13% for other languages. Other makers split text differently, so what people are told is
/// wider than that. Rarer scripts, emoji, drawn lines and scrambled text (base64, hashes) are weighed by length, and
/// makers differ so much on those that no margin is given.
/// </summary>
public record struct TokenEstimate
{
    public long Words;
    /// <summary>Letters past the fifth in a word.</summary>
    public long LongLetters;
    /// <summary>The capitals in camelCase.</summary>
    public long Humps;
    public long Digits;
    /// <summary>Digits taken three at a time.</summary>
    public long DigitGroups;
    /// <summary>Runs of punctuation.</summary>
    public long Marks;
    /// <summary>Line breaks, together with the indent after them.</summary>
    public long Lines;
    public long Accents;
    /// <summary>Words in Cyrillic, Arabic, Devanagari and the like.</summary>
    public long OtherWords;
    /// <summary>Chinese, Japanese, Korean.</summary>
    public long Ideographs;
    /// <summary>Letters of scripts split into small pieces, in tenths of a token.</summary>
    public long Rare;
    /// <summary>And letters from the math alphabets, used as fancy text.</summary>
    public long Emoji;
    /// <summary>Arrows, box lines and the like, past the first in a run.</summary>
    public long Symbols;
    /// <summary>Characters of base64, hashes and other codes.</summary>
    public long Scrambled;
    /// <summary>Characters in all.</summary>
    public long Scalars;

    private enum Kind { None, Space, Digit, Letter, Mark, Ideograph, Other, Rare, Emoji }

    /// <summary>A stretch of letters, digits and "+/=-_" that may turn out to be a code rather than words.</summary>
    private struct Stretch(TokenEstimate before)
    {
        private enum Class { Lower, Upper, Digit }
        public readonly TokenEstimate Before = before;
        public long Length = 0;
        private long _switches = 0;
        private Class _last = Class.Lower;

        public void Add(int v)
        {
            Length++;
            Class now;
            if (v is >= '0' and <= '9') now = Class.Digit;
            else if (v is >= 'A' and <= 'Z') now = Class.Upper;
            else if (v is >= 'a' and <= 'z') now = Class.Lower;
            else return;
            // A capital before small letters is how words start.
            if (Length > 1 && now != _last && !(_last == Class.Upper && now == Class.Lower)) _switches++;
            _last = now;
        }

        public readonly bool IsCode => Length >= 16 && _switches * 10 >= Length * 3;
        public static bool Holds(int v) => v is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '+' or '/' or '=' or '-' or '_';
    }

    public static TokenEstimate Of(string text)
    {
        var e = new TokenEstimate();
        var kind = Kind.None;
        var run = 0L;
        bool newline = false, wasLower = false;
        Stretch? stretch = null;

        void Close()
        {
            switch (kind)
            {
                case Kind.Letter: e.Words++; e.LongLetters += Math.Max(0, run - 5); break;
                case Kind.Digit: e.DigitGroups += (run + 2) / 3; break;
                case Kind.Mark: e.Marks++; break;
                case Kind.Space: if (newline) e.Lines++; break;
            }
        }
        // Takes back what a code was counted as, and counts its length instead.
        void EndStretch()
        {
            if (stretch is not { } s) return;
            stretch = null;
            if (!s.IsCode) return;
            e = s.Before with { Scalars = e.Scalars, Scrambled = s.Before.Scrambled + s.Length };
            kind = Kind.None;
        }

        foreach (var rune in text.EnumerateRunes())
        {
            var v = rune.Value;
            if (stretch != null && !Stretch.Holds(v)) EndStretch();
            e.Scalars++;
            var k = KindOf(rune, kind);
            if (k == Kind.Rare) e.Rare += Weight(v);
            if (k != kind)
            {
                Close();
                (kind, run, newline, wasLower) = (k, 0, false, false);
                if (stretch == null && v < 0x80 && (k is Kind.Letter or Kind.Digit)) stretch = new Stretch(e);
            }
            if (stretch is { } open) { open.Add(v); stretch = open; }
            run++;
            switch (k)
            {
                case Kind.Letter:
                    if (v >= 0x80) e.Accents++;
                    if (v <= 'Z' && wasLower) e.Humps++;
                    wasLower = v is >= 'a' and <= 'z';
                    break;
                case Kind.Digit: e.Digits++; break;
                case Kind.Ideograph: e.Ideographs++; break;
                case Kind.Emoji: e.Emoji++; break;
                case Kind.Mark: if (v >= 0x80 && run > 1) e.Symbols++; break;
                case Kind.Other: if (run == 1) e.OtherWords++; break;
                case Kind.Space: if (v == '\n') newline = true; break;
            }
        }
        EndStretch();
        Close();
        return e;
    }

    private static Kind KindOf(Rune rune, Kind before)
    {
        var v = rune.Value;
        switch (v)
        {
            case ' ' or '\t' or '\n' or '\r': return Kind.Space;
            case >= '0' and <= '9': return Kind.Digit;
            case >= 'A' and <= 'Z' or >= 'a' and <= 'z': return Kind.Letter;
            case < 0x80: return Kind.Mark;
            case >= 0x3040 and < 0x3100 or >= 0x3400 and < 0xA000 or >= 0xAC00 and < 0xD7B0 or >= 0x20000 and < 0x30000: return Kind.Ideograph;
            case >= 0x0530 and < 0x0590 or >= 0x0980 and < 0x1100 or >= 0x1200 and < 0x13A0 or >= 0x1780 and < 0x1800: return Kind.Rare;
            case >= 0x1F000 and < 0x20000 or >= 0x2600 and < 0x27C0 or >= 0x1D400 and < 0x1D800: return Kind.Emoji;
            case 0xFE0F or 0x200D: return before == Kind.Emoji ? Kind.Emoji : Kind.Mark;
        }
        var category = Rune.GetUnicodeCategory(rune);
        // Letters, letter-like numbers and circled letters.
        if (Rune.IsLetter(rune) || category == UnicodeCategory.LetterNumber || v is >= 0x24B6 and < 0x24EA) return v < 0x250 ? Kind.Letter : Kind.Other;
        // Vowel signs and the like belong to the word they sit in.
        return before == Kind.Other && (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark) ? Kind.Other : Kind.Mark;
    }

    /// <summary>What a letter of a rare script weighs, in tenths of a token.</summary>
    private static int Weight(int v) => v switch
    {
        >= 0x0E00 and < 0x0E80 => 3,                                                              // Thai
        >= 0x0530 and < 0x0590 or >= 0x0980 and < 0x0E00 or >= 0x10A0 and < 0x1100 => 6,          // Armenian, Bengali to Sinhala, Georgian
        >= 0x1200 and < 0x13A0 => 17,                                                             // Ethiopic
        _ => 9,                                                                                   // Lao, Tibetan, Burmese, Khmer
    };

    public static TokenEstimate operator +(TokenEstimate a, TokenEstimate b) => new()
    {
        Words = a.Words + b.Words, LongLetters = a.LongLetters + b.LongLetters, Humps = a.Humps + b.Humps, Digits = a.Digits + b.Digits, DigitGroups = a.DigitGroups + b.DigitGroups,
        Marks = a.Marks + b.Marks, Lines = a.Lines + b.Lines, Accents = a.Accents + b.Accents, OtherWords = a.OtherWords + b.OtherWords, Ideographs = a.Ideographs + b.Ideographs,
        Rare = a.Rare + b.Rare, Emoji = a.Emoji + b.Emoji, Symbols = a.Symbols + b.Symbols, Scrambled = a.Scrambled + b.Scrambled, Scalars = a.Scalars + b.Scalars,
    };

    /// <summary>The part where makers' tokenizers differ the most.</summary>
    private readonly double Wild => 0.1 * Rare + 2.2 * Emoji + 0.5 * Symbols + 0.77 * Scrambled;

    /// <summary>The estimate for one maker's models.</summary>
    public readonly long Tokens(string maker)
    {
        if (Scalars == 0) return 0;
        double numbers = maker == "OpenAI" ? DigitGroups : Digits;
        var latin = 0.943 * Words + 0.159 * LongLetters + 0.13 * Humps + 0.965 * Accents;
        var sum = Wild + latin + 1.08 * numbers + 0.924 * Marks + 1.6 * Lines + 1.8 * OtherWords + 0.63 * Ideographs;
        // Anthropic says other tokenizers count 15 to 20% too few for Claude.
        return Math.Max(1, (long)Math.Round(maker == "Anthropic" ? sum * 1.2 : sum, MidpointRounding.AwayFromZero));
    }

    /// <summary>How far off to expect it to be, in percent, as people are told. Null when there's no telling.</summary>
    public readonly int? Margin(string maker)
    {
        if (Wild > 0.2 * Tokens(maker)) return null;
        var foreign = Ideographs + OtherWords * 5 > Scalars * 0.3;
        return maker == "Anthropic" || foreign ? 25 : 15;
    }

    /// <summary>1,240 or 12.4k: no more digits than the guess deserves.</summary>
    public static string Rounded(long n) => n is >= 1000 and < 10_000 ? ((n + 5) / 10 * 10).ToString("N0", CultureInfo.InvariantCulture) : Format.Compact(n);
}
