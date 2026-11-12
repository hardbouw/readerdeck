import CPDFium
import CoreGraphics
import Foundation

public struct SearchHit: Sendable, Equatable, Hashable {
    public var page: Int
    public var charIndex: Int
    public var charCount: Int
    /// Highlight rectangles in page points (origin bottom-left).
    public var rects: [CGRect]
    /// Surrounding text for result lists.
    public var context: String
}

public struct OutlineItem: Sendable, Identifiable, Hashable {
    public var id: Int
    public var title: String
    public var pageIndex: Int?
    public var children: [OutlineItem]?
}

extension PdfEngine {
    // MARK: text

    func textPage(_ index: Int) -> FPDF_TEXTPAGE? {
        if let t = textPages[index] { return t }
        guard let (page, _) = try? page(index, keep: true), let t = FPDFText_LoadPage(page) else { return nil }
        textPages[index] = t
        return t
    }

    public func charCount(page: Int) -> Int {
        textPage(page).map { Int(FPDFText_CountChars($0)) } ?? 0
    }

    /// Text of `range` on a page (whole page when nil).
    public func text(page: Int, range: Range<Int>? = nil) -> String {
        guard let t = textPage(page) else { return "" }
        let total = Int(FPDFText_CountChars(t))
        let r = (range ?? 0..<total).clamped(to: 0..<total)
        guard !r.isEmpty else { return "" }
        var buf = [UInt16](repeating: 0, count: r.count + 1)
        let n = FPDFText_GetText(t, Int32(r.lowerBound), Int32(r.count), &buf)
        return String(decoding: buf.prefix(max(0, Int(n) - 1)), as: UTF16.self)
    }

    /// Character index nearest to a point in page coordinates, or nil.
    public func charIndex(page: Int, at point: CGPoint, tolerance: Double = 6) -> Int? {
        guard let t = textPage(page) else { return nil }
        let i = FPDFText_GetCharIndexAtPos(t, point.x, point.y, tolerance, tolerance)
        return i >= 0 ? Int(i) : nil
    }

    /// Line-merged rectangles covering a character range, in page points.
    public func rects(page: Int, range: Range<Int>) -> [CGRect] {
        guard let t = textPage(page), !range.isEmpty else { return [] }
        let n = FPDFText_CountRects(t, Int32(range.lowerBound), Int32(range.count))
        return (0..<max(0, n)).compactMap { i in
            var l = 0.0, top = 0.0, r = 0.0, b = 0.0
            guard FPDFText_GetRect(t, i, &l, &top, &r, &b) != 0 else { return nil }
            return CGRect(x: l, y: b, width: r - l, height: top - b)
        }
    }

    // MARK: search

    public func search(_ query: String, matchCase: Bool = false, wholeWord: Bool = false, limit: Int = 2000) -> [SearchHit] {
        guard !query.isEmpty else { return [] }
        var hits: [SearchHit] = []
        let flags = UInt(matchCase ? FPDF_MATCHCASE : 0) | UInt(wholeWord ? FPDF_MATCHWHOLEWORD : 0)
        for p in 0..<pageCount {
            guard let t = textPage(p) else { continue }
            let found: [(Int, Int)] = withWide(query) { q in
                guard let h = FPDFText_FindStart(t, q, flags, 0) else { return [] }
                defer { FPDFText_FindClose(h) }
                var r: [(Int, Int)] = []
                while FPDFText_FindNext(h) != 0 && r.count < limit {
                    r.append((Int(FPDFText_GetSchResultIndex(h)), Int(FPDFText_GetSchCount(h))))
                }
                return r
            }
            for (start, count) in found {
                let ctxStart = max(0, start - 30)
                let context = text(page: p, range: ctxStart..<(start + count + 30))
                    .replacingOccurrences(of: "\r\n", with: " ").replacingOccurrences(of: "\n", with: " ")
                hits.append(SearchHit(page: p, charIndex: start, charCount: count,
                                      rects: rects(page: p, range: start..<(start + count)), context: context))
            }
            if hits.count >= limit { break }
        }
        return hits
    }

    // MARK: outline & metadata

    public func outline() -> [OutlineItem] {
        guard let doc else { return [] }
        var nextID = 0
        var visited = Set<OpaquePointer>()
        func children(of parent: FPDF_BOOKMARK?, depth: Int) -> [OutlineItem] {
            guard depth < 32 else { return [] }
            var items: [OutlineItem] = []
            var bm = FPDFBookmark_GetFirstChild(doc, parent)
            while let b = bm, !visited.contains(b), items.count < 10_000 {
                visited.insert(b)
                let title = pdfString { FPDFBookmark_GetTitle(b, $0, $1) } ?? ""
                var dest = FPDFBookmark_GetDest(doc, b)
                if dest == nil, let action = FPDFBookmark_GetAction(b) { dest = FPDFAction_GetDest(doc, action) }
                let page = dest.map { Int(FPDFDest_GetDestPageIndex(doc, $0)) }.flatMap { $0 >= 0 ? $0 : nil }
                nextID += 1
                let id = nextID
                let kids = children(of: b, depth: depth + 1)
                items.append(OutlineItem(id: id, title: title, pageIndex: page, children: kids.isEmpty ? nil : kids))
                bm = FPDFBookmark_GetNextSibling(doc, b)
            }
            return items
        }
        return children(of: nil, depth: 0)
    }

    public func metadata(_ key: String) -> String? {
        guard let doc else { return nil }
        let s = key.withCString { k in pdfString { FPDF_GetMetaText(doc, k, $0, $1) } }
        return (s?.isEmpty ?? true) ? nil : s
    }

    public var isSigned: Bool {
        guard let doc else { return false }
        return FPDF_GetSignatureCount(doc) > 0
    }
}
