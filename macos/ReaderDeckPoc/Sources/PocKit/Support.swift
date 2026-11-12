import CoreGraphics
import Foundation
import ImageIO
import ReaderDeckEngine

// MARK: - Report

public enum Verdict: String, Sendable { case PASS, FAIL, PARTIAL, SKIP }

/// Plain, greppable report: every line is prefixed with the question tag.
public struct Report: Sendable {
    public let tag: String
    public private(set) var lines: [String] = []
    public var verdict: Verdict = .PASS
    public var problems: [String] = []

    public init(tag: String) { self.tag = tag }

    public mutating func log(_ s: String) { lines.append(s) }

    public mutating func fail(_ s: String) {
        problems.append(s); lines.append("FAIL: \(s)")
        verdict = .FAIL
    }

    /// A known limitation: downgrades PASS to PARTIAL, never hides a FAIL.
    public mutating func partial(_ s: String) {
        problems.append(s); lines.append("PARTIAL: \(s)")
        if verdict == .PASS { verdict = .PARTIAL }
    }

    public mutating func skip(_ s: String) {
        lines.append("SKIP: \(s)")
        if verdict == .PASS && problems.isEmpty { verdict = .SKIP }
    }

    public func printOut() {
        for l in lines { print("\(tag) \(l)") }
        print("\(tag) RESULT: \(verdict.rawValue)")
    }
}

// MARK: - Paths & corpus

public enum Paths {
    /// Repository root: READERDECK_ROOT, else derived from this source file.
    public static let root: URL = {
        if let r = ProcessInfo.processInfo.environment["READERDECK_ROOT"] { return URL(fileURLWithPath: r) }
        return URL(fileURLWithPath: #filePath)  // macos/ReaderDeckPoc/Sources/PocKit/Support.swift
            .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent().deletingLastPathComponent()
    }()
    public static let generated = root.appendingPathComponent("testpdfs/generated")
    public static let manual = root.appendingPathComponent("testpdfs/manual")
    public static var out: URL {
        let variant = PDFiumVariant.current.rawValue
        let u = root.appendingPathComponent("macos/.poc-out/\(variant)")
        try? FileManager.default.createDirectory(at: u, withIntermediateDirectories: true)
        return u
    }
    public static func gen(_ name: String) -> URL { generated.appendingPathComponent(name) }
    public static let python = root.appendingPathComponent("tools/.venv/bin/python")
}

public struct PasswordEntry: Decodable, Sendable {
    public var user: String?
    public var owner: String?
    public var filter: String?
    public var cipher: String?
    public var R: Int?
}

public enum Corpus {
    public static func passwords() -> [String: PasswordEntry] {
        var all: [String: PasswordEntry] = [:]
        for dir in [Paths.generated, Paths.manual] {
            let u = dir.appendingPathComponent("passwords.json")
            if let d = try? Data(contentsOf: u), let m = try? JSONDecoder().decode([String: PasswordEntry].self, from: d) {
                all.merge(m) { a, _ in a }
            }
        }
        return all
    }

    /// All PDFs in generated/ and manual/ (sorted), excluding work files.
    public static func allFiles() -> [URL] {
        [Paths.generated, Paths.manual].flatMap { dir in
            ((try? FileManager.default.contentsOfDirectory(at: dir, includingPropertiesForKeys: nil)) ?? [])
                .filter { $0.pathExtension.lowercased() == "pdf" }
                .sorted { $0.lastPathComponent < $1.lastPathComponent }
        }
    }

    public static var isGenerated: Bool {
        FileManager.default.fileExists(atPath: Paths.gen("plain_v1.7.pdf").path)
    }
}

// MARK: - External tools

public enum Tool {
    static let searchPath = (ProcessInfo.processInfo.environment["PATH"] ?? "")
        .split(separator: ":").map(String.init) + ["/opt/homebrew/bin", "/usr/local/bin", "/usr/bin"]

    public static func find(_ name: String) -> String? {
        searchPath.map { "\($0)/\(name)" }.first { FileManager.default.isExecutableFile(atPath: $0) }
    }

    public struct Result: Sendable { public var status: Int32; public var output: String }

    /// Runs a tool synchronously; stdout+stderr merged.
    @discardableResult
    public static func run(_ exe: String, _ args: [String]) -> Result {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: exe)
        p.arguments = args
        let pipe = Pipe()
        p.standardOutput = pipe
        p.standardError = pipe
        do { try p.run() } catch { return Result(status: -1, output: "\(error)") }
        let data = pipe.fileHandleForReading.readDataToEndOfFile()
        p.waitUntilExit()
        return Result(status: p.terminationStatus, output: String(decoding: data, as: UTF8.self))
    }
}

// MARK: - Images

public struct Bitmap: Sendable {
    public var width: Int
    public var height: Int
    public var bgra: [UInt8]  // tightly packed, premultiplied, opaque pages

    public init(width: Int, height: Int, bgra: [UInt8]) { self.width = width; self.height = height; self.bgra = bgra }

    public init(_ page: RenderedPage) {
        var out = [UInt8](repeating: 0, count: page.width * page.height * 4)
        page.bgra.withUnsafeBytes { src in
            for y in 0..<page.height {
                let s = src.baseAddress! + y * page.bytesPerRow
                out.withUnsafeMutableBytes { d in
                    (d.baseAddress! + y * page.width * 4).copyMemory(from: s, byteCount: page.width * 4)
                }
            }
        }
        self.init(width: page.width, height: page.height, bgra: out)
    }

