import CoreGraphics
import Foundation

extension RenderedPage {
    /// Wraps the BGRA bytes in an sRGB CGImage.
    ///
    /// PDFium's FPDFBitmap_BGRA is *straight* (non-premultiplied) alpha.
    /// CoreGraphics prefers premultiplied, so any pixel with alpha < 255 is
    /// premultiplied here. Pages rendered by `renderPage` sit on opaque white
    /// (alpha 255 everywhere), in which case the bytes are used as-is.
    public func makeCGImage() -> CGImage? {
        var bytes = bgra
        bytes.withUnsafeMutableBytes { raw in
            let p = raw.bindMemory(to: UInt8.self)
            var i = 0
            while i < p.count {
                let a = UInt16(p[i + 3])
                if a != 255 {
                    p[i] = UInt8((UInt16(p[i]) * a + 127) / 255)
                    p[i + 1] = UInt8((UInt16(p[i + 1]) * a + 127) / 255)
                    p[i + 2] = UInt8((UInt16(p[i + 2]) * a + 127) / 255)
                }
                i += 4
            }
        }
        guard let provider = CGDataProvider(data: bytes as CFData),
              let space = CGColorSpace(name: CGColorSpace.sRGB) else { return nil }
        // BGRA in memory == 32-bit little-endian ARGB, alpha first.
        let info = CGBitmapInfo(rawValue: CGImageAlphaInfo.premultipliedFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue)
        return CGImage(width: width, height: height, bitsPerComponent: 8, bitsPerPixel: 32,
                       bytesPerRow: bytesPerRow, space: space, bitmapInfo: info, provider: provider,
                       decode: nil, shouldInterpolate: false, intent: .defaultIntent)
    }
}
