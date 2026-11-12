import CPDFium
import CoreGraphics
import Foundation

/// One open PDF document. All work happens on `PDFiumActor` (a single serial
/// queue shared by every engine), so callers from other isolation domains
/// use `await`.
@PDFiumActor
public final class PdfEngine {
    var doc: FPDF_DOCUMENT?
    var form: FPDF_FORMHANDLE?
    private var formInfo: UnsafeMutablePointer<FPDF_FORMFILLINFO>?
    private var jsPlatform: UnsafeMutablePointer<IPDF_JSPLATFORM>?
    /// Backing store for documents opened from memory; must outlive `doc`.
    private var memory: UnsafeMutableRawBufferPointer?
    /// Raw source bytes, used for securityInfo() (raw /Encrypt parse).
    var sourceBytes: Data?
    /// Password the document was opened with (needed to re-open the
    /// original for incremental-save pruning).
    var openPassword: String?
    /// Pages kept loaded for form interaction (FORM_OnAfterLoadPage).
    var pages: [Int: FPDF_PAGE] = [:]
    /// Text pages for search/selection, keyed by page index.
    var textPages: [Int: FPDF_TEXTPAGE] = [:]
    /// Every page index PDFium has parsed since open (render, text, forms).
    /// PDFium re-serialises parsed objects on incremental save, so the
    /// pruner replays the same loads on a pristine copy.
    var touchedPages = Set<Int>()

    /// True when the XFA build loaded the document's XFA packets
    /// (FPDF_LoadXFA succeeded). Always false with the plain build.
    public private(set) var xfaLoaded = false

    public nonisolated init() {}

    // MARK: open / close

    public func open(url: URL, password: String? = nil) -> OpenResult {
        guard let data = try? Data(contentsOf: url, options: .mappedIfSafe) else { return .other(code: UInt(FPDF_ERR_FILE)) }
        return open(data: data, password: password)
    }

    /// Opens from memory. PDFium reads lazily from the buffer, which this
    /// engine owns until `close()`.
    public func open(data: Data, password: String? = nil) -> OpenResult {
        PDFiumLibrary.ensureInitialized()
        close()
        let buf = UnsafeMutableRawBufferPointer.allocate(byteCount: max(data.count, 1), alignment: 16)
        data.copyBytes(to: buf)
        let handle: FPDF_DOCUMENT? = password.withOptionalCString { pw in
            FPDF_LoadMemDocument64(buf.baseAddress, data.count, pw)
        }
        guard let handle else {
            buf.deallocate()
            let err = FPDF_GetLastError()
            switch Int32(err) {
            case FPDF_ERR_PASSWORD:
                return (password?.isEmpty ?? true) ? .passwordRequired : .wrongPassword
            case FPDF_ERR_SECURITY:
                return .unsupportedSecurity(filter: EncryptDictionary.parse(data)?.filter.name)
            case FPDF_ERR_FORMAT:
                return .corrupt
            default:
                return .other(code: UInt(err))
            }
        }
        doc = handle
        memory = buf
        sourceBytes = data
        openPassword = password
        setUpForms()
        return .ok
    }

    public func close() {
        guard let doc else { return }
        closeAllPages()
        if let form {
            FORM_DoDocumentAAction(form, Int32(FPDFDOC_AACTION_WC))
            FPDFDOC_ExitFormFillEnvironment(form)
        }
        FPDF_CloseDocument(doc)
        form = nil
        self.doc = nil
        formInfo?.deallocate(); formInfo = nil
        jsPlatform?.deallocate(); jsPlatform = nil
        memory?.deallocate(); memory = nil
        sourceBytes = nil
        openPassword = nil
        touchedPages.removeAll()
        xfaLoaded = false
    }

    // Callers must close() explicitly: a deinit of a global-actor class is
    // nonisolated and must not touch PDFium (it could run on any thread).