    /// Loads any ImageIO-readable file and draws it into a BGRA buffer.
    public init?(contentsOf url: URL) {
        guard let src = CGImageSourceCreateWithURL(url as CFURL, nil),
              let img = CGImageSourceCreateImageAtIndex(src, 0, nil) else { return nil }
        let w = img.width, h = img.height
        var buf = [UInt8](repeating: 255, count: w * h * 4)
        let ok = buf.withUnsafeMutableBytes { raw -> Bool in
            guard let ctx = CGContext(data: raw.baseAddress, width: w, height: h, bitsPerComponent: 8, bytesPerRow: w * 4,
                                      space: CGColorSpace(name: CGColorSpace.sRGB)!,
                                      bitmapInfo: CGImageAlphaInfo.premultipliedFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue)
            else { return false }
            ctx.setFillColor(CGColor(red: 1, green: 1, blue: 1, alpha: 1))
            ctx.fill(CGRect(x: 0, y: 0, width: w, height: h))
            ctx.draw(img, in: CGRect(x: 0, y: 0, width: w, height: h))
            return true
        }
        guard ok else { return nil }
        self.init(width: w, height: h, bgra: buf)
    }

    public func writePNG(to url: URL) throws {
        let page = RenderedPage(width: width, height: height, bytesPerRow: width * 4, bgra: Data(bgra))
        guard let img = page.makeCGImage(),
              let dest = CGImageDestinationCreateWithURL(url as CFURL, "public.png" as CFString, 1, nil)
        else { throw PocError("cannot create PNG") }
        CGImageDestinationAddImage(dest, img, nil)
        guard CGImageDestinationFinalize(dest) else { throw PocError("PNG write failed") }
    }
}

public struct PixelDiff: Sendable, CustomStringConvertible {
    /// Mean absolute difference per channel, 0...255, full resolution.
    public var meanAbs: Double
    /// % of pixels whose max channel difference exceeds 64.
    public var pctStrong: Double
    /// % of 4x4 blocks whose averaged colour differs by > 24 (ignores AA/sub-pixel noise).
    public var pctBlocks: Double

    public var description: String {
        String(format: "meanAbs=%.2f strongPx=%.2f%% blocks4x4=%.2f%%", meanAbs, pctStrong, pctBlocks)
    }
}

public enum ImageCompare {
    public static func diff(_ a: Bitmap, _ b: Bitmap, region: (x: Int, y: Int, w: Int, h: Int)? = nil) -> PixelDiff? {
        guard a.width == b.width, a.height == b.height else { return nil }
        let r = region ?? (0, 0, a.width, a.height)
        let x0 = max(0, r.x), y0 = max(0, r.y), x1 = min(a.width, r.x + r.w), y1 = min(a.height, r.y + r.h)
        guard x1 > x0, y1 > y0 else { return nil }
        var sum = 0.0, strong = 0, n = 0
        for y in y0..<y1 {
            for x in x0..<x1 {
                let i = (y * a.width + x) * 4
                var m = 0
                for c in 0..<3 {
                    let d = abs(Int(a.bgra[i + c]) - Int(b.bgra[i + c]))
                    sum += Double(d); m = max(m, d)
                }
                if m > 64 { strong += 1 }
                n += 1
            }
        }
        var blocks = 0, blockDiff = 0
        var by = y0
        while by + 4 <= y1 {
            var bx = x0
            while bx + 4 <= x1 {
                var da = [0, 0, 0], db = [0, 0, 0]
                for y in by..<by + 4 { for x in bx..<bx + 4 {
                    let i = (y * a.width + x) * 4
                    for c in 0..<3 { da[c] += Int(a.bgra[i + c]); db[c] += Int(b.bgra[i + c]) }
                } }
                if (0..<3).contains(where: { abs(da[$0] - db[$0]) / 16 > 24 }) { blockDiff += 1 }
                blocks += 1
                bx += 4
            }
            by += 4
        }
        return PixelDiff(meanAbs: sum / Double(n * 3), pctStrong: 100 * Double(strong) / Double(n),
                         pctBlocks: blocks == 0 ? 0 : 100 * Double(blockDiff) / Double(blocks))
    }
}

public struct PocError: Error, CustomStringConvertible {
    public var description: String
    public init(_ s: String) { description = s }
}

// MARK: - Measurements

public enum Measure {
    /// Peak resident set size of this process in MiB (getrusage; bytes on macOS).
    public static var peakRSSMiB: Double {
        var u = rusage()
        getrusage(RUSAGE_SELF, &u)
        return Double(u.ru_maxrss) / 1_048_576
    }

    public static func ms(_ d: Duration) -> Double {
        Double(d.components.seconds) * 1000 + Double(d.components.attoseconds) / 1e15
    }

    public static func time<T>(_ body: () async throws -> T) async rethrows -> (T, Double) {
        let clock = ContinuousClock()
        let start = clock.now
        let v = try await body()
        return (v, ms(clock.now - start))
    }
}

/// Opens with the corpus password (user, else owner) when one is known.
public func openWithCorpusPassword(_ engine: PdfEngine, _ url: URL) async -> (OpenResult, String?) {
    let entry = Corpus.passwords()[url.lastPathComponent]
    let first = await engine.open(url: url, password: nil)
    guard first == .passwordRequired, let pw = entry?.user ?? entry?.owner else { return (first, nil) }
    return (await engine.open(url: url, password: pw), pw)
}
