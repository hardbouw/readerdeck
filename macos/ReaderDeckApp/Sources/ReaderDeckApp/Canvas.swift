import AppKit
import ReaderDeckEngine
import SwiftUI

/// SwiftUI wrapper around the AppKit page canvas. The value parameters make
/// SwiftUI call `updateNSView` whenever layout, zoom or pixels change.
struct DocumentCanvas: NSViewRepresentable {
    let model: DocumentModel
    let signatures: SignatureStore
    let zoom: Double
    let generation: Int
    let layoutGeneration: Int
    let scrollRequestID: Int
    let fitWidthRequested: Int
    let tool: Tool

    func makeNSView(context: Context) -> NSScrollView {
        let scroll = NSScrollView()
        scroll.hasVerticalScroller = true
        scroll.hasHorizontalScroller = true
        scroll.autohidesScrollers = true
        scroll.backgroundColor = .underPageBackgroundColor
        scroll.drawsBackground = true
        let pages = PagesView(model: model, signatures: signatures)
        scroll.documentView = pages
        scroll.contentView.postsBoundsChangedNotifications = true
        NotificationCenter.default.addObserver(pages, selector: #selector(PagesView.visibleAreaChanged),
                                               name: NSView.boundsDidChangeNotification, object: scroll.contentView)
        NotificationCenter.default.addObserver(pages, selector: #selector(PagesView.containerResized),
                                               name: NSView.frameDidChangeNotification, object: scroll)
        context.coordinator.pages = pages
        return scroll
    }

    func updateNSView(_ scroll: NSScrollView, context: Context) {
        guard let pages = context.coordinator.pages else { return }
        let c = context.coordinator
        if c.fitWidth != fitWidthRequested {
            c.fitWidth = fitWidthRequested
            if let z = pages.fittedZoom(automatic: model.autoZoom) { model.zoom = z }
        } else if model.autoZoom, c.layout != layoutGeneration, let z = pages.fittedZoom(automatic: true) {
            model.zoom = z  // first layout of a document, or page sizes changed
        }
        if c.layout >= 0, c.zoom != model.zoom {
            // zoom change: keep the point under the cursor (wheel, pinch) or
            // the middle of the window where it is
            let viewPoint = model.zoomAnchor?.viewPoint ?? pages.visibleCenter
            let anchor = model.zoomAnchor.map { ($0.page, $0.pointInPage) } ?? pages.pagePoint(atVisible: viewPoint)
            model.zoomAnchor = nil
            c.layout = layoutGeneration
            c.zoom = model.zoom
            pages.relayout()
            if let a = anchor { pages.keep(page: a.0, point: a.1, atVisible: viewPoint) }
        } else if c.layout != layoutGeneration {
            let anchorPage = pages.firstVisiblePage()
            c.layout = layoutGeneration
            c.zoom = model.zoom
            pages.relayout()
            if let p = anchorPage { pages.scroll(to: p, rect: nil) }
        }
        if c.scroll != scrollRequestID, let req = model.scrollRequest {
            c.scroll = scrollRequestID
            pages.scroll(to: req.page, rect: req.rectInPage)
        }
        pages.tool = tool
        if c.generation != generation {
            c.generation = generation
            pages.refreshDirtyPages()
        }
    }

    func makeCoordinator() -> Coordinator { Coordinator() }

    @MainActor final class Coordinator {
        weak var pages: PagesView?
        var layout = -1, zoom = -1.0, scroll = 0, generation = -1, fitWidth = 0
    }
}

/// Flipped document view stacking one `PageView` per page.
final class PagesView: NSView {
    static let margin: CGFloat = 20
    static let gap: CGFloat = 14
    let model: DocumentModel
    let signatures: SignatureStore
    var tool: Tool = .select { didSet { window?.invalidateCursorRects(for: self) } }
    private var pageViews: [PageView] = []

    init(model: DocumentModel, signatures: SignatureStore) {
        self.model = model
        self.signatures = signatures
        super.init(frame: .zero)
    }
    required init?(coder: NSCoder) { fatalError() }