    private func setUpForms() {
        guard let doc else { return }
        let js = UnsafeMutablePointer<IPDF_JSPLATFORM>.allocate(capacity: 1)
        js.initialize(to: IPDF_JSPLATFORM())
        js.pointee.version = 3  // all callbacks NULL; PDFium null-checks them
        let info = UnsafeMutablePointer<FPDF_FORMFILLINFO>.allocate(capacity: 1)
        info.initialize(to: FPDF_FORMFILLINFO())
        info.pointee.version = 2  // 2 = XFA-capable when the build has XFA
        // A non-NULL JS platform is what makes PDFium create a real JS
        // runtime (in V8 builds); without it scripts silently do nothing.
        info.pointee.m_pJsPlatform = js
        formInfo = info
        jsPlatform = js
        form = FPDFDOC_InitFormFillEnvironment(doc, info)
        if let form {
            if let loadXFA = PDFiumLibrary.loadXFA {
                xfaLoaded = loadXFA(doc) != 0
            }
            FORM_DoDocumentJSAction(form)
            FORM_DoDocumentOpenAction(form)
        }
    }

    // MARK: document info

    public var pageCount: Int {
        guard let doc else { return 0 }
        return Int(FPDF_GetPageCount(doc))
    }

    /// Page size in PDF points.
    public func pageSize(_ index: Int) throws -> CGSize {
        let doc = try requireDoc()
        var size = FS_SIZEF()
        guard FPDF_GetPageSizeByIndexF(doc, Int32(index), &size) != 0 else { throw PdfEngineError.pageOutOfRange(index) }
        return CGSize(width: CGFloat(size.width), height: CGFloat(size.height))
    }

    public func formType() -> FormType {
        guard let doc else { return .none }
        switch FPDF_GetFormType(doc) {
        case Int32(FORMTYPE_ACRO_FORM): return .acroForm
        case Int32(FORMTYPE_XFA_FULL): return .xfaFull
        case Int32(FORMTYPE_XFA_FOREGROUND): return .xfaForeground
        default: return .none
        }
    }

    /// Encryption info: filter name/V/key length from the raw /Encrypt
    /// dictionary (PDFium has no API for them), revision from PDFium.
    public func securityInfo() -> SecurityInfo {
        var info = sourceBytes.flatMap(EncryptDictionary.parse)
            ?? SecurityInfo(filter: .none, subFilter: nil, v: nil, r: nil, keyLengthBits: nil,
                            cryptFilterMethod: nil, permissions: nil, pdfiumRevision: nil)
        if let doc { info.pdfiumRevision = Int(FPDF_GetSecurityHandlerRevision(doc)) }
        return info
    }

    /// Security info without opening (works for files PDFium refuses).
    public nonisolated static func securityInfo(fileData: Data) -> SecurityInfo? {
        EncryptDictionary.parse(fileData)
    }

    public var permissions: UInt32 {
        guard let doc else { return 0 }
        return UInt32(FPDF_GetDocPermissions(doc))
    }

    // MARK: rendering

    /// Renders page `index` to `widthPx*scale` x `heightPx*scale` pixels
    /// (scale 2 = Retina), BGRA on opaque white, including form widgets.
    public func renderPage(_ index: Int, widthPx: Int, heightPx: Int, scale: Double = 1,
                           forPrinting: Bool = false) throws -> RenderedPage {
        let w = Int((Double(widthPx) * scale).rounded())
        let h = Int((Double(heightPx) * scale).rounded())
        return try renderTile(index, pageWidthPx: w, pageHeightPx: h, tile: CGRect(x: 0, y: 0, width: w, height: h),
                              forPrinting: forPrinting)
    }

