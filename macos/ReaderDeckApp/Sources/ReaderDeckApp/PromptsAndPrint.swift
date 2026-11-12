import AppKit
import ReaderDeckEngine
import SwiftUI

/// Small modal text prompts used by the page tools.
@MainActor
enum Prompt {
    static func text(title: String, message: String, multiline: Bool = false, initial: String = "") -> String? {
        let alert = NSAlert()
        alert.messageText = title
        alert.informativeText = message
        alert.addButton(withTitle: "OK")
        alert.addButton(withTitle: "Cancel")
        let field: NSTextView
        let scroll = NSScrollView(frame: CGRect(x: 0, y: 0, width: 320, height: multiline ? 90 : 24))
        field = NSTextView(frame: scroll.bounds)
        field.string = initial
        field.isRichText = false
        field.font = .systemFont(ofSize: 13)
        scroll.documentView = field
        scroll.hasVerticalScroller = multiline
        scroll.borderType = .bezelBorder
        alert.accessoryView = scroll
        alert.window.initialFirstResponder = field
        guard alert.runModal() == .alertFirstButtonReturn else { return nil }
        let s = field.string.trimmingCharacters(in: .whitespacesAndNewlines)
        return s.isEmpty ? nil : s
    }

    static func textWithSize(title: String, message: String) -> (String, Double)? {
        let alert = NSAlert()
        alert.messageText = title
        alert.informativeText = message
        alert.addButton(withTitle: "Place")
        alert.addButton(withTitle: "Cancel")
        let box = NSView(frame: CGRect(x: 0, y: 0, width: 320, height: 120))
        let scroll = NSScrollView(frame: CGRect(x: 0, y: 30, width: 320, height: 90))
        let tv = NSTextView(frame: scroll.bounds)
        tv.isRichText = false
        tv.font = .systemFont(ofSize: 13)
        scroll.documentView = tv
        scroll.borderType = .bezelBorder
        let sizeLabel = NSTextField(labelWithString: "Font size:")
        sizeLabel.frame = CGRect(x: 0, y: 2, width: 70, height: 20)
        let size = NSPopUpButton(frame: CGRect(x: 75, y: 0, width: 80, height: 24))
        size.addItems(withTitles: ["8", "9", "10", "11", "12", "14", "16", "18", "24"])
        size.selectItem(withTitle: "11")
        box.addSubview(scroll); box.addSubview(sizeLabel); box.addSubview(size)
        alert.accessoryView = box
        alert.window.initialFirstResponder = tv
        guard alert.runModal() == .alertFirstButtonReturn else { return nil }
        let s = tv.string.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !s.isEmpty else { return nil }
        return (s, Double(size.titleOfSelectedItem ?? "11") ?? 11)
    }
}

/// Prints through AppKit, rendering each page with PDFium (FPDF_PRINTING)
/// at 300 dpi when AppKit asks for it.
@MainActor
enum Printing {
    static func printDocument(_ model: DocumentModel, window: NSWindow?) {
        guard model.pageCount > 0 else { return }
        let info = NSPrintInfo.shared.copy() as! NSPrintInfo
        info.horizontalPagination = .fit
        info.verticalPagination = .fit
        info.isHorizontallyCentered = true
        info.isVerticallyCentered = true
        info.topMargin = 18; info.bottomMargin = 18; info.leftMargin = 18; info.rightMargin = 18
        let view = PrintView(model: model, printInfo: info)
        let op = NSPrintOperation(view: view, printInfo: info)
        op.jobTitle = model.title
        op.showsPrintPanel = true
        op.showsProgressPanel = true
        if let window { op.runModal(for: window, delegate: nil, didRun: nil, contextInfo: nil) } else { op.run() }
    }
}

/// Box for handing a value from the PDFium actor back to a blocked thread.
private final class ResultBox: @unchecked Sendable {
    var page: RenderedPage?
}

final class PrintView: NSView {
    let model: DocumentModel
    let engine: PdfEngine
    let paper: CGSize

    init(model: DocumentModel, printInfo: NSPrintInfo) {
        self.model = model
        self.engine = model.engine
        let b = printInfo.imageablePageBounds
        self.paper = b.size
        super.init(frame: CGRect(x: 0, y: 0, width: b.width, height: b.height * CGFloat(model.pageCount)))
    }
    required init?(coder: NSCoder) { fatalError() }

    override var isFlipped: Bool { true }

    override func knowsPageRange(_ range: NSRangePointer) -> Bool {
        range.pointee = NSRange(location: 1, length: model.pageCount)
        return true
    }

    override func rectForPage(_ page: Int) -> NSRect {
        CGRect(x: 0, y: CGFloat(page - 1) * paper.height, width: paper.width, height: paper.height)
    }

    override func draw(_ dirtyRect: NSRect) {
        guard let op = NSPrintOperation.current, let ctx = NSGraphicsContext.current?.cgContext else { return }
        let pageIndex = op.currentPage - 1
        guard pageIndex >= 0, pageIndex < model.pageCount else { return }
        let size = model.pageSizes[pageIndex]
        let fit = min(paper.width / size.width, paper.height / size.height)
        let w = size.width * fit, h = size.height * fit
        let dpi = 300.0 / 72.0
        let pxW = Int(w * dpi), pxH = Int(h * dpi)
        // Block this (main) thread until PDFium renders; PDFium runs on its
        // own queue and never waits for the main actor, so this cannot deadlock.
        let box = ResultBox()
        let sem = DispatchSemaphore(value: 0)
        let engine = self.engine
        Task.detached {
            box.page = try? await engine.renderPage(pageIndex, widthPx: pxW, heightPx: pxH, forPrinting: true)
            sem.signal()
        }
        sem.wait()
        guard let img = box.page?.makeCGImage() else { return }
        let page = rectForPage(pageIndex + 1)
        let r = CGRect(x: page.minX + (paper.width - w) / 2, y: page.minY + (paper.height - h) / 2, width: w, height: h)
        ctx.saveGState()
        ctx.translateBy(x: r.minX, y: r.maxY)
        ctx.scaleBy(x: 1, y: -1)
        ctx.draw(img, in: CGRect(origin: .zero, size: r.size))
        ctx.restoreGState()
    }
}
