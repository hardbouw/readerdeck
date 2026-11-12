import Foundation
import ReaderDeckEngine

/// Q4: open an encrypted file, edit, save; the output must keep the same
/// encryption, open with the same password, and not without it.
public enum Q4Encryption {
    public static let files = ["enc_rc4_40.pdf", "enc_rc4_128.pdf", "enc_aes_128.pdf",
                               "enc_aes_256_r5.pdf", "enc_aes_256_r6.pdf", "enc_owner_only.pdf"]

    public static func run() async -> Report {
        var rep = Report(tag: "Q4")
        guard Corpus.isGenerated else { rep.skip("corpus missing: run tools/make_corpus.sh"); return rep }
        guard let qpdf = Tool.find("qpdf") else { rep.skip("qpdf missing (brew install qpdf)"); return rep }
        let pws = Corpus.passwords()
        for name in files {
            let src = Paths.gen(name)
            guard FileManager.default.fileExists(atPath: src.path), let entry = pws[name] else { rep.skip("\(name) missing"); continue }
            let pw = (entry.user?.isEmpty == false) ? entry.user : nil
            for incremental in [false, true] {
                let mode = incremental ? "incremental" : "full"
                let outURL = Paths.out.appendingPathComponent("q4_\(mode)_\(name)")
                do {
                    let e = PdfEngine()
                    let r = await e.open(url: src, password: pw)
                    guard r == .ok else { rep.fail("\(name): open with password -> \(r.label)"); continue }
                    let value = "Q4 edited (\(mode))"
                    try await e.setFieldValue("note", .text(value))
                    try await e.save(to: outURL, incremental: incremental)
                    await e.close()

                    let before = encryption(qpdf, src, pw ?? entry.owner)
                    let after = encryption(qpdf, outURL, pw ?? entry.owner)
                    let same = before == after && after.encrypted
                    // qpdf --requires-password: 0 = password needed, 2 = not encrypted,
                    // 3 = encrypted but opens without a password. Must match the source.
                    let req = Tool.run(qpdf, ["--requires-password", outURL.path]).status
                    let wantReq = Tool.run(qpdf, ["--requires-password", src.path]).status

                    let f1 = PdfEngine()
                    let noPw = await f1.open(url: outURL, password: nil)
                    await f1.close()
                    let f2 = PdfEngine()
                    let withPw = await f2.open(url: outURL, password: pw)
                    let readBack = (try? await f2.listAllFormFields())?.first { $0.name == "note" }?.value
                    await f2.close()

                    let wantNoPw: OpenResult = pw == nil ? .ok : .passwordRequired
                    let ok = same && req == wantReq && noPw == wantNoPw && withPw == .ok && readBack == value
                    rep.log("file=\(name) save=\(mode) before=[\(before)] after=[\(after)] same_scheme=\(same) qpdf_requires_password_exit=\(req) open_nopw=\(noPw.label) open_pw=\(withPw.label) readback_ok=\(readBack == value) => \(ok ? "OK" : "FAIL")")
                    if !ok { rep.fail("\(name) (\(mode)): encryption not preserved as required") }
                } catch {
                    rep.fail("\(name) (\(mode)): \(error)")
                }
            }
        }
        return rep
    }

    public struct Encryption: Equatable, CustomStringConvertible, Sendable {
        public var encrypted: Bool
        public var R: String, P: String, streamMethod: String, stringMethod: String
        public var description: String { encrypted ? "R=\(R) P=\(P) stream=\(streamMethod) string=\(stringMethod)" : "not encrypted" }
    }

    /// Parses `qpdf --show-encryption`.
    public static func encryption(_ qpdf: String, _ url: URL, _ pw: String?) -> Encryption {
        var args = ["--show-encryption", url.path]
        if let pw { args.insert("--password=\(pw)", at: 0) }
        let out = Tool.run(qpdf, args).output
        func val(_ key: String) -> String {
            out.split(separator: "\n").first { $0.hasPrefix(key) }
                .map { String($0.dropFirst(key.count)).trimmingCharacters(in: .whitespaces) } ?? "?"
        }
        if out.contains("File is not encrypted") { return Encryption(encrypted: false, R: "", P: "", streamMethod: "", stringMethod: "") }
        return Encryption(encrypted: true, R: val("R = "), P: val("P = "),
                          streamMethod: val("stream encryption method:"), stringMethod: val("string encryption method:"))
    }
}