    /// Renders only `tile` (in pixels, origin top-left) of the page laid out
    /// at `pageWidthPx` x `pageHeightPx`. Used for zoomed views so the bitmap
    /// never exceeds what is on screen.
    public func renderTile(_ index: Int, pageWidthPx: Int, pageHeightPx: Int, tile: CGRect,
                           forPrinting: Bool = false) throws -> RenderedPage {
        let t = tile.integral
        let w = Int(t.width), h = Int(t.height)
        guard w > 0, h > 0, pageWidthPx > 0, pageHeightPx > 0 else { throw PdfEngineError.renderFailed }
        let (page, temporary) = try page(index, keep: false)
        defer { if temporary { closeLoadedPage(page) } }
        let stride = w * 4
        var data = Data(count: stride * h)
        let x = -Int32(t.minX), y = -Int32(t.minY), pw = Int32(pageWidthPx), ph = Int32(pageHeightPx)
        let base = forPrinting ? Int32(FPDF_PRINTING) : 0
        let markup = hasMarkupAnnotations(page)
        let ok = data.withUnsafeMutableBytes { raw -> Bool in
            guard let bmp = FPDFBitmap_CreateEx(Int32(w), Int32(h), Int32(FPDFBitmap_BGRA), raw.baseAddress, Int32(stride)) else { return false }
            defer { FPDFBitmap_Destroy(bmp) }
            FPDFBitmap_FillRect(bmp, 0, 0, Int32(w), Int32(h), 0xFFFF_FFFF)
            guard markup, let form else {
                FPDF_RenderPageBitmap(bmp, page, x, y, pw, ph, 0, base | Int32(FPDF_ANNOT))
                if let form { FPDF_FFLDraw(form, bmp, page, x, y, pw, ph, 0, base | Int32(FPDF_ANNOT)) }
                return true
            }
            // PDFium paints interactive form fields (FPDF_FFLDraw) AFTER all
            // other annotations, so a signature/markup stamp over a field would
            // end up underneath it. Annotations must stay on top: render the
            // page without and with annotations, then, after the fields are
            // drawn, copy every pixel the annotations changed back on top.
            FPDF_RenderPageBitmap(bmp, page, x, y, pw, ph, 0, base)
            let contentOnly = Data(bytes: raw.baseAddress!, count: raw.count)
            var withAnnots = Data(repeating: 0xFF, count: raw.count)
            withAnnots.withUnsafeMutableBytes { a in
                guard let b2 = FPDFBitmap_CreateEx(Int32(w), Int32(h), Int32(FPDFBitmap_BGRA), a.baseAddress, Int32(stride)) else { return }
                FPDF_RenderPageBitmap(b2, page, x, y, pw, ph, 0, base | Int32(FPDF_ANNOT))
                FPDFBitmap_Destroy(b2)
            }
            FPDF_FFLDraw(form, bmp, page, x, y, pw, ph, 0, base | Int32(FPDF_ANNOT))
            let dst = raw.bindMemory(to: UInt32.self)
            contentOnly.withUnsafeBytes { c in withAnnots.withUnsafeBytes { a in
                let cp = c.bindMemory(to: UInt32.self), ap = a.bindMemory(to: UInt32.self)
                for i in 0..<dst.count where cp[i] != ap[i] { dst[i] = ap[i] }
            } }
            return true
        }
        guard ok else { throw PdfEngineError.renderFailed }
        return RenderedPage(width: w, height: h, bytesPerRow: stride, bgra: data)
    }

    // MARK: forms

    public func listFormFields(page index: Int) throws -> [FormField] {
        guard let form else { return [] }
        let (page, _) = try page(index, keep: true)
        var result: [FormField] = []
        for i in 0..<FPDFPage_GetAnnotCount(page) {
            guard let annot = FPDFPage_GetAnnot(page, i) else { continue }
            defer { FPDFPage_CloseAnnot(annot) }
            guard FPDFAnnot_GetSubtype(annot) == FPDF_ANNOT_WIDGET else { continue }
            result.append(describe(annot, form: form, page: index))
        }
        return result
    }

    public func listAllFormFields() throws -> [FormField] {
        try (0..<pageCount).flatMap { try listFormFields(page: $0) }
    }

