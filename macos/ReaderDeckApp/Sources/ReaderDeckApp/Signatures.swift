import AppKit
import ImageIO
import Observation
import SwiftUI
import UniformTypeIdentifiers

/// A saved signature: a transparent PNG in
/// ~/Library/Application Support/ReaderDeck/Signatures/.
struct Signature: Identifiable, Hashable {
    let id: String
    let url: URL

    var image: NSImage? { NSImage(contentsOf: url) }

    var cgImage: CGImage? {
        guard let src = CGImageSourceCreateWithURL(url as CFURL, nil) else { return nil }
        return CGImageSourceCreateImageAtIndex(src, 0, nil)
    }

    /// BGRA bytes with straight (non-premultiplied) alpha, as PDFium expects.
    func straightBGRA() -> (bytes: Data, width: Int, height: Int)? {
        guard let src = CGImageSourceCreateWithURL(url as CFURL, nil),
              let img = CGImageSourceCreateImageAtIndex(src, 0, nil) else { return nil }
        let w = img.width, h = img.height
        var buf = [UInt8](repeating: 0, count: w * h * 4)
        let ok = buf.withUnsafeMutableBytes { raw -> Bool in
            guard let ctx = CGContext(data: raw.baseAddress, width: w, height: h, bitsPerComponent: 8, bytesPerRow: w * 4,
                                      space: CGColorSpace(name: CGColorSpace.sRGB)!,
                                      bitmapInfo: CGImageAlphaInfo.premultipliedFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue)
            else { return false }
            ctx.draw(img, in: CGRect(x: 0, y: 0, width: w, height: h))
            return true
        }
        guard ok else { return nil }
        // un-premultiply
        for i in stride(from: 0, to: buf.count, by: 4) {
            let a = Int(buf[i + 3])
            if a > 0 && a < 255 {
                for c in 0..<3 { buf[i + c] = UInt8(min(255, (Int(buf[i + c]) * 255 + a / 2) / a)) }
            }
        }
        return (Data(buf), w, h)
    }
}

@MainActor
@Observable
final class SignatureStore {
    private(set) var signatures: [Signature] = []
    var selectedID: String?

    var selected: Signature? { signatures.first { $0.id == selectedID } ?? signatures.first }

    let directory: URL = {
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
        return base.appendingPathComponent("ReaderDeck/Signatures", isDirectory: true)
    }()

    init() { reload() }

    func reload() {
        try? FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        let files = (try? FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: [.creationDateKey])) ?? []
        signatures = files.filter { $0.pathExtension == "png" }
            .sorted { $0.lastPathComponent < $1.lastPathComponent }
            .map { Signature(id: $0.deletingPathExtension().lastPathComponent, url: $0) }
        if selectedID == nil || !signatures.contains(where: { $0.id == selectedID }) { selectedID = signatures.first?.id }
    }

    /// Saves a CGImage (transparent background) as a new signature.
    @discardableResult
    func add(_ image: CGImage) -> Signature? {
        let id = "\(Int(Date().timeIntervalSince1970 * 1000))"
        let url = directory.appendingPathComponent("\(id).png")
        guard let dest = CGImageDestinationCreateWithURL(url as CFURL, UTType.png.identifier as CFString, 1, nil) else { return nil }
        CGImageDestinationAddImage(dest, image, nil)
        guard CGImageDestinationFinalize(dest) else { return nil }
        reload()
        selectedID = id
        return signatures.first { $0.id == id }
    }

    func delete(_ sig: Signature) {
        try? FileManager.default.removeItem(at: sig.url)
        reload()
    }
}

// MARK: - Rendering helpers

enum SignatureRender {
    /// Renders typed text in a script font onto a transparent image, trimmed.
    static func typed(_ text: String, fontName: String, size: CGFloat = 96) -> CGImage? {
        let font = NSFont(name: fontName, size: size) ?? NSFont.systemFont(ofSize: size)
        let attr = NSAttributedString(string: text, attributes: [.font: font, .foregroundColor: NSColor.black])
        let bounds = attr.boundingRect(with: CGSize(width: 10_000, height: 1000), options: [.usesLineFragmentOrigin, .usesFontLeading])
        let w = Int(bounds.width + 40), h = Int(bounds.height + 40)
        guard w > 0, h > 0, let ctx = transparentContext(w, h) else { return nil }
        let gc = NSGraphicsContext(cgContext: ctx, flipped: false)
        NSGraphicsContext.saveGraphicsState()
        NSGraphicsContext.current = gc
        attr.draw(at: CGPoint(x: 20, y: 20 - bounds.minY))
        NSGraphicsContext.restoreGraphicsState()
        return ctx.makeImage().flatMap(trim)
    }

