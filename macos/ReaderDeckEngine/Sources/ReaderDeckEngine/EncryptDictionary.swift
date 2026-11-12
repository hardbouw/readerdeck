import Foundation

/// Reads the /Encrypt dictionary straight from the file bytes.
///
/// Why: PDFium's public API exposes only the security handler revision
/// (FPDF_GetSecurityHandlerRevision) and permissions; it has no call for the
/// /Filter name, /V or key length, and it cannot report anything for files it
/// refuses to open (Adobe.APS, Adobe.PubSec). Those are exactly the files we
/// need to identify to hand them to another reader.
///
/// This works because the spec forbids storing the encryption dictionary in
/// an object stream (ISO 32000-2, 7.5.7) and never encrypts it, so it is
/// always plain text in the file. The parser is defensive: bounded scans, no
/// recursion on untrusted depth, returns nil on anything unexpected.
enum EncryptDictionary {
    static func parse(_ data: Data) -> SecurityInfo? {
        let bytes = [UInt8](data)
        guard let dictRange = locateEncryptDict(bytes) else { return nil }
        var top: [String: Token] = [:]
        var cfm: String?
        var tok = Tokenizer(bytes: bytes, pos: dictRange.lowerBound, end: dictRange.upperBound)
        var depth = 0
        var pendingKey: String?
        var lastName: String?
        while let t = tok.next() {
            switch t {
            case .dictOpen:
                depth += 1
                if depth > 1 { pendingKey = nil }
            case .dictClose:
                depth -= 1
                if depth <= 0 { break }
            case .name(let n):
                if lastName == "CFM", cfm == nil { cfm = n }
                if depth == 1 {
                    if let k = pendingKey { top[k] = t; pendingKey = nil } else { pendingKey = n }
                }
                lastName = n
                continue
            default:
                if depth == 1, let k = pendingKey { top[k] = t; pendingKey = nil }
            }
            lastName = nil
            if depth <= 0 { break }
        }
        func name(_ k: String) -> String? { if case .name(let n)? = top[k] { n } else { nil } }
        func int(_ k: String) -> Int? { if case .number(let n)? = top[k] { Int(n) } else { nil } }
        guard let filterName = name("Filter") else { return nil }
        let v = int("V")
        var length = int("Length")
        if length == nil, v == 1 { length = 40 }
        return SecurityInfo(
            filter: SecurityFilter(name: filterName),
            subFilter: name("SubFilter"),
            v: v, r: int("R"),
            keyLengthBits: length,
            cryptFilterMethod: cfm,
            permissions: int("P").map { Int32(truncatingIfNeeded: $0) },
            pdfiumRevision: nil)
    }

    /// Finds the byte range of the encryption dictionary referenced by the
    /// last /Encrypt key in the file (the newest trailer wins).
    private static func locateEncryptDict(_ b: [UInt8]) -> Range<Int>? {
        let key = Array("/Encrypt".utf8)
        // last "/Encrypt" that is a whole name (not /EncryptMetadata)
        var searchEnd = b.count
        var found: Int?
        while let p = lastIndex(of: key, in: b, before: searchEnd) {
            let after = p + key.count
            if after >= b.count || isWhite(b[after]) || Tokenizer.isDelim(b[after]) { found = p; break }
            searchEnd = p + key.count - 1
        }
        guard let keyPos = found else { return nil }
        var tok = Tokenizer(bytes: b, pos: keyPos + key.count, end: min(b.count, keyPos + 200))
        switch tok.next() {
        case .dictOpen:
            return dictExtent(b, from: tok.pos - 2)
        case .number(let num):
            guard case .number(let gen)? = tok.next(), case .ref? = tok.next() else { return nil }
            let header = Array("\(Int(num)) \(Int(gen)) obj".utf8)
            // last definition of that object, preceded by a delimiter
            var search = b.count
            while let p = lastIndex(of: header, in: b, before: search) {
                if p == 0 || isWhite(b[p - 1]) {
                    var t2 = Tokenizer(bytes: b, pos: p + header.count, end: min(b.count, p + header.count + 64))
                    if case .dictOpen? = t2.next() { return dictExtent(b, from: t2.pos - 2) }
                    return nil
                }
                search = p
            }
            return nil
        default:
            return nil
        }
    }

    private static func dictExtent(_ b: [UInt8], from start: Int) -> Range<Int>? {
        var tok = Tokenizer(bytes: b, pos: start, end: min(b.count, start + 65_536))
        var depth = 0
        while let t = tok.next() {
            if case .dictOpen = t { depth += 1 }
            if case .dictClose = t { depth -= 1; if depth == 0 { return start..<tok.pos } }
        }
        return nil
    }

    private static func lastIndex(of needle: [UInt8], in hay: [UInt8], before end: Int) -> Int? {
        guard needle.count <= end else { return nil }
        var i = end - needle.count
        while i >= 0 {
            if hay[i] == needle[0] && Array(hay[i..<i + needle.count]) == needle { return i }
            i -= 1
        }
        return nil
    }

    static func isWhite(_ c: UInt8) -> Bool { c == 0 || c == 9 || c == 10 || c == 12 || c == 13 || c == 32 }

    enum Token { case dictOpen, dictClose, arrayOpen, arrayClose, name(String), number(Double), string, ref, keyword }

    /// Minimal PDF lexer, enough for dictionaries of names/numbers/strings.
    struct Tokenizer {
        let bytes: [UInt8]
        var pos: Int
        let end: Int

        static func isDelim(_ c: UInt8) -> Bool { "()<>[]{}/%".utf8.contains(c) }

        mutating func next() -> Token? {
            while pos < end {
                let c = bytes[pos]
                if isWhite(c) { pos += 1; continue }
                if c == UInt8(ascii: "%") { while pos < end, bytes[pos] != 10, bytes[pos] != 13 { pos += 1 }; continue }
                break
            }
            guard pos < end else { return nil }
            let c = bytes[pos]
            switch c {
            case UInt8(ascii: "<"):
                if pos + 1 < end, bytes[pos + 1] == UInt8(ascii: "<") { pos += 2; return .dictOpen }
                while pos < end, bytes[pos] != UInt8(ascii: ">") { pos += 1 }
                pos += 1; return .string
            case UInt8(ascii: ">"):
                if pos + 1 < end, bytes[pos + 1] == UInt8(ascii: ">") { pos += 2; return .dictClose }
                pos += 1; return .keyword
            case UInt8(ascii: "["): pos += 1; return .arrayOpen
            case UInt8(ascii: "]"): pos += 1; return .arrayClose
            case UInt8(ascii: "("):
                var depth = 0
                while pos < end {
                    let d = bytes[pos]
                    if d == UInt8(ascii: "\\") { pos += 2; continue }
                    if d == UInt8(ascii: "(") { depth += 1 }
                    if d == UInt8(ascii: ")") { depth -= 1; if depth == 0 { pos += 1; break } }
                    pos += 1
                }
                return .string
            case UInt8(ascii: "/"):
                pos += 1
                let s = pos
                while pos < end, !isWhite(bytes[pos]), !Self.isDelim(bytes[pos]) { pos += 1 }
                return .name(String(decoding: bytes[s..<pos], as: UTF8.self))
            default:
                let s = pos
                while pos < end, !isWhite(bytes[pos]), !Self.isDelim(bytes[pos]) { pos += 1 }
                if pos == s { pos += 1; return .keyword }
                let word = String(decoding: bytes[s..<pos], as: UTF8.self)
                if word == "R" { return .ref }
                if let d = Double(word) { return .number(d) }
                return .keyword
            }
        }
    }
}