    /// Sets a field value through PDFium's interactive form layer (focus,
    /// type/click, kill focus), so keystroke/format/calculate scripts run
    /// exactly as they would for a user.
    public func setFieldValue(_ name: String, _ value: FieldValue) throws {
        guard let form else { throw PdfEngineError.fieldNotFound(name) }
        var touched = false
        for pageIndex in 0..<pageCount {
            let (page, _) = try page(pageIndex, keep: true)
            for i in 0..<FPDFPage_GetAnnotCount(page) {
                guard let annot = FPDFPage_GetAnnot(page, i) else { continue }
                defer { FPDFPage_CloseAnnot(annot) }
                guard FPDFAnnot_GetSubtype(annot) == FPDF_ANNOT_WIDGET,
                      pdfString({ FPDFAnnot_GetFormFieldName(form, annot, $0, $1) }) == name else { continue }
                let type = FieldType(pdfium: FPDFAnnot_GetFormFieldType(form, annot))
                switch (type, value) {
                case (.text, .text(let s)), (.comboBox, .text(let s)):
                    guard FORM_SetFocusedAnnot(form, annot) != 0 else { continue }
                    FORM_SelectAllText(form, page)
                    withWide(s) { FORM_ReplaceSelection(form, page, $0) }
                    FORM_ForceToKillFocus(form)
                    return
                case (.checkBox, .checked(let on)):
                    if (FPDFAnnot_IsChecked(form, annot) != 0) != on { click(annot, page: page, form: form) }
                    return
                case (.radioButton, .select(let export)):
                    if pdfString({ FPDFAnnot_GetFormFieldExportValue(form, annot, $0, $1) }) == export {
                        if FPDFAnnot_IsChecked(form, annot) == 0 { click(annot, page: page, form: form) }
                        return
                    }
                    touched = true
                case (.comboBox, .select(let label)), (.listBox, .select(let label)):
                    let n = FPDFAnnot_GetOptionCount(form, annot)
                    guard let idx = (0..<max(n, 0)).first(where: { k in
                        pdfString({ FPDFAnnot_GetOptionLabel(form, annot, k, $0, $1) }) == label
                    }) else { throw PdfEngineError.valueNotSupported("\(name): no option \(label)") }
                    guard FORM_SetFocusedAnnot(form, annot) != 0 else { continue }
                    FORM_SetIndexSelected(form, page, idx, 1)
                    FORM_ForceToKillFocus(form)
                    return
                default:
                    throw PdfEngineError.valueNotSupported("\(name): \(type.rawValue) <- \(value)")
                }
            }
        }
        throw touched ? PdfEngineError.valueNotSupported("\(name): no radio with that export value")
                      : PdfEngineError.fieldNotFound(name)
    }

    private func click(_ annot: FPDF_ANNOTATION, page: FPDF_PAGE, form: FPDF_FORMHANDLE) {
        var r = FS_RECTF()
        FPDFAnnot_GetRect(annot, &r)
        let x = Double(r.left + r.right) / 2, y = Double(r.top + r.bottom) / 2
        FORM_OnMouseMove(form, page, 0, x, y)
        FORM_OnLButtonDown(form, page, 0, x, y)
        FORM_OnLButtonUp(form, page, 0, x, y)
        FORM_ForceToKillFocus(form)
    }

    private func describe(_ annot: FPDF_ANNOTATION, form: FPDF_FORMHANDLE, page: Int) -> FormField {
        let type = FieldType(pdfium: FPDFAnnot_GetFormFieldType(form, annot))
        var r = FS_RECTF()
        FPDFAnnot_GetRect(annot, &r)
        let bounds = CGRect(x: CGFloat(min(r.left, r.right)), y: CGFloat(min(r.top, r.bottom)),
                            width: CGFloat(abs(r.right - r.left)), height: CGFloat(abs(r.top - r.bottom)))
        let isButton = type == .checkBox || type == .radioButton
        var options: [String] = []
        if type == .comboBox || type == .listBox {
            let n = FPDFAnnot_GetOptionCount(form, annot)
            for k in 0..<max(n, 0) { options.append(pdfString { FPDFAnnot_GetOptionLabel(form, annot, k, $0, $1) } ?? "") }
        }
        return FormField(
            name: pdfString { FPDFAnnot_GetFormFieldName(form, annot, $0, $1) } ?? "",
            type: type, page: page, bounds: bounds,
            value: pdfString { FPDFAnnot_GetFormFieldValue(form, annot, $0, $1) } ?? "",
            isChecked: isButton ? FPDFAnnot_IsChecked(form, annot) != 0 : nil,
            exportValue: isButton ? pdfString { FPDFAnnot_GetFormFieldExportValue(form, annot, $0, $1) } : nil,
            options: options,
            isReadOnly: FPDFAnnot_GetFormFieldFlags(form, annot) & Int32(FPDF_FORMFLAG_READONLY) != 0)
    }

