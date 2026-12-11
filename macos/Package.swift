// swift-tools-version: 6.0
// ReaderDeck macOS: PDFium engine library + headless PoC harness.
//
// PDFium variant is chosen at BUILD time via PDFIUM_VARIANT (plain | v8),
// with a separate --build-path per variant so both can coexist:
//   swift build                                         -> .build      (plain)
//   PDFIUM_VARIANT=v8 swift build --build-path .build-v8 -> .build-v8  (V8+XFA)
// Both dylibs share the install name @rpath/libpdfium.dylib; the rpath baked
// in here points at the chosen variant, so `swift run` / `swift test` need no
// DYLD_* environment variables. Run macos/scripts/fetch-pdfium.sh first.
import Foundation
import PackageDescription

let macosDir = URL(fileURLWithPath: #filePath).deletingLastPathComponent().path
let variant = ProcessInfo.processInfo.environment["PDFIUM_VARIANT"] ?? "plain"
precondition(["plain", "v8"].contains(variant), "PDFIUM_VARIANT must be plain or v8")
let pdfiumLib = "\(macosDir)/ThirdParty/pdfium-\(variant)/lib"

let linkPDFium: [LinkerSetting] = [
    .unsafeFlags(["-L\(pdfiumLib)", "-Xlinker", "-rpath", "-Xlinker", pdfiumLib])
]
let strict: [SwiftSetting] = [.swiftLanguageMode(.v6)]

let package = Package(
    name: "ReaderDeck",
    platforms: [.macOS(.v15)],
    products: [
        .library(name: "ReaderDeckEngine", targets: ["ReaderDeckEngine"]),
        .executable(name: "readerdeck-poc", targets: ["readerdeck-poc"]),
        .executable(name: "ReaderDeck", targets: ["ReaderDeck"]),
    ],
    targets: [
        .systemLibrary(name: "CPDFium", path: "ReaderDeckEngine/CPDFium"),
        .target(
            name: "ReaderDeckEngine",
            dependencies: ["CPDFium"],
            path: "ReaderDeckEngine/Sources/ReaderDeckEngine",
            swiftSettings: strict,
            // propagates to every product/test bundle that links the engine
            linkerSettings: linkPDFium),
        .testTarget(
            name: "ReaderDeckEngineTests",
            dependencies: ["ReaderDeckEngine"],
            path: "ReaderDeckEngine/Tests/ReaderDeckEngineTests",
            swiftSettings: strict),
        .target(
            name: "PocKit",
            dependencies: ["ReaderDeckEngine"],
            path: "ReaderDeckPoc/Sources/PocKit",
            swiftSettings: strict),
        .executableTarget(
            name: "readerdeck-poc",
            dependencies: ["PocKit"],
            path: "ReaderDeckPoc/Sources/readerdeck-poc",
            swiftSettings: strict),
        // The shared About page, copied in by AboutKit's `aboutkit.py sync` (don't edit it here).
        // Swift 5 mode: it is AboutKit's code, written for Swift 5.9.
        .target(
            name: "AboutKit",
            path: "ReaderDeckApp/Sources/AboutKit",
            exclude: ["embed.py", "SYNCED_FROM_ABOUTKIT"],
            swiftSettings: [.swiftLanguageMode(.v5)]),
        .executableTarget(
            name: "ReaderDeck",
            dependencies: ["ReaderDeckEngine", "AboutKit"],
            path: "ReaderDeckApp/Sources/ReaderDeckApp",
            swiftSettings: strict),
        .testTarget(
            name: "PocTests",
            dependencies: ["PocKit"],
            path: "ReaderDeckPoc/Tests/PocTests",
            swiftSettings: strict),
    ]
)
