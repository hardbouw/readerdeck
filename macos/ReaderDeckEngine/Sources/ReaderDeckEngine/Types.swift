import CoreGraphics
import Foundation

/// Result of `PdfEngine.open`. Mapped from FPDF_GetLastError().
public enum OpenResult: Sendable, Equatable {
    case ok
    /// FPDF_ERR_PASSWORD and no password was given.
    case passwordRequired
    /// FPDF_ERR_PASSWORD and a password was given.
    case wrongPassword
    /// FPDF_ERR_SECURITY (e.g. Adobe.APS / Adobe.PubSec). `filter` comes
    /// from the raw /Encrypt dictionary so the caller can hand the file to
    /// another application.
    case unsupportedSecurity(filter: String?)
    /// FPDF_ERR_FORMAT: not a PDF, or damaged beyond PDFium's repair.
    case corrupt
    /// FPDF_ERR_FILE / FPDF_ERR_UNKNOWN / anything else, with the raw code.
    case other(code: UInt)

    public var label: String {
        switch self {
        case .ok: "ok"
        case .passwordRequired: "passwordRequired"
        case .wrongPassword: "wrongPassword"
        case .unsupportedSecurity(let f): "unsupportedSecurity(\(f ?? "?"))"
        case .corrupt: "corrupt"
        case .other(let c): "other(\(c))"
        }
    }
}

public enum FormType: String, Sendable {
    case none, acroForm, xfaFull, xfaForeground
}

public enum FieldType: String, Sendable {
    case unknown, pushButton, checkBox, radioButton, comboBox, listBox, text, signature
    // XFA-only types reported by XFA builds
    case xfa

    init(pdfium: Int32) {
        switch pdfium {
        case 1: self = .pushButton
        case 2: self = .checkBox
        case 3: self = .radioButton
        case 4: self = .comboBox
        case 5: self = .listBox
        case 6: self = .text
        case 7: self = .signature
        case 8...15: self = .xfa
        default: self = .unknown
        }
    }
}

/// One widget annotation of a form field (radio groups have several).
public struct FormField: Sendable, Equatable {
    public var name: String
    public var type: FieldType
    public var page: Int
    /// Widget rectangle in PDF page points (origin bottom-left).
    public var bounds: CGRect
    /// Field value (/V) as PDFium reports it.
    public var value: String
    /// Checkbox / radio: whether this widget is on; nil for other types.
    public var isChecked: Bool?
    /// Checkbox / radio: this widget's export ("on") value.
    public var exportValue: String?
    /// Combo / list box option labels.
    public var options: [String]
    public var isReadOnly: Bool
}

public enum FieldValue: Sendable, Equatable {
    case text(String)
    case checked(Bool)
    /// Radio export value, or combo/list option label.
    case select(String)
}

public enum SecurityFilter: Sendable, Equatable {
    case none, standard, adobeAPS, adobePubSec
    case other(String)

    init(name: String?) {
        switch name {
        case nil: self = .none
        case "Standard": self = .standard
        case "Adobe.APS": self = .adobeAPS
        case "Adobe.PubSec": self = .adobePubSec
        case let n?: self = .other(n)
        }
    }

    public var name: String {
        switch self {
        case .none: "none"
        case .standard: "Standard"
        case .adobeAPS: "Adobe.APS"
        case .adobePubSec: "Adobe.PubSec"
        case .other(let n): n
        }
    }
}

public struct SecurityInfo: Sendable, Equatable {
    public var filter: SecurityFilter
    public var subFilter: String?
    /// /V (algorithm) and /R (revision) from /Encrypt.
    public var v: Int?
    public var r: Int?
    /// Key length in bits (/Length, default 40 for V1).
    public var keyLengthBits: Int?
    /// Crypt filter method from /CF (V2 = RC4, AESV2 = AES-128, AESV3 = AES-256).
    public var cryptFilterMethod: String?
    /// /P from the raw dictionary.
    public var permissions: Int32?
    /// Revision as reported by PDFium (FPDF_GetSecurityHandlerRevision), -1 if none.
    public var pdfiumRevision: Int?

    public var cipherDescription: String {
        switch (filter, v, cryptFilterMethod) {
        case (.none, _, _): return "none"
        case (_, 1?, _): return "RC4-40"
        case (_, 2?, _), (_, 3?, _): return "RC4-\(keyLengthBits ?? 40)"
        case (_, 4?, "AESV2"?): return "AES-128"
        case (_, 4?, "V2"?): return "RC4-128"
        case (_, 5?, _): return "AES-256"
        default: return "\(filter.name) V\(v.map(String.init) ?? "?")"
        }
    }
}

/// Rendered page in PDFium's native layout: BGRA, 8 bits per channel,
/// row stride `bytesPerRow`. Rendered onto opaque white, so alpha is 255
/// everywhere and premultiplied == straight alpha.
public struct RenderedPage: Sendable {
    public var width: Int
    public var height: Int
    public var bytesPerRow: Int
    public var bgra: Data

    public init(width: Int, height: Int, bytesPerRow: Int, bgra: Data) {
        self.width = width; self.height = height; self.bytesPerRow = bytesPerRow; self.bgra = bgra
    }
}

public enum PdfEngineError: Error, Sendable, Equatable {
    case notOpen
    case pageOutOfRange(Int)
    case pageLoadFailed(Int)
    case fieldNotFound(String)
    case valueNotSupported(String)
    case renderFailed
    case saveFailed
}
