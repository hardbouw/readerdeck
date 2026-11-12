import Foundation
import ReaderDeckEngine

/// Q1: does PDFium render the corpus like poppler, and how fast?
public enum Q1Render {
    /// A page is reported as visibly different when its 4x4-block difference
    /// exceeds this % against poppler AND against mupdf (when installed).
    public static let visibleBlockPct = 1.0
    public static let dpi = 100.0

    public static let largeFile = "large_500p.pdf"

    /// `childExecutable`: path of readerdeck-poc, used to measure a cold
    /// time-to-first-page in a fresh process. nil (tests) = in-process only.
    public static func run(childExecutable: String? = nil) async -> Report {
        var rep = Report(tag: "Q1")
        guard Corpus.isGenerated else { rep.skip("corpus missing: run tools/make_corpus.sh"); return rep }
        let pdftoppm = Tool.find("pdftoppm")
        let mutool = Tool.find("mutool")
        if pdftoppm == nil { rep.partial("pdftoppm not found (brew install poppler): no reference comparison") }
        let outDir = Paths.out.appendingPathComponent("q1")
        try? FileManager.default.createDirectory(at: outDir, withIntermediateDirectories: true)

        var rendered = 0, compared = 0
        var visible: [String] = []
        for url in Corpus.allFiles() where url.lastPathComponent != largeFile {
            let name = url.lastPathComponent
            let engine = PdfEngine()
            let (res, pw) = await openWithCorpusPassword(engine, url)
            guard res == .ok else { rep.log("file=\(name) open=\(res.label) render=n/a"); continue }
            let count = await engine.pageCount
            for index in Set([0, count / 2]).sorted() {
                do {
                    let pts = try await engine.pageSize(index)
                    let w = Int((pts.width * dpi / 72).rounded()), h = Int((pts.height * dpi / 72).rounded())
                    let page = try await engine.renderPage(index, widthPx: w, heightPx: h)
                    let bmp = Bitmap(page)
                    let png = outDir.appendingPathComponent("\(name)-p\(index + 1).pdfium.png")
                    try bmp.writePNG(to: png)
                    rendered += 1
                    guard let pdftoppm else { continue }
                    let prefix = outDir.appendingPathComponent("\(name)-p\(index + 1).poppler")
                    var args = ["-f", "\(index + 1)", "-l", "\(index + 1)", "-scale-to-x", "\(w)", "-scale-to-y", "\(h)",
                                "-png", "-singlefile"]
                    if let pw { args += ["-upw", pw] }
                    let r = Tool.run(pdftoppm, args + [url.path, prefix.path])
                    guard r.status == 0, let ref = Bitmap(contentsOf: prefix.appendingPathExtension("png")) else {
                        rep.log("file=\(name) page=\(index + 1) poppler=FAILED(\(r.status)) \(r.output.prefix(120))")
                        continue
                    }
                    guard let d = ImageCompare.diff(bmp, ref) else {
                        rep.log("file=\(name) page=\(index + 1) size-mismatch pdfium=\(w)x\(h) poppler=\(ref.width)x\(ref.height)")
                        continue
                    }
                    compared += 1
                    // Second reference (mupdf): poppler's own font substitution
                    // differs from the other two engines on non-embedded fonts.
                    var dm: PixelDiff?
                    if let mutool {
                        let mpng = outDir.appendingPathComponent("\(name)-p\(index + 1).mupdf.png")
                        var margs = ["draw", "-q", "-w", "\(w)", "-h", "\(h)", "-o", mpng.path]
                        if let pw { margs += ["-p", pw] }
                        if Tool.run(mutool, margs + [url.path, "\(index + 1)"]).status == 0, let m = Bitmap(contentsOf: mpng) {
                            dm = ImageCompare.diff(bmp, m)
                        }
                    }
                    let vsPoppler = d.pctBlocks > visibleBlockPct
                    let vsMupdf = dm.map { $0.pctBlocks > visibleBlockPct }
                    let vis = vsPoppler && (vsMupdf ?? true)
                    if vis { visible.append("\(name) p\(index + 1)") }
                    rep.log("file=\(name) page=\(index + 1) size=\(w)x\(h) vs_poppler{\(d)} vs_mupdf{\(dm.map(\.description) ?? "n/a")} visible_diff=\(vis ? "YES" : "no")")
                } catch {
                    rep.fail("\(name) page \(index + 1): render error \(error)")
                }
            }
            await engine.close()
        }
        rep.log("rendered=\(rendered) compared_with_poppler=\(compared) visibly_differing=\(visible.count) threshold_blocks>\(visibleBlockPct)%")
        if !visible.isEmpty { rep.partial("visibly differs from poppler: \(visible.joined(separator: ", "))") }
        await performance(&rep, childExecutable: childExecutable)
        return rep
    }

