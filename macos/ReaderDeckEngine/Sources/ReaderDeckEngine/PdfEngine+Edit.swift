import CPDFium
import CoreGraphics
import Foundation

public enum MarkupKind: Int32, Sendable, CaseIterable {
    case highlight = 9   // FPDF_ANNOT_HIGHLIGHT
    case underline = 10  // FPDF_ANNOT_UNDERLINE
    case squiggly = 11   // FPDF_ANNOT_SQUIGGLY
    case strikeOut = 12  // FPDF_ANNOT_STRIKEOUT
}

public struct RGBA: Sendable, Equatable {
    public var r, g, b, a: UInt8
    public init(_ r: UInt8, _ g: UInt8, _ b: UInt8, _ a: UInt8 = 255) { self.r = r; self.g = g; self.b = b; self.a = a }
    public static let yellow = RGBA(255, 220, 0)
    public static let red = RGBA(220, 30, 30)
    public static let blue = RGBA(20, 60, 200)
    public static let black = RGBA(0, 0, 0)
}

/// A non-widget annotation on a page, for listing / hit testing / deleting.
public struct AnnotationInfo: Sendable, Equatable {
    public var index: Int
    public var subtype: Int32
    public var rect: CGRect
    public var contents: String
    public var isMarkup: Bool { subtype != FPDF_ANNOT_WIDGET && subtype != FPDF_ANNOT_LINK && subtype != FPDF_ANNOT_POPUP }
}

extension PdfEngine {
    // MARK: page tools

    public func pageRotation(_ index: Int) throws -> Int {
        let (p, _) = try page(index, keep: true)
        return Int(FPDFPage_GetRotation(p)) * 90
    }

    /// Rotates a page by `quarterTurns` * 90 degrees clockwise.
    public func rotatePage(_ index: Int, quarterTurns: Int) throws {
        let (p, _) = try page(index, keep: true)
        let r = (Int(FPDFPage_GetRotation(p)) + quarterTurns % 4 + 4) % 4
        FPDFPage_SetRotation(p, Int32(r))
    }

    public func deletePage(_ index: Int) throws {
        let doc = try requireDoc()
        guard index >= 0, index < pageCount, pageCount > 1 else { throw PdfEngineError.pageOutOfRange(index) }
        closeAllPages()
        FPDFPage_Delete(doc, Int32(index))
        touchedPages = []
    }

    /// Moves `indices` so they start at `destination` (index in the result).
    public func movePages(_ indices: [Int], to destination: Int) throws {
        let doc = try requireDoc()
        closeAllPages()
        var idx = indices.map { Int32($0) }
        guard FPDF_MovePages(doc, &idx, UInt(idx.count), Int32(destination)) != 0 else {
            throw PdfEngineError.valueNotSupported("move pages \(indices) -> \(destination)")
        }
        touchedPages = []
    }

    public func insertBlankPage(at index: Int, size: CGSize = CGSize(width: 595.28, height: 841.89)) throws {
        let doc = try requireDoc()
        closeAllPages()
        guard let p = FPDFPage_New(doc, Int32(index), size.width, size.height) else { throw PdfEngineError.pageLoadFailed(index) }
        FPDF_ClosePage(p)
    }

    /// Inserts pages from another PDF (all pages when `pages` is nil).
    public func importPages(from data: Data, password: String? = nil, pages: [Int]? = nil, at index: Int) throws -> Int {
        let doc = try requireDoc()
        let src = PdfEngine()
        guard src.open(data: data, password: password) == .ok, let sdoc = src.doc else { throw PdfEngineError.notOpen }
        defer { src.close() }
        closeAllPages()
        let list = pages ?? Array(0..<src.pageCount)
        var idx = list.map { Int32($0) }
        guard FPDF_ImportPagesByIndex(doc, sdoc, &idx, UInt(idx.count), Int32(index)) != 0 else { throw PdfEngineError.saveFailed }
        return list.count
    }

