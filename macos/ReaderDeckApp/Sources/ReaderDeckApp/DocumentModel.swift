import AppKit
import Observation
import ReaderDeckEngine
import SwiftUI

enum Tool: String, CaseIterable, Identifiable {
    case select, highlight, underline, strikeOut, ink, note, text, signature
    var id: String { rawValue }
    var label: String {
        switch self {
        case .select: "Select & fill forms"
        case .highlight: "Highlight"
        case .underline: "Underline"
        case .strikeOut: "Strike out"
        case .ink: "Draw"
        case .note: "Note"
        case .text: "Add text"
        case .signature: "Signature"
        }
    }
    /// Short label for the tool rail.
    var shortLabel: String { self == .select ? "Select" : label }

    var symbol: String {
        switch self {
        case .select: "cursorarrow"
        case .highlight: "highlighter"
        case .underline: "underline"
        case .strikeOut: "strikethrough"
        case .ink: "scribble"
        case .note: "note.text"
        case .text: "character.textbox"
        case .signature: "signature"
        }
    }
    var markupKind: MarkupKind? {
        switch self {
        case .highlight: .highlight
        case .underline: .underline
        case .strikeOut: .strikeOut
        default: nil
        }
    }
}

enum LoadState: Equatable {
    case empty
    case loading
    case needsPassword(wrong: Bool)
    case unsupportedSecurity(filter: String)
    case failed(String)
    case ready
}

/// Text selection in display coordinates (points at zoom 1, origin top-left
/// of the page as shown, i.e. after page rotation).
struct TextSelection: Equatable {
    var page: Int
    var anchor: Int
    var focus: Int
    var range: Range<Int> { min(anchor, focus)..<(max(anchor, focus) + 1) }
}

/// One open PDF window. UI state lives here; every PDFium call goes through
/// `engine` (serialised on the PDFium actor). Input events are processed in
/// order through `enqueue`.
@MainActor
@Observable
final class DocumentModel {
    let engine = PdfEngine()
    private(set) var url: URL?
    private var password: String?
    var state: LoadState = .empty
    private(set) var pageSizes: [CGSize] = []  // display size in points (rotation applied)
    var pageCount: Int { pageSizes.count }
    private(set) var formType: FormType = .none
    private(set) var isSigned = false
    private(set) var securityDescription = ""
    private(set) var outline: [OutlineItem] = []
    private(set) var title = "ReaderDeck"

    var zoom: Double = 1.0
    /// Automatic zoom (Adobe's default): the canvas fits the page width to the
    /// window, never wider than the window is tall, and re-fits on resize.
    /// Any explicit zoom turns it off.
    var autoZoom = true
    /// Point that must stay under the cursor across the next zoom change
    /// (Cmd/Ctrl + wheel); consumed by the canvas.
    var zoomAnchor: (page: Int, pointInPage: CGPoint, viewPoint: CGPoint)?
    var currentPage = 0
    var tool: Tool = .select
    var isDirty = false
    /// Bumped when page pixels change; views re-render the listed pages.
    private(set) var generation = 0
    private(set) var dirtyPages = Set<Int>()
    /// Bumped when page count/sizes change (layout).
    private(set) var layoutGeneration = 0
    /// Page the canvas should scroll to (consumed by the canvas).
    var scrollRequest: (page: Int, rectInPage: CGRect?)?
    var scrollRequestID = 0

    // search
    var searchQuery = ""
    private(set) var searchHits: [SearchHit] = []
    private(set) var searchDisplayRects: [Int: [[CGRect]]] = [:]  // page -> per-hit rects
    var currentHit: Int?
    var isSearching = false

    // selection & overlays
    private(set) var selection: TextSelection?
    private(set) var selectionRects: [CGRect] = []
    var statusMessage: String?

    private var queue: Task<Void, Never>?
    private var thumbnails: [Int: CGImage] = [:]
    private var thumbGeneration: [Int: Int] = [:]

    init() {}

    // MARK: serial event queue

    /// Runs `work` after all previously enqueued work (keeps mouse/key order).
    func enqueue(_ work: @escaping @MainActor () async -> Void) {
        let previous = queue
        queue = Task { @MainActor in
            await previous?.value
            await work()
        }
    }

