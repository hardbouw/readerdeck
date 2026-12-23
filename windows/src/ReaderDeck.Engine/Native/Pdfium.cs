// Raw PDFium surface (P/Invoke). The Windows counterpart of
// android/engine/src/main/jni/pdfium_jni.c and the macOS CPDFium module.
//
// Windows x64 is LLP64: C `unsigned long` (FPDF_DWORD, buffer lengths) is
// 32 bits -> uint here; size_t -> nuint. Wide strings (FPDF_WIDESTRING) are
// UTF-16LE, which is exactly a .NET string marshalled as LPWStr.
//
// NOT thread-safe: call only on PdfiumThread (see PdfiumThread.cs).
using System.Reflection;
using System.Runtime.InteropServices;

namespace ReaderDeck.Engine.Native;

[StructLayout(LayoutKind.Sequential)]
internal struct FS_RECTF { public float left, top, right, bottom; }

[StructLayout(LayoutKind.Sequential)]
internal struct FS_SIZEF { public float width, height; }

[StructLayout(LayoutKind.Sequential)]
internal struct FS_POINTF { public float x, y; }

[StructLayout(LayoutKind.Sequential)]
internal struct FS_QUADPOINTSF { public float x1, y1, x2, y2, x3, y3, x4, y4; }

/// <summary>Loads pdfium.dll (plain or V8) and answers which build it is.</summary>
public static class PdfiumLibrary
{
    private static readonly object Gate = new();
    private static IntPtr _handle;
    private static string? _path;

    /// <summary>
    /// Full path of the pdfium.dll to load. Set it before the first engine
    /// call; otherwise READERDECK_PDFIUM or pdfium.dll next to the app is used.
    /// </summary>
    public static string? Path
    {
        get => _path;
        set { lock (Gate) { if (_handle != IntPtr.Zero) throw new InvalidOperationException("PDFium already loaded"); _path = value; } }
    }

    static PdfiumLibrary() =>
        NativeLibrary.SetDllImportResolver(typeof(PdfiumLibrary).Assembly, (name, asm, search) =>
            name == Pdfium.Lib ? Handle : IntPtr.Zero);

    internal static void EnsureResolver() { /* forces the static constructor */ }

    internal static IntPtr Handle
    {
        get
        {
            lock (Gate)
            {
                if (_handle != IntPtr.Zero) return _handle;
                var explicitPath = _path ?? Environment.GetEnvironmentVariable("READERDECK_PDFIUM");
                if (!string.IsNullOrEmpty(explicitPath))
                {
                    _handle = NativeLibrary.Load(explicitPath);
                    _path = explicitPath;
                }
                else
                {
                    var local = System.IO.Path.Combine(AppContext.BaseDirectory, "pdfium.dll");
                    _handle = File.Exists(local) ? NativeLibrary.Load(local)
                        : NativeLibrary.Load("pdfium", typeof(PdfiumLibrary).Assembly, DllImportSearchPath.SafeDirectories);
                    _path = File.Exists(local) ? local : "pdfium";
                }
                return _handle;
            }
        }
    }

    /// <summary>True for the V8 (+XFA) build: it exports FPDF_GetRecommendedV8Flags.</summary>
    public static bool IsV8 => NativeLibrary.TryGetExport(Handle, "FPDF_GetRecommendedV8Flags", out _);

    /// <summary>True for XFA builds (plain PDFium exports a stub FPDF_LoadXFA, but no FPDF_BStr_Init).</summary>
    internal static bool HasXfa => NativeLibrary.TryGetExport(Handle, "FPDF_BStr_Init", out _);

    internal static IntPtr Export(string name) =>
        NativeLibrary.TryGetExport(Handle, name, out var p) ? p : IntPtr.Zero;

    public static string LoadedPath { get { _ = Handle; return _path ?? "?"; } }
}

internal static unsafe class Pdfium
{
    public const string Lib = "pdfium";