    /// New PDF containing only `pages` of this document.
    public func extractPages(_ pages: [Int]) throws -> Data {
        let doc = try requireDoc()
        if let form { FORM_ForceToKillFocus(form) }
        guard let newDoc = FPDF_CreateNewDocument() else { throw PdfEngineError.saveFailed }
        defer { FPDF_CloseDocument(newDoc) }
        var idx = pages.map { Int32($0) }
        guard FPDF_ImportPagesByIndex(newDoc, doc, &idx, UInt(idx.count), 0) != 0 else { throw PdfEngineError.saveFailed }
        let sink = WriteSink()
        guard sink.withFileWrite({ FPDF_SaveAsCopy(newDoc, $0, FPDF_DWORD(FPDF_NO_INCREMENTAL)) }) != 0 else { throw PdfEngineError.saveFailed }
        return sink.data
    }

    // MARK: annotations

    public func annotations(page index: Int) throws -> [AnnotationInfo] {
        let (p, _) = try page(index, keep: true)
        return (0..<FPDFPage_GetAnnotCount(p)).compactMap { i in
            guard let a = FPDFPage_GetAnnot(p, i) else { return nil }
            defer { FPDFPage_CloseAnnot(a) }
            var r = FS_RECTF()
            FPDFAnnot_GetRect(a, &r)
            let contents = "Contents".withCString { k in pdfString { FPDFAnnot_GetStringValue(a, k, $0, $1) } } ?? ""
            return AnnotationInfo(index: Int(i), subtype: FPDFAnnot_GetSubtype(a), rect: Self.rect(r), contents: contents)
        }
    }

    public func removeAnnotation(page index: Int, annotIndex: Int) throws {
        let (p, _) = try page(index, keep: true)
        guard FPDFPage_RemoveAnnot(p, Int32(annotIndex)) != 0 else { throw PdfEngineError.valueNotSupported("remove annot \(annotIndex)") }
    }

    /// Text markup over `rects` (page points, one per line).
    public func addMarkup(_ kind: MarkupKind, page index: Int, rects: [CGRect], color: RGBA = .yellow, note: String? = nil) throws {
        guard !rects.isEmpty else { return }
        let (p, _) = try page(index, keep: true)
        guard let a = FPDFPage_CreateAnnot(p, kind.rawValue) else { throw PdfEngineError.valueNotSupported("markup") }
        defer { FPDFPage_CloseAnnot(a) }
        let color = kind == .highlight ? color : (color == .yellow ? .red : color)
        FPDFAnnot_SetColor(a, FPDFANNOT_COLORTYPE_Color, UInt32(color.r), UInt32(color.g), UInt32(color.b), UInt32(color.a))
        for r in rects {
            var q = FS_QUADPOINTSF(x1: Float(r.minX), y1: Float(r.maxY), x2: Float(r.maxX), y2: Float(r.maxY),
                                   x3: Float(r.minX), y3: Float(r.minY), x4: Float(r.maxX), y4: Float(r.minY))
            FPDFAnnot_AppendAttachmentPoints(a, &q)
        }
        var bounds = Self.fsRect(rects.reduce(rects[0]) { $0.union($1) })
        FPDFAnnot_SetRect(a, &bounds)
        FPDFAnnot_SetFlags(a, FPDF_ANNOT_FLAG_PRINT)
        if let note { setString(a, "Contents", note) }
    }

