import CoreGraphics
import Foundation
import Testing
@testable import ReaderDeckEngine

/// Phase 1 engine features: text, search, outline, page tools, markup,
/// stamps (text / image), live form input, pruned incremental saves.
@Suite(.enabled(if: TestCorpus.present, Comment(rawValue: corpusMissing)))
struct Phase1Tests {
    func open(_ name: String, password: String? = nil) async throws -> PdfEngine {
        let e = PdfEngine()
        try #require(await e.open(url: TestCorpus.url(name), password: password) == .ok)
        return e
    }

    func reopen(_ data: Data, password: String? = nil) async throws -> PdfEngine {
        let e = PdfEngine()
        try #require(await e.open(data: data, password: password) == .ok)
        return e
    }

    @Test func textAndSearch() async throws {
        let e = try await open("plain_v1.7.pdf")
        let text = await e.text(page: 0)
        #expect(text.contains("The quick brown fox"))
        let hits = await e.search("lazy dog")
        #expect(hits.count == 5 * 18)  // 18 lines per page, 5 pages
        #expect(hits.allSatisfy { !$0.rects.isEmpty && $0.context.contains("lazy dog") })
        #expect(await e.search("LAZY DOG", matchCase: true).isEmpty)
        #expect(await e.search("fox", wholeWord: true).count == 90)
        // char hit test lands inside the found word
        let h = hits[0]
        let center = CGPoint(x: h.rects[0].midX, y: h.rects[0].midY)
        let idx = try #require(await e.charIndex(page: 0, at: center))
        #expect((h.charIndex..<(h.charIndex + h.charCount)).contains(idx))
        await e.close()
    }

    @Test func cjkSearch() async throws {
        let e = try await open("cjk_embedded.pdf")
        #expect(await e.search("日本語").count >= 1)
        #expect(await e.search("한국어").count >= 1)
        await e.close()
    }

    @Test func outline() async throws {
        let e = try await open("outline.pdf")
        let o = await e.outline()
        #expect(o.map(\.title) == ["Introduction", "Methods", "Results", "Discussion"])
        #expect(o.map(\.pageIndex) == [0, 2, 4, 6])
        #expect(o[1].children?.first?.title == "Methods detail")
        #expect(o[1].children?.first?.pageIndex == 3)
        await e.close()
    }

    @Test func pageTools() async throws {
        let e = try await open("outline.pdf")
        let page2 = await e.text(page: 2)
        #expect(page2.hasPrefix("Methods (1)"))
        try await e.rotatePage(0, quarterTurns: 1)
        #expect(try await e.pageRotation(0) == 90)
        let s = try await e.pageSize(0)
        #expect(s.width > s.height)  // landscape after rotation
        try await e.movePages([7], to: 0)
        #expect((await e.text(page: 0)).hasPrefix("Discussion (2)"))
        try await e.deletePage(0)
        #expect(await e.pageCount == 7)
        try await e.insertBlankPage(at: 7)
        #expect(await e.pageCount == 8)
        let plain = try Data(contentsOf: TestCorpus.url("plain_v1.4.pdf"))
        #expect(try await e.importPages(from: plain, pages: [0, 1], at: 0) == 2)
        #expect(await e.pageCount == 10)
        #expect((await e.text(page: 0)).hasPrefix("Plain multi-page"))
        let extracted = try await e.extractPages([2, 3])
        let saved = try await e.saveData(incremental: false)
        await e.close()

        let x = try await reopen(extracted)
        #expect(await x.pageCount == 2)
        #expect(try await x.pageRotation(0) == 90)  // rotation travels with the page
        await x.close()
        let r = try await reopen(saved)
        #expect(await r.pageCount == 10)
        #expect(try await r.pageRotation(2) == 90)
        await r.close()
    }

    @Test func markupInkNoteSurviveSave() async throws {
        let e = try await open("plain_v1.7.pdf")
        let hit = try #require(await e.search("quick brown").first)
        try await e.addMarkup(.highlight, page: 0, rects: hit.rects)
        try await e.addMarkup(.underline, page: 0, rects: hit.rects)
        try await e.addMarkup(.strikeOut, page: 0, rects: hit.rects)
        try await e.addInk(page: 0, strokes: [[CGPoint(x: 100, y: 100), CGPoint(x: 200, y: 150), CGPoint(x: 250, y: 90)]])
        try await e.addNote(page: 0, at: CGPoint(x: 500, y: 800), text: "Check this")
        let before = try await e.renderPage(0, widthPx: 600, heightPx: 848)
        let data = try await e.saveData(incremental: false)
        await e.close()

        let r = try await reopen(data)
        let annots = try await r.annotations(page: 0)
        #expect(annots.map(\.subtype).sorted() == [1, 9, 10, 12, 15].sorted())  // text, highlight, underline, strikeout, ink
        #expect(annots.contains { $0.contents == "Check this" })
        // appearance streams were generated and saved: re-render matches
        let after = try await r.renderPage(0, widthPx: 600, heightPx: 848)
        #expect(Self.meanDiff(before, after) < 1.0)
        let original = try await (try await open("plain_v1.7.pdf")).renderPage(0, widthPx: 600, heightPx: 848)
        #expect(Self.meanDiff(original, after) > 0.05)  // markup is visible
        // delete one
        try await r.removeAnnotation(page: 0, annotIndex: 0)
        #expect(try await r.annotations(page: 0).count == annots.count - 1)
        await r.close()
    }

