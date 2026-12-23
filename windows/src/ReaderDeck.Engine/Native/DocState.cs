// One open PDFium document plus its form environment and kept pages.
// Port of the Doc struct and helpers in android/engine/src/main/jni/pdfium_jni.c.
// Every member runs on PdfiumThread.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static ReaderDeck.Engine.Native.Pdfium;

namespace ReaderDeck.Engine.Native;

internal sealed unsafe class DocState : IDisposable
{
    public IntPtr Doc { get; private set; }
    public IntPtr Form { get; private set; }
    private IntPtr _info, _js, _buf;
    private IntPtr[] _pages = [];
    private IntPtr[] _text = [];
    private bool[] _touched = [];
    public bool XfaLoaded { get; private set; }

    private DocState() { }

    /// <summary>Loads from memory (copied to an unmanaged buffer that lives as long as the document).</summary>
    public static DocState? Open(byte[] data, string? password)
    {
        var buf = Marshal.AllocHGlobal(Math.Max(1, data.Length));
        Marshal.Copy(data, 0, buf, data.Length);
        var h = FPDF_LoadMemDocument64((void*)buf, (nuint)data.Length, string.IsNullOrEmpty(password) ? null : password);
        if (h == IntPtr.Zero) { Marshal.FreeHGlobal(buf); return null; }
        var d = new DocState { Doc = h, _buf = buf };
        d.EnsureCapacity();
        d.SetupForms();
        return d;
    }

    /// <summary>Same form setup as macOS / Android: JS platform present, FPDF_LoadXFA on XFA builds.</summary>
    private void SetupForms()
    {
        _js = Marshal.AllocHGlobal(JsPlatform_AllocSize);
        new Span<byte>((void*)_js, JsPlatform_AllocSize).Clear();
        *(int*)_js = 3;  // all callbacks NULL; a non-NULL platform enables JS
        _info = Marshal.AllocHGlobal(FormFillInfo_AllocSize);
        new Span<byte>((void*)_info, FormFillInfo_AllocSize).Clear();
        *(int*)_info = 2;
        *(IntPtr*)((byte*)_info + FormFillInfo_JsPlatformOffset) = _js;
        Form = FPDFDOC_InitFormFillEnvironment(Doc, (void*)_info);
        if (Form == IntPtr.Zero) return;
        if (PdfiumLibrary.HasXfa)
        {
            var fn = PdfiumLibrary.Export("FPDF_LoadXFA");
            if (fn != IntPtr.Zero) XfaLoaded = ((delegate* unmanaged<IntPtr, int>)fn)(Doc) != 0;
        }
        FORM_DoDocumentJSAction(Form);
        FORM_DoDocumentOpenAction(Form);
    }

    public void Dispose()
    {
        if (Doc == IntPtr.Zero) return;
        CloseAllPages();
        if (Form != IntPtr.Zero)
        {
            FORM_DoDocumentAAction(Form, FPDFDOC_AACTION_WC);
            FPDFDOC_ExitFormFillEnvironment(Form);
            Form = IntPtr.Zero;
        }
        FPDF_CloseDocument(Doc);
        Doc = IntPtr.Zero;
        Marshal.FreeHGlobal(_info); Marshal.FreeHGlobal(_js); Marshal.FreeHGlobal(_buf);
        _info = _js = _buf = IntPtr.Zero;
    }

    // ------------------------------------------------------------ pages

    public int PageCount => FPDF_GetPageCount(Doc);

    public void EnsureCapacity()
    {
        int n = FPDF_GetPageCount(Doc);
        if (n <= _pages.Length) return;
        Array.Resize(ref _pages, n);
        Array.Resize(ref _text, n);
        Array.Resize(ref _touched, n);
    }

    private void ClosePageHandle(IntPtr p)
    {
        if (Form != IntPtr.Zero)
        {
            FORM_DoPageAAction(p, Form, FPDFPAGE_AACTION_CLOSE);
            FORM_OnBeforeClosePage(p, Form);
        }
        FPDF_ClosePage(p);
    }

    public void CloseAllPages()
    {
        for (int i = 0; i < _pages.Length; i++)
        {
            if (_text[i] != IntPtr.Zero) { FPDFText_ClosePage(_text[i]); _text[i] = IntPtr.Zero; }
            if (_pages[i] != IntPtr.Zero) { ClosePageHandle(_pages[i]); _pages[i] = IntPtr.Zero; }
        }
    }

    /// <summary>Kept pages stay loaded (form interaction, text); others are closed by the caller via <see cref="Release"/>.</summary>
    public IntPtr LoadPage(int index, bool keep, out bool temporary)
    {
        temporary = false;
        if (index < 0 || index >= FPDF_GetPageCount(Doc)) return IntPtr.Zero;
        EnsureCapacity();
        if (_pages[index] != IntPtr.Zero) return _pages[index];
        var p = FPDF_LoadPage(Doc, index);
        if (p == IntPtr.Zero) return IntPtr.Zero;
        _touched[index] = true;
        if (Form != IntPtr.Zero)
        {
            FORM_OnAfterLoadPage(p, Form);
            FORM_DoPageAAction(p, Form, FPDFPAGE_AACTION_OPEN);
        }
        if (keep) _pages[index] = p; else temporary = true;
        return p;
    }

    public void Release(IntPtr page, bool temporary) { if (temporary) ClosePageHandle(page); }

    public IntPtr KeptPage(int index) => LoadPage(index, true, out _);