    // MARK: open

    func open(_ url: URL, password: String? = nil) async {
        self.url = url
        self.password = password
        title = url.lastPathComponent
        state = .loading
        let result = await engine.open(url: url, password: password)
        switch result {
        case .ok:
            await loadDocumentInfo()
            state = .ready
            NSDocumentController.shared.noteNewRecentDocumentURL(url)
            restorePosition()
        case .passwordRequired: state = .needsPassword(wrong: false)
        case .wrongPassword: state = .needsPassword(wrong: true)
        case .unsupportedSecurity(let f): state = .unsupportedSecurity(filter: f ?? "unknown")
        case .corrupt: state = .failed("The file is damaged or is not a PDF.")
        case .other(let code): state = .failed("Could not open the file (PDFium error \(code)).")
        }
    }

    func retry(password: String) async {
        guard let url else { return }
        await open(url, password: password)
    }

    private func loadDocumentInfo() async {
        let n = await engine.pageCount
        var sizes: [CGSize] = []
        for i in 0..<n { sizes.append((try? await engine.pageSize(i)) ?? CGSize(width: 612, height: 792)) }
        pageSizes = sizes
        formType = await engine.formType()
        isSigned = await engine.isSigned
        outline = await engine.outline()
        let sec = await engine.securityInfo()
        securityDescription = sec.filter == .none ? "" : "\(sec.filter.name) \(sec.cipherDescription)"
        if let t = await engine.metadata("Title"), !t.isEmpty, let url { title = "\(url.lastPathComponent) — \(t)" }
        await engine.setFieldHighlight(RGBA(204, 215, 255, 90))
        thumbnails = [:]
        layoutGeneration += 1
        markAllPagesDirty()
    }

    func close() async {
        await engine.close()
    }

    // MARK: remembered position (page + zoom per file)

    // v2: zoom 0 = automatic. The v1 key stored 1.0 for every file.
    private static let positionsKey = "ReaderDeck.positions.v2"

    private func restorePosition() {
        guard let url, let all = UserDefaults.standard.dictionary(forKey: Self.positionsKey) as? [String: [Double]],
              let pos = all[url.path], pos.count == 2 else { return }
        // 0 means the file was last shown with automatic zoom
        if pos[1] > 0 { setZoom(pos[1]) }
        go(to: Int(pos[0]))
    }

    /// Called when the window closes or the page changes.
    func rememberPosition() {
        guard let url, state == .ready else { return }
        var all = (UserDefaults.standard.dictionary(forKey: Self.positionsKey) as? [String: [Double]]) ?? [:]
        all[url.path] = [Double(currentPage), autoZoom ? 0 : zoom]
        if all.count > 200 { all.removeValue(forKey: all.keys.first!) }
        UserDefaults.standard.set(all, forKey: Self.positionsKey)
    }

    // MARK: rendering bookkeeping

    func markDirty(_ pages: some Sequence<Int>) {
        dirtyPages.formUnion(pages)
        generation += 1
    }

    func markAllPagesDirty() { markDirty(0..<pageCount) }

    func consumeDirty(_ page: Int) -> Bool { dirtyPages.remove(page) != nil }

    func thumbnail(_ page: Int) async -> CGImage? {
        if let t = thumbnails[page], thumbGeneration[page] == layoutGeneration { return t }
        guard page < pageCount else { return nil }
        let size = pageSizes[page]
        let w = 150, h = max(1, Int(150 * size.height / max(size.width, 1)))
        guard let r = try? await engine.renderPage(page, widthPx: w, heightPx: h, scale: 2), let img = r.makeCGImage() else { return nil }
        thumbnails[page] = img
        thumbGeneration[page] = layoutGeneration
        return img
    }

    private func pagesChanged(_ pages: [Int]) {
        for p in pages { thumbnails[p] = nil }
        isDirty = true
        markDirty(pages)
    }

    // MARK: coordinates (display points <-> page points)

    private let precision = 8.0

    func pagePoint(page: Int, display: CGPoint) async -> CGPoint? {
        let s = pageSizes[page]
        return await engine.pagePoint(page: page, sizePx: CGSize(width: s.width * precision, height: s.height * precision),
                                      device: CGPoint(x: display.x * precision, y: display.y * precision))
    }

