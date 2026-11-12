import Foundation
import ReaderDeckEngine

/// (a) open() result per corpus file, (c) XFA / security-filter reporting.
public enum OpenTable {
    public struct Row: Sendable {
        public var file: String
        public var noPassword: OpenResult
        public var withPassword: OpenResult?
        public var formType: FormType?
        public var security: SecurityInfo?
        public var pageCount: Int
    }

    public static func rows() async -> [Row] {
        let pws = Corpus.passwords()
        var rows: [Row] = []
        for url in Corpus.allFiles() {
            let name = url.lastPathComponent
            let e = PdfEngine()
            let r0 = await e.open(url: url, password: nil)
            var r1: OpenResult?
            if r0 != .ok, let pw = pws[name]?.user ?? pws[name]?.owner {
                r1 = await e.open(url: url, password: pw)
            }
            let opened = r0 == .ok || r1 == .ok
            let sec: SecurityInfo? = opened ? await e.securityInfo()
                : (try? Data(contentsOf: url)).flatMap(PdfEngine.securityInfo(fileData:))
            rows.append(Row(file: name, noPassword: r0, withPassword: r1,
                            formType: opened ? await e.formType() : nil, security: sec,
                            pageCount: await e.pageCount))
            await e.close()
        }
        return rows
    }

    public static func run() async -> Report {
        var rep = Report(tag: "OPEN")
        guard Corpus.isGenerated else { rep.skip("corpus missing"); return rep }
        rep.log("variant=\(PDFiumVariant.current.rawValue)")
        for r in await rows() {
            let sec = r.security.map { s in
                s.filter == .none ? "none" : "\(s.filter.name) \(s.cipherDescription) V=\(s.v.map(String.init) ?? "?") R=\(s.r.map(String.init) ?? "?") len=\(s.keyLengthBits.map(String.init) ?? "?") pdfiumR=\(s.pdfiumRevision.map(String.init) ?? "n/a")"
            } ?? "?"
            rep.log("file=\(r.file) nopw=\(r.noPassword.label) pw=\(r.withPassword?.label ?? "-") pages=\(r.pageCount) form=\(r.formType?.rawValue ?? "-") security=[\(sec)]")
        }
        let missing = ["Adobe.APS (real rights-managed file)", "dynamic XFA (real)", "scanned PDF", "real-world forms"]
        let manual = Corpus.allFiles().filter { $0.path.contains("/testpdfs/manual/") }
        if manual.isEmpty { rep.log("NOTE: testpdfs/manual is empty; not covered: \(missing.joined(separator: ", "))") }
        return rep
    }
}

/// (b) Plain vs V8 probe for the variant loaded in this process.
public enum VariantProbe {
    public static func run() async -> Report {
        var rep = Report(tag: "VARIANT")
        let v = PDFiumVariant.current
        let lib = PDFiumVariant.loadedLibraryPath
        let size = ((try? FileManager.default.attributesOfItem(atPath: lib))?[.size] as? Int) ?? 0
        rep.log("variant=\(v.rawValue)")
        rep.log("dylib=\(lib)")
        rep.log(String(format: "dylib_mib=%.1f", Double(size) / 1_048_576))
        rep.log(String(format: "rss_before_init_mib=%.1f", Measure.peakRSSMiB))
        let src = Paths.gen("form_js.pdf")
        guard FileManager.default.fileExists(atPath: src.path) else { rep.skip("form_js.pdf missing"); return rep }

        let e = PdfEngine()
        let (res, loadMs) = await Measure.time { await e.open(url: src) }
        rep.log(String(format: "first_open_ms(incl. library init)=%.1f result=%@", loadMs, res.label))
        let (_, reopenMs) = await Measure.time { await e.open(url: src) }
        rep.log(String(format: "warm_open_ms=%.1f", reopenMs))
        do {
            try await e.setFieldValue("a", .text("2"))
            try await e.setFieldValue("b", .text("3"))
            try await e.setFieldValue("amount", .text("1234.5"))
            let total = try await e.listAllFormFields().first { $0.name == "total" }?.value ?? ""
            let calcRuns = total == "5"
            rep.log("js_calculation(a=2,b=3 -> total)=\(total.debugDescription) runs=\(calcRuns ? "YES" : "NO")")
            let out = Paths.out.appendingPathComponent("variant_form_js.pdf")
            try await e.save(to: out, incremental: false)
            // Format script output only lives in the field's appearance stream.
            var formatRuns = "unknown(qpdf missing)"
            if let qpdf = Tool.find("qpdf") {
                let qdf = Tool.run(qpdf, ["--qdf", "--object-streams=disable", out.path, "-"]).output
                formatRuns = qdf.contains("R 1,234.50") ? "YES (appearance shows \"R 1,234.50\")"
                    : qdf.contains("1234.5") ? "NO (appearance shows raw \"1234.5\")" : "NO (value not found)"
            }
            rep.log("js_format(amount=1234.5)=\(formatRuns)")
        } catch { rep.fail("form probe: \(error)") }
        await e.close()

        for name in ["xfa_full_synthetic.pdf", "xfa_foreground_synthetic.pdf", "form_js.pdf"] {
            let x = PdfEngine()
            let r = await x.open(url: Paths.gen(name))
            rep.log("formType file=\(name) open=\(r.label) formType=\(await x.formType().rawValue) xfaLoaded=\(await x.xfaLoaded) pages=\(await x.pageCount) fields=\((try? await x.listAllFormFields().count) ?? -1)")
            await x.close()
        }
        for name in ["enc_pubsec.pdf", "synthetic_adobe_aps.pdf", "synthetic_unknown_filter.pdf"] {
            let x = PdfEngine()
            let r0 = await x.open(url: Paths.gen(name))
            let r1 = await x.open(url: Paths.gen(name), password: Corpus.passwords()[name]?.user ?? nil)
            await x.close()
            let raw = (try? Data(contentsOf: Paths.gen(name))).flatMap(PdfEngine.securityInfo(fileData:))
            rep.log("security file=\(name) open_nopw=\(r0.label) open_pw=\(r1.label) raw_filter=\(raw?.filter.name ?? "?")")
        }
        rep.log(String(format: "peak_rss_mib=%.1f", Measure.peakRSSMiB))
        return rep
    }
}