    override var isFlipped: Bool { true }
    override var acceptsFirstResponder: Bool { true }

    func relayout() {
        let z = model.zoom
        while pageViews.count > model.pageCount { pageViews.removeLast().removeFromSuperview() }
        while pageViews.count < model.pageCount {
            let v = PageView(index: pageViews.count, owner: self)
            pageViews.append(v)
            addSubview(v)
        }
        let maxW = (model.pageSizes.map(\.width).max() ?? 0) * z
        let containerW = max(maxW + 2 * Self.margin, enclosingScrollView?.contentSize.width ?? 0)
        var y = Self.margin
        for (i, v) in pageViews.enumerated() {
            let s = model.pageSizes[i]
            let w = s.width * z, h = s.height * z
            v.frame = CGRect(x: ((containerW - w) / 2).rounded(), y: y.rounded(), width: w.rounded(), height: h.rounded())
            v.invalidateRender(all: true)
            y += h + Self.gap
        }
        setFrameSize(CGSize(width: containerW, height: y + Self.margin))
        visibleAreaChanged()
    }

    /// Re-centres the pages after the window or sidebar changes size, and
    /// re-fits them when the zoom is automatic.
    @objc func containerResized() {
        if model.autoZoom, let z = fittedZoom(automatic: true), abs(z - model.zoom) > 0.001 {
            model.zoom = z  // the canvas relayouts on the next update
        } else if let avail = enclosingScrollView?.contentSize.width, abs(max(avail, contentWidth) - frame.width) > 0.5 {
            relayout()
        }
        visibleAreaChanged()
    }

    private var contentWidth: CGFloat { (model.pageSizes.map(\.width).max() ?? 0) * model.zoom + 2 * Self.margin }

    /// Fit width; automatic also keeps the page no wider than the window is
    /// tall, as Adobe Reader's automatic zoom does on a wide window.
    func fittedZoom(automatic: Bool) -> Double? {
        guard let scroll = enclosingScrollView, let maxW = model.pageSizes.map(\.width).max(), maxW > 0 else { return nil }
        var avail = scroll.contentSize.width - 2 * Self.margin - 16
        if automatic { avail = min(avail, scroll.contentSize.height - 2 * Self.margin) }
        guard avail > 50 else { return nil }
        return min(8, max(0.1, avail / maxW))
    }

    /// Middle of the visible area, in visible-area coordinates.
    var visibleCenter: CGPoint { CGPoint(x: visibleRect.width / 2, y: visibleRect.height / 2) }

    /// Page and point in it (display points at zoom 1) under a point of the
    /// visible area; the nearest page when the point is in a gap.
    func pagePoint(atVisible p: CGPoint) -> (Int, CGPoint)? {
        let doc = CGPoint(x: visibleRect.minX + p.x, y: visibleRect.minY + p.y)
        guard let v = pageViews.first(where: { $0.frame.maxY + Self.gap >= doc.y }) ?? pageViews.last else { return nil }
        let z = model.zoom
        return (v.index, CGPoint(x: (doc.x - v.frame.minX) / z, y: (doc.y - v.frame.minY) / z))
    }

    /// Scrolls so that `point` of `page` sits at `p` of the visible area.
    func keep(page: Int, point: CGPoint, atVisible p: CGPoint) {
        guard let v = pageViews[safe: page], let scroll = enclosingScrollView else { return }
        let z = model.zoom
        let doc = CGPoint(x: v.frame.minX + point.x * z, y: v.frame.minY + point.y * z)
        let maxX = max(0, frame.width - visibleRect.width), maxY = max(0, frame.height - visibleRect.height)
        let origin = CGPoint(x: min(maxX, max(0, doc.x - p.x)), y: min(maxY, max(0, doc.y - p.y)))
        scroll.contentView.scroll(to: origin)
        scroll.reflectScrolledClipView(scroll.contentView)
        visibleAreaChanged()
    }