    func displayRect(page: Int, pageRect: CGRect) async -> CGRect? {
        let s = pageSizes[page]
        guard let r = await engine.deviceRect(page: page, sizePx: CGSize(width: s.width * precision, height: s.height * precision), rect: pageRect)
        else { return nil }
        return CGRect(x: r.minX / precision, y: r.minY / precision, width: r.width / precision, height: r.height / precision)
    }

    // MARK: navigation & zoom

    func go(to page: Int, rect: CGRect? = nil) {
        guard pageCount > 0 else { return }
        let p = min(max(0, page), pageCount - 1)
        currentPage = p
        scrollRequest = (p, rect)
        scrollRequestID += 1
    }

    func setZoom(_ z: Double) {
        autoZoom = false
        zoom = min(8, max(0.1, z))
    }
    func zoomIn() { setZoom(zoom * 1.25) }
    func zoomOut() { setZoom(zoom / 1.25) }
    func actualSize() { setZoom(1) }
    func automaticZoom() { autoZoom = true; fitWidthRequested += 1 }
    var fitWidthRequested = 0
    func fitWidth() { autoZoom = false; fitWidthRequested += 1 }

    // MARK: forms & selection (select tool)

    /// Mouse down in display points. Returns via enqueue; decides between
    /// form interaction and text selection.
    func mouseDown(page: Int, at display: CGPoint, clickCount: Int, shift: Bool) {
        enqueue { [self] in
            guard let pt = await pagePoint(page: page, display: display) else { return }
            switch tool {
            case .select:
                if await engine.formField(at: pt, page: page) != nil {
                    clearSelection()
                    await engine.formMouse(.move, page: page, at: pt)
                    await engine.formMouse(clickCount >= 2 ? .doubleClick : .down, page: page, at: pt, modifiers: shift ? .shift : [])
                    formMouseActive = true
                    markDirty([page])
                    return
                }
                if await engine.hasFocusedField {
                    await engine.killFormFocus()
                    markDirty(0..<pageCount)
                }
                await beginSelection(page: page, at: pt)
            case .highlight, .underline, .strikeOut:
                await beginSelection(page: page, at: pt)
            default:
                break
            }
        }
    }

    private var formMouseActive = false

    func mouseDragged(page: Int, at display: CGPoint) {
        enqueue { [self] in
            guard let pt = await pagePoint(page: page, display: display) else { return }
            if formMouseActive {
                await engine.formMouse(.move, page: page, at: pt)
                markDirty([page])
            } else if var sel = selection, sel.page == page, let idx = await engine.charIndex(page: page, at: pt, tolerance: 20) {
                sel.focus = idx
                await setSelection(sel)
            }
        }
    }

    func mouseUp(page: Int, at display: CGPoint) {
        enqueue { [self] in
            guard let pt = await pagePoint(page: page, display: display) else { return }
            if formMouseActive {
                formMouseActive = false
                await engine.formMouse(.up, page: page, at: pt)
                pagesChanged([page])
                return
            }
            if let kind = tool.markupKind, let sel = selection {
                let rects = await engine.rects(page: sel.page, range: sel.range)
                do {
                    try await engine.addMarkup(kind, page: sel.page, rects: rects)
                    clearSelection()
                    pagesChanged([sel.page])
                } catch { statusMessage = "Markup failed: \(error)" }
            }
        }
    }

    /// Applies highlight/underline/strike-out to the current text selection.
    func markupSelection(_ tool: Tool) {
        guard let kind = tool.markupKind, let sel = selection else { return }
        enqueue { [self] in
            let rects = await engine.rects(page: sel.page, range: sel.range)
            do { try await engine.addMarkup(kind, page: sel.page, rects: rects); clearSelection(); pagesChanged([sel.page]) }
            catch { statusMessage = "Markup failed: \(error)" }
        }
    }

    private func beginSelection(page: Int, at pt: CGPoint) async {
        if let idx = await engine.charIndex(page: page, at: pt, tolerance: 6) {
            await setSelection(TextSelection(page: page, anchor: idx, focus: idx))
        } else {
            clearSelection()
        }
    }

