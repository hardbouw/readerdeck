import CommonCrypto
import CoreGraphics
import Foundation
import Testing
@testable import ReaderDeckEngine

/// Repo-relative corpus location (tests never generate it themselves).
enum TestCorpus {
    static let root = URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
        .deletingLastPathComponent().deletingLastPathComponent()
    static let dir = root.appendingPathComponent("testpdfs/generated")
    static func url(_ n: String) -> URL { dir.appendingPathComponent(n) }
    static let present = FileManager.default.fileExists(atPath: url("plain_v1.7.pdf").path)
    static let userPassword = "user-pw-123"
}

let corpusMissing = "corpus missing: run tools/make_corpus.sh"

/// Fails clearly when a generated test file was saved over (e.g. by opening
/// it in the app and saving), instead of confusing form/value failures.
@Suite(.enabled(if: TestCorpus.present, Comment(rawValue: corpusMissing)))
struct CorpusIntegrityTests {
    @Test func generatedFilesMatchManifest() throws {
        let manifest = TestCorpus.dir.appendingPathComponent("MANIFEST.sha256")
        guard let text = try? String(contentsOf: manifest, encoding: .utf8) else { return }  // older corpus: no manifest
        var modified: [String] = []
        for line in text.split(separator: "\n") {
            let parts = line.split(separator: " ", maxSplits: 1)
            guard parts.count == 2 else { continue }
            let name = parts[1].trimmingCharacters(in: .whitespaces)
            guard let data = try? Data(contentsOf: TestCorpus.url(name)) else { continue }
            if sha256Hex(data) != parts[0] { modified.append(name) }
        }
        #expect(modified.isEmpty, "corpus files were modified after generation: \(modified). Delete them and run tools/make_corpus.sh")
    }

    private func sha256Hex(_ d: Data) -> String {
        // Small dependency-free SHA-256 via CommonCrypto.
        var digest = [UInt8](repeating: 0, count: 32)
        d.withUnsafeBytes { _ = CC_SHA256($0.baseAddress, CC_LONG(d.count), &digest) }
        return digest.map { String(format: "%02x", $0) }.joined()
    }
}

@Suite struct EncryptDictionaryTests {
    @Test func parsesIndirectDictionaryAndIgnoresNestedLength() {
        let pdf = """
        %PDF-1.7
        5 0 obj
        << /Filter /Standard /V 4 /R 4 /Length 128 /P -1028
           /CF << /StdCF << /AuthEvent /DocOpen /CFM /AESV2 /Length 16 >> >>
           /StmF /StdCF /StrF /StdCF /O (a\\)b) /U <00ff> /EncryptMetadata false >>
        endobj
        trailer << /Size 6 /Encrypt 5 0 R /Root 1 0 R >>
        """
        let info = EncryptDictionary.parse(Data(pdf.utf8))
        #expect(info?.filter == .standard)
        #expect(info?.v == 4)
        #expect(info?.r == 4)
        #expect(info?.keyLengthBits == 128)
        #expect(info?.cryptFilterMethod == "AESV2")
        #expect(info?.permissions == -1028)
        #expect(info?.cipherDescription == "AES-128")
    }

    @Test func directDictionaryAndDRMFilter() {
        let pdf = "trailer << /Encrypt << /Filter /Adobe.APS /SubFilter /x /V 2 >> >>"
        let info = EncryptDictionary.parse(Data(pdf.utf8))
        #expect(info?.filter == .adobeAPS)
        #expect(info?.subFilter == "x")
    }

    @Test func unencryptedAndGarbageReturnNil() {
        #expect(EncryptDictionary.parse(Data("%PDF-1.4 /EncryptMetadata false".utf8)) == nil)
        #expect(EncryptDictionary.parse(Data("/Encrypt 9 0 R".utf8)) == nil)  // dangling ref
        #expect(EncryptDictionary.parse(Data((0..<5000).map { UInt8($0 % 251) })) == nil)
    }
}

@Suite(.enabled(if: TestCorpus.present, Comment(rawValue: corpusMissing)))
struct OpenTests {
    @Test(arguments: [
        ("plain_v1.3.pdf", nil, OpenResult.ok),
        ("plain_v2.0.pdf", nil, .ok),
        ("enc_rc4_40.pdf", nil, .passwordRequired),
        ("enc_rc4_40.pdf", "nope", .wrongPassword),
        ("enc_rc4_40.pdf", TestCorpus.userPassword, .ok),
        ("enc_aes_256_r5.pdf", TestCorpus.userPassword, .ok),
        ("enc_aes_256_r6.pdf", nil, .passwordRequired),
        ("enc_aes_256_r6.pdf", "owner-pw-456", .ok),
        ("enc_owner_only.pdf", nil, .ok),
        ("enc_pubsec.pdf", nil, .unsupportedSecurity(filter: "Adobe.PubSec")),
        ("synthetic_adobe_aps.pdf", TestCorpus.userPassword, .unsupportedSecurity(filter: "Adobe.APS")),
        ("truncated.pdf", nil, .corrupt),
        ("garbage.pdf", nil, .corrupt),
    ] as [(String, String?, OpenResult)])
    func openResult(file: String, password: String?, expected: OpenResult) async {
        let e = PdfEngine()
        #expect(await e.open(url: TestCorpus.url(file), password: password) == expected)
        await e.close()
    }