    @Test func textAndImageStampsOnFormlessPdf() async throws {
        let e = try await open("formless.pdf")
        let rect = try await e.addText(page: 0, text: "Filled by ReaderDeck\nLine two Ünïcödé", at: CGPoint(x: 72, y: 300), fontSize: 14)
        #expect(rect.width > 100)
        try await e.addText(page: 0, text: "名前 テスト", at: CGPoint(x: 72, y: 250), fontSize: 14)
        // 40x20 opaque red image with a transparent half
        var px = [UInt8](repeating: 0, count: 40 * 20 * 4)
        for i in stride(from: 0, to: px.count, by: 4) where (i / 4) % 40 < 20 { px[i + 2] = 255; px[i + 3] = 255 }
        try await e.addImage(page: 0, bgra: Data(px), width: 40, height: 20, in: CGRect(x: 300, y: 400, width: 120, height: 60))
        let data = try await e.saveData(incremental: true)
        await e.close()

        let r = try await reopen(data)
        let annots = try await r.annotations(page: 0)
        #expect(annots.filter { $0.subtype == 13 }.count == 3)  // FPDF_ANNOT_STAMP
        #expect(annots.contains { $0.contents.hasPrefix("Filled by ReaderDeck") })
        // the image renders: red on the left half, white (transparent) on the right
        let size = try await r.pageSize(0)
        let page = try await r.renderPage(0, widthPx: Int(size.width), heightPx: Int(size.height))
        func pixel(_ x: Int, _ yFromBottom: Int) -> (UInt8, UInt8, UInt8) {
            let y = Int(size.height) - yFromBottom
            let i = y * page.bytesPerRow + x * 4
            return (page.bgra[i + 2], page.bgra[i + 1], page.bgra[i])  // r g b
        }
        let left = pixel(330, 430), right = pixel(400, 430)
        #expect(left.0 > 200 && left.1 < 60)
        #expect(right.0 > 240 && right.1 > 240 && right.2 > 240)
        await r.close()
    }

    /// Signatures (image stamps) must render on top of form fields, even with
    /// the field highlight on and a value in the field.
    @Test func stampRendersAboveFormFields() async throws {
        let e = try await open("form_all_types.pdf")
        await e.setFieldHighlight(RGBA(204, 215, 255, 255))
        try await e.setFieldValue("name", .text("Jane Doe"))
        let field = try #require(try await e.listFormFields(page: 0).first { $0.name == "name" })
        var px = [UInt8](repeating: 0, count: 8 * 8 * 4)
        for i in stride(from: 0, to: px.count, by: 4) { px[i + 2] = 255; px[i + 3] = 255 }  // opaque red (BGRA)
        try await e.addImage(page: 0, bgra: Data(px), width: 8, height: 8, in: field.bounds)
        let size = try await e.pageSize(0)
        let page = try await e.renderPage(0, widthPx: Int(size.width), heightPx: Int(size.height))
        let cx = Int(field.bounds.midX), cy = Int(size.height - field.bounds.midY)
        let i = cy * page.bytesPerRow + cx * 4
        #expect(page.bgra[i + 2] > 200 && page.bgra[i + 1] < 40 && page.bgra[i] < 40, "stamp is under the field")
        // pages without markup still render in one pass and keep the field visible
        let other = try await (try await open("form_all_types.pdf")).renderPage(0, widthPx: Int(size.width), heightPx: Int(size.height))
        #expect(other.bgra[i + 2] < 250 || other.bgra[i + 1] > 40)
        await e.close()
    }