    /// Zooms by `factor` keeping the document point under the event where it is.
    private func zoom(by factor: Double, at event: NSEvent) {
        let local = convert(event.locationInWindow, from: nil)
        let vp = CGPoint(x: local.x - visibleRect.minX, y: local.y - visibleRect.minY)
        if let a = pagePoint(atVisible: vp) { model.zoomAnchor = (a.0, a.1, vp) }
        model.setZoom(model.zoom * factor)
    }

    /// Cmd or Ctrl + mouse wheel zooms, like Adobe Reader.
    override func scrollWheel(with event: NSEvent) {
        let mods = event.modifierFlags.intersection(.deviceIndependentFlagsMask)
        guard mods.contains(.command) || mods.contains(.control) else { super.scrollWheel(with: event); return }
        var d = event.scrollingDeltaY != 0 ? event.scrollingDeltaY : event.scrollingDeltaX
        if event.isDirectionInvertedFromDevice { d = -d }  // wheel away from you = zoom in
        guard d != 0 else { return }
        let factor = event.hasPreciseScrollingDeltas ? pow(1.005, Double(d)) : pow(1.1, Double(max(-5, min(5, d))))
        zoom(by: factor, at: event)
    }

    func refreshDirtyPages() {
        for v in pageViews {
            if model.consumeDirty(v.index) { v.invalidateRender(all: true) }
            v.needsDisplay = true  // overlays (search, selection) may have changed
        }
    }

    @objc func visibleAreaChanged() {
        let visible = visibleRect
        for v in pageViews where v.frame.intersects(visible) { v.scheduleRender() }
        if let p = firstVisiblePage(), p != model.currentPage { model.currentPage = p }
    }

    func firstVisiblePage() -> Int? {
        let v = visibleRect
        let probe = v.minY + v.height * 0.3
        return pageViews.first { $0.frame.maxY >= probe }?.index ?? pageViews.last?.index
    }

    func scroll(to page: Int, rect: CGRect?) {
        guard let v = pageViews[safe: page] else { return }
        if let r = rect {
            let z = model.zoom
            let target = CGRect(x: v.frame.minX + r.minX * z - 40, y: v.frame.minY + r.minY * z - 80,
                                width: r.width * z + 80, height: r.height * z + 160)
            scrollToVisible(target)
        } else {
            enclosingScrollView?.contentView.scroll(to: CGPoint(x: visibleRect.minX, y: max(0, v.frame.minY - Self.margin)))
            enclosingScrollView?.reflectScrolledClipView(enclosingScrollView!.contentView)
        }
        visibleAreaChanged()
    }

    override func magnify(with event: NSEvent) {
        zoom(by: 1 + event.magnification, at: event)
    }

    // MARK: keyboard → focused form field

    override func keyDown(with event: NSEvent) {
        // signature placement: Return fixes it, Delete/Esc removes it
        if model.pendingSignature != nil {
            switch Int(event.keyCode) {
            case 36, 76: model.commitPendingSignature(); return
            case 51, 117, 53: model.discardPendingSignature(); return
            default: break
            }
        }
        if model.armedSignature != nil, event.keyCode == 53 { model.cancelArmedSignature(); return }
        let mods = event.modifierFlags
        var fm: FormModifiers = []
        if mods.contains(.shift) { fm.insert(.shift) }
        if mods.contains(.option) { fm.insert(.alt) }
        if mods.contains(.command) {
            switch event.charactersIgnoringModifiers {
            case "c": model.copySelection()
            case "a": model.key(.a, modifiers: [.control])
            case "z": model.undo()
            case "v":
                if let s = NSPasteboard.general.string(forType: .string) { model.type(s) }
            default: super.keyDown(with: event)
            }
            return
        }
        switch Int(event.keyCode) {
        case 51: model.key(.backspace, modifiers: fm)
        case 117: model.key(.delete, modifiers: fm)
        case 48: model.key(.tab, modifiers: fm)
        case 36, 76: model.key(.enter, modifiers: fm)
        case 53: model.key(.escape, modifiers: fm); model.clearSelection()
        case 123: model.key(.left, modifiers: fm)
        case 124: model.key(.right, modifiers: fm)
        case 125: model.key(.down, modifiers: fm)
        case 126: model.key(.up, modifiers: fm)
        case 115: model.key(.home, modifiers: fm)
        case 119: model.key(.end, modifiers: fm)
        default:
            if let chars = event.characters, !chars.isEmpty,
               chars.unicodeScalars.allSatisfy({ !CharacterSet.controlCharacters.contains($0) }) {
                model.type(chars)
            } else {
                super.keyDown(with: event)
            }
        }
    }

