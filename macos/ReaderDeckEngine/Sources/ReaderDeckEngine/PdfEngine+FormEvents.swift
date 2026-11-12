import CPDFium
import CoreGraphics
import Foundation

/// Live form interaction: the UI forwards mouse and keyboard events in page
/// coordinates and PDFium's own form layer (incl. JavaScript keystroke,
/// format, validate and calculate events) does the editing. The UI then
/// re-renders the page; PDFium draws caret, selection and focus itself.
public struct FormModifiers: OptionSet, Sendable {
    public let rawValue: Int32
    public init(rawValue: Int32) { self.rawValue = rawValue }
    public static let shift = FormModifiers(rawValue: 1)
    public static let control = FormModifiers(rawValue: 2)
    public static let alt = FormModifiers(rawValue: 4)
    public static let meta = FormModifiers(rawValue: 8)
}

public enum FormKey: Int32, Sendable {
    case backspace = 0x08, tab = 0x09, enter = 0x0D, escape = 0x1B
    case end = 0x23, home = 0x24, left = 0x25, up = 0x26, right = 0x27, down = 0x28, delete = 0x2E
    case a = 0x41, c = 0x43, v = 0x56, x = 0x58, z = 0x5A
}

extension PdfEngine {
    /// Field type under `point` (page points) or nil.
    public func formField(at point: CGPoint, page index: Int) -> FieldType? {
        guard let form, let (p, _) = try? page(index, keep: true) else { return nil }
        let t = FPDFPage_HasFormFieldAtPoint(form, p, point.x, point.y)
        return t >= 0 ? FieldType(pdfium: t) : nil
    }

    public var hasFocusedField: Bool {
        guard let form else { return false }
        var pageIndex: Int32 = -1
        var annot: FPDF_ANNOTATION?
        guard FORM_GetFocusedAnnot(form, &pageIndex, &annot) != 0, let annot else { return false }
        FPDFPage_CloseAnnot(annot)
        return true
    }

    /// Returns true when PDFium handled the event.
    @discardableResult
    public func formMouse(_ kind: MouseKind, page index: Int, at point: CGPoint, modifiers: FormModifiers = []) -> Bool {
        guard let form, let (p, _) = try? page(index, keep: true) else { return false }
        switch kind {
        case .move: return FORM_OnMouseMove(form, p, modifiers.rawValue, point.x, point.y) != 0
        case .down: return FORM_OnLButtonDown(form, p, modifiers.rawValue, point.x, point.y) != 0
        case .up: return FORM_OnLButtonUp(form, p, modifiers.rawValue, point.x, point.y) != 0
        case .doubleClick: return FORM_OnLButtonDoubleClick(form, p, modifiers.rawValue, point.x, point.y) != 0
        }
    }

    public enum MouseKind: Sendable { case move, down, up, doubleClick }

    @discardableResult
    public func formKey(_ key: FormKey, page index: Int, modifiers: FormModifiers = []) -> Bool {
        guard let form, let (p, _) = try? page(index, keep: true) else { return false }
        var handled = FORM_OnKeyDown(form, p, key.rawValue, modifiers.rawValue) != 0
        // PDFium's edit controls process Backspace and Enter as characters
        // (FORM_OnChar), not as key-down events.
        if !handled && (key == .backspace || key == .enter) {
            handled = FORM_OnChar(form, p, key.rawValue, modifiers.rawValue) != 0
        }
        FORM_OnKeyUp(form, p, key.rawValue, modifiers.rawValue)
        return handled
    }

    /// Types text into the focused field, one UTF-16 unit at a time.
    @discardableResult
    public func formType(_ text: String, page index: Int) -> Bool {
        guard let form, let (p, _) = try? page(index, keep: true) else { return false }
        var handled = false
        for unit in text.utf16 { handled = FORM_OnChar(form, p, Int32(unit), 0) != 0 || handled }
        return handled
    }

    public func formSelectedText() -> String {
        guard let form, let (p, _) = try? page(focusedPage ?? 0, keep: true) else { return "" }
        return pdfString { FORM_GetSelectedText(form, p, $0, $1) } ?? ""
    }

    /// Page index of the focused widget, if any.
    public var focusedPage: Int? {
        guard let form else { return nil }
        var pageIndex: Int32 = -1
        var annot: FPDF_ANNOTATION?
        guard FORM_GetFocusedAnnot(form, &pageIndex, &annot) != 0, let annot else { return nil }
        FPDFPage_CloseAnnot(annot)
        return pageIndex >= 0 ? Int(pageIndex) : nil
    }

    public func killFormFocus() {
        if let form { FORM_ForceToKillFocus(form) }
    }

    public func formUndo(page index: Int) -> Bool {
        guard let form, let (p, _) = try? page(index, keep: true), FORM_CanUndo(form, p) != 0 else { return false }
        return FORM_Undo(form, p) != 0
    }

    /// Acrobat-style tint on fillable fields (nil = off).
    public func setFieldHighlight(_ color: RGBA?) {
        guard let form else { return }
        if let c = color {
            FPDF_SetFormFieldHighlightColor(form, 0, UInt(c.r) << 16 | UInt(c.g) << 8 | UInt(c.b))
            FPDF_SetFormFieldHighlightAlpha(form, c.a)
        } else {
            FPDF_SetFormFieldHighlightAlpha(form, 0)
        }
    }

    // MARK: coordinates

    /// Converts a point in a page laid out at `sizePx` (origin top-left) to
    /// page points, honouring page rotation.
    public func pagePoint(page index: Int, sizePx: CGSize, device: CGPoint) -> CGPoint? {
        guard let (p, temp) = try? page(index, keep: false) else { return nil }
        defer { if temp { closeLoadedPage(p) } }
        var x = 0.0, y = 0.0
        guard FPDF_DeviceToPage(p, 0, 0, Int32(sizePx.width), Int32(sizePx.height), 0,
                                Int32(device.x.rounded()), Int32(device.y.rounded()), &x, &y) != 0 else { return nil }
        return CGPoint(x: x, y: y)
    }

    /// Converts a rect in page points to device pixels (origin top-left).
    public func deviceRect(page index: Int, sizePx: CGSize, rect: CGRect) -> CGRect? {
        guard let (p, temp) = try? page(index, keep: false) else { return nil }
        defer { if temp { closeLoadedPage(p) } }
        var x1: Int32 = 0, y1: Int32 = 0, x2: Int32 = 0, y2: Int32 = 0
        let w = Int32(sizePx.width), h = Int32(sizePx.height)
        guard FPDF_PageToDevice(p, 0, 0, w, h, 0, rect.minX, rect.minY, &x1, &y1) != 0,
              FPDF_PageToDevice(p, 0, 0, w, h, 0, rect.maxX, rect.maxY, &x2, &y2) != 0 else { return nil }
        return CGRect(x: CGFloat(min(x1, x2)), y: CGFloat(min(y1, y2)), width: CGFloat(abs(x2 - x1)), height: CGFloat(abs(y2 - y1)))
    }
}