    static Pdfium() => PdfiumLibrary.EnsureResolver();

    // ------------------------------------------------------------ constants
    public const int FPDF_ANNOT = 0x01;
    public const int FPDF_PRINTING = 0x800;
    public const int FPDF_REVERSE_BYTE_ORDER = 0x10;
    public const int FPDFBitmap_BGRA = 4;
    public const uint FPDF_INCREMENTAL = 1;
    public const uint FPDF_NO_INCREMENTAL = 2;

    public const int FPDF_ERR_FILE = 2, FPDF_ERR_FORMAT = 3, FPDF_ERR_PASSWORD = 4, FPDF_ERR_SECURITY = 5;

    public const int FPDF_ANNOT_TEXT = 1, FPDF_ANNOT_LINK = 2, FPDF_ANNOT_STAMP = 13, FPDF_ANNOT_INK = 15,
        FPDF_ANNOT_POPUP = 16, FPDF_ANNOT_WIDGET = 20;
    public const int FPDF_ANNOT_FLAG_PRINT = 1 << 2;
    public const int FPDFANNOT_COLORTYPE_Color = 0;

    public const int FPDF_FORMFIELD_PUSHBUTTON = 1, FPDF_FORMFIELD_CHECKBOX = 2, FPDF_FORMFIELD_RADIOBUTTON = 3,
        FPDF_FORMFIELD_COMBOBOX = 4, FPDF_FORMFIELD_LISTBOX = 5, FPDF_FORMFIELD_TEXTFIELD = 6;
    public const int FPDF_FORMFLAG_READONLY = 1 << 0;

    public const int FPDFPAGE_AACTION_OPEN = 0, FPDFPAGE_AACTION_CLOSE = 1;
    public const int FPDFDOC_AACTION_WC = 0x10;
    public const int FPDF_FONT_TRUETYPE = 2;

    /// <summary>Offset of m_pJsPlatform in FPDF_FORMFILLINFO on x64: int version (+pad) then 15 callbacks.</summary>
    public const int FormFillInfo_JsPlatformOffset = 8 + 15 * 8;
    public const int FormFillInfo_AllocSize = 1024;   // > sizeof(FPDF_FORMFILLINFO) v2; zero-filled
    public const int JsPlatform_AllocSize = 256;      // > sizeof(IPDF_JSPLATFORM) v3; zero-filled

    // ------------------------------------------------------------ library
    [DllImport(Lib)] public static extern void FPDF_InitLibraryWithConfig(void* config);
    [DllImport(Lib)] public static extern uint FPDF_GetLastError();

    // ------------------------------------------------------------ document
    [DllImport(Lib)] public static extern IntPtr FPDF_LoadMemDocument64(void* data, nuint size,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? password);
    [DllImport(Lib)] public static extern IntPtr FPDF_CreateNewDocument();
    [DllImport(Lib)] public static extern void FPDF_CloseDocument(IntPtr doc);
    [DllImport(Lib)] public static extern int FPDF_GetPageCount(IntPtr doc);
    [DllImport(Lib)] public static extern int FPDF_GetPageSizeByIndexF(IntPtr doc, int index, out FS_SIZEF size);
    [DllImport(Lib)] public static extern int FPDF_GetFormType(IntPtr doc);
    [DllImport(Lib)] public static extern int FPDF_GetSecurityHandlerRevision(IntPtr doc);
    [DllImport(Lib)] public static extern uint FPDF_GetDocPermissions(IntPtr doc);
    [DllImport(Lib)] public static extern int FPDF_GetSignatureCount(IntPtr doc);
    [DllImport(Lib)] public static extern uint FPDF_GetMetaText(IntPtr doc, [MarshalAs(UnmanagedType.LPStr)] string tag, void* buffer, uint buflen);
    [DllImport(Lib)] public static extern int FPDF_SaveAsCopy(IntPtr doc, void* fileWrite, uint flags);