    private func setSelection(_ sel: TextSelection) async {
        selection = sel
        var rects: [CGRect] = []
        for r in await engine.rects(page: sel.page, range: sel.range) {
            if let d = await displayRect(page: sel.page, pageRect: r) { rects.append(d) }
        }
        selectionRects = rects
        generation += 1
    }

    func clearSelection() {
        if selection != nil { selection = nil; selectionRects = []; generation += 1 }
    }

    func copySelection() {
        enqueue { [self] in
            var text = ""
            if await engine.hasFocusedField { text = await engine.formSelectedText() }
            else if let sel = selection { text = await engine.text(page: sel.page, range: sel.range) }
            guard !text.isEmpty else { return }
            NSPasteboard.general.clearContents()
            NSPasteboard.general.setString(text, forType: .string)
        }
    }

    /// Keyboard input for the focused form field. Returns false (synchronously
    /// unknown) — the caller always forwards; PDFium ignores keys with no focus.
    func key(_ key: FormKey, modifiers: FormModifiers = []) {
        enqueue { [self] in
            guard let p = await engine.focusedPage else { return }
            // navigation keys re-render (caret moves) but do not edit
            let edits: Set<FormKey> = [.backspace, .delete, .enter, .v, .x]
            let handled = await engine.formKey(key, page: p, modifiers: modifiers)
            if handled && edits.contains(key) { pagesChanged([p]) } else { markDirty([p]) }
        }
    }

    func type(_ text: String) {
        enqueue { [self] in
            guard let p = await engine.focusedPage else { return }
            if await engine.formType(text, page: p) { pagesChanged([p]) }
        }
    }

    func undo() {
        enqueue { [self] in
            guard let p = await engine.focusedPage else { return }
            if await engine.formUndo(page: p) { pagesChanged([p]) }
        }
    }

    // MARK: annotations & stamps

    func addInk(page: Int, strokes: [[CGPoint]]) {
        enqueue { [self] in
            var pageStrokes: [[CGPoint]] = []
            for s in strokes {
                var out: [CGPoint] = []
                for p in s { if let q = await pagePoint(page: page, display: p) { out.append(q) } }
                pageStrokes.append(out)
            }
            do { try await engine.addInk(page: page, strokes: pageStrokes); pagesChanged([page]) }
            catch { statusMessage = "Drawing failed: \(error)" }
        }
    }

    func addNote(page: Int, at display: CGPoint, text: String) {
        enqueue { [self] in
            guard let pt = await pagePoint(page: page, display: display) else { return }
            do { try await engine.addNote(page: page, at: pt, text: text); pagesChanged([page]) }
            catch { statusMessage = "Note failed: \(error)" }
        }
    }

    func addText(page: Int, at display: CGPoint, text: String, fontSize: Double) {
        enqueue { [self] in
            // click point = top-left of the text; baseline is one font size lower
            guard let pt = await pagePoint(page: page, display: CGPoint(x: display.x, y: display.y + fontSize * 0.8)) else { return }
            do { try await engine.addText(page: page, text: text, at: pt, fontSize: fontSize); pagesChanged([page]) }
            catch { statusMessage = "Adding text failed: \(error)" }
        }
    }

    // MARK: signature placement
    //
    // Clicking a saved signature in the tool rail *arms* one placement. The
    // next click on a page drops it as a pending, movable/resizable overlay
    // (not yet in the PDF). Further page clicks do not place more: only
    // clicking the signature in the rail again does. The pending signature is
    // written into the PDF on Return, a click outside it, a tool change,
    // arming another signature, save or print; Delete/Esc removes it.

    struct PendingSignature {
        var signature: Signature
        var page: Int
        /// Display points (zoom 1, top-left origin of the page as shown).
        var rect: CGRect
        let image: CGImage
    }

    private(set) var armedSignature: Signature?
    private(set) var pendingSignature: PendingSignature?

    func arm(_ sig: Signature) {
        commitPendingSignature()
        clearSelection()
        armedSignature = sig
        tool = .signature
        generation += 1
    }

    func cancelArmedSignature() {
        armedSignature = nil
        if tool == .signature { tool = .select }
        generation += 1
    }

