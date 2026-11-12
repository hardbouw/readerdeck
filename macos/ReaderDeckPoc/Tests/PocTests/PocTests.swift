import Foundation
import PocKit
import Testing

// The four go/no-go questions as tests. Each prints its greppable report;
// a test fails only on FAIL. PARTIAL (a recorded PDFium limitation) passes
// the test but is visible in the output. Missing inputs make the test SKIP.

let corpus = Corpus.isGenerated
let haveQpdf = Tool.find("qpdf") != nil
let havePoppler = Tool.find("pdftoppm") != nil
let havePyhanko = FileManager.default.isExecutableFile(atPath: Paths.python.path)

@Suite(.serialized)
struct GoNoGo {
    @Test("Q1 render vs poppler/mupdf + timings",
          .enabled(if: corpus, "corpus missing: run tools/make_corpus.sh"),
          .enabled(if: havePoppler, "pdftoppm missing: brew install poppler"))
    func q1() async {
        let r = await Q1Render.run()
        r.printOut()
        #expect(r.verdict != .FAIL, "\(r.problems)")
    }

    @Test("Q2 form round-trip",
          .enabled(if: corpus, "corpus missing: run tools/make_corpus.sh"),
          .enabled(if: haveQpdf && havePoppler, "qpdf/pdftoppm missing"))
    func q2() async {
        let r = await Q2Forms.run()
        r.printOut()
        #expect(r.verdict == .PASS, "\(r.problems)")
    }

    @Test("Q3 incremental save vs signature",
          .enabled(if: corpus, "corpus missing: run tools/make_corpus.sh"),
          .enabled(if: havePyhanko && haveQpdf, "tools/.venv (pyHanko) or qpdf missing"))
    func q3() async {
        let r = await Q3Signature.run()
        r.printOut()
        #expect(r.verdict != .FAIL, "\(r.problems)")
        #expect(r.lines.contains { $0.contains("original_is_exact_prefix=true") })
        #expect(r.lines.contains { $0.contains("full rewrite breaks the signature") })
    }

    @Test("Q4 encryption is preserved",
          .enabled(if: corpus, "corpus missing: run tools/make_corpus.sh"),
          .enabled(if: haveQpdf, "qpdf missing: brew install qpdf"))
    func q4() async {
        let r = await Q4Encryption.run()
        r.printOut()
        #expect(r.verdict == .PASS, "\(r.problems)")
    }

    @Test("open() table and variant probe", .enabled(if: corpus, "corpus missing: run tools/make_corpus.sh"))
    func openAndVariant() async {
        let o = await OpenTable.run()
        o.printOut()
        #expect(o.verdict != .FAIL)
        let v = await VariantProbe.run()
        v.printOut()
        #expect(v.verdict != .FAIL)
    }
}

/// Files the user supplies by hand (testpdfs/manual). Always SKIP when absent.
@Suite struct ManualFiles {
    static func manual(_ name: String) -> URL { Paths.manual.appendingPathComponent(name) }
    static func has(_ name: String) -> Bool { FileManager.default.fileExists(atPath: manual(name).path) }

    @Test("Adobe.APS file is reported as unsupported security",
          .enabled(if: has("adobe_aps.pdf"), "testpdfs/manual/adobe_aps.pdf not supplied (see testpdfs/manual/README.md)"))
    func adobeAPS() async {
        let rows = await OpenTable.rows()
        let row = rows.first { $0.file == "adobe_aps.pdf" }
        #expect(row?.noPassword == .unsupportedSecurity(filter: "Adobe.APS"))
    }

    @Test("Real dynamic XFA form is detected as xfaFull",
          .enabled(if: has("xfa_dynamic.pdf"), "testpdfs/manual/xfa_dynamic.pdf not supplied (see testpdfs/manual/README.md)"))
    func dynamicXFA() async {
        let rows = await OpenTable.rows()
        #expect(rows.first { $0.file == "xfa_dynamic.pdf" }?.formType == .xfaFull)
    }

    @Test("Real certificate-encrypted file is reported as Adobe.PubSec",
          .enabled(if: has("pubsec_real.pdf"), "testpdfs/manual/pubsec_real.pdf not supplied (see testpdfs/manual/README.md)"))
    func pubSec() async {
        let rows = await OpenTable.rows()
        #expect(rows.first { $0.file == "pubsec_real.pdf" }?.noPassword == .unsupportedSecurity(filter: "Adobe.PubSec"))
    }

    @Test("Scanned PDF renders", .enabled(if: has("scanned.pdf"), "testpdfs/manual/scanned.pdf not supplied (see testpdfs/manual/README.md)"))
    func scanned() async {
        let rows = await OpenTable.rows()
        #expect(rows.first { $0.file == "scanned.pdf" }?.noPassword == .ok)
    }
}