    // MARK: save

    /// Serialises the document. `incremental: true` appends an update
    /// section after the untouched original bytes (keeps signatures valid);
    /// false rewrites the whole file.
    ///
    /// With `incremental` and `pruneUnchanged` (default), objects PDFium
    /// re-wrote without changing them are dropped from the update section,
    /// so signature validators see only the real edits (see Phase 0 Q3).
    public func saveData(incremental: Bool, pruneUnchanged: Bool = true) throws -> Data {
        let raw = try rawSave(incremental: incremental)
        guard incremental, pruneUnchanged, let original = sourceBytes else { return raw }
        let reference: Data
        do { reference = try referenceSave() } catch { debugTrace("referenceSave failed: \(error)"); return raw }
        debugTrace("raw=\(raw.count) ref=\(reference.count) orig=\(original.count) out=\(IncrementalPruner.parseSection(raw, from: original.count)?.objects.keys.sorted() ?? []) ref=\(IncrementalPruner.parseSection(reference, from: original.count)?.objects.keys.sorted() ?? []) size=\(String(describing: IncrementalPruner.lastSize(in: original)))")
        return IncrementalPruner.prune(original: original, output: raw, reference: reference) ?? raw
    }

    /// An incremental save of the *unmodified* original after parsing the
    /// same pages this engine parsed: PDFium re-writes those objects
    /// identically, which tells the pruner what did not really change.
    func referenceSave() throws -> Data {
        guard let original = sourceBytes else { throw PdfEngineError.notOpen }
        let ref = PdfEngine()
        guard ref.open(data: original, password: openPassword) == .ok else { throw PdfEngineError.saveFailed }
        defer { ref.close() }
        for i in touchedPages.sorted() where i < ref.pageCount {
            _ = try? ref.page(i, keep: true)
            _ = try? ref.renderPage(i, widthPx: 32, heightPx: 32)
            if textPages[i] != nil { _ = ref.textPage(i) }
        }
        return try ref.rawSave(incremental: true)
    }

    func rawSave(incremental: Bool) throws -> Data {
        let doc = try requireDoc()
        if let form { FORM_ForceToKillFocus(form) }
        let sink = WriteSink()
        let ok = sink.withFileWrite { fw in
            FPDF_SaveAsCopy(doc, fw, FPDF_DWORD(incremental ? FPDF_INCREMENTAL : FPDF_NO_INCREMENTAL))
        }
        guard ok != 0 else { throw PdfEngineError.saveFailed }
        return sink.data
    }

    public func save(to url: URL, incremental: Bool) throws {
        try saveData(incremental: incremental).write(to: url, options: .atomic)
    }

    // MARK: helpers

    func requireDoc() throws -> FPDF_DOCUMENT {
        guard let doc else { throw PdfEngineError.notOpen }
        return doc
    }

    /// Returns a loaded page. `keep` caches it (needed for form interaction);
    /// otherwise an uncached page is returned with `temporary == true`.
    func page(_ index: Int, keep: Bool) throws -> (FPDF_PAGE, temporary: Bool) {
        let doc = try requireDoc()
        if let p = pages[index] { return (p, false) }
        guard index >= 0, index < pageCount else { throw PdfEngineError.pageOutOfRange(index) }
        guard let p = FPDF_LoadPage(doc, Int32(index)) else { throw PdfEngineError.pageLoadFailed(index) }
        touchedPages.insert(index)
        if let form {
            FORM_OnAfterLoadPage(p, form)
            FORM_DoPageAAction(p, form, Int32(FPDFPAGE_AACTION_OPEN))
        }
        if keep { pages[index] = p }
        return (p, !keep)
    }