    /// Freehand ink annotation; strokes in page points.
    public func addInk(page index: Int, strokes: [[CGPoint]], color: RGBA = .blue, width: Double = 2) throws {
        let pts = strokes.filter { $0.count > 1 }
        guard !pts.isEmpty else { return }
        let (p, _) = try page(index, keep: true)
        guard let a = FPDFPage_CreateAnnot(p, FPDF_ANNOT_INK) else { throw PdfEngineError.valueNotSupported("ink") }
        defer { FPDFPage_CloseAnnot(a) }
        FPDFAnnot_SetColor(a, FPDFANNOT_COLORTYPE_Color, UInt32(color.r), UInt32(color.g), UInt32(color.b), UInt32(color.a))
        FPDFAnnot_SetBorder(a, 0, 0, Float(width))
        for s in pts {
            var fs = s.map { FS_POINTF(x: Float($0.x), y: Float($0.y)) }
            _ = FPDFAnnot_AddInkStroke(a, &fs, fs.count)
        }
        let all = pts.flatMap { $0 }
        let xs = all.map(\.x), ys = all.map(\.y)
        var r = Self.fsRect(CGRect(x: xs.min()!, y: ys.min()!, width: xs.max()! - xs.min()!, height: ys.max()! - ys.min()!)
            .insetBy(dx: -width, dy: -width))
        FPDFAnnot_SetRect(a, &r)
        FPDFAnnot_SetFlags(a, FPDF_ANNOT_FLAG_PRINT)
    }

    /// Sticky note at `point` (page points).
    public func addNote(page index: Int, at point: CGPoint, text: String, color: RGBA = .yellow) throws {
        let (p, _) = try page(index, keep: true)
        guard let a = FPDFPage_CreateAnnot(p, FPDF_ANNOT_TEXT) else { throw PdfEngineError.valueNotSupported("note") }
        defer { FPDFPage_CloseAnnot(a) }
        var r = Self.fsRect(CGRect(x: point.x, y: point.y - 20, width: 20, height: 20))
        FPDFAnnot_SetRect(a, &r)
        FPDFAnnot_SetColor(a, FPDFANNOT_COLORTYPE_Color, UInt32(color.r), UInt32(color.g), UInt32(color.b), UInt32(color.a))
        setString(a, "Contents", text)
        FPDFAnnot_SetFlags(a, FPDF_ANNOT_FLAG_PRINT)
    }

    /// Places text on a page (e.g. filling a form-less PDF). Stored as a Stamp
    /// annotation whose appearance holds a real text object, so the page
    /// content stream is untouched (incremental- and signature-friendly).
    /// `origin` is the baseline start in page points. Returns the annotation rect.
    @discardableResult
    public func addText(page index: Int, text: String, at origin: CGPoint, fontSize: Double = 12, color: RGBA = .black) throws -> CGRect {
        let doc = try requireDoc()
        let (p, _) = try page(index, keep: true)
        let lines = text.components(separatedBy: .newlines)
        guard let font = loadFont(doc, for: text) else { throw PdfEngineError.valueNotSupported("font") }
        defer { FPDFFont_Close(font) }
        guard let a = FPDFPage_CreateAnnot(p, FPDF_ANNOT_STAMP) else { throw PdfEngineError.valueNotSupported("stamp") }
        defer { FPDFPage_CloseAnnot(a) }
        // Build the text objects and measure them first: the annotation rect
        // must be set BEFORE appending, because PDFium generates the stamp's
        // appearance stream (BBox) from the rect at append time.
        var objects: [FPDF_PAGEOBJECT] = []
        var bounds = CGRect.null
        for (i, line) in lines.enumerated() where !line.isEmpty {
            guard let obj = FPDFPageObj_CreateTextObj(doc, font, Float(fontSize)) else { continue }
            withWide(line) { _ = FPDFText_SetText(obj, $0) }
            FPDFPageObj_SetFillColor(obj, UInt32(color.r), UInt32(color.g), UInt32(color.b), UInt32(color.a))
            FPDFPageObj_Transform(obj, 1, 0, 0, 1, origin.x, origin.y - Double(i) * fontSize * 1.25)
            var l: Float = 0, b: Float = 0, r: Float = 0, t: Float = 0
            if FPDFPageObj_GetBounds(obj, &l, &b, &r, &t) != 0 {
                bounds = bounds.union(CGRect(x: CGFloat(l), y: CGFloat(b), width: CGFloat(r - l), height: CGFloat(t - b)))
            }
            objects.append(obj)
        }
        if bounds.isNull { bounds = CGRect(origin: origin, size: CGSize(width: 1, height: fontSize)) }
        var r = Self.fsRect(bounds.insetBy(dx: -1, dy: -1))
        FPDFAnnot_SetRect(a, &r)
        for obj in objects where FPDFAnnot_AppendObject(a, obj) == 0 { FPDFPageObj_Destroy(obj) }
        FPDFAnnot_SetFlags(a, FPDF_ANNOT_FLAG_PRINT)
        setString(a, "Contents", text)
        return bounds
    }