    @objc func copy(_ sender: Any?) { model.copySelection() }
}

/// One page: low-res whole-page image as placeholder, plus a high-res tile of
/// exactly the visible area at screen resolution. Draws search, selection and
/// in-progress ink overlays on top.
final class PageView: NSView {
    let index: Int
    unowned let owner: PagesView
    private var model: DocumentModel { owner.model }
    private var lowRes: CGImage?
    private var tile: (image: CGImage, rect: CGRect, size: CGSize)?
    private var renderTask: Task<Void, Never>?
    private var needsLowRes = true
    private var inkStrokes: [[CGPoint]] = []

    init(index: Int, owner: PagesView) {
        self.index = index
        self.owner = owner
        super.init(frame: .zero)
        wantsLayer = true
        layer?.shadowOpacity = 0.25
        layer?.shadowRadius = 3
        layer?.shadowOffset = CGSize(width: 0, height: -1)
    }
    required init?(coder: NSCoder) { fatalError() }

    override var isFlipped: Bool { true }

    func invalidateRender(all: Bool) {
        if all { needsLowRes = true }
        tile = nil
        if superview.map({ $0.visibleRect.intersects(frame) }) ?? false { scheduleRender() }
        needsDisplay = true
    }

    func scheduleRender() {
        renderTask?.cancel()
        renderTask = Task { [weak self] in
            try? await Task.sleep(for: .milliseconds(30))
            guard let self, !Task.isCancelled else { return }
            await self.render()
        }
    }

    private func render() async {
        let scale = window?.backingScaleFactor ?? 2
        let size = bounds.size
        guard size.width > 1, size.height > 1 else { return }
        let engine = model.engine
        if needsLowRes || lowRes == nil {
            let w = min(900, Int(size.width * scale)), h = Int(Double(w) * size.height / size.width)
            if let r = try? await engine.renderPage(index, widthPx: w, heightPx: max(1, h)) {
                lowRes = r.makeCGImage()
                needsLowRes = false
                needsDisplay = true
            }
        }
        // high-res tile when the low-res image is not sharp enough
        let pagePx = CGSize(width: (size.width * scale).rounded(), height: (size.height * scale).rounded())
        guard pagePx.width > CGFloat(lowRes?.width ?? 0) + 1 else { tile = nil; return }
        let vis = visibleRect.intersection(bounds)
        guard !vis.isEmpty else { return }
        let tilePx = CGRect(x: vis.minX * scale, y: vis.minY * scale, width: vis.width * scale, height: vis.height * scale).integral
        if let t = tile, t.size == pagePx, t.rect.contains(tilePx) { return }
        guard !Task.isCancelled,
              let r = try? await engine.renderTile(index, pageWidthPx: Int(pagePx.width), pageHeightPx: Int(pagePx.height), tile: tilePx),
              let img = r.makeCGImage(), !Task.isCancelled else { return }
        tile = (img, tilePx, pagePx)
        needsDisplay = true
    }