    /// True when the page has annotations other than form widgets, links
    /// and popups (markup, stamps/signatures, notes, ink).
    func hasMarkupAnnotations(_ page: FPDF_PAGE) -> Bool {
        for i in 0..<FPDFPage_GetAnnotCount(page) {
            guard let a = FPDFPage_GetAnnot(page, i) else { continue }
            let t = FPDFAnnot_GetSubtype(a)
            FPDFPage_CloseAnnot(a)
            if t != FPDF_ANNOT_WIDGET && t != FPDF_ANNOT_LINK && t != FPDF_ANNOT_POPUP { return true }
        }
        return false
    }

    /// Closes every cached page and text page. Required before structural
    /// changes (delete/move/import pages) because indices shift.
    func closeAllPages() {
        for (_, t) in textPages { FPDFText_ClosePage(t) }
        textPages.removeAll()
        for (_, page) in pages { closeLoadedPage(page) }
        pages.removeAll()
    }

    func closeLoadedPage(_ p: FPDF_PAGE) {
        if let form {
            FORM_DoPageAAction(p, form, Int32(FPDFPAGE_AACTION_CLOSE))
            FORM_OnBeforeClosePage(p, form)
        }
        FPDF_ClosePage(p)
    }

    /// Calls a PDFium "fill UTF-16LE buffer, return byte length" API twice.
    func pdfString(_ call: (UnsafeMutablePointer<FPDF_WCHAR>?, UInt) -> UInt) -> String? {
        let bytes = call(nil, 0)
        guard bytes >= 2 else { return bytes == 0 ? nil : "" }
        var buf = [FPDF_WCHAR](repeating: 0, count: Int(bytes) / 2)
        _ = buf.withUnsafeMutableBufferPointer { call($0.baseAddress, bytes) }
        if buf.last == 0 { buf.removeLast() }
        return String(decoding: buf, as: UTF16.self)
    }

    func withWide<R>(_ s: String, _ body: (FPDF_WIDESTRING) -> R) -> R {
        var units = Array(s.utf16).map { FPDF_WCHAR($0) }
        units.append(0)
        return units.withUnsafeBufferPointer { body($0.baseAddress!) }
    }
}

func debugTrace(_ s: @autoclosure () -> String) {
    if ProcessInfo.processInfo.environment["READERDECK_TRACE"] != nil { FileHandle.standardError.write(Data(("TRACE " + s() + "\n").utf8)) }
}

/// FPDF_FILEWRITE adapter. PDFium passes back the FPDF_FILEWRITE pointer; we
/// allocate it at the start of a block whose tail holds an unmanaged
/// reference to the sink, so the C callback can find it without globals.
final class WriteSink {
    var data = Data()

    func withFileWrite<R>(_ body: (UnsafeMutablePointer<FPDF_FILEWRITE>) -> R) -> R {
        let headerSize = MemoryLayout<FPDF_FILEWRITE>.stride
        let raw = UnsafeMutableRawPointer.allocate(byteCount: headerSize + MemoryLayout<UnsafeRawPointer>.stride,
                                                   alignment: MemoryLayout<UnsafeRawPointer>.alignment)
        defer { raw.deallocate() }
        let fw = raw.bindMemory(to: FPDF_FILEWRITE.self, capacity: 1)
        fw.initialize(to: FPDF_FILEWRITE())
        fw.pointee.version = 1
        fw.pointee.WriteBlock = { this, bytes, size in
            guard let this, let bytes else { return 0 }
            let ctx = UnsafeMutableRawPointer(this).load(fromByteOffset: MemoryLayout<FPDF_FILEWRITE>.stride, as: UnsafeRawPointer.self)
            let sink = Unmanaged<WriteSink>.fromOpaque(ctx).takeUnretainedValue()
            sink.data.append(bytes.assumingMemoryBound(to: UInt8.self), count: Int(size))
            return 1
        }
        raw.storeBytes(of: UnsafeRawPointer(Unmanaged.passUnretained(self).toOpaque()),
                       toByteOffset: headerSize, as: UnsafeRawPointer.self)
        return withExtendedLifetime(self) { body(fw) }
    }
}

extension Optional where Wrapped == String {
    func withOptionalCString<R>(_ body: (UnsafePointer<CChar>?) -> R) -> R {
        switch self {
        case .some(let s): s.withCString { body($0) }
        case .none: body(nil)
        }
    }
}