    // ------------------------------------------------------------ pages
    [DllImport(Lib)] public static extern IntPtr FPDF_LoadPage(IntPtr doc, int index);
    [DllImport(Lib)] public static extern void FPDF_ClosePage(IntPtr page);
    [DllImport(Lib)] public static extern int FPDFPage_GetRotation(IntPtr page);
    [DllImport(Lib)] public static extern void FPDFPage_SetRotation(IntPtr page, int rotate);
    [DllImport(Lib)] public static extern void FPDFPage_Delete(IntPtr doc, int index);
    [DllImport(Lib)] public static extern IntPtr FPDFPage_New(IntPtr doc, int index, double width, double height);
    [DllImport(Lib)] public static extern int FPDF_MovePages(IntPtr doc, int* pages, uint count, int dest);
    [DllImport(Lib)] public static extern int FPDF_ImportPagesByIndex(IntPtr dest, IntPtr src, int* pages, uint count, int index);
    [DllImport(Lib)] public static extern void FPDF_DeviceToPage(IntPtr page, int startX, int startY, int sizeX, int sizeY,
        int rotate, int deviceX, int deviceY, out double pageX, out double pageY);
    [DllImport(Lib)] public static extern void FPDF_PageToDevice(IntPtr page, int startX, int startY, int sizeX, int sizeY,
        int rotate, double pageX, double pageY, out int deviceX, out int deviceY);