    // MARK: performance on the 500-page file

    public struct FirstPage: Sendable { public var openMs, renderMs, totalMs, peakRSSMiB: Double }

    /// Open + render page 1 at 100 dpi, timed. Used for cold (fresh process) and warm.
    public static func timeToFirstPage(_ url: URL, scale: Double = 1) async throws -> FirstPage {
        let engine = PdfEngine()
        let (res, openMs) = await Measure.time { await engine.open(url: url) }
        guard res == .ok else { throw PocError("open \(res.label)") }
        let (_, renderMs) = try await Measure.time {
            let pts = try await engine.pageSize(0)
            return try await engine.renderPage(0, widthPx: Int(pts.width * dpi / 72), heightPx: Int(pts.height * dpi / 72), scale: scale)
        }
        await engine.close()
        return FirstPage(openMs: openMs, renderMs: renderMs, totalMs: openMs + renderMs, peakRSSMiB: Measure.peakRSSMiB)
    }

    static func performance(_ rep: inout Report, childExecutable: String?) async {
        let url = Paths.gen(largeFile)
        guard FileManager.default.fileExists(atPath: url.path) else { rep.skip("\(largeFile) missing"); return }
        do {
            if let exe = childExecutable {
                // fresh process: includes dyld + PDFium init + first file read
                let r = Tool.run(exe, ["ttfp", url.path])
                let line = r.output.split(separator: "\n").first { $0.hasPrefix("TTFP") } ?? "TTFP failed: \(r.output)"
                rep.log("large cold(fresh process): \(line)")
            } else {
                let first = try await timeToFirstPage(url)
                rep.log(String(format: "large cold(first in this process) open_ms=%.1f render_ms=%.1f total_ms=%.1f",
                               first.openMs, first.renderMs, first.totalMs))
            }
            var warm: [Double] = []
            for _ in 0..<5 { warm.append(try await timeToFirstPage(url).totalMs) }
            warm.sort()
            rep.log(String(format: "large warm total_ms median=%.1f min=%.1f max=%.1f (5 runs)", warm[2], warm[0], warm[4]))
            let x1 = try await timeToFirstPage(url, scale: 1)
            let x2 = try await timeToFirstPage(url, scale: 2)
            rep.log(String(format: "large page1 render_ms 1x=%.1f 2x(Retina)=%.1f", x1.renderMs, x2.renderMs))

            // thumbnails: every page at 0.25x, sequentially
            let engine = PdfEngine()
            _ = await engine.open(url: url)
            let n = await engine.pageCount
            let (_, allMs) = try await Measure.time {
                for i in 0..<n {
                    let pts = try await engine.pageSize(i)
                    _ = try await engine.renderPage(i, widthPx: Int(pts.width * dpi / 72), heightPx: Int(pts.height * dpi / 72), scale: 0.25)
                }
            }
            await engine.close()
            rep.log(String(format: "large all %d pages at 0.25x: total_ms=%.0f per_page_ms=%.2f", n, allMs, allMs / Double(n)))
            rep.log(String(format: "peak_rss_mib=%.1f (whole Q1 run, this process)", Measure.peakRSSMiB))
        } catch {
            rep.fail("large-file timing: \(error)")
        }
    }
}