    override func draw(_ dirtyRect: NSRect) {
        guard let ctx = NSGraphicsContext.current?.cgContext else { return }
        NSColor.white.setFill()
        bounds.fill()
        ctx.interpolationQuality = .high
        if let img = lowRes { drawImage(ctx, img, in: bounds) }
        let scale = window?.backingScaleFactor ?? 2
        if let t = tile, t.size.width == (bounds.width * scale).rounded() {
            let r = CGRect(x: t.rect.minX / scale, y: t.rect.minY / scale, width: t.rect.width / scale, height: t.rect.height / scale)
            drawImage(ctx, t.image, in: r)
        }
        let z = model.zoom
        func scaled(_ r: CGRect) -> CGRect { CGRect(x: r.minX * z, y: r.minY * z, width: r.width * z, height: r.height * z) }
        // search hits
        let hits = model.hitRects(page: index)
        NSColor.systemYellow.withAlphaComponent(0.35).setFill()
        for r in hits.all { scaled(r).fill(using: .multiply) }
        NSColor.systemOrange.withAlphaComponent(0.55).setFill()
        for r in hits.current { scaled(r).insetBy(dx: -1, dy: -1).fill(using: .multiply) }
        // selection
        if model.selection?.page == index {
            NSColor.selectedTextBackgroundColor.withAlphaComponent(0.5).setFill()
            for r in model.selectionRects { scaled(r).fill(using: .multiply) }
        }
        // pending (movable) signature
        if let ps = model.pendingSignature, ps.page == index {
            let r = scaled(ps.rect)
            drawImage(ctx, ps.image, in: r)
            let border = NSBezierPath(rect: r.insetBy(dx: -2, dy: -2))
            border.lineWidth = 1.5
            border.setLineDash([5, 3], count: 2, phase: 0)
            NSColor.controlAccentColor.setStroke()
            border.stroke()
            NSColor.controlAccentColor.setFill()
            handleRect(r).fill()
        }
        // in-progress ink
        if !inkStrokes.isEmpty {
            NSColor.systemBlue.setStroke()
            for s in inkStrokes where s.count > 1 {
                let path = NSBezierPath()
                path.lineWidth = 2 * z
                path.move(to: CGPoint(x: s[0].x * z, y: s[0].y * z))
                for p in s.dropFirst() { path.line(to: CGPoint(x: p.x * z, y: p.y * z)) }
                path.stroke()
            }
        }
    }

    /// Resize handle at the bottom-right corner of a (view-space) rect.
    private func handleRect(_ r: CGRect) -> CGRect {
        CGRect(x: r.maxX - 5, y: r.maxY - 5, width: 10, height: 10)
    }

    /// Draws a CGImage into a flipped view rect (CG images are bottom-up).
    private func drawImage(_ ctx: CGContext, _ img: CGImage, in r: CGRect) {
        ctx.saveGState()
        ctx.translateBy(x: r.minX, y: r.maxY)
        ctx.scaleBy(x: 1, y: -1)
        ctx.draw(img, in: CGRect(origin: .zero, size: r.size))
        ctx.restoreGState()
    }

    // MARK: mouse

    /// Event location in display points (zoom 1, top-left origin).
    private func displayPoint(_ e: NSEvent) -> CGPoint {
        let p = convert(e.locationInWindow, from: nil)
        return CGPoint(x: p.x / model.zoom, y: p.y / model.zoom)
    }

    override func resetCursorRects() {
        switch owner.tool {
        case .select, .highlight, .underline, .strikeOut: addCursorRect(bounds, cursor: .iBeam)
        default: addCursorRect(bounds, cursor: .crosshair)
        }
    }

    /// Drag state for the pending signature: move (offset) or resize (anchor = top-left).
    private enum SigDrag { case move(offset: CGSize), resize(origin: CGPoint, aspect: CGFloat) }
    private var sigDrag: SigDrag?

