import Foundation

/// A small, forgiving HTML reader: enough of a tree to find tables in a server-made page. Never
/// runs scripts, never fetches anything.
final class SchoolHTML {
    final class Node {
        let tag: String
        let attributes: [String: String]
        fileprivate(set) var children: [Node] = []
        /// Only for text nodes (an empty `tag`).
        fileprivate(set) var text = ""

        init(_ tag: String, _ attributes: [String: String] = [:]) { self.tag = tag; self.attributes = attributes }

        var id: String { attributes["id"] ?? "" }
        var classes: [Substring] { (attributes["class"] ?? "").split(whereSeparator: \.isWhitespace) }
        var hidden: Bool {
            attributes["hidden"] != nil || (attributes["style"] ?? "").lowercased().filter { !$0.isWhitespace }.contains("display:none")
        }

        /// Everything inside that matches, in page order. Doesn't look inside `stop` tags.
        func all(stop: Set<String> = [], where test: (Node) -> Bool) -> [Node] {
            var found: [Node] = []
            var stack = Array(children.reversed())
            while let n = stack.popLast() {
                if n.tag.isEmpty { continue }
                if test(n) { found.append(n) }
                if !stop.contains(n.tag) { stack.append(contentsOf: n.children.reversed()) }
            }
            return found
        }

        func first(where test: (Node) -> Bool) -> Node? { all(where: test).first }

        /// The words a person would see, with single spaces.
        var visibleText: String {
            var out = ""
            var stack = Array(children.reversed())
            while let n = stack.popLast() {
                if n.tag.isEmpty { out += n.text; continue }
                if n.hidden { continue }
                out += " "
                stack.append(contentsOf: n.children.reversed())
            }
            return out.split(whereSeparator: { $0.isWhitespace || $0 == "\u{A0}" }).joined(separator: " ")
        }
    }

    private static let void: Set<String> = ["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr"]
    /// Opening one of these closes the ones listed, up to the nearest table or list.
    private static let closes: [String: Set<String>] = ["td": ["td", "th"], "th": ["td", "th"], "tr": ["tr", "td", "th"],
                                                        "tbody": ["tbody", "thead", "tr", "td", "th"], "option": ["option"], "li": ["li"]]
    private static let fences: Set<String> = ["table", "ul", "ol", "select"]