    public IntPtr TextPage(int index)
    {
        var p = KeptPage(index);
        if (p == IntPtr.Zero) return IntPtr.Zero;
        if (_text[index] == IntPtr.Zero) _text[index] = FPDFText_LoadPage(p);
        return _text[index];
    }

    public bool HasTextPage(int index) => index >= 0 && index < _text.Length && _text[index] != IntPtr.Zero;

    public int[] TouchedPages() => Enumerable.Range(0, _touched.Length).Where(i => _touched[i]).ToArray();

    public void ResetTouched() => Array.Clear(_touched);

    // ------------------------------------------------------------ render

    /// <summary>True when the page has annotations other than widgets, links and popups.</summary>
    private static bool HasMarkup(IntPtr p)
    {
        int n = FPDFPage_GetAnnotCount(p);
        for (int i = 0; i < n; i++)
        {
            var a = FPDFPage_GetAnnot(p, i);
            if (a == IntPtr.Zero) continue;
            int t = FPDFAnnot_GetSubtype(a);
            FPDFPage_CloseAnnot(a);
            if (t != FPDF_ANNOT_WIDGET && t != FPDF_ANNOT_LINK && t != FPDF_ANNOT_POPUP) return true;
        }
        return false;
    }

    /// <summary>
    /// Renders the tile (tileX, tileY, bitmap size) of a page laid out at
    /// pageW x pageH. BGRA is Windows' native order (no FPDF_REVERSE_BYTE_ORDER).
    /// </summary>
    public bool Render(int index, PageBitmap bmp, int pageW, int pageH, int tileX, int tileY, bool printing)
    {
        var p = LoadPage(index, false, out var tmp);
        if (p == IntPtr.Zero) return false;
        try
        {
            int flags = printing ? FPDF_PRINTING : 0;
            fixed (byte* px = bmp.Pixels)
            {
                var fb = FPDFBitmap_CreateEx(bmp.Width, bmp.Height, FPDFBitmap_BGRA, px, bmp.Stride);
                if (fb == IntPtr.Zero) return false;
                FPDFBitmap_FillRect(fb, 0, 0, bmp.Width, bmp.Height, 0xFFFFFFFF);
                if (Form == IntPtr.Zero || !HasMarkup(p))
                {
                    FPDF_RenderPageBitmap(fb, p, -tileX, -tileY, pageW, pageH, 0, flags | FPDF_ANNOT);
                    if (Form != IntPtr.Zero) FPDF_FFLDraw(Form, fb, p, -tileX, -tileY, pageW, pageH, 0, flags | FPDF_ANNOT);
                }
                else
                {
                    // FPDF_FFLDraw paints form fields AFTER all other annotations, which
                    // would put signatures/markup underneath fields. Render without and
                    // with annotations, draw the fields, then copy every pixel the
                    // annotations changed back on top (same as macOS and Android).
                    FPDF_RenderPageBitmap(fb, p, -tileX, -tileY, pageW, pageH, 0, flags);
                    var content = bmp.Pixels.ToArray();
                    var annots = new byte[content.Length];
                    annots.AsSpan().Fill(0xFF);
                    fixed (byte* ap = annots)
                    {
                        var fb2 = FPDFBitmap_CreateEx(bmp.Width, bmp.Height, FPDFBitmap_BGRA, ap, bmp.Stride);
                        FPDF_RenderPageBitmap(fb2, p, -tileX, -tileY, pageW, pageH, 0, flags | FPDF_ANNOT);
                        FPDFBitmap_Destroy(fb2);
                    }
                    FPDF_FFLDraw(Form, fb, p, -tileX, -tileY, pageW, pageH, 0, flags | FPDF_ANNOT);
                    var dst = MemoryMarshal.Cast<byte, uint>(bmp.Pixels.AsSpan());
                    var c = MemoryMarshal.Cast<byte, uint>(content.AsSpan());
                    var a = MemoryMarshal.Cast<byte, uint>(annots.AsSpan());
                    for (int i = 0; i < dst.Length; i++) if (c[i] != a[i]) dst[i] = a[i];
                }
                FPDFBitmap_Destroy(fb);
            }
            return true;
        }
        finally { Release(p, tmp); }
    }

    // ------------------------------------------------------------ save

    [ThreadStatic] private static MemoryStream? _sink;

    [UnmanagedCallersOnly]
    private static int WriteBlock(IntPtr self, byte* data, uint size)
    {
        _sink!.Write(new ReadOnlySpan<byte>(data, checked((int)size)));
        return 1;
    }

    /// <summary>FPDF_SaveAsCopy into memory. FPDF_FILEWRITE = { int version; WriteBlock* }.</summary>
    public static byte[]? SaveDoc(IntPtr doc, uint flags)
    {
        var fw = stackalloc byte[16];
        new Span<byte>(fw, 16).Clear();
        *(int*)fw = 1;
        *(delegate* unmanaged<IntPtr, byte*, uint, int>*)(fw + 8) = &WriteBlock;
        _sink = new MemoryStream();
        try { return FPDF_SaveAsCopy(doc, fw, flags) != 0 ? _sink.ToArray() : null; }
        finally { _sink = null; }
    }

    /// <param name="incremental">Append to the original instead of rewriting it.</param>
    /// <param name="leaveField">First leave the form field that has the focus, which writes what was typed in it.</param>
    public byte[]? SaveRaw(bool incremental, bool leaveField = true)
    {
        if (leaveField && Form != IntPtr.Zero) FORM_ForceToKillFocus(Form);
        return SaveDoc(Doc, incremental ? FPDF_INCREMENTAL : FPDF_NO_INCREMENTAL);
    }
}