    override func mouseDown(with e: NSEvent) {
        window?.makeFirstResponder(owner)
        let p = displayPoint(e)
        // A pending signature takes the click: drag it, resize it, or (click
        // outside) fix it into the PDF. That click does nothing else.
        if let ps = model.pendingSignature {
            let z = model.zoom
            let view = CGRect(x: ps.rect.minX * z, y: ps.rect.minY * z, width: ps.rect.width * z, height: ps.rect.height * z)
            let v = CGPoint(x: p.x * z, y: p.y * z)
            if ps.page == index && handleRect(view).insetBy(dx: -4, dy: -4).contains(v) {
                sigDrag = .resize(origin: ps.rect.origin, aspect: ps.rect.width / max(ps.rect.height, 1))
            } else if ps.page == index && ps.rect.contains(p) {
                sigDrag = .move(offset: CGSize(width: p.x - ps.rect.minX, height: p.y - ps.rect.minY))
            } else {
                model.commitPendingSignature()
            }
            return
        }
        switch owner.tool {
        case .select, .highlight, .underline, .strikeOut:
            model.mouseDown(page: index, at: p, clickCount: e.clickCount, shift: e.modifierFlags.contains(.shift))
        case .ink:
            inkStrokes.append([p])
        case .note:
            if let text = Prompt.text(title: "Add note", message: "Note text:", multiline: true) {
                model.addNote(page: index, at: p, text: text)
            }
        case .text:
            if let (text, size) = Prompt.textWithSize(title: "Add text", message: "Text to place on the page:") {
                model.addText(page: index, at: p, text: text, fontSize: size)
            }
        case .signature:
            if model.armedSignature != nil {
                model.placeArmedSignature(page: index, at: p)
            } else {
                model.statusMessage = "Click a signature in the sidebar to place it."
            }
        }
    }

    override func mouseDragged(with e: NSEvent) {
        let p = displayPoint(e)
        if let drag = sigDrag, let ps = model.pendingSignature {
            switch drag {
            case .move(let off):
                model.movePendingSignature(to: CGRect(x: p.x - off.width, y: p.y - off.height, width: ps.rect.width, height: ps.rect.height))
            case .resize(let origin, let aspect):
                let w = max(30, p.x - origin.x)
                model.movePendingSignature(to: CGRect(x: origin.x, y: origin.y, width: w, height: w / aspect))
            }
            return
        }
        switch owner.tool {
        case .ink:
            inkStrokes[inkStrokes.count - 1].append(p)
            needsDisplay = true
        case .select, .highlight, .underline, .strikeOut:
            model.mouseDragged(page: index, at: p)
        default: break
        }
    }

    override func mouseUp(with e: NSEvent) {
        let p = displayPoint(e)
        if sigDrag != nil { sigDrag = nil; return }
        if model.pendingSignature != nil { return }
        switch owner.tool {
        case .ink:
            // a short pause groups strokes; commit each stroke immediately
            let strokes = inkStrokes
            inkStrokes = []
            model.addInk(page: index, strokes: strokes)
        case .select, .highlight, .underline, .strikeOut:
            model.mouseUp(page: index, at: p)
        default: break
        }
    }

    override func rightMouseDown(with e: NSEvent) {
        let p = displayPoint(e)
        let location = convert(e.locationInWindow, from: nil)
        let page = index
        Task { @MainActor [weak self] in
            guard let self else { return }
            let menu = NSMenu()
            if let annot = await self.model.annotation(page: page, at: p) {
                let item = MenuAction.item("Delete annotation") { self.model.deleteAnnotation(page: page, index: annot.index) }
                menu.addItem(item)
                if !annot.contents.isEmpty {
                    menu.addItem(.separator())
                    let info = NSMenuItem(title: String(annot.contents.prefix(80)), action: nil, keyEquivalent: "")
                    info.isEnabled = false
                    menu.addItem(info)
                }
            }
            if self.model.selection != nil {
                menu.addItem(MenuAction.item("Copy") { self.model.copySelection() })
                for kind in [Tool.highlight, .underline, .strikeOut] {
                    menu.addItem(MenuAction.item(kind.label) { self.model.markupSelection(kind) })
                }
            }
            menu.addItem(MenuAction.item("Rotate page right") { self.model.rotate(page, by: 1) })
            menu.popUp(positioning: nil, at: location, in: self)
        }
    }
}

/// Closure-backed NSMenuItem.
final class MenuAction: NSObject {
    let action: @MainActor () -> Void
    init(_ a: @escaping @MainActor () -> Void) { action = a }
    @MainActor @objc func run() { action() }

    @MainActor static func item(_ title: String, _ a: @escaping @MainActor () -> Void) -> NSMenuItem {
        let target = MenuAction(a)
        let item = NSMenuItem(title: title, action: #selector(run), keyEquivalent: "")
        item.target = target
        item.representedObject = target  // keep alive
        return item
    }
}
