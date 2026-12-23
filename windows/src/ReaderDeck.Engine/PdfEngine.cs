using ReaderDeck.Engine.Native;
using static ReaderDeck.Engine.Native.Pdfium;

namespace ReaderDeck.Engine;

/// <summary>
/// One open PDF. Same API and behaviour as android PdfEngine.kt and macOS
/// PdfEngine.swift; every method hops to <see cref="PdfiumThread"/>.
/// </summary>
public sealed partial class PdfEngine : IAsyncDisposable
{
    private DocState? _doc;
    private byte[]? _source;
    private string? _password;

    /// <summary>TrueType fonts with wide coverage for non-Latin-1 text stamps.</summary>
    public static readonly string[] UnicodeFonts =
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "segoeui.ttf"),
    ];

    private DocState D => _doc ?? throw new PdfEngineException("not open");

    private static Task<T> Pdfium<T>(Func<T> block) => PdfiumThread.Run(block);
    private static Task Pdfium(Action block) => PdfiumThread.Run(block);

    public bool IsOpen => _doc is not null;

    // ---------------------------------------------------------------- open

    public async Task<OpenResult> OpenAsync(string path, string? password = null)
    {
        byte[] data;
        try { data = await File.ReadAllBytesAsync(path).ConfigureAwait(false); }
        catch (IOException) { return new OpenResult.Other(2); }
        catch (UnauthorizedAccessException) { return new OpenResult.Other(2); }
        return await OpenAsync(data, password).ConfigureAwait(false);
    }

    public Task<OpenResult> OpenAsync(byte[] data, string? password = null) => Pdfium<OpenResult>(() =>
    {
        CloseNow();
        var d = DocState.Open(data, password);
        if (d is null)
        {
            var err = FPDF_GetLastError();
            return err switch
            {
                FPDF_ERR_PASSWORD => string.IsNullOrEmpty(password) ? new OpenResult.PasswordRequired() : new OpenResult.WrongPassword(),
                FPDF_ERR_SECURITY => new OpenResult.UnsupportedSecurity(EncryptDictionary.Parse(data)?.FilterName),
                FPDF_ERR_FORMAT => new OpenResult.Corrupt(),
                _ => new OpenResult.Other(err),
            };
        }
        _doc = d;
        _source = _root = data;
        _password = password;
        return OpenResult.OkResult;
    });

    public Task CloseAsync() => Pdfium(CloseNow);

    public async ValueTask DisposeAsync() => await CloseAsync().ConfigureAwait(false);

    private void CloseNow()
    {
        _doc?.Dispose();
        _doc = null;
        _source = _root = null;
        _password = null;
    }

    // ---------------------------------------------------------------- info

    public Task<int> PageCountAsync() => Pdfium(() => _doc?.PageCount ?? 0);

    /// <summary>Page size in points, rotation applied.</summary>
    public Task<PdfSize> PageSizeAsync(int index) => Pdfium(() =>
    {
        if (FPDF_GetPageSizeByIndexF(D.Doc, index, out var s) == 0) throw new PdfEngineException($"page {index} out of range");
        return new PdfSize(s.width, s.height);
    });

    /// <summary>All page sizes at once (one hop).</summary>
    public Task<PdfSize[]> PageSizesAsync() => Pdfium(() =>
    {
        var d = D;
        var r = new PdfSize[d.PageCount];
        for (int i = 0; i < r.Length; i++)
            r[i] = FPDF_GetPageSizeByIndexF(d.Doc, i, out var s) != 0 ? new PdfSize(s.width, s.height) : new PdfSize(612, 792);
        return r;
    });

    public Task<FormType> FormTypeAsync() => Pdfium(() => FPDF_GetFormType(D.Doc) switch
    {
        1 => FormType.AcroForm, 2 => FormType.XfaFull, 3 => FormType.XfaForeground, _ => FormType.None,
    });

    public Task<bool> XfaLoadedAsync() => Pdfium(() => D.XfaLoaded);
    public Task<bool> IsSignedAsync() => Pdfium(() => FPDF_GetSignatureCount(D.Doc) > 0);
    public Task<uint> PermissionsAsync() => Pdfium(() => FPDF_GetDocPermissions(D.Doc));

    public unsafe Task<string?> MetadataAsync(string key) => Pdfium(() =>
    {
        var d = D;
        var s = ReadWide((b, l) => FPDF_GetMetaText(d.Doc, key, (void*)b, l));
        return s.Length == 0 ? null : s;
    });

    public Task<SecurityInfo> SecurityInfoAsync() => Pdfium(() =>
    {
        var raw = (_source is null ? null : EncryptDictionary.Parse(_source)) ?? SecurityInfo.None;
        return raw with { PdfiumRevision = FPDF_GetSecurityHandlerRevision(D.Doc) };
    });

    // ---------------------------------------------------------------- render

    /// <summary>
    /// Renders bitmap.Width x bitmap.Height pixels of the page laid out at
    /// pageW x pageH, starting at (tileX, tileY).
    /// </summary>
    public Task RenderAsync(int index, PageBitmap bitmap, int pageW, int pageH, int tileX = 0, int tileY = 0, bool printing = false) =>
        Pdfium(() =>
        {
            if (!D.Render(index, bitmap, pageW, pageH, tileX, tileY, printing)) throw new PdfEngineException("render failed");
        });

    public async Task<PageBitmap> RenderPageAsync(int index, int widthPx, int heightPx, bool printing = false)
    {
        var bmp = new PageBitmap(widthPx, heightPx);
        await RenderAsync(index, bmp, widthPx, heightPx, printing: printing).ConfigureAwait(false);
        return bmp;
    }

    // ---------------------------------------------------------------- forms

    public Task<List<FormField>> ListFormFieldsAsync(int page) => Pdfium(() => ListFields(D, page));

    public Task<List<FormField>> ListAllFormFieldsAsync() => Pdfium(() =>
    {
        var d = D;
        var all = new List<FormField>();
        for (int i = 0; i < d.PageCount; i++) all.AddRange(ListFields(d, i));
        return all;
    });

    private static unsafe List<FormField> ListFields(DocState d, int index)
    {
        var result = new List<FormField>();
        var p = d.KeptPage(index);
        if (p == IntPtr.Zero || d.Form == IntPtr.Zero) return result;
        var f = d.Form;
        int n = FPDFPage_GetAnnotCount(p);
        for (int i = 0; i < n; i++)
        {
            var a = FPDFPage_GetAnnot(p, i);
            if (a == IntPtr.Zero) continue;
            try
            {
                if (FPDFAnnot_GetSubtype(a) != FPDF_ANNOT_WIDGET) continue;
                int type = FPDFAnnot_GetFormFieldType(f, a);
                FPDFAnnot_GetRect(a, out var r);
                bool button = type is FPDF_FORMFIELD_CHECKBOX or FPDF_FORMFIELD_RADIOBUTTON;
                var options = new List<string>();
                if (type is FPDF_FORMFIELD_COMBOBOX or FPDF_FORMFIELD_LISTBOX)
                {
                    int oc = FPDFAnnot_GetOptionCount(f, a);
                    for (int k = 0; k < oc; k++) options.Add(ReadWide((b, l) => FPDFAnnot_GetOptionLabel(f, a, k, (void*)b, l)));
                }
                var export = button ? ReadWide((b, l) => FPDFAnnot_GetFormFieldExportValue(f, a, (void*)b, l)) : "";
                result.Add(new FormField(
                    Name: ReadWide((b, l) => FPDFAnnot_GetFormFieldName(f, a, (void*)b, l)),
                    Type: FieldTypes.Of(type),
                    Page: index,
                    Bounds: PdfRect.FromCorners(r.left, r.bottom, r.right, r.top),
                    Value: ReadWide((b, l) => FPDFAnnot_GetFormFieldValue(f, a, (void*)b, l)),
                    IsChecked: button ? FPDFAnnot_IsChecked(f, a) != 0 : null,
                    ExportValue: button && export.Length > 0 ? export : null,
                    Options: options,
                    IsReadOnly: (FPDFAnnot_GetFormFieldFlags(f, a) & FPDF_FORMFLAG_READONLY) != 0));
            }
            finally { FPDFPage_CloseAnnot(a); }
        }
        return result;
    }

    private static void ClickAnnot(IntPtr f, IntPtr p, IntPtr a)
    {
        FPDFAnnot_GetRect(a, out var r);
        double x = (r.left + r.right) / 2, y = (r.top + r.bottom) / 2;
        FORM_OnMouseMove(f, p, 0, x, y);
        FORM_OnLButtonDown(f, p, 0, x, y);
        FORM_OnLButtonUp(f, p, 0, x, y);
        FORM_ForceToKillFocus(f);
    }

    /// <summary>Sets a field through PDFium's interactive form layer (so JS and appearances run).</summary>
    public unsafe Task SetFieldValueAsync(string name, FieldValue value) => Pdfium(() =>
    {
        var d = D;
        if (d.Form == IntPtr.Zero) throw new PdfEngineException($"field not found: {name}");
        var f = d.Form;
        // 0 ok, 1 not found, 2 unsupported, 3 field found (radio: keep looking for the widget)
        int result = 1;
        for (int pi = 0; pi < d.PageCount && result is 1 or 3; pi++)
        {
            var p = d.KeptPage(pi);
            if (p == IntPtr.Zero) continue;
            int n = FPDFPage_GetAnnotCount(p);
            for (int i = 0; i < n && result is 1 or 3; i++)
            {
                var a = FPDFPage_GetAnnot(p, i);
                if (a == IntPtr.Zero) continue;
                try
                {
                    if (FPDFAnnot_GetSubtype(a) != FPDF_ANNOT_WIDGET) continue;
                    if (ReadWide((b, l) => FPDFAnnot_GetFormFieldName(f, a, (void*)b, l)) != name) continue;
                    int type = FPDFAnnot_GetFormFieldType(f, a);
                    switch (value)
                    {
                        case FieldValue.Text t when type is FPDF_FORMFIELD_TEXTFIELD or FPDF_FORMFIELD_COMBOBOX:
                            if (FORM_SetFocusedAnnot(f, a) != 0)
                            {
                                FORM_SelectAllText(f, p);
                                FORM_ReplaceSelection(f, p, t.Value);
                                FORM_ForceToKillFocus(f);
                                result = 0;
                            }
                            break;
                        case FieldValue.Checked c when type == FPDF_FORMFIELD_CHECKBOX:
                            if ((FPDFAnnot_IsChecked(f, a) != 0) != c.On) ClickAnnot(f, p, a);
                            result = 0;
                            break;
                        case FieldValue.Select s when type == FPDF_FORMFIELD_RADIOBUTTON:
                            if (ReadWide((b, l) => FPDFAnnot_GetFormFieldExportValue(f, a, (void*)b, l)) == s.Option)
                            {
                                if (FPDFAnnot_IsChecked(f, a) == 0) ClickAnnot(f, p, a);
                                result = 0;
                            }
                            else result = 3;
                            break;
                        case FieldValue.Select s when type is FPDF_FORMFIELD_COMBOBOX or FPDF_FORMFIELD_LISTBOX:
                        {
                            int oc = FPDFAnnot_GetOptionCount(f, a), idx = -1;
                            for (int k = 0; k < oc && idx < 0; k++)
                                if (ReadWide((b, l) => FPDFAnnot_GetOptionLabel(f, a, k, (void*)b, l)) == s.Option) idx = k;
                            if (idx >= 0 && FORM_SetFocusedAnnot(f, a) != 0)
                            {
                                FORM_SetIndexSelected(f, p, idx, 1);
                                FORM_ForceToKillFocus(f);
                                result = 0;
                            }
                            else result = 2;
                            break;
                        }
                        default:
                            result = 2;
                            break;
                    }
                }
                finally { FPDFPage_CloseAnnot(a); }
            }
        }
        if (result == 1) throw new PdfEngineException($"field not found: {name}");
        if (result != 0) throw new PdfEngineException($"value not supported: {name} <- {value}");
    });

    /// <summary>Field type under a page point, or null.</summary>
    public Task<FieldType?> FieldAtAsync(int page, PdfPoint point) => Pdfium<FieldType?>(() =>
    {
        var d = D;
        var p = d.KeptPage(page);
        if (p == IntPtr.Zero || d.Form == IntPtr.Zero) return null;
        int t = FPDFPage_HasFormFieldAtPoint(d.Form, p, point.X, point.Y);
        return t >= 0 ? FieldTypes.Of(t) : null;
    });

    /// <summary>Live mouse input for forms (page points).</summary>
    public Task<bool> FormMouseAsync(int page, FormMouse kind, PdfPoint point) => Pdfium(() =>
    {
        var d = D;
        var p = d.KeptPage(page);
        if (p == IntPtr.Zero || d.Form == IntPtr.Zero) return false;
        return kind switch
        {
            FormMouse.Move => FORM_OnMouseMove(d.Form, p, 0, point.X, point.Y),
            FormMouse.Down => FORM_OnLButtonDown(d.Form, p, 0, point.X, point.Y),
            FormMouse.Up => FORM_OnLButtonUp(d.Form, p, 0, point.X, point.Y),
            _ => FORM_OnLButtonDoubleClick(d.Form, p, 0, point.X, point.Y),
        } != 0;
    });

    public Task<int?> FocusedPageAsync() => Pdfium<int?>(() =>
    {
        var d = D;
        if (d.Form == IntPtr.Zero) return null;
        if (FORM_GetFocusedAnnot(d.Form, out var page, out var a) == 0 || a == IntPtr.Zero) return null;
        FPDFPage_CloseAnnot(a);
        return page >= 0 ? page : null;
    });

    /// <summary>
    /// Backspace and Enter are characters for PDFium edit fields: they are sent
    /// with FORM_OnChar when FORM_OnKeyDown ignores them (Phase 1 finding 2).
    /// </summary>
    public Task<bool> FormKeyAsync(int page, FormKey key) => Pdfium(() =>
    {
        var d = D;
        var p = d.KeptPage(page);
        if (p == IntPtr.Zero || d.Form == IntPtr.Zero) return false;
        int code = (int)key;
        bool handled = FORM_OnKeyDown(d.Form, p, code, 0) != 0;
        if (!handled && key is FormKey.Backspace or FormKey.Enter) handled = FORM_OnChar(d.Form, p, code, 0) != 0;
        FORM_OnKeyUp(d.Form, p, code, 0);
        return handled;
    });

    /// <summary>Types text into the focused field.</summary>
    public Task<bool> FormTypeTextAsync(int page, string text) => Pdfium(() =>
    {
        var d = D;
        var p = d.KeptPage(page);
        if (p == IntPtr.Zero || d.Form == IntPtr.Zero) return false;
        bool handled = false;
        foreach (char c in text) handled |= FORM_OnChar(d.Form, p, c, 0) != 0;
        return handled;
    });

    public Task KillFormFocusAsync() => Pdfium(() => { if (D.Form != IntPtr.Zero) FORM_ForceToKillFocus(D.Form); });

    /// <summary>Acrobat-style tint on fillable fields; null = off (default).</summary>
    public Task SetFieldHighlightAsync(int? rgb, int alpha = 90) => Pdfium(() =>
    {
        _highlight = (rgb, alpha);
        ApplyHighlight(D);
    });

    /// <summary>Field highlight as last set (reapplied when the document is reopened).</summary>
    private (int? Rgb, int Alpha) _highlight = (null, 90);

    private void ApplyHighlight(DocState d)
    {
        if (d.Form == IntPtr.Zero) return;
        FPDF_SetFormFieldHighlightColor(d.Form, 0, (uint)((_highlight.Rgb ?? 0) & 0xFFFFFF));
        FPDF_SetFormFieldHighlightAlpha(d.Form, (byte)(_highlight.Rgb is null ? 0 : _highlight.Alpha));
    }

    // ---------------------------------------------------------------- save

    /// <summary>
    /// Full rewrite, or incremental update. With <paramref name="pruneUnchanged"/>,
    /// objects PDFium re-wrote without change are dropped (keeps signatures
    /// valid under strict validators; Phase 0 Q3).
    /// </summary>
    public Task<byte[]> SaveDataAsync(bool incremental, bool pruneUnchanged = true) => Pdfium(() =>
    {
        var d = D;
        var raw = d.SaveRaw(incremental) ?? throw new PdfEngineException("save failed");
        var original = _source;
        if (!incremental || !pruneUnchanged || original is null) return raw;
        var reference = ReferenceSave(d, original, _password);
        if (reference is null) return raw;
        return IncrementalPruner.Prune(original, raw, reference) ?? raw;
    });

    /// <summary>Incremental save of a pristine copy after parsing the same pages.</summary>
    private byte[]? ReferenceSave(DocState d, byte[] original, string? password)
    {
        using var reference = DocState.Open(original, password);
        if (reference is null) return null;
        ApplyHighlight(reference);  // the tint makes PDFium load every field, and then write it again
        int count = reference.PageCount;
        var probe = new PageBitmap(32, 32);
        foreach (int i in d.TouchedPages())
        {
            if (i >= count) continue;
            if (d.HasTextPage(i)) reference.TextPage(i); else reference.KeptPage(i);
            reference.Render(i, probe, 32, 32, 0, 0, false);
        }
        return reference.SaveRaw(true);
    }

    /// <summary>Saves to a file: write to a temp file next to it, then replace.</summary>
    public async Task SaveToFileAsync(string path, bool incremental, bool pruneUnchanged = true)
    {
        var data = await SaveDataAsync(incremental, pruneUnchanged).ConfigureAwait(false);
        var tmp = path + ".readerdeck-tmp";
        await File.WriteAllBytesAsync(tmp, data).ConfigureAwait(false);
        File.Move(tmp, path, overwrite: true);
    }

    // ---------------------------------------------------------------- text & search

    public Task<string> TextAsync(int page, int start = 0, int count = -1) => Pdfium(() => Text(D, page, start, count));

    private static unsafe string Text(DocState d, int page, int start, int count)
    {
        var t = d.TextPage(page);
        if (t == IntPtr.Zero) return "";
        int total = FPDFText_CountChars(t);
        if (start < 0) start = 0;
        if (count < 0 || start + count > total) count = total - start;
        if (count <= 0) return "";
        var buf = new char[count + 1];
        int n;
        fixed (char* b = buf) n = FPDFText_GetText(t, start, count, b);
        return new string(buf, 0, Math.Max(0, n - 1));
    }

    public Task<int?> CharIndexAtAsync(int page, PdfPoint point, double tolerance = 6.0) => Pdfium<int?>(() =>
    {
        var t = D.TextPage(page);
        if (t == IntPtr.Zero) return null;
        int i = FPDFText_GetCharIndexAtPos(t, point.X, point.Y, tolerance, tolerance);
        return i >= 0 ? i : null;
    });

    public Task<int> CharCountAsync(int page) => Pdfium(() =>
    {
        var t = D.TextPage(page);
        return t == IntPtr.Zero ? 0 : FPDFText_CountChars(t);
    });

    public Task<List<PdfRect>> TextRectsAsync(int page, int start, int count) => Pdfium(() => TextRects(D, page, start, count));

    private static List<PdfRect> TextRects(DocState d, int page, int start, int count)
    {
        var rects = new List<PdfRect>();
        var t = d.TextPage(page);
        if (t == IntPtr.Zero) return rects;
        int n = FPDFText_CountRects(t, start, count);
        for (int i = 0; i < n; i++)
            if (FPDFText_GetRect(t, i, out var l, out var top, out var r, out var b) != 0) rects.Add(new PdfRect(l, b, r, top));
        return rects;
    }

    public Task<List<SearchHit>> SearchAsync(string query, bool matchCase = false, bool wholeWord = false, int limit = 2000) =>
        Pdfium(() => Search(D, query, matchCase, wholeWord, limit, null));

    /// <summary>Search one page (for incremental UI).</summary>
    public Task<List<SearchHit>> SearchPageAsync(int page, string query, bool matchCase = false, bool wholeWord = false) =>
        Pdfium(() => Search(D, query, matchCase, wholeWord, int.MaxValue, page));

    private static List<SearchHit> Search(DocState d, string query, bool matchCase, bool wholeWord, int limit, int? onlyPage)
    {
        var hits = new List<SearchHit>();
        if (query.Length == 0) return hits;
        uint flags = (matchCase ? 1u : 0) | (wholeWord ? 2u : 0);
        int from = onlyPage ?? 0, to = onlyPage + 1 ?? d.PageCount;
        for (int p = from; p < to && hits.Count < limit; p++)
        {
            var t = d.TextPage(p);
            if (t == IntPtr.Zero) continue;
            var s = FPDFText_FindStart(t, query, flags, 0);
            if (s == IntPtr.Zero) continue;
            var found = new List<(int, int)>();
            try
            {
                while (FPDFText_FindNext(s) != 0 && found.Count < 10000) found.Add((FPDFText_GetSchResultIndex(s), FPDFText_GetSchCount(s)));
            }
            finally { FPDFText_FindClose(s); }
            foreach (var (start, count) in found)
            {
                if (hits.Count >= limit) break;
                int ctxStart = Math.Max(0, start - 30);
                var context = Text(d, p, ctxStart, start - ctxStart + count + 30).Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
                hits.Add(new SearchHit(p, start, count, TextRects(d, p, start, count), context));
            }
        }
        return hits;
    }

    public unsafe Task<List<OutlineItem>> OutlineAsync() => Pdfium(() =>
    {
        var d = D;
        var items = new List<OutlineItem>();
        int budget = 10000;
        void Walk(IntPtr parent, int depth)
        {
            if (depth > 32) return;
            var bm = FPDFBookmark_GetFirstChild(d.Doc, parent);
            while (bm != IntPtr.Zero && budget-- > 0)
            {
                var dest = FPDFBookmark_GetDest(d.Doc, bm);
                if (dest == IntPtr.Zero)
                {
                    var act = FPDFBookmark_GetAction(bm);
                    if (act != IntPtr.Zero) dest = FPDFAction_GetDest(d.Doc, act);
                }
                int page = dest != IntPtr.Zero ? FPDFDest_GetDestPageIndex(d.Doc, dest) : -1;
                var b = bm;
                items.Add(new OutlineItem(depth, ReadWide((buf, l) => FPDFBookmark_GetTitle(b, (void*)buf, l)), page >= 0 ? page : null));
                Walk(bm, depth + 1);
                bm = FPDFBookmark_GetNextSibling(d.Doc, bm);
            }
        }
        Walk(IntPtr.Zero, 0);
        return items;
    });

    // ---------------------------------------------------------------- page tools

    public Task<int> RotationAsync(int page) => Pdfium(() =>
    {
        var p = D.KeptPage(page);
        return p == IntPtr.Zero ? 0 : FPDFPage_GetRotation(p) * 90;
    });

    public Task RotatePageAsync(int page, int quarterTurns) => Pdfium(() =>
    {
        var p = D.KeptPage(page);
        if (p != IntPtr.Zero) FPDFPage_SetRotation(p, ((FPDFPage_GetRotation(p) + quarterTurns) % 4 + 4) % 4);
    });

    public Task DeletePageAsync(int page) => Pdfium(() =>
    {
        var d = D;
        if (d.PageCount <= 1 || page < 0 || page >= d.PageCount) throw new PdfEngineException($"cannot delete page {page}");
        d.CloseAllPages();
        FPDFPage_Delete(d.Doc, page);
        d.ResetTouched();
    });

    public unsafe Task MovePagesAsync(int[] pages, int to) => Pdfium(() =>
    {
        var d = D;
        d.CloseAllPages();
        bool ok;
        fixed (int* idx = pages) ok = FPDF_MovePages(d.Doc, idx, (uint)pages.Length, to) != 0;
        d.ResetTouched();
        if (!ok) throw new PdfEngineException("move failed");
    });

    public Task InsertBlankPageAsync(int at, double width = 595.28, double height = 841.89) => Pdfium(() =>
    {
        var d = D;
        d.CloseAllPages();
        var p = FPDFPage_New(d.Doc, at, width, height);
        if (p != IntPtr.Zero) FPDF_ClosePage(p);
        d.EnsureCapacity();
        RefreshXfaPageCache();
    });

    /// <summary>
    /// V8/XFA builds keep a per-index page cache in the XFA context that
    /// FPDFPage_New and FPDF_ImportPagesByIndex do not update, so FPDF_LoadPage
    /// returned the page that used to be at an inserted index (the saved page
    /// tree is right). Same fix as the Linux engine (PHASE1_REPORT, Linux
    /// finding 6): reopen from an incremental save of the current state, which
    /// rebuilds every cache. That save is pruned like a normal one, and it
    /// becomes the new source, so the original file stays a byte-exact prefix
    /// and later incremental saves keep existing signatures valid.
    /// </summary>
    private void RefreshXfaPageCache()
    {
        if (!PdfiumLibrary.HasXfa || _doc is null || _source is null) return;
        var raw = _doc.SaveRaw(incremental: true) ?? throw new PdfEngineException("save failed after page insert");
        var reference = ReferenceSave(_doc, _source, _password);
        var data = (reference is null ? null : IncrementalPruner.Prune(_source, raw, reference)) ?? raw;
        var reopened = DocState.Open(data, _password) ?? throw new PdfEngineException("reopen after page insert failed");
        _doc.Dispose();
        _doc = reopened;
        _source = data;
        ApplyHighlight(reopened);
    }

    /// <summary>Imports pages (all when <paramref name="pages"/> is null); returns the number imported.</summary>
    public unsafe Task<int> ImportPagesAsync(byte[] data, string? password = null, int[]? pages = null, int at = 0) => Pdfium(() =>
    {
        var d = D;
        using var src = DocState.Open(data, password) ?? throw new PdfEngineException("cannot open source");
        var list = pages ?? Enumerable.Range(0, src.PageCount).ToArray();
        d.CloseAllPages();
        bool ok;
        fixed (int* idx = list) ok = FPDF_ImportPagesByIndex(d.Doc, src.Doc, idx, (uint)list.Length, at) != 0;
        d.EnsureCapacity();
        if (!ok) throw new PdfEngineException("import failed");
        RefreshXfaPageCache();
        return list.Length;
    });

    /// <summary>A new PDF holding copies of the given pages.</summary>
    public unsafe Task<byte[]> ExtractPagesAsync(int[] pages) => Pdfium(() =>
    {
        var d = D;
        if (d.Form != IntPtr.Zero) FORM_ForceToKillFocus(d.Form);
        var nd = FPDF_CreateNewDocument();
        try
        {
            bool ok;
            fixed (int* idx = pages) ok = FPDF_ImportPagesByIndex(nd, d.Doc, idx, (uint)pages.Length, 0) != 0;
            return (ok ? DocState.SaveDoc(nd, FPDF_NO_INCREMENTAL) : null) ?? throw new PdfEngineException("extract failed");
        }
        finally { FPDF_CloseDocument(nd); }
    });

    // ---------------------------------------------------------------- annotations

    public unsafe Task<List<AnnotationInfo>> AnnotationsAsync(int page) => Pdfium(() =>
    {
        var list = new List<AnnotationInfo>();
        var p = D.KeptPage(page);
        if (p == IntPtr.Zero) return list;
        int n = FPDFPage_GetAnnotCount(p);
        for (int i = 0; i < n; i++)
        {
            var a = FPDFPage_GetAnnot(p, i);
            if (a == IntPtr.Zero) continue;
            try
            {
                FPDFAnnot_GetRect(a, out var r);
                list.Add(new AnnotationInfo(i, FPDFAnnot_GetSubtype(a), PdfRect.FromCorners(r.left, r.bottom, r.right, r.top),
                    ReadWide((b, l) => FPDFAnnot_GetStringValue(a, "Contents", (void*)b, l))));
            }
            finally { FPDFPage_CloseAnnot(a); }
        }
        return list;
    });

    public Task RemoveAnnotationAsync(int page, int index) => Pdfium(() =>
    {
        var p = D.KeptPage(page);
        if (p == IntPtr.Zero || FPDFPage_RemoveAnnot(p, index) == 0) throw new PdfEngineException("remove failed");
    });

    private static void SetColor(IntPtr a, uint argb) =>
        FPDFAnnot_SetColor(a, FPDFANNOT_COLORTYPE_Color, (argb >> 16) & 0xFF, (argb >> 8) & 0xFF, argb & 0xFF, (argb >> 24) & 0xFF);

    private static FS_RECTF FsRect(double l, double b, double r, double t) =>
        new() { left = (float)l, top = (float)t, right = (float)r, bottom = (float)b };

    public const uint DefaultHighlight = 0xFFFFDC00, DefaultLine = 0xFFDC1E1E, DefaultInk = 0xFF143CC8;

    /// <summary>Highlight / underline / strike-out over text rects (page points).</summary>
    public Task AddMarkupAsync(MarkupKind kind, int page, IReadOnlyList<PdfRect> rects, uint? argb = null) => Pdfium(() =>
    {
        var p = D.KeptPage(page);
        if (p == IntPtr.Zero || rects.Count == 0) throw new PdfEngineException("markup failed");
        var a = FPDFPage_CreateAnnot(p, (int)kind);
        if (a == IntPtr.Zero) throw new PdfEngineException("markup failed");
        try
        {
            SetColor(a, argb ?? (kind == MarkupKind.Highlight ? DefaultHighlight : DefaultLine));
            double l = rects[0].Left, b = rects[0].Bottom, r = rects[0].Right, t = rects[0].Top;
            foreach (var q in rects)
            {
                var qp = new FS_QUADPOINTSF
                {
                    x1 = (float)q.Left, y1 = (float)q.Top, x2 = (float)q.Right, y2 = (float)q.Top,
                    x3 = (float)q.Left, y3 = (float)q.Bottom, x4 = (float)q.Right, y4 = (float)q.Bottom,
                };
                FPDFAnnot_AppendAttachmentPoints(a, qp);
                l = Math.Min(l, q.Left); b = Math.Min(b, q.Bottom); r = Math.Max(r, q.Right); t = Math.Max(t, q.Top);
            }
            FPDFAnnot_SetRect(a, FsRect(l, b, r, t));
            FPDFAnnot_SetFlags(a, FPDF_ANNOT_FLAG_PRINT);
        }
        finally { FPDFPage_CloseAnnot(a); }
    });

    /// <summary>Freehand ink; strokes in page points.</summary>
    public unsafe Task AddInkAsync(int page, IReadOnlyList<IReadOnlyList<PdfPoint>> strokes, uint argb = DefaultInk, float width = 2f) => Pdfium(() =>
    {
        var s = strokes.Where(x => x.Count > 1).ToList();
        if (s.Count == 0) return;
        var p = D.KeptPage(page);
        if (p == IntPtr.Zero) throw new PdfEngineException("ink failed");
        var a = FPDFPage_CreateAnnot(p, FPDF_ANNOT_INK);
        if (a == IntPtr.Zero) throw new PdfEngineException("ink failed");
        try
        {
            SetColor(a, argb);
            FPDFAnnot_SetBorder(a, 0, 0, width);
            double l = 1e9, b = 1e9, r = -1e9, t = -1e9;
            foreach (var stroke in s)
            {
                var pts = new FS_POINTF[stroke.Count];
                for (int k = 0; k < pts.Length; k++)
                {
                    pts[k] = new FS_POINTF { x = (float)stroke[k].X, y = (float)stroke[k].Y };
                    l = Math.Min(l, stroke[k].X); r = Math.Max(r, stroke[k].X);
                    b = Math.Min(b, stroke[k].Y); t = Math.Max(t, stroke[k].Y);
                }
                fixed (FS_POINTF* pp = pts) FPDFAnnot_AddInkStroke(a, pp, (nuint)pts.Length);
            }
            FPDFAnnot_SetRect(a, FsRect(l - width, b - width, r + width, t + width));
            FPDFAnnot_SetFlags(a, FPDF_ANNOT_FLAG_PRINT);
        }
        finally { FPDFPage_CloseAnnot(a); }
    });

    /// <summary>Sticky note (text annotation) with its icon's top-left at <paramref name="at"/>.</summary>
    public Task AddNoteAsync(int page, PdfPoint at, string text, uint argb = DefaultHighlight) => Pdfium(() =>
    {
        var p = D.KeptPage(page);
        if (p == IntPtr.Zero) throw new PdfEngineException("note failed");
        var a = FPDFPage_CreateAnnot(p, FPDF_ANNOT_TEXT);
        if (a == IntPtr.Zero) throw new PdfEngineException("note failed");
        try
        {
            FPDFAnnot_SetRect(a, FsRect(at.X, at.Y - 20, at.X + 20, at.Y));
            SetColor(a, argb);
            FPDFAnnot_SetStringValue(a, "Contents", text);
            FPDFAnnot_SetFlags(a, FPDF_ANNOT_FLAG_PRINT);
        }
        finally { FPDFPage_CloseAnnot(a); }
    });

    /// <summary>
    /// Text stamp (filling form-less PDFs). <paramref name="origin"/> = first
    /// baseline, page points. Standard Helvetica for Latin-1, else an embedded
    /// TrueType font. Returns the stamp's bounds.
    /// </summary>
    public unsafe Task<PdfRect> AddTextAsync(int page, string text, PdfPoint origin, double fontSize = 12.0, uint argb = 0xFF000000) => Pdfium(() =>
    {
        var d = D;
        var p = d.KeptPage(page);
        if (p == IntPtr.Zero) throw new PdfEngineException("text failed");
        bool latin1 = text.All(c => c < 0x100);
        IntPtr font;
        if (latin1) font = FPDFText_LoadStandardFont(d.Doc, "Helvetica");
        else
        {
            var path = UnicodeFonts.FirstOrDefault(File.Exists) ?? throw new PdfEngineException("no Unicode font found");
            var data = File.ReadAllBytes(path);
            fixed (byte* fb = data) font = FPDFText_LoadFont(d.Doc, fb, (uint)data.Length, FPDF_FONT_TRUETYPE, 1);
        }
        if (font == IntPtr.Zero) throw new PdfEngineException("text failed");
        var a = FPDFPage_CreateAnnot(p, FPDF_ANNOT_STAMP);
        if (a == IntPtr.Zero) { FPDFFont_Close(font); throw new PdfEngineException("text failed"); }
        try
        {
            var lines = text.Replace("\r\n", "\n").Split('\n');
            var objs = new List<IntPtr>();
            double L = 1e9, B = 1e9, R = -1e9, T = -1e9;
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Length == 0) continue;
                var o = FPDFPageObj_CreateTextObj(d.Doc, font, (float)fontSize);
                if (o == IntPtr.Zero) continue;
                FPDFText_SetText(o, lines[i]);
                FPDFPageObj_SetFillColor(o, (argb >> 16) & 0xFF, (argb >> 8) & 0xFF, argb & 0xFF, (argb >> 24) & 0xFF);
                FPDFPageObj_Transform(o, 1, 0, 0, 1, origin.X, origin.Y - i * fontSize * 1.25);
                if (FPDFPageObj_GetBounds(o, out var l, out var b, out var r, out var t) != 0)
                {
                    L = Math.Min(L, l); B = Math.Min(B, b); R = Math.Max(R, r); T = Math.Max(T, t);
                }
                objs.Add(o);
            }
            if (objs.Count == 0) { L = origin.X; B = origin.Y; R = origin.X + 1; T = origin.Y + fontSize; }
            // The rect is set BEFORE appending: PDFium builds the stamp
            // appearance BBox from it at append time (Phase 1 finding 3).
            FPDFAnnot_SetRect(a, FsRect(L - 1, B - 1, R + 1, T + 1));
            foreach (var o in objs) if (FPDFAnnot_AppendObject(a, o) == 0) FPDFPageObj_Destroy(o);
            FPDFAnnot_SetFlags(a, FPDF_ANNOT_FLAG_PRINT);
            FPDFAnnot_SetStringValue(a, "Contents", text);
            return new PdfRect(L, B, R, T);
        }
        finally
        {
            FPDFPage_CloseAnnot(a);
            FPDFFont_Close(font);
        }
    });

    /// <summary>
    /// Image stamp (saved signatures). <paramref name="bgra"/> is straight
    /// (non-premultiplied) BGRA, width*4 stride. <paramref name="rect"/> in page points.
    /// </summary>
    public unsafe Task AddImageAsync(int page, int width, int height, byte[] bgra, PdfRect rect) => Pdfium(() =>
    {
        var d = D;
        var p = d.KeptPage(page);
        if (p == IntPtr.Zero || bgra.Length < width * height * 4) throw new PdfEngineException("image failed");
        var a = FPDFPage_CreateAnnot(p, FPDF_ANNOT_STAMP);
        var o = FPDFPageObj_NewImageObj(d.Doc);
        bool ok = false;
        try
        {
            fixed (byte* px = bgra)
            {
                var bmp = FPDFBitmap_CreateEx(width, height, FPDFBitmap_BGRA, px, width * 4);
                var pages = stackalloc IntPtr[1];
                pages[0] = p;
                ok = a != IntPtr.Zero && o != IntPtr.Zero && bmp != IntPtr.Zero && FPDFImageObj_SetBitmap(pages, 1, o, bmp) != 0;
                if (bmp != IntPtr.Zero) FPDFBitmap_Destroy(bmp);
            }
            if (ok)
            {
                FPDFImageObj_SetMatrix(o, rect.Width, 0, 0, rect.Height, rect.Left, rect.Bottom);
                FPDFAnnot_SetRect(a, FsRect(rect.Left, rect.Bottom, rect.Right, rect.Top));
                ok = FPDFAnnot_AppendObject(a, o) != 0;
                FPDFAnnot_SetFlags(a, FPDF_ANNOT_FLAG_PRINT);
            }
            if (!ok && o != IntPtr.Zero) FPDFPageObj_Destroy(o);
        }
        finally { if (a != IntPtr.Zero) FPDFPage_CloseAnnot(a); }
        if (!ok) throw new PdfEngineException("image failed");
    });

    // ---------------------------------------------------------------- coordinates

    /// <summary>Device pixel (origin top-left of a page laid out at w x h) -> page points.</summary>
    public Task<PdfPoint?> PagePointAsync(int page, int w, int h, double dx, double dy) => Pdfium<PdfPoint?>(() =>
    {
        var d = D;
        var p = d.LoadPage(page, false, out var tmp);
        if (p == IntPtr.Zero) return null;
        try
        {
            FPDF_DeviceToPage(p, 0, 0, w, h, 0, (int)Math.Round(dx), (int)Math.Round(dy), out var x, out var y);
            return new PdfPoint(x, y);
        }
        finally { d.Release(p, tmp); }
    });

    /// <summary>Page rect -> device rect (top-left origin) for a page laid out at w x h.</summary>
    public Task<DeviceRect?> DeviceRectAsync(int page, int w, int h, PdfRect rect) => Pdfium<DeviceRect?>(() =>
    {
        var d = D;
        var p = d.LoadPage(page, false, out var tmp);
        if (p == IntPtr.Zero) return null;
        try
        {
            FPDF_PageToDevice(p, 0, 0, w, h, 0, rect.Left, rect.Top, out var ax, out var ay);
            FPDF_PageToDevice(p, 0, 0, w, h, 0, rect.Right, rect.Bottom, out var bx, out var by);
            return new DeviceRect(Math.Min(ax, bx), Math.Min(ay, by), Math.Max(ax, bx), Math.Max(ay, by));
        }
        finally { d.Release(p, tmp); }
    });

    /// <summary>
    /// Pure-math page/device transform for the current page rotation, so the
    /// UI can map points without a PDFium hop (same result as FPDF_DeviceToPage).
    /// </summary>
    public Task<PageTransform> PageTransformAsync(int page) => Pdfium(() =>
    {
        var d = D;
        var p = d.LoadPage(page, false, out var tmp);
        if (p == IntPtr.Zero) throw new PdfEngineException($"page {page} out of range");
        try
        {
            // Probe the transform with PDFium itself on a 1000x1000 box.
            const int S = 1000;
            FPDF_DeviceToPage(p, 0, 0, S, S, 0, 0, 0, out var x00, out var y00);
            FPDF_DeviceToPage(p, 0, 0, S, S, 0, S, 0, out var x10, out var y10);
            FPDF_DeviceToPage(p, 0, 0, S, S, 0, 0, S, out var x01, out var y01);
            return new PageTransform(x00, y00, (x10 - x00) / S, (y10 - y00) / S, (x01 - x00) / S, (y01 - y00) / S);
        }
        finally { d.Release(p, tmp); }
    });
}

/// <summary>
/// Maps normalised device coordinates (u, v in 0..1 of the laid-out page,
/// origin top-left) to page points and back. Captures page rotation.
/// </summary>
public readonly record struct PageTransform(double X0, double Y0, double Xu, double Yu, double Xv, double Yv)
{
    // page = origin + u*S*(Xu,Yu) + v*S*(Xv,Yv), with S = 1000 folded in (u, v in 0..1).
    public PdfPoint ToPage(double u, double v) => new(X0 + u * 1000 * Xu + v * 1000 * Xv, Y0 + u * 1000 * Yu + v * 1000 * Yv);

    public (double U, double V) ToDevice(PdfPoint p)
    {
        double a = 1000 * Xu, b = 1000 * Xv, c = 1000 * Yu, d = 1000 * Yv;
        double det = a * d - b * c;
        double px = p.X - X0, py = p.Y - Y0;
        return ((d * px - b * py) / det, (-c * px + a * py) / det);
    }
}