    /// Places an image (e.g. a saved signature, BGRA straight alpha) into
    /// `rect` (page points) as a Stamp annotation.
    public func addImage(page index: Int, bgra: Data, width: Int, height: Int, in rect: CGRect) throws {
        let doc = try requireDoc()
        let (p, _) = try page(index, keep: true)
        guard let a = FPDFPage_CreateAnnot(p, FPDF_ANNOT_STAMP),
              let obj = FPDFPageObj_NewImageObj(doc) else { throw PdfEngineError.valueNotSupported("image stamp") }
        defer { FPDFPage_CloseAnnot(a) }
        var copy = bgra
        let ok = copy.withUnsafeMutableBytes { raw -> Bool in
            guard let bmp = FPDFBitmap_CreateEx(Int32(width), Int32(height), Int32(FPDFBitmap_BGRA), raw.baseAddress, Int32(width * 4)) else { return false }
            defer { FPDFBitmap_Destroy(bmp) }
            var pg: FPDF_PAGE? = p
            return FPDFImageObj_SetBitmap(&pg, 1, obj, bmp) != 0
        }
        guard ok else { FPDFPageObj_Destroy(obj); throw PdfEngineError.valueNotSupported("image bitmap") }
        FPDFImageObj_SetMatrix(obj, rect.width, 0, 0, rect.height, rect.minX, rect.minY)
        var r = Self.fsRect(rect)
        FPDFAnnot_SetRect(a, &r)  // before append: the AP BBox comes from the rect
        guard FPDFAnnot_AppendObject(a, obj) != 0 else { FPDFPageObj_Destroy(obj); throw PdfEngineError.valueNotSupported("append image") }
        FPDFAnnot_SetFlags(a, FPDF_ANNOT_FLAG_PRINT)
    }

    // MARK: helpers

    /// Helvetica (standard 14, not embedded) for WinAnsi text; otherwise an
    /// embedded TrueType font with wide Unicode coverage.
    func loadFont(_ doc: FPDF_DOCUMENT, for text: String) -> FPDF_FONT? {
        if text.unicodeScalars.allSatisfy({ $0.value < 0x100 }) {
            return FPDFText_LoadStandardFont(doc, "Helvetica")
        }
        for path in ["/System/Library/Fonts/Supplemental/Arial Unicode.ttf", "/Library/Fonts/Arial Unicode.ttf",
                     "/System/Library/Fonts/Supplemental/Arial.ttf"] {
            if let data = FileManager.default.contents(atPath: path) {
                let font = data.withUnsafeBytes { FPDFText_LoadFont(doc, $0.bindMemory(to: UInt8.self).baseAddress, UInt32(data.count), FPDF_FONT_TRUETYPE, 1) }
                if font != nil { return font }
            }
        }
        return FPDFText_LoadStandardFont(doc, "Helvetica")
    }

    func setString(_ a: FPDF_ANNOTATION, _ key: String, _ value: String) {
        key.withCString { k in withWide(value) { _ = FPDFAnnot_SetStringValue(a, k, $0) } }
    }

    static func rect(_ r: FS_RECTF) -> CGRect {
        CGRect(x: CGFloat(min(r.left, r.right)), y: CGFloat(min(r.top, r.bottom)),
               width: CGFloat(abs(r.right - r.left)), height: CGFloat(abs(r.top - r.bottom)))
    }

    static func fsRect(_ r: CGRect) -> FS_RECTF {
        FS_RECTF(left: Float(r.minX), top: Float(r.maxY), right: Float(r.maxX), bottom: Float(r.minY))
    }
}
