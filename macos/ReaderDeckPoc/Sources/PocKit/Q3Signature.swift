import Foundation
import ReaderDeckEngine

/// Q3: an incremental save after editing must keep an existing signature
/// valid; a full rewrite must break it.
public enum Q3Signature {
    public static let file = "signed.pdf"

    public struct SigStatus: Sendable {
        public var intact: Bool?
        public var valid: Bool?
        public var coverage: String?
        public var modificationLevel: String?
        public var docmdpOK: Bool?
        public var bottomLine: Bool?
        public var raw: String
    }

    public static func run() async -> Report {
        var rep = Report(tag: "Q3")
        let src = Paths.gen(file)
        let root = Paths.gen("signer.cert.pem")
        guard FileManager.default.fileExists(atPath: src.path) else { rep.skip("\(file) missing: run tools/make_corpus.sh"); return rep }
        guard FileManager.default.isExecutableFile(atPath: Paths.python.path) else {
            rep.skip("tools/.venv missing (pyHanko): run tools/make_corpus.sh"); return rep
        }
        do {
            let original = try Data(contentsOf: src)
            let before = validate(src, root: root)
            rep.log("original: intact=\(str(before.intact)) valid=\(str(before.valid)) coverage=\(before.coverage ?? "?")")
            guard before.intact == true, before.valid == true else { rep.fail("original signature not valid: \(before.raw)"); return rep }

            let engine = PdfEngine()
            guard await engine.open(url: src) == .ok else { rep.fail("cannot open \(file)"); return rep }
            try await engine.setFieldValue("note", .text("Edited after signing"))
            let incremental = try await engine.saveData(incremental: true)
            let full = try await engine.saveData(incremental: false)
            await engine.close()

            let incURL = Paths.out.appendingPathComponent("q3_incremental.pdf")
            let fullURL = Paths.out.appendingPathComponent("q3_full_rewrite.pdf")
            try incremental.write(to: incURL)
            try full.write(to: fullURL)

            // incremental: original bytes must be an exact prefix
            let prefix = incremental.count > original.count && incremental.prefix(original.count) == original
            rep.log("incremental: size \(original.count) -> \(incremental.count) bytes, original_is_exact_prefix=\(prefix)")
            if !prefix { rep.fail("incremental output does not start with the original bytes") }
            let inc = validate(incURL, root: root)
            rep.log("incremental: intact=\(str(inc.intact)) valid=\(str(inc.valid)) coverage=\(inc.coverage ?? "?") modification_level=\(inc.modificationLevel ?? "?")")
            if inc.intact != true || inc.valid != true { rep.fail("signature broken by incremental save: \(inc.raw)") }
            rep.log("incremental: pyhanko docmdp_ok=\(str(inc.docmdpOK)) bottom_line=\(str(inc.bottomLine))")
            let rewritten = rewrittenObjects(original: original, output: incremental, originalURL: src, outputURL: incURL)
            rep.log("incremental: update section rewrites \(rewritten.all.count) objects \(rewritten.all); unchanged-but-rewritten=\(rewritten.unchanged.count) \(rewritten.unchanged)")
            if inc.docmdpOK != true {
                rep.partial("pyHanko modification analysis rejects the incremental update (docmdp_ok=false, level=\(inc.modificationLevel ?? "?")): PDFium re-serialises every object it loaded, incl. unchanged page/font/signature-widget objects, not just the edited field")
            }

            // control: open + incremental save with NO edit
            let ctl = PdfEngine()
            _ = await ctl.open(url: src)
            let noEdit = try await ctl.saveData(incremental: true)
            await ctl.close()
            let ctlURL = Paths.out.appendingPathComponent("q3_incremental_noedit.pdf")
            try noEdit.write(to: ctlURL)
            let ctlObjs = rewrittenObjects(original: original, output: noEdit, originalURL: src, outputURL: ctlURL)
            let ctlSig = validate(ctlURL, root: root)
            rep.log("control(no edit): appended \(noEdit.count - original.count) bytes, rewrites \(ctlObjs.all.count) objects \(ctlObjs.all), pyhanko docmdp_ok=\(str(ctlSig.docmdpOK)) bottom_line=\(str(ctlSig.bottomLine))")

            // the edit really is in the incremental output
            let check = PdfEngine()
            _ = await check.open(url: incURL)
            let note = try await check.listAllFormFields().first { $0.name == "note" }?.value
            await check.close()
            rep.log("incremental: reopened note=\(note.debugDescription)")
            if note != "Edited after signing" { rep.fail("edit not present after incremental save") }

            // full rewrite: expected to break the signature
            let fullPrefix = full.count >= original.count && full.prefix(original.count) == original
            let fs = validate(fullURL, root: root)
            rep.log("full rewrite: size \(full.count) bytes, original_is_exact_prefix=\(fullPrefix), intact=\(str(fs.intact)) valid=\(str(fs.valid))")
            if fs.intact == true && fs.valid == true {
                rep.partial("full rewrite did NOT break the signature; rule not evidenced: \(fs.raw)")
            } else {
                rep.log("full rewrite breaks the signature as expected -> rule: after signing, always save incrementally")
            }
        } catch {
            rep.fail("unexpected: \(error)")
        }
        return rep
    }

