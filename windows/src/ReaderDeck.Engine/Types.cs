// Engine value types: same shapes as android Types.kt / macOS Types.swift.
namespace ReaderDeck.Engine;

/// <summary>Rectangle in PDF page points, origin bottom-left (Top &gt; Bottom).</summary>
public readonly record struct PdfRect(double Left, double Bottom, double Right, double Top)
{
    public double Width => Right - Left;
    public double Height => Top - Bottom;
    public double CenterX => (Left + Right) / 2;
    public double CenterY => (Bottom + Top) / 2;
    public PdfPoint Center => new(CenterX, CenterY);
    public bool Contains(PdfPoint p) => p.X >= Left && p.X <= Right && p.Y >= Bottom && p.Y <= Top;
    public static PdfRect FromCorners(double x1, double y1, double x2, double y2) =>
        new(Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2));
}

/// <summary>Point in PDF page points.</summary>
public readonly record struct PdfPoint(double X, double Y);

/// <summary>Page size in points (rotation applied).</summary>
public readonly record struct PdfSize(double Width, double Height);

/// <summary>Device rectangle in pixels, origin top-left.</summary>
public readonly record struct DeviceRect(double Left, double Top, double Right, double Bottom)
{
    public double Width => Right - Left;
    public double Height => Bottom - Top;
}

/// <summary>Outcome of opening a document (same cases as macOS / Android).</summary>
public abstract record OpenResult
{
    public sealed record Ok : OpenResult;
    public sealed record PasswordRequired : OpenResult;
    public sealed record WrongPassword : OpenResult;
    public sealed record UnsupportedSecurity(string? Filter) : OpenResult;
    public sealed record Corrupt : OpenResult;
    public sealed record Other(long Code) : OpenResult;

    public static readonly OpenResult OkResult = new Ok();

    public bool IsOk => this is Ok;

    public string Label => this switch
    {
        Ok => "ok",
        PasswordRequired => "passwordRequired",
        WrongPassword => "wrongPassword",
        UnsupportedSecurity u => $"unsupportedSecurity({u.Filter ?? "?"})",
        Corrupt => "corrupt",
        Other o => $"other({o.Code})",
        _ => "?",
    };
}

public enum FormType { None, AcroForm, XfaFull, XfaForeground }

public enum FieldType
{
    Unknown, PushButton, CheckBox, RadioButton, ComboBox, ListBox, Text, Signature, Xfa,
}

public static class FieldTypes
{
    public static FieldType Of(int pdfium) => pdfium switch
    {
        1 => FieldType.PushButton, 2 => FieldType.CheckBox, 3 => FieldType.RadioButton, 4 => FieldType.ComboBox,
        5 => FieldType.ListBox, 6 => FieldType.Text, 7 => FieldType.Signature,
        >= 8 and <= 15 => FieldType.Xfa, _ => FieldType.Unknown,
    };
}

/// <summary>One widget of a form field. Bounds in page points.</summary>
public sealed record FormField(
    string Name, FieldType Type, int Page, PdfRect Bounds, string Value,
    bool? IsChecked, string? ExportValue, IReadOnlyList<string> Options, bool IsReadOnly);

public abstract record FieldValue
{
    public sealed record Text(string Value) : FieldValue;
    public sealed record Checked(bool On) : FieldValue;
    /// <summary>Radio export value, or combo/list option label.</summary>
    public sealed record Select(string Option) : FieldValue;
}

public enum SecurityFilter { None, Standard, AdobeAps, AdobePubSec, Other }

public sealed record SecurityInfo(
    SecurityFilter Filter, string FilterName, string? SubFilter = null, int? V = null, int? R = null,
    int? KeyLengthBits = null, string? CryptFilterMethod = null, int? Permissions = null, int? PdfiumRevision = null)
{
    public static readonly SecurityInfo None = new(SecurityFilter.None, "none");

    public string CipherDescription => this switch
    {
        { Filter: SecurityFilter.None } => "none",
        { V: 1 } => "RC4-40",
        { V: 2 or 3 } => $"RC4-{KeyLengthBits ?? 40}",
        { V: 4, CryptFilterMethod: "AESV2" } => "AES-128",
        { V: 4, CryptFilterMethod: "V2" } => "RC4-128",
        { V: 5 } => "AES-256",
        _ => $"{FilterName} V{(V?.ToString() ?? "?")}",
    };
}

public sealed record SearchHit(int Page, int CharIndex, int CharCount, IReadOnlyList<PdfRect> Rects, string Context);

public sealed record OutlineItem(int Depth, string Title, int? PageIndex);

public sealed record AnnotationInfo(int Index, int Subtype, PdfRect Rect, string Contents)
{
    public const int SubtypeText = 1, SubtypeLink = 2, SubtypeHighlight = 9, SubtypeUnderline = 10,
        SubtypeStrikeOut = 12, SubtypeStamp = 13, SubtypeInk = 15, SubtypePopup = 16, SubtypeWidget = 20;

    public bool IsMarkup => Subtype != SubtypeWidget && Subtype != SubtypeLink && Subtype != SubtypePopup;
}

public enum MarkupKind { Highlight = 9, Underline = 10, StrikeOut = 12 }

/// <summary>Keys PDFium form fields understand (Windows virtual-key codes).</summary>
public enum FormKey { Backspace = 0x08, Tab = 0x09, Enter = 0x0D, Delete = 0x2E, Left = 0x25, Right = 0x27, Home = 0x24, End = 0x23 }

/// <summary>Mouse events for live form interaction.</summary>
public enum FormMouse { Move = 0, Down = 1, Up = 2, DoubleClick = 3 }

public sealed class PdfEngineException(string message) : Exception(message);

/// <summary>
/// A BGRA pixel buffer (Windows / WPF Bgra32 order; PDFium's native
/// FPDFBitmap_BGRA). Stride is Width * 4.
/// </summary>
public sealed class PageBitmap(int width, int height)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public int Stride => Width * 4;
    public byte[] Pixels { get; } = new byte[checked(width * height * 4)];

    /// <summary>0xAARRGGBB of one pixel.</summary>
    public uint GetPixel(int x, int y)
    {
        int i = (y * Width + x) * 4;
        return (uint)(Pixels[i + 3] << 24 | Pixels[i + 2] << 16 | Pixels[i + 1] << 8 | Pixels[i]);
    }

    public void Fill(uint argb)
    {
        for (int i = 0; i < Pixels.Length; i += 4)
        {
            Pixels[i] = (byte)argb; Pixels[i + 1] = (byte)(argb >> 8);
            Pixels[i + 2] = (byte)(argb >> 16); Pixels[i + 3] = (byte)(argb >> 24);
        }
    }
}