    /// Renders strokes (view coordinates, flipped) onto a transparent image, trimmed.
    static func drawn(_ strokes: [[CGPoint]], canvas: CGSize, lineWidth: CGFloat = 3) -> CGImage? {
        let scale: CGFloat = 3
        let w = Int(canvas.width * scale), h = Int(canvas.height * scale)
        guard let ctx = transparentContext(w, h) else { return nil }
        ctx.setStrokeColor(NSColor.black.cgColor)
        ctx.setLineWidth(lineWidth * scale)
        ctx.setLineCap(.round)
        ctx.setLineJoin(.round)
        for s in strokes where s.count > 1 {
            ctx.beginPath()
            ctx.move(to: CGPoint(x: s[0].x * scale, y: CGFloat(h) - s[0].y * scale))
            for p in s.dropFirst() { ctx.addLine(to: CGPoint(x: p.x * scale, y: CGFloat(h) - p.y * scale)) }
            ctx.strokePath()
        }
        return ctx.makeImage().flatMap(trim)
    }

    /// Loads an image file; near-white pixels become transparent (scans of
    /// signatures on paper).
    static func uploaded(_ url: URL) -> CGImage? {
        guard let src = CGImageSourceCreateWithURL(url as CFURL, nil),
              let img = CGImageSourceCreateImageAtIndex(src, 0, nil) else { return nil }
        let w = img.width, h = img.height
        guard let ctx = transparentContext(w, h), let data = ctx.data else { return nil }
        ctx.draw(img, in: CGRect(x: 0, y: 0, width: w, height: h))
        let p = data.bindMemory(to: UInt8.self, capacity: w * h * 4)
        for i in stride(from: 0, to: w * h * 4, by: 4) where p[i] > 235 && p[i + 1] > 235 && p[i + 2] > 235 {
            p[i] = 0; p[i + 1] = 0; p[i + 2] = 0; p[i + 3] = 0
        }
        return ctx.makeImage().flatMap(trim)
    }

    static func transparentContext(_ w: Int, _ h: Int) -> CGContext? {
        CGContext(data: nil, width: w, height: h, bitsPerComponent: 8, bytesPerRow: w * 4,
                  space: CGColorSpace(name: CGColorSpace.sRGB)!,
                  bitmapInfo: CGImageAlphaInfo.premultipliedFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue)
    }

    /// Crops to the non-transparent bounding box (plus a small margin).
    static func trim(_ img: CGImage) -> CGImage? {
        let w = img.width, h = img.height
        guard let ctx = transparentContext(w, h), let data = ctx.data else { return img }
        ctx.draw(img, in: CGRect(x: 0, y: 0, width: w, height: h))
        let p = data.bindMemory(to: UInt8.self, capacity: w * h * 4)
        var minX = w, minY = h, maxX = -1, maxY = -1
        for y in 0..<h { for x in 0..<w where p[(y * w + x) * 4 + 3] > 8 {
            minX = min(minX, x); maxX = max(maxX, x); minY = min(minY, y); maxY = max(maxY, y)
        } }
        guard maxX >= minX, maxY >= minY else { return nil }
        let m = 6
        let r = CGRect(x: max(0, minX - m), y: max(0, minY - m), width: min(w, maxX + m + 1) - max(0, minX - m),
                       height: min(h, maxY + m + 1) - max(0, minY - m))
        return ctx.makeImage()?.cropping(to: r)
    }

    static let scriptFonts = ["Snell Roundhand", "Zapfino", "Bradley Hand", "Noteworthy", "Savoye LET", "Apple Chancery"]
        .filter { NSFont(name: $0, size: 12) != nil }
}

// MARK: - Editor UI