    static func parse(_ data: Data) -> Node {
        let b = [UInt8](data)
        let root = Node("html-root")
        var open = [root]
        var i = 0, textStart = 0

        func addText(_ end: Int) {
            guard end > textStart, open.count < 400 else { return }
            let node = Node("")
            node.text = decode(String(decoding: b[textStart..<end], as: UTF8.self))
            open[open.count - 1].children.append(node)
        }
        func find(_ s: String, from: Int) -> Int? {
            let needle = Array(s.utf8)
            guard b.count >= needle.count, from <= b.count - needle.count else { return nil }
            var j = from
            while j <= b.count - needle.count {
                if lower(b[j]) == needle[0] {
                    var k = 1
                    while k < needle.count, lower(b[j + k]) == needle[k] { k += 1 }
                    if k == needle.count { return j }
                }
                j += 1
            }
            return nil
        }

        while i < b.count {
            guard b[i] == 0x3C, i + 1 < b.count else { i += 1; continue }        // "<"
            let next = b[i + 1]
            if next == 0x21 || next == 0x3F {                                     // "<!" or "<?"
                addText(i)
                if i + 3 < b.count, b[i + 2] == 0x2D, b[i + 3] == 0x2D {
                    i = find("-->", from: i + 4).map { $0 + 3 } ?? b.count
                } else {
                    i = find(">", from: i).map { $0 + 1 } ?? b.count
                }
                textStart = i
                continue
            }
            let closing = next == 0x2F
            var j = i + (closing ? 2 : 1)
            guard j < b.count, isLetter(b[j]) else { i += 1; continue }
            addText(i)
            let nameStart = j
            while j < b.count, !isSpace(b[j]), b[j] != 0x3E, b[j] != 0x2F { j += 1 }
            let tag = String(decoding: b[nameStart..<j], as: UTF8.self).lowercased()
            var attributes: [String: String] = [:]
            // Attributes, with > allowed inside quotes.
            while j < b.count, b[j] != 0x3E {
                if isSpace(b[j]) || b[j] == 0x2F { j += 1; continue }
                let s = j
                while j < b.count, !isSpace(b[j]), b[j] != 0x3D, b[j] != 0x3E, b[j] != 0x2F { j += 1 }
                if j == s { j += 1; continue }
                let name = String(decoding: b[s..<j], as: UTF8.self).lowercased()
                while j < b.count, isSpace(b[j]) { j += 1 }
                var value = ""
                if j < b.count, b[j] == 0x3D {
                    j += 1
                    while j < b.count, isSpace(b[j]) { j += 1 }
                    if j < b.count, b[j] == 0x22 || b[j] == 0x27 {
                        let quote = b[j], v = j + 1
                        j = v
                        while j < b.count, b[j] != quote { j += 1 }
                        value = String(decoding: b[v..<min(j, b.count)], as: UTF8.self)
                        j += 1
                    } else {
                        let v = j
                        while j < b.count, !isSpace(b[j]), b[j] != 0x3E { j += 1 }
                        value = String(decoding: b[v..<j], as: UTF8.self)
                    }
                }
                if !closing, attributes[name] == nil { attributes[name] = decode(value) }
            }
            i = min(j + 1, b.count)
            textStart = i

            if closing {
                // Ignore a stray close; never close past the table it's in.
                var k = open.count - 1
                while k > 0, open[k].tag != tag {
                    if fences.contains(open[k].tag), closes[tag] != nil { k = 0; break }
                    k -= 1
                }
                if k > 0 { open.removeSubrange(k...) }
                continue
            }
            if tag == "script" || tag == "style" || tag == "noscript" || tag == "template" {
                i = find("</\(tag)", from: i).flatMap { find(">", from: $0) }.map { $0 + 1 } ?? b.count
                textStart = i
                continue
            }
            if let ends = closes[tag] {
                var k = open.count - 1, cut: Int?
                while k > 0, !fences.contains(open[k].tag) {
                    if ends.contains(open[k].tag) { cut = k }
                    k -= 1
                }
                if let cut { open.removeSubrange(cut...) }
            }
            // A page nested deeper than any real one is flattened, so nothing here can run away.
            guard open.count < 400 else { continue }
            let node = Node(tag, attributes)
            open[open.count - 1].children.append(node)
            if !void.contains(tag) { open.append(node) }
        }
        addText(b.count)
        return root
    }

    private static func lower(_ c: UInt8) -> UInt8 { c >= 0x41 && c <= 0x5A ? c + 32 : c }
    private static func isLetter(_ c: UInt8) -> Bool { (0x61...0x7A).contains(lower(c)) }
    private static func isSpace(_ c: UInt8) -> Bool { c == 0x20 || (c >= 0x09 && c <= 0x0D) }

    private static let named: [String: String] = ["amp": "&", "lt": "<", "gt": ">", "quot": "\"", "apos": "'", "nbsp": " ", "ndash": "\u{2013}",
                                                  "mdash": "\u{2014}", "rsquo": "\u{2019}", "lsquo": "\u{2018}", "rdquo": "\u{201D}", "ldquo": "\u{201C}",
                                                  "hellip": "\u{2026}", "eacute": "é", "ntilde": "ñ", "aacute": "á", "iacute": "í", "oacute": "ó", "uacute": "ú"]

    static func decode(_ s: String) -> String {
        guard s.contains("&") else { return s }
        var out = "", rest = Substring(s)
        while let amp = rest.firstIndex(of: "&") {
            out += rest[..<amp]
            let after = rest[rest.index(after: amp)...]
            guard let semi = after.prefix(12).firstIndex(of: ";") else { out += "&"; rest = after; continue }
            let name = after[..<semi]
            var value: String?
            if name.hasPrefix("#") {
                let digits = name.dropFirst()
                let code = digits.lowercased().hasPrefix("x") ? UInt32(digits.dropFirst(), radix: 16) : UInt32(digits)
                value = code.flatMap(Unicode.Scalar.init).map { String(Character($0)) }
            } else {
                value = named[String(name)]
            }
            if let value { out += value; rest = after[after.index(after: semi)...] } else { out += "&"; rest = after }
        }
        return out + rest
    }
}