    /// Object numbers PDFium wrote in its update section, and which of those
    /// are byte-identical to the original after qpdf normalisation.
    static func rewrittenObjects(original: Data, output: Data, originalURL: URL, outputURL: URL) -> (all: [Int], unchanged: [Int]) {
        let tail = String(decoding: output.suffix(from: original.count), as: UTF8.self)
        let regex = /(?m)^(\d+) 0 obj/
        let nums = tail.matches(of: regex).compactMap { Int($0.1) }
        guard let qpdf = Tool.find("qpdf") else { return (nums, []) }
        let unchanged = nums.filter { n in
            let a = Tool.run(qpdf, ["--show-object=\(n)", "--filtered-stream-data", originalURL.path])
            let b = Tool.run(qpdf, ["--show-object=\(n)", "--filtered-stream-data", outputURL.path])
            let c = Tool.run(qpdf, ["--show-object=\(n)", originalURL.path])
            let d = Tool.run(qpdf, ["--show-object=\(n)", outputURL.path])
            return a.status == b.status && a.output == b.output && normalise(c.output) == normalise(d.output)
        }
        return (nums, unchanged)
    }

    /// Ignores pure serialisation differences: stream compression/length and
    /// number spelling (0.6 vs .6). Stream *content* is compared decoded.
    static func normalise(_ s: String) -> String {
        s.replacing(/\/Filter \[? ?\/FlateDecode ?\]? ?/, with: "")
            .replacing(/\/Length \d+ ?/, with: "")
            .replacing(/([ \[])\.(\d)/) { "\($0.1)0.\($0.2)" }
    }

    static func str(_ b: Bool?) -> String { b.map { "\($0)" } ?? "error" }

    /// Runs tools/validate_signature.py (pyHanko) and parses the first signature.
    public static func validate(_ url: URL, root: URL) -> SigStatus {
        let script = Paths.root.appendingPathComponent("tools/validate_signature.py").path
        let r = Tool.run(Paths.python.path, ["-I", script, url.path, root.path])
        let line = r.output.split(separator: "\n").last { $0.hasPrefix("{") }.map(String.init) ?? r.output
        guard let json = try? JSONSerialization.jsonObject(with: Data(line.utf8)) as? [String: Any],
              let sig = (json["signatures"] as? [[String: Any]])?.first else {
            return SigStatus(raw: line)
        }
        return SigStatus(intact: sig["intact"] as? Bool, valid: sig["valid"] as? Bool,
                         coverage: sig["coverage"] as? String, modificationLevel: sig["modification_level"] as? String,
                         docmdpOK: sig["docmdp_ok"] as? Bool, bottomLine: sig["bottom_line"] as? Bool, raw: line)
    }
}