    // ------------------------------------------------------------ render
    [DllImport(Lib)] public static extern IntPtr FPDFBitmap_CreateEx(int width, int height, int format, void* firstScan, int stride);
    [DllImport(Lib)] public static extern int FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);
    [DllImport(Lib)] public static extern void FPDFBitmap_Destroy(IntPtr bitmap);
    [DllImport(Lib)] public static extern void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int startX, int startY,
        int sizeX, int sizeY, int rotate, int flags);
    [DllImport(Lib)] public static extern void FPDF_FFLDraw(IntPtr form, IntPtr bitmap, IntPtr page, int startX, int startY,
        int sizeX, int sizeY, int rotate, int flags);

    // ------------------------------------------------------------ forms
    [DllImport(Lib)] public static extern IntPtr FPDFDOC_InitFormFillEnvironment(IntPtr doc, void* formInfo);
    [DllImport(Lib)] public static extern void FPDFDOC_ExitFormFillEnvironment(IntPtr form);
    [DllImport(Lib)] public static extern void FORM_OnAfterLoadPage(IntPtr page, IntPtr form);
    [DllImport(Lib)] public static extern void FORM_OnBeforeClosePage(IntPtr page, IntPtr form);
    [DllImport(Lib)] public static extern void FORM_DoDocumentJSAction(IntPtr form);
    [DllImport(Lib)] public static extern void FORM_DoDocumentOpenAction(IntPtr form);
    [DllImport(Lib)] public static extern void FORM_DoDocumentAAction(IntPtr form, int aaType);
    [DllImport(Lib)] public static extern void FORM_DoPageAAction(IntPtr page, IntPtr form, int aaType);
    [DllImport(Lib)] public static extern int FORM_OnMouseMove(IntPtr form, IntPtr page, int modifier, double x, double y);
    [DllImport(Lib)] public static extern int FORM_OnLButtonDown(IntPtr form, IntPtr page, int modifier, double x, double y);
    [DllImport(Lib)] public static extern int FORM_OnLButtonUp(IntPtr form, IntPtr page, int modifier, double x, double y);
    [DllImport(Lib)] public static extern int FORM_OnLButtonDoubleClick(IntPtr form, IntPtr page, int modifier, double x, double y);
    [DllImport(Lib)] public static extern int FORM_OnKeyDown(IntPtr form, IntPtr page, int keyCode, int modifier);
    [DllImport(Lib)] public static extern int FORM_OnKeyUp(IntPtr form, IntPtr page, int keyCode, int modifier);
    [DllImport(Lib)] public static extern int FORM_OnChar(IntPtr form, IntPtr page, int ch, int modifier);
    [DllImport(Lib)] public static extern int FORM_ForceToKillFocus(IntPtr form);
    [DllImport(Lib)] public static extern int FORM_GetFocusedAnnot(IntPtr form, out int pageIndex, out IntPtr annot);
    [DllImport(Lib)] public static extern int FORM_SetFocusedAnnot(IntPtr form, IntPtr annot);
    [DllImport(Lib)] public static extern void FORM_SelectAllText(IntPtr form, IntPtr page);
    [DllImport(Lib)] public static extern void FORM_ReplaceSelection(IntPtr form, IntPtr page, [MarshalAs(UnmanagedType.LPWStr)] string text);
    [DllImport(Lib)] public static extern int FORM_SetIndexSelected(IntPtr form, IntPtr page, int index, int selected);
    [DllImport(Lib)] public static extern int FPDFPage_HasFormFieldAtPoint(IntPtr form, IntPtr page, double x, double y);
    [DllImport(Lib)] public static extern void FPDF_SetFormFieldHighlightColor(IntPtr form, int fieldType, uint color);
    [DllImport(Lib)] public static extern void FPDF_SetFormFieldHighlightAlpha(IntPtr form, byte alpha);

    [DllImport(Lib)] public static extern int FORM_CanUndo(IntPtr form, IntPtr page);
    [DllImport(Lib)] public static extern int FORM_CanRedo(IntPtr form, IntPtr page);
    [DllImport(Lib)] public static extern int FORM_Undo(IntPtr form, IntPtr page);
    [DllImport(Lib)] public static extern int FORM_Redo(IntPtr form, IntPtr page);

    // ------------------------------------------------------------ links
    public const uint PDFACTION_GOTO = 1, PDFACTION_URI = 3;
    [DllImport(Lib)] public static extern int FPDFLink_Enumerate(IntPtr page, ref int position, out IntPtr link);
    [DllImport(Lib)] public static extern int FPDFLink_GetAnnotRect(IntPtr link, out FS_RECTF rect);
    [DllImport(Lib)] public static extern IntPtr FPDFLink_GetDest(IntPtr doc, IntPtr link);
    [DllImport(Lib)] public static extern IntPtr FPDFLink_GetAction(IntPtr link);
    [DllImport(Lib)] public static extern uint FPDFAction_GetType(IntPtr action);
    [DllImport(Lib)] public static extern uint FPDFAction_GetURIPath(IntPtr doc, IntPtr action, byte* buffer, uint buflen);
    [DllImport(Lib)] public static extern int FPDFDest_GetLocationInPage(IntPtr dest, out int hasX, out int hasY, out int hasZoom,
        out float x, out float y, out float zoom);
    [DllImport(Lib)] public static extern IntPtr FPDFLink_LoadWebLinks(IntPtr textPage);
    [DllImport(Lib)] public static extern void FPDFLink_CloseWebLinks(IntPtr pageLinks);
    [DllImport(Lib)] public static extern int FPDFLink_CountWebLinks(IntPtr pageLinks);
    [DllImport(Lib)] public static extern int FPDFLink_GetURL(IntPtr pageLinks, int index, char* buffer, int buflen);
    [DllImport(Lib)] public static extern int FPDFLink_CountRects(IntPtr pageLinks, int index);
    [DllImport(Lib)] public static extern int FPDFLink_GetRect(IntPtr pageLinks, int index, int rect, out double left, out double top, out double right, out double bottom);

    // ------------------------------------------------------------ annotations
    [DllImport(Lib)] public static extern int FPDFPage_GetAnnotCount(IntPtr page);
    [DllImport(Lib)] public static extern IntPtr FPDFPage_GetAnnot(IntPtr page, int index);
    [DllImport(Lib)] public static extern void FPDFPage_CloseAnnot(IntPtr annot);
    [DllImport(Lib)] public static extern IntPtr FPDFPage_CreateAnnot(IntPtr page, int subtype);
    [DllImport(Lib)] public static extern int FPDFPage_RemoveAnnot(IntPtr page, int index);
    [DllImport(Lib)] public static extern int FPDFAnnot_GetSubtype(IntPtr annot);
    [DllImport(Lib)] public static extern int FPDFAnnot_GetRect(IntPtr annot, out FS_RECTF rect);
    [DllImport(Lib)] public static extern int FPDFAnnot_SetRect(IntPtr annot, in FS_RECTF rect);
    [DllImport(Lib)] public static extern int FPDFAnnot_SetFlags(IntPtr annot, int flags);
    [DllImport(Lib)] public static extern int FPDFAnnot_SetColor(IntPtr annot, int type, uint r, uint g, uint b, uint a);
    [DllImport(Lib)] public static extern int FPDFAnnot_SetBorder(IntPtr annot, float hRadius, float vRadius, float width);
    [DllImport(Lib)] public static extern int FPDFAnnot_AppendAttachmentPoints(IntPtr annot, in FS_QUADPOINTSF quad);
    [DllImport(Lib)] public static extern int FPDFAnnot_AddInkStroke(IntPtr annot, FS_POINTF* points, nuint count);
    [DllImport(Lib)] public static extern int FPDFAnnot_AppendObject(IntPtr annot, IntPtr obj);
    [DllImport(Lib)] public static extern int FPDFAnnot_SetStringValue(IntPtr annot, [MarshalAs(UnmanagedType.LPStr)] string key,
        [MarshalAs(UnmanagedType.LPWStr)] string value);
    [DllImport(Lib)] public static extern uint FPDFAnnot_GetStringValue(IntPtr annot, [MarshalAs(UnmanagedType.LPStr)] string key, void* buffer, uint buflen);
    [DllImport(Lib)] public static extern int FPDFAnnot_GetFormFieldType(IntPtr form, IntPtr annot);
    [DllImport(Lib)] public static extern int FPDFAnnot_GetFormFieldFlags(IntPtr form, IntPtr annot);
    [DllImport(Lib)] public static extern uint FPDFAnnot_GetFormFieldName(IntPtr form, IntPtr annot, void* buffer, uint buflen);
    [DllImport(Lib)] public static extern uint FPDFAnnot_GetFormFieldValue(IntPtr form, IntPtr annot, void* buffer, uint buflen);
    [DllImport(Lib)] public static extern uint FPDFAnnot_GetFormFieldExportValue(IntPtr form, IntPtr annot, void* buffer, uint buflen);
    [DllImport(Lib)] public static extern int FPDFAnnot_GetOptionCount(IntPtr form, IntPtr annot);
    [DllImport(Lib)] public static extern uint FPDFAnnot_GetOptionLabel(IntPtr form, IntPtr annot, int index, void* buffer, uint buflen);
    [DllImport(Lib)] public static extern int FPDFAnnot_IsChecked(IntPtr form, IntPtr annot);

    // ------------------------------------------------------------ page objects (stamps)
    [DllImport(Lib)] public static extern IntPtr FPDFText_LoadStandardFont(IntPtr doc, [MarshalAs(UnmanagedType.LPStr)] string font);
    [DllImport(Lib)] public static extern IntPtr FPDFText_LoadFont(IntPtr doc, byte* data, uint size, int fontType, int cid);
    [DllImport(Lib)] public static extern void FPDFFont_Close(IntPtr font);
    [DllImport(Lib)] public static extern IntPtr FPDFPageObj_CreateTextObj(IntPtr doc, IntPtr font, float size);
    [DllImport(Lib)] public static extern int FPDFText_SetText(IntPtr textObj, [MarshalAs(UnmanagedType.LPWStr)] string text);
    [DllImport(Lib)] public static extern int FPDFPageObj_SetFillColor(IntPtr obj, uint r, uint g, uint b, uint a);
    [DllImport(Lib)] public static extern void FPDFPageObj_Transform(IntPtr obj, double a, double b, double c, double d, double e, double f);
    [DllImport(Lib)] public static extern int FPDFPageObj_GetBounds(IntPtr obj, out float left, out float bottom, out float right, out float top);
    [DllImport(Lib)] public static extern void FPDFPageObj_Destroy(IntPtr obj);
    [DllImport(Lib)] public static extern IntPtr FPDFPageObj_NewImageObj(IntPtr doc);
    [DllImport(Lib)] public static extern int FPDFImageObj_SetBitmap(IntPtr* pages, int count, IntPtr imageObj, IntPtr bitmap);
    [DllImport(Lib)] public static extern int FPDFImageObj_SetMatrix(IntPtr imageObj, double a, double b, double c, double d, double e, double f);

    // ------------------------------------------------------------ text
    [DllImport(Lib)] public static extern IntPtr FPDFText_LoadPage(IntPtr page);
    [DllImport(Lib)] public static extern void FPDFText_ClosePage(IntPtr textPage);
    [DllImport(Lib)] public static extern int FPDFText_CountChars(IntPtr textPage);
    [DllImport(Lib)] public static extern int FPDFText_GetText(IntPtr textPage, int start, int count, char* result);
    [DllImport(Lib)] public static extern int FPDFText_GetCharIndexAtPos(IntPtr textPage, double x, double y, double xTol, double yTol);
    [DllImport(Lib)] public static extern int FPDFText_CountRects(IntPtr textPage, int start, int count);
    [DllImport(Lib)] public static extern int FPDFText_GetRect(IntPtr textPage, int index, out double left, out double top, out double right, out double bottom);
    [DllImport(Lib)] public static extern IntPtr FPDFText_FindStart(IntPtr textPage, [MarshalAs(UnmanagedType.LPWStr)] string what, uint flags, int start);
    [DllImport(Lib)] public static extern int FPDFText_FindNext(IntPtr search);
    [DllImport(Lib)] public static extern int FPDFText_GetSchResultIndex(IntPtr search);
    [DllImport(Lib)] public static extern int FPDFText_GetSchCount(IntPtr search);
    [DllImport(Lib)] public static extern void FPDFText_FindClose(IntPtr search);

    // ------------------------------------------------------------ outline
    [DllImport(Lib)] public static extern IntPtr FPDFBookmark_GetFirstChild(IntPtr doc, IntPtr bookmark);
    [DllImport(Lib)] public static extern IntPtr FPDFBookmark_GetNextSibling(IntPtr doc, IntPtr bookmark);
    [DllImport(Lib)] public static extern uint FPDFBookmark_GetTitle(IntPtr bookmark, void* buffer, uint buflen);
    [DllImport(Lib)] public static extern IntPtr FPDFBookmark_GetDest(IntPtr doc, IntPtr bookmark);
    [DllImport(Lib)] public static extern IntPtr FPDFBookmark_GetAction(IntPtr bookmark);
    [DllImport(Lib)] public static extern IntPtr FPDFAction_GetDest(IntPtr doc, IntPtr action);
    [DllImport(Lib)] public static extern int FPDFDest_GetDestPageIndex(IntPtr doc, IntPtr dest);

    // ------------------------------------------------------------ helpers

    /// <summary>
    /// Reads a UTF-16LE string from a PDFium "fill buffer" call (returns the
    /// byte length including the terminator; buffer null -> length only).
    /// </summary>
    public static string ReadWide(Func<IntPtr, uint, uint> call)
    {
        uint n = call(IntPtr.Zero, 0);
        if (n < 2) return "";
        var buf = new byte[n];
        fixed (byte* p = buf) call((IntPtr)p, n);
        int chars = (int)(n / 2);
        // up to the first NUL (PDFium includes one terminator)
        var s = System.Text.Encoding.Unicode.GetString(buf, 0, chars * 2);
        int z = s.IndexOf('\0');
        return z >= 0 ? s[..z] : s;
    }
}
