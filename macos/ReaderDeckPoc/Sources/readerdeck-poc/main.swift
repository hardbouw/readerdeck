import Foundation
import PocKit
import ReaderDeckEngine

// Headless PoC harness. Output is plain text; every line starts with a tag
// (Q1..Q4, OPEN, VARIANT) and each section ends with "<TAG> RESULT: <verdict>".

let usage = """
usage: readerdeck-poc <command>
  q1 | render     render corpus vs poppler, timings for the 500-page file
  q2 | forms      fill every field type, save, verify (qpdf/poppler/mupdf/fresh engine)
  q3 | signature  incremental save keeps signature, full rewrite breaks it
  q4 | encryption edits keep the encryption scheme and password
  open            open() result per corpus file
  variant-probe   JS/XFA/memory probe for the PDFium variant in THIS binary
  variants        run variant-probe in both builds (.build and .build-v8) side by side
  all             open + q1..q4 + variant-probe
  ttfp <file>     (internal) time to first page in a fresh process
"""

let args = Array(CommandLine.arguments.dropFirst())
let selfPath = URL(fileURLWithPath: CommandLine.arguments[0]).resolvingSymlinksInPath().path
print("# readerdeck-poc variant=\(PDFiumVariant.current.rawValue) pdfium=\(PDFiumVariant.loadedLibraryPath)")

@MainActor func runAll() async -> Bool {
    var verdicts: [String] = []
    for (tag, r) in [("OPEN", await OpenTable.run()), ("Q1", await Q1Render.run(childExecutable: selfPath)),
                     ("Q2", await Q2Forms.run()), ("Q3", await Q3Signature.run()),
                     ("Q4", await Q4Encryption.run()), ("VARIANT", await VariantProbe.run())] {
        r.printOut()
        verdicts.append("\(tag)=\(r.verdict.rawValue)")
    }
    print("SUMMARY variant=\(PDFiumVariant.current.rawValue) " + verdicts.joined(separator: " "))
    return true
}

var exitCode: Int32 = 0
@MainActor func emit(_ r: Report) { r.printOut(); if r.verdict == .FAIL { exitCode = 1 } }

switch args.first {
case "q1", "render": emit(await Q1Render.run(childExecutable: selfPath))
case "q2", "forms": emit(await Q2Forms.run())
case "q3", "signature": emit(await Q3Signature.run())
case "q4", "encryption": emit(await Q4Encryption.run())
case "open": emit(await OpenTable.run())
case "variant-probe": emit(await VariantProbe.run())
case "variants":
    let macos = Paths.root.appendingPathComponent("macos")
    for (variant, dir) in [("plain", ".build"), ("v8", ".build-v8")] {
        let exe = macos.appendingPathComponent("\(dir)/debug/readerdeck-poc").path
        guard FileManager.default.isExecutableFile(atPath: exe) else {
            print("VARIANT \(variant): not built; run macos/scripts/build.sh \(variant)"); exitCode = 1; continue
        }
        print(Tool.run(exe, ["variant-probe"]).output, terminator: "")
    }
case "all": _ = await runAll()
case "ttfp":
    guard args.count > 1 else { print(usage); exit(2) }
    do {
        let r = try await Q1Render.timeToFirstPage(URL(fileURLWithPath: args[1]))
        print(String(format: "TTFP open_ms=%.1f render_ms=%.1f total_ms=%.1f peak_rss_mib=%.1f", r.openMs, r.renderMs, r.totalMs, r.peakRSSMiB))
    } catch { print("TTFP error \(error)"); exitCode = 1 }
default:
    print(usage); exitCode = 2
}
exit(exitCode)