    @Test func missingFileIsOther() async {
        let e = PdfEngine()
        #expect(await e.open(url: TestCorpus.url("does-not-exist.pdf")) == .other(code: 2))
    }

    @Test func securityInfoForOpenDocument() async {
        let e = PdfEngine()
        #expect(await e.open(url: TestCorpus.url("enc_aes_256_r6.pdf"), password: TestCorpus.userPassword) == .ok)
        let s = await e.securityInfo()
        #expect(s.filter == .standard)
        #expect(s.r == 6 && s.pdfiumRevision == 6)
        #expect(s.cipherDescription == "AES-256")
        await e.close()
    }

    @Test(arguments: [("form_all_types.pdf", FormType.acroForm), ("formless.pdf", .none),
                      ("xfa_full_synthetic.pdf", .xfaFull), ("xfa_foreground_synthetic.pdf", .xfaForeground)])
    func formType(file: String, expected: FormType) async {
        let e = PdfEngine()
        _ = await e.open(url: TestCorpus.url(file))
        #expect(await e.formType() == expected)
        await e.close()
    }
}

@Suite(.enabled(if: TestCorpus.present, Comment(rawValue: corpusMissing)))
struct RenderTests {
    @Test func renderSizeAndScale() async throws {
        let e = PdfEngine()
        #expect(await e.open(url: TestCorpus.url("plain_v1.7.pdf")) == .ok)
        #expect(await e.pageCount == 5)
        let size = try await e.pageSize(0)
        #expect(abs(size.width - 595.28) < 0.1)
        let p1 = try await e.renderPage(0, widthPx: 300, heightPx: 400)
        let p2 = try await e.renderPage(0, widthPx: 300, heightPx: 400, scale: 2)
        #expect(p1.width == 300 && p1.height == 400 && p1.bgra.count == 300 * 400 * 4)
        #expect(p2.width == 600 && p2.height == 800)
        // not blank: some dark pixels
        #expect(p1.bgra.contains { $0 < 64 })
        let img = try #require(p1.makeCGImage())
        #expect(img.width == 300 && img.colorSpace?.name == CGColorSpace.sRGB)
        await #expect(throws: PdfEngineError.pageOutOfRange(9)) { try await e.renderPage(9, widthPx: 10, heightPx: 10) }
        await e.close()
    }

    /// Many engines rendering at once from concurrent tasks: all PDFium calls
    /// must be serialised on the single PDFium executor (would crash otherwise).
    @Test func concurrentEnginesAreSerialised() async throws {
        try await withThrowingTaskGroup(of: Int.self) { group in
            for i in 0..<16 {
                group.addTask {
                    let e = PdfEngine()
                    _ = await e.open(url: TestCorpus.url(i % 2 == 0 ? "plain_v1.4.pdf" : "large_500p.pdf"))
                    let p = try await e.renderPage(i % 5, widthPx: 200, heightPx: 280)
                    await e.close()
                    return p.width
                }
            }
            for try await w in group { #expect(w == 200) }
        }
    }
}

@Suite(.enabled(if: TestCorpus.present, Comment(rawValue: corpusMissing)))
struct FormTests {
    @Test func listFieldsAllTypes() async throws {
        let e = PdfEngine()
        _ = await e.open(url: TestCorpus.url("form_all_types.pdf"))
        let fields = try await e.listFormFields(page: 0)
        let types = Dictionary(fields.map { ($0.name, $0.type) }, uniquingKeysWith: { a, _ in a })
        #expect(types == ["name": .text, "notes": .text, "agree": .checkBox, "size": .radioButton,
                          "country": .comboBox, "colours": .listBox, "date": .text])
        #expect(fields.filter { $0.name == "size" }.compactMap(\.exportValue).sorted() == ["large", "medium", "small"])
        #expect(fields.first { $0.name == "country" }?.options == ["South Africa", "Netherlands", "Japan"])
        await e.close()
    }

    @Test func setSaveReopen() async throws {
        let e = PdfEngine()
        _ = await e.open(url: TestCorpus.url("form_all_types.pdf"))
        try await e.setFieldValue("name", .text("Ünïcødé 名前"))
        try await e.setFieldValue("agree", .checked(true))
        try await e.setFieldValue("size", .select("large"))
        try await e.setFieldValue("country", .select("Netherlands"))
        await #expect(throws: PdfEngineError.fieldNotFound("nope")) { try await e.setFieldValue("nope", .text("x")) }
        let data = try await e.saveData(incremental: true)
        await e.close()

        let f = PdfEngine()
        #expect(await f.open(data: data) == .ok)
        let fields = try await f.listAllFormFields()
        #expect(fields.first { $0.name == "name" }?.value == "Ünïcødé 名前")
        #expect(fields.first { $0.name == "agree" }?.isChecked == true)
        #expect(fields.first { $0.name == "size" && $0.exportValue == "large" }?.isChecked == true)
        #expect(fields.first { $0.name == "country" }?.value == "Netherlands")
        await f.close()
    }

    @Test func javaScriptRunsOnlyWithV8() async throws {
        let e = PdfEngine()
        _ = await e.open(url: TestCorpus.url("form_js.pdf"))
        try await e.setFieldValue("a", .text("2"))
        try await e.setFieldValue("b", .text("40"))
        let total = try await e.listAllFormFields().first { $0.name == "total" }?.value
        await e.close()
        switch PDFiumVariant.current {
        case .v8: #expect(total == "42")
        case .plain: #expect(total == "")
        }
    }
}