    /// Tool change from the rail or menus; finishes any pending placement.
    func setTool(_ t: Tool) {
        commitPendingSignature()
        armedSignature = nil
        tool = t
        generation += 1
    }

    /// Drops the armed signature centred on `display`, 160 pt wide.
    func placeArmedSignature(page: Int, at display: CGPoint, width: Double = 160) {
        guard let sig = armedSignature, let img = sig.cgImage else {
            statusMessage = "Choose a signature in the sidebar first."
            return
        }
        let h = width * Double(img.height) / Double(max(img.width, 1))
        let rect = clamp(CGRect(x: display.x - width / 2, y: display.y - h / 2, width: width, height: h), page: page)
        pendingSignature = PendingSignature(signature: sig, page: page, rect: rect, image: img)
        armedSignature = nil
        tool = .select  // further clicks on the page do not place another one
        generation += 1
    }

    func movePendingSignature(to rect: CGRect) {
        guard var p = pendingSignature else { return }
        p.rect = clamp(rect, page: p.page)
        pendingSignature = p
        generation += 1
    }

    func discardPendingSignature() {
        guard pendingSignature != nil else { return }
        pendingSignature = nil
        generation += 1
    }

    /// Writes the pending signature into the PDF as an image stamp.
    func commitPendingSignature() {
        guard let p = pendingSignature else { return }
        pendingSignature = nil
        generation += 1
        guard let bitmap = p.signature.straightBGRA() else { statusMessage = "Signature image unreadable"; return }
        let topLeft = CGPoint(x: p.rect.minX, y: p.rect.minY), bottomRight = CGPoint(x: p.rect.maxX, y: p.rect.maxY)
        enqueue { [self] in
            guard let a = await pagePoint(page: p.page, display: topLeft), let b = await pagePoint(page: p.page, display: bottomRight) else { return }
            let rect = CGRect(x: min(a.x, b.x), y: min(a.y, b.y), width: abs(b.x - a.x), height: abs(b.y - a.y))
            do {
                try await engine.addImage(page: p.page, bgra: bitmap.bytes, width: bitmap.width, height: bitmap.height, in: rect)
                pagesChanged([p.page])
            } catch { statusMessage = "Placing signature failed: \(error)" }
        }
    }

    /// Keeps a rect (display points) inside its page.
    private func clamp(_ r: CGRect, page: Int) -> CGRect {
        guard let size = pageSizes[safe: page] else { return r }
        let w = min(max(r.width, 20), size.width), h = min(max(r.height, 8), size.height)
        return CGRect(x: min(max(0, r.minX), size.width - w), y: min(max(0, r.minY), size.height - h), width: w, height: h)
    }

    /// Commits pending work and waits until everything queued has run
    /// (save and print must see the final document).
    func finishPendingEdits() async {
        commitPendingSignature()
        await queue?.value
    }

    /// Non-widget annotation under a display point, if any.
    func annotation(page: Int, at display: CGPoint) async -> AnnotationInfo? {
        guard let pt = await pagePoint(page: page, display: display),
              let list = try? await engine.annotations(page: page) else { return nil }
        return list.last { $0.isMarkup && $0.rect.insetBy(dx: -3, dy: -3).contains(pt) }
    }

    func deleteAnnotation(page: Int, index: Int) {
        enqueue { [self] in
            do { try await engine.removeAnnotation(page: page, annotIndex: index); pagesChanged([page]) }
            catch { statusMessage = "Delete failed: \(error)" }
        }
    }

    // MARK: search

    func runSearch() {
        let q = searchQuery
        enqueue { [self] in
            isSearching = true
            defer { isSearching = false }
            let hits = await engine.search(q)
            var rects: [Int: [[CGRect]]] = [:]
            for h in hits {
                var dr: [CGRect] = []
                for r in h.rects { if let d = await displayRect(page: h.page, pageRect: r) { dr.append(d) } }
                rects[h.page, default: []].append(dr)
            }
            searchHits = hits
            searchDisplayRects = rects
            currentHit = hits.isEmpty ? nil : 0
            if !hits.isEmpty { showHit(0) }
            generation += 1
        }
    }