struct SignatureManager: View {
    @Bindable var store: SignatureStore
    @Environment(\.dismiss) private var dismiss
    @State private var mode = 0
    @State private var typed = ""
    @State private var font = SignatureRender.scriptFonts.first ?? "Helvetica"
    @State private var strokes: [[CGPoint]] = []
    @State private var error: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Signatures").font(.title2.bold())
            if store.signatures.isEmpty {
                Text("No saved signatures yet.").foregroundStyle(.secondary)
            } else {
                ScrollView(.horizontal) {
                    HStack {
                        ForEach(store.signatures) { sig in
                            VStack {
                                if let img = sig.image {
                                    Image(nsImage: img).resizable().scaledToFit().frame(width: 140, height: 50)
                                }
                                HStack {
                                    Button(store.selectedID == sig.id ? "Selected" : "Use") { store.selectedID = sig.id }
                                        .disabled(store.selectedID == sig.id)
                                    Button(role: .destructive) { store.delete(sig) } label: { Image(systemName: "trash") }
                                }
                            }
                            .padding(8)
                            .background(RoundedRectangle(cornerRadius: 8).stroke(store.selectedID == sig.id ? Color.accentColor : .secondary.opacity(0.3)))
                        }
                    }
                }
            }
            Divider()
            Text("New signature").font(.headline)
            Picker("", selection: $mode) {
                Text("Draw").tag(0); Text("Type").tag(1); Text("Image").tag(2)
            }
            .pickerStyle(.segmented)
            .labelsHidden()
            Group {
                switch mode {
                case 0:
                    DrawPad(strokes: $strokes).frame(height: 160)
                        .background(Color.white).border(.secondary.opacity(0.4))
                    HStack {
                        Button("Clear") { strokes = [] }
                        Spacer()
                        Button("Save drawn signature") {
                            if let img = SignatureRender.drawn(strokes, canvas: CGSize(width: 480, height: 160)) {
                                store.add(img); strokes = []
                            } else { error = "Draw something first." }
                        }.keyboardShortcut(.defaultAction)
                    }
                case 1:
                    TextField("Your name", text: $typed).textFieldStyle(.roundedBorder)
                    Picker("Font", selection: $font) {
                        ForEach(SignatureRender.scriptFonts, id: \.self) { Text($0).font(.custom($0, size: 16)).tag($0) }
                    }
                    Text(typed.isEmpty ? "Preview" : typed).font(.custom(font, size: 40)).frame(height: 70)
                    HStack {
                        Spacer()
                        Button("Save typed signature") {
                            if let img = SignatureRender.typed(typed, fontName: font) { store.add(img); typed = "" }
                        }.disabled(typed.isEmpty)
                    }
                default:
                    Text("Choose a PNG/JPEG of your signature. White background is made transparent.")
                        .foregroundStyle(.secondary)
                    Button("Choose image…") {
                        let panel = NSOpenPanel()
                        panel.allowedContentTypes = [.png, .jpeg, .tiff, .heic]
                        if panel.runModal() == .OK, let url = panel.url {
                            if let img = SignatureRender.uploaded(url) { store.add(img) } else { error = "Could not read that image." }
                        }
                    }
                }
            }
            if let error { Text(error).foregroundStyle(.red) }
            HStack { Spacer(); Button("Done") { dismiss() } }
        }
        .padding(20)
        .frame(width: 540)
    }
}

/// Mouse drawing pad (flipped coordinates).
struct DrawPad: NSViewRepresentable {
    @Binding var strokes: [[CGPoint]]
    func makeNSView(context: Context) -> PadView { PadView(binding: $strokes) }
    func updateNSView(_ v: PadView, context: Context) { v.strokes = strokes; v.needsDisplay = true }

    final class PadView: NSView {
        var binding: Binding<[[CGPoint]]>
        var strokes: [[CGPoint]] = []
        init(binding: Binding<[[CGPoint]]>) { self.binding = binding; super.init(frame: .zero) }
        required init?(coder: NSCoder) { fatalError() }
        override var isFlipped: Bool { true }
        override func mouseDown(with e: NSEvent) { strokes.append([convert(e.locationInWindow, from: nil)]); needsDisplay = true }
        override func mouseDragged(with e: NSEvent) {
            strokes[strokes.count - 1].append(convert(e.locationInWindow, from: nil)); needsDisplay = true
        }
        override func mouseUp(with e: NSEvent) { binding.wrappedValue = strokes }
        override func draw(_ r: NSRect) {
            NSColor.white.setFill(); bounds.fill()
            NSColor.black.setStroke()
            for s in strokes where s.count > 1 {
                let p = NSBezierPath(); p.lineWidth = 3; p.lineCapStyle = .round; p.lineJoinStyle = .round
                p.move(to: s[0]); s.dropFirst().forEach { p.line(to: $0) }; p.stroke()
            }
        }
    }
}