    @Test func liveFormTypingRunsJavaScript() async throws {
        let e = try await open("form_js.pdf")
        let fields = try await e.listFormFields(page: 0)
        func center(_ n: String) -> CGPoint { let b = fields.first { $0.name == n }!.bounds; return CGPoint(x: b.midX, y: b.midY) }
        #expect(await e.formField(at: center("a"), page: 0) == .text)
        #expect(await e.formField(at: CGPoint(x: 5, y: 5), page: 0) == nil)
        await e.formMouse(.down, page: 0, at: center("a"))
        await e.formMouse(.up, page: 0, at: center("a"))
        #expect(await e.focusedPage == 0)
        await e.formType("12", page: 0)
        await e.formKey(.backspace, page: 0)
        await e.formType("5", page: 0)
        await e.formKey(.tab, page: 0)  // tab moves focus to b and commits a
        await e.formType("30", page: 0)
        await e.killFormFocus()
        let after = try await e.listFormFields(page: 0)
        #expect(after.first { $0.name == "a" }?.value == "15")
        #expect(after.first { $0.name == "b" }?.value == "30")
        let total = after.first { $0.name == "total" }?.value
        switch PDFiumVariant.current {
        case .v8: #expect(total == "45")
        case .plain: #expect(total == "")
        }
        // click the checkbox
        await e.formMouse(.down, page: 0, at: center("agree"))
        await e.formMouse(.up, page: 0, at: center("agree"))
        await e.killFormFocus()
        #expect(try await e.listFormFields(page: 0).first { $0.name == "agree" }?.isChecked == true)
        await e.close()
    }

    @Test func prunedIncrementalSaveOnSignedFile() async throws {
        let original = try Data(contentsOf: TestCorpus.url("signed.pdf"))
        let e = try await open("signed.pdf")
        #expect(await e.isSigned)
        try await e.setFieldValue("note", .text("pruned"))
        _ = try await e.renderPage(0, widthPx: 300, heightPx: 400)
        _ = await e.search("Signed")
        let pruned = try await e.saveData(incremental: true)
        let raw = try await e.saveData(incremental: true, pruneUnchanged: false)
        // no edit: pruning returns the original bytes unchanged
        let untouched = try await (try await open("signed.pdf")).saveData(incremental: true)
        await e.close()
        #expect(untouched == original)
        #expect(pruned.prefix(original.count) == original)
        #expect(pruned.count < raw.count)
        let r = try await reopen(pruned)
        #expect(try await r.listAllFormFields().first { $0.name == "note" }?.value == "pruned")
        #expect(await r.isSigned)
        await r.close()
    }

    @Test func prunerRejectsUnexpectedInput() {
        let a = Data("%PDF-1.7\nhello\n".utf8)
        #expect(IncrementalPruner.prune(original: a, output: a + Data("garbage".utf8), reference: a) == nil)
        #expect(IncrementalPruner.prune(original: a, output: Data("other".utf8), reference: a) == nil)
    }

    @Test func tileMatchesFullRender() async throws {
        let e = try await open("plain_v1.7.pdf")
        let full = try await e.renderPage(0, widthPx: 400, heightPx: 566)
        let tile = try await e.renderTile(0, pageWidthPx: 400, pageHeightPx: 566, tile: CGRect(x: 100, y: 200, width: 120, height: 80))
        #expect(tile.width == 120 && tile.height == 80)
        // same pixels up to glyph anti-aliasing at the tile edge
        var sum = 0
        for y in 0..<80 { for x in 0..<120 { for c in 0..<3 {
            let a = Int(full.bgra[(y + 200) * full.bytesPerRow + (x + 100) * 4 + c])
            let b = Int(tile.bgra[y * tile.bytesPerRow + x * 4 + c])
            sum += abs(a - b)
        } } }
        #expect(Double(sum) / Double(80 * 120 * 3) < 1.0)
        await e.close()
    }

    @Test func coordinateRoundTripWithRotation() async throws {
        let e = try await open("plain_v1.7.pdf")
        try await e.rotatePage(0, quarterTurns: 1)
        let s = try await e.pageSize(0)
        let size = CGSize(width: s.width * 4, height: s.height * 4)
        let p = try #require(await e.pagePoint(page: 0, sizePx: size, device: CGPoint(x: 400, y: 200)))
        let back = try #require(await e.deviceRect(page: 0, sizePx: size, rect: CGRect(x: p.x, y: p.y, width: 0, height: 0)))
        #expect(abs(back.minX - 400) <= 1 && abs(back.minY - 200) <= 1)
        await e.close()
    }

    static func meanDiff(_ a: RenderedPage, _ b: RenderedPage) -> Double {
        guard a.bgra.count == b.bgra.count else { return 255 }
        var sum = 0
        a.bgra.withUnsafeBytes { pa in b.bgra.withUnsafeBytes { pb in
            for i in 0..<pa.count { sum += abs(Int(pa[i]) - Int(pb[i])) }
        } }
        return Double(sum) / Double(a.bgra.count)
    }
}