    func showHit(_ i: Int) {
        guard !searchHits.isEmpty else { return }
        let idx = (i % searchHits.count + searchHits.count) % searchHits.count
        currentHit = idx
        let hit = searchHits[idx]
        let pageHits = searchHits.enumerated().filter { $0.element.page == hit.page }.map(\.offset)
        let local = pageHits.firstIndex(of: idx) ?? 0
        let rect = searchDisplayRects[hit.page]?[safe: local]?.first
        go(to: hit.page, rect: rect)
        generation += 1
    }

    /// Rects of hits on a page, and which one is current.
    func hitRects(page: Int) -> (all: [CGRect], current: [CGRect]) {
        guard let perHit = searchDisplayRects[page] else { return ([], []) }
        var current: [CGRect] = []
        if let c = currentHit, searchHits[safe: c]?.page == page {
            let pageHits = searchHits.enumerated().filter { $0.element.page == page }.map(\.offset)
            if let local = pageHits.firstIndex(of: c) { current = perHit[safe: local] ?? [] }
        }
        return (perHit.flatMap { $0 }, current)
    }

    func clearSearch() {
        searchHits = []; searchDisplayRects = [:]; currentHit = nil; generation += 1
    }

    // MARK: page tools

    func rotate(_ page: Int, by quarterTurns: Int) {
        structural { try await self.engine.rotatePage(page, quarterTurns: quarterTurns) }
    }

    func deletePage(_ page: Int) {
        structural { try await self.engine.deletePage(page) }
    }

    func movePage(_ page: Int, by delta: Int) {
        let dest = page + delta
        guard dest >= 0, dest < pageCount else { return }
        structural {
            try await self.engine.movePages([page], to: dest)
            self.currentPage = dest
        }
    }

    func insertBlankPage(after page: Int) {
        let size = pageSizes[safe: page] ?? CGSize(width: 595.28, height: 841.89)
        structural { try await self.engine.insertBlankPage(at: page + 1, size: size) }
    }

    func insertPages(from url: URL, after page: Int) {
        structural {
            let data = try Data(contentsOf: url)
            _ = try await self.engine.importPages(from: data, at: page + 1)
        }
    }

    func extractPages(_ pages: [Int], to url: URL) {
        enqueue { [self] in
            do { try await engine.extractPages(pages).write(to: url, options: .atomic) }
            catch { statusMessage = "Extract failed: \(error)" }
        }
    }

    private func structural(_ op: @escaping @MainActor () async throws -> Void) {
        enqueue { [self] in
            do {
                try await op()
                clearSearch(); clearSelection()
                let n = await engine.pageCount
                var sizes: [CGSize] = []
                for i in 0..<n { sizes.append((try? await engine.pageSize(i)) ?? .zero) }
                pageSizes = sizes
                outline = await engine.outline()
                thumbnails = [:]
                currentPage = min(currentPage, max(0, n - 1))
                isDirty = true
                layoutGeneration += 1
                markAllPagesDirty()
            } catch { statusMessage = "Page operation failed: \(error)" }
        }
    }

    // MARK: save

    /// Signed documents are always saved incrementally (pruned to the real
    /// edits) so existing signatures stay valid; other files are rewritten.
    func save(to target: URL? = nil) async -> Bool {
        guard let dest = target ?? url else { return false }
        await finishPendingEdits()
        do {
            await engine.killFormFocus()
            let data = try await engine.saveData(incremental: isSigned)
            try data.write(to: dest, options: .atomic)
            isDirty = false
            if target != nil { url = dest; title = dest.lastPathComponent }
            statusMessage = isSigned ? "Saved incrementally (signatures preserved)." : "Saved."
            return true
        } catch {
            statusMessage = "Save failed: \(error.localizedDescription)"
            return false
        }
    }

    var adobeReaderURL: URL? {
        for id in ["com.adobe.Reader", "com.adobe.Acrobat.Pro"] {
            if let u = NSWorkspace.shared.urlForApplication(withBundleIdentifier: id) { return u }
        }
        return nil
    }

    func openInAdobe() {
        guard let url, let app = adobeReaderURL else { return }
        NSWorkspace.shared.open([url], withApplicationAt: app, configuration: NSWorkspace.OpenConfiguration())
    }
}

extension Array {
    subscript(safe i: Int) -> Element? { indices.contains(i) ? self[i] : nil }
}
