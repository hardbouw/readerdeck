import CoreGraphics
import Foundation
import ReaderDeckEngine

/// Q2: fill every field type, save, verify with qpdf / poppler / mupdf and a
/// fresh engine instance.
public enum Q2Forms {
    public static let file = "form_all_types.pdf"

    /// field -> (value to set, expected read-back value, widget to inspect for rendering)
    public static let fills: [(name: String, value: FieldValue, expect: String, widgetExport: String?)] = [
        ("name", .text("Jane Doe"), "Jane Doe", nil),
        ("notes", .text("Line one\rLine two"), "Line two", nil),  // multi-line: \r is PDFium's line break
        ("agree", .checked(true), "checked", nil),
        ("size", .select("medium"), "medium", "medium"),
        ("country", .select("Japan"), "Japan", nil),
        ("colours", .select("Blue"), "Blue", nil),
        ("date", .text("2026-11-12"), "2026-11-12", nil),
    ]

    public static func run() async -> Report {
        var rep = Report(tag: "Q2")
        let src = Paths.gen(file)
        guard FileManager.default.fileExists(atPath: src.path) else { rep.skip("\(file) missing: run tools/make_corpus.sh"); return rep }
        let out = Paths.out
        do {
            let engine = PdfEngine()
            guard await engine.open(url: src) == .ok else { rep.fail("cannot open \(file)"); return rep }
            let before = try await engine.listAllFormFields()
            let pageSize = try await engine.pageSize(0)
            rep.log("fields: " + before.map { "\($0.name):\($0.type.rawValue)" }.joined(separator: " "))
            for f in fills {
                do { try await engine.setFieldValue(f.name, f.value); rep.log("set \(f.name) = \(f.value)") }
                catch { rep.fail("set \(f.name): \(error)") }
            }
            let outputs = [("full", out.appendingPathComponent("q2_filled_full.pdf"), false),
                           ("incremental", out.appendingPathComponent("q2_filled_incremental.pdf"), true)]
            for (_, url, inc) in outputs { try await engine.save(to: url, incremental: inc) }
            await engine.close()

            for (label, url, _) in outputs {
                rep.log("--- \(label) save: \(url.lastPathComponent)")
                await verify(url, original: src, fieldsBefore: before, pageSize: pageSize, rep: &rep)
            }
        } catch {
            rep.fail("unexpected: \(error)")
        }
        return rep
    }

    static func verify(_ url: URL, original: URL, fieldsBefore: [FormField], pageSize: CGSize, rep: inout Report) async {
        // 1. qpdf --check
        if let qpdf = Tool.find("qpdf") {
            let r = Tool.run(qpdf, ["--check", url.path])
            let last = r.output.split(separator: "\n").last.map(String.init) ?? ""
            if r.status == 0 { rep.log("qpdf --check: exit 0 (\(last))") }
            else { rep.fail("qpdf --check exit \(r.status): \(r.output.prefix(300))") }
        } else { rep.partial("qpdf missing: structural check skipped") }

        // 2. fresh engine instance reads values back
        let fresh = PdfEngine()
        guard await fresh.open(url: url) == .ok, let after = try? await fresh.listAllFormFields() else {
            rep.fail("fresh engine cannot reopen \(url.lastPathComponent)"); return
        }
        await fresh.close()
        for f in fills {
            let widgets = after.filter { $0.name == f.name }
            let got: String
            switch f.value {
            case .checked: got = widgets.first?.isChecked == true ? "checked" : "unchecked"
            default: got = widgets.first?.value ?? "<missing>"
            }
            let ok = got.contains(f.expect)
            rep.log("readback \(f.name): \(got.debugDescription) \(ok ? "OK" : "MISMATCH (want \(f.expect))")")
            if !ok { rep.fail("readback \(f.name) = \(got) (want \(f.expect))") }
        }

        // 3. values visible when rendered by other engines
        for (toolName, render) in renderers() {
            guard let render else { rep.partial("\(toolName) not installed: render check skipped"); continue }
            guard let a = render(original), let b = render(url) else { rep.fail("\(toolName) failed to render"); continue }
            var shown: [String] = []
            var missing: [String] = []
            for f in fills {
                guard let w = fieldsBefore.first(where: { $0.name == f.name && (f.widgetExport == nil || $0.exportValue == f.widgetExport) })
                else { missing.append("\(f.name)(no widget)"); continue }
                let pageH = pageSize.height
                let s = Double(a.width) / pageSize.width  // pixels per point
                let region = (x: Int(w.bounds.minX * s), y: Int((pageH - w.bounds.maxY) * s),
                              w: Int(w.bounds.width * s), h: Int(w.bounds.height * s))
                let d = ImageCompare.diff(a, b, region: region)
                if let d, d.pctStrong > 0.5 { shown.append(f.name) } else { missing.append("\(f.name)(\(d.map(\.description) ?? "?"))") }
            }
            rep.log("\(toolName): values visible for \(shown.count)/\(fills.count): \(shown.joined(separator: ","))")
            if !missing.isEmpty { rep.fail("\(toolName) does not show: \(missing.joined(separator: " "))") }
        }
    }

    typealias Renderer = (URL) -> Bitmap?

    /// Page-1 renderers at 144 dpi: poppler and (if installed) mupdf.
    static func renderers() -> [(String, Renderer?)] {
        let tmp = Paths.out.appendingPathComponent("q2_renders")
        try? FileManager.default.createDirectory(at: tmp, withIntermediateDirectories: true)
        let poppler: Renderer? = Tool.find("pdftoppm").map { exe in { url in
            let prefix = tmp.appendingPathComponent(url.deletingPathExtension().lastPathComponent + ".poppler")
            guard Tool.run(exe, ["-f", "1", "-l", "1", "-r", "144", "-png", "-singlefile", url.path, prefix.path]).status == 0 else { return nil }
            return Bitmap(contentsOf: prefix.appendingPathExtension("png"))
        } }
        let mupdf: Renderer? = Tool.find("mutool").map { exe in { url in
            let png = tmp.appendingPathComponent(url.deletingPathExtension().lastPathComponent + ".mupdf.png")
            guard Tool.run(exe, ["draw", "-q", "-r", "144", "-o", png.path, url.path, "1"]).status == 0 else { return nil }
            return Bitmap(contentsOf: png)
        } }
        return [("pdftoppm", poppler), ("mutool", mupdf)]
    }
}
