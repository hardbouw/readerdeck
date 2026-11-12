import Foundation

/// Removes objects from PDFium's incremental update section that PDFium
/// re-wrote without changing them.
///
/// Why: PDFium has no dirty tracking. On FPDF_INCREMENTAL it appends every
/// object it has *parsed* (pages, fonts, the signature widget...), not just
/// the edited ones. The signature bytes stay intact, but validators that
/// analyse what changed after signing (pyHanko, likely Acrobat) then report
/// unexplained modifications (Phase 0, Q3).
///
/// How: the engine also produces a *reference* update section by
/// incrementally saving a pristine copy of the original after parsing the
/// same pages. PDFium serialises deterministically, so an object whose bytes
/// are identical in both sections was not changed by the user, and is dropped.
/// The xref table and trailer are rebuilt for the remaining objects.
///
/// Limits (returns nil = caller keeps PDFium's unpruned output):
/// - only classic xref tables (what PDFium writes for incremental saves);
/// - with AES encryption every string/stream gets a fresh random IV, so
///   encrypted objects never compare equal and are kept (still correct, just
///   not pruned).
enum IncrementalPruner {
    struct Section {
        var objects: [Int: (gen: Int, bytes: Data)]
        var trailer: Data  // "<< ... >>"
    }

    static func prune(original: Data, output: Data, reference: Data) -> Data? {
        guard output.count > original.count, output.prefix(original.count) == original,
              reference.count >= original.count, reference.prefix(original.count) == original,
              let out = parseSection(output, from: original.count),
              let ref = parseSection(reference, from: original.count) else { return nil }
        // Only objects that already existed in the original may be dropped;
        // a new object (number >= original /Size) must stay even if the
        // reference produced an identical one, or kept objects could dangle.
        guard let originalSize = lastSize(in: original) else { return nil }
        let kept = out.objects.filter { num, obj in
            guard num < originalSize, let r = ref.objects[num] else { return true }
            return trim(r.bytes) != trim(obj.bytes) || r.gen != obj.gen
        }
        if kept.isEmpty { return original }
        if kept.count == out.objects.count { return output }

        var result = original
        if result.last != 0x0A && result.last != 0x0D { result.append(0x0A) }
        var offsets: [(num: Int, gen: Int, offset: Int)] = []
        for num in kept.keys.sorted() {
            let obj = kept[num]!
            offsets.append((num, obj.gen, result.count))
            result.append(trim(obj.bytes))
            result.append(contentsOf: Array("\n".utf8))
        }
        let xrefOffset = result.count
        var xref = "xref\n"
        // contiguous subsections
        var i = 0
        while i < offsets.count {
            var j = i
            while j + 1 < offsets.count && offsets[j + 1].num == offsets[j].num + 1 { j += 1 }
            xref += "\(offsets[i].num) \(j - i + 1)\n"
            for k in i...j {
                xref += String(format: "%010d %05d n\r\n", offsets[k].offset, offsets[k].gen)
            }
            i = j + 1
        }
        result.append(contentsOf: Array(xref.utf8))
        result.append(contentsOf: Array("trailer\n".utf8))
        result.append(out.trailer)
        result.append(contentsOf: Array("\nstartxref\n\(xrefOffset)\n%%EOF\n".utf8))
        return result
    }

    /// Parses the update section that starts at `start`: classic xref table
    /// (offsets locate each object, robust against binary stream data) and
    /// the trailer dictionary.
    static func parseSection(_ data: Data, from start: Int) -> Section? {
        let bytes = [UInt8](data)
        guard let xrefPos = lastToken("xref", in: bytes, from: start),
              let trailerPos = lastToken("trailer", in: bytes, from: xrefPos) else { return nil }
        // xref entries
        let table = String(decoding: bytes[(xrefPos + 4)..<trailerPos], as: UTF8.self)
        var lines = table.split(whereSeparator: \.isNewline).map { $0.trimmingCharacters(in: .whitespaces) }
            .filter { !$0.isEmpty }[...]
        var entries: [(num: Int, offset: Int, gen: Int)] = []
        while let header = lines.popFirst() {
            let parts = header.split(separator: " ")
            guard parts.count == 2, let first = Int(parts[0]), let count = Int(parts[1]) else { return nil }
            for k in 0..<count {
                guard let line = lines.popFirst() else { return nil }
                let f = line.split(separator: " ")
                guard f.count == 3, let off = Int(f[0]), let gen = Int(f[1]) else { return nil }
                switch f[2] {
                case "n": entries.append((first + k, off, gen))
                case "f": if first + k != 0 { return nil }  // freed objects: don't touch
                default: return nil
                }
            }
        }
        guard !entries.isEmpty, entries.allSatisfy({ $0.offset >= start && $0.offset < xrefPos }) else { return nil }
        let sorted = entries.sorted { $0.offset < $1.offset }
        var objects: [Int: (gen: Int, bytes: Data)] = [:]
        for (k, e) in sorted.enumerated() {
            let end = k + 1 < sorted.count ? sorted[k + 1].offset : xrefPos
            let chunk = Data(bytes[e.offset..<end])
            guard String(decoding: chunk.prefix(32), as: UTF8.self).hasPrefix("\(e.num) \(e.gen) obj") else { return nil }
            objects[e.num] = (e.gen, chunk)
        }
        // trailer dictionary: balanced << >> after "trailer"
        var p = trailerPos + 7
        while p < bytes.count, bytes[p] != UInt8(ascii: "<") { p += 1 }
        var depth = 0, q = p
        while q + 1 < bytes.count {
            if bytes[q] == UInt8(ascii: "<") && bytes[q + 1] == UInt8(ascii: "<") { depth += 1; q += 2; continue }
            if bytes[q] == UInt8(ascii: ">") && bytes[q + 1] == UInt8(ascii: ">") {
                depth -= 1; q += 2
                if depth == 0 { break }
                continue
            }
            q += 1
        }
        guard depth == 0, q > p else { return nil }
        return Section(objects: objects, trailer: Data(bytes[p..<q]))
    }

    /// /Size of the newest trailer (or xref stream dictionary) in the file.
    static func lastSize(in data: Data) -> Int? {
        let text = String(decoding: data.suffix(262_144), as: UTF8.self)
        guard let m = text.matches(of: /\/Size\s+(\d+)/).last else { return nil }
        return Int(m.1)
    }

    private static func lastToken(_ token: String, in b: [UInt8], from start: Int) -> Int? {
        let t = Array(token.utf8)
        var i = b.count - t.count
        while i >= start {
            if b[i] == t[0], Array(b[i..<i + t.count]) == t,
               i == 0 || b[i - 1] == 0x0A || b[i - 1] == 0x0D {
                return i
            }
            i -= 1
        }
        return nil
    }

    private static func trim(_ d: Data) -> Data {
        var s = d.startIndex, e = d.endIndex
        while e > s, [0x0A, 0x0D, 0x20, 0x09].contains(d[e - 1]) { e -= 1 }
        while s < e, [0x0A, 0x0D, 0x20, 0x09].contains(d[s]) { s += 1 }
        return Data(d[s..<e])
    }
}
