using ReaderDeck.Engine.Native;
using static ReaderDeck.Engine.Native.Pdfium;

namespace ReaderDeck.Engine;

/// <summary>
/// The whole document at one moment, for undo. Normally the bytes it was opened from (shared by all
/// snapshots) plus the incremental update PDFium would append, so a big file is not copied each time.
/// </summary>
public sealed class DocumentSnapshot
{
    internal readonly byte[] Base, Tail;
    internal DocumentSnapshot(byte[] @base, byte[] tail) { Base = @base; Tail = tail; }

    /// <summary>Memory this snapshot takes by itself (the shared part is not counted).</summary>
    public long Size => Tail.Length;

    internal byte[] ToArray() => Tail.Length == 0 ? Base : [.. Base, .. Tail];
}

public sealed partial class PdfEngine
{
    /// <summary>The file as it was opened. Every later state is this plus incremental updates.</summary>
    private byte[]? _root;

    /// <summary>
    /// The current state. <paramref name="untouched"/>: nothing was edited since the file was opened, so
    /// the file itself is the snapshot. <paramref name="endFormEditing"/> first leaves the field that has
    /// the focus, which writes what was typed in it.
    /// </summary>
    public Task<DocumentSnapshot> SnapshotAsync(bool untouched, bool endFormEditing = true) => Pdfium(() =>
    {
        var d = D;
        if (_source is not { } source || _root is not { } root) throw new PdfEngineException("nothing to snapshot");
        if (untouched && endFormEditing && d.Form != IntPtr.Zero) FORM_ForceToKillFocus(d.Form);
        if (untouched) return new DocumentSnapshot(root, []);
        var raw = d.SaveRaw(incremental: true, leaveField: endFormEditing) ?? throw new PdfEngineException("could not record the change for undo");
        // Signed documents: only real edits may follow the signed bytes (see SaveDataAsync).
        if (FPDF_GetSignatureCount(d.Doc) > 0 && ReferenceSave(d, source, _password) is { } reference)
            raw = IncrementalPruner.Prune(source, raw, reference) ?? raw;
        // PDFium may drop junk before the %PDF header; then the snapshot stands alone
        return raw.AsSpan().StartsWith(root) ? new DocumentSnapshot(root, raw[root.Length..]) : new DocumentSnapshot(raw, []);
    });

    /// <summary>Goes back (or forward) to a snapshot of this document.</summary>
    public Task RestoreAsync(DocumentSnapshot snapshot) => Pdfium(() =>
    {
        var data = snapshot.ToArray();
        var reopened = DocState.Open(data, _password) ?? throw new PdfEngineException("could not go back to that state");
        _doc?.Dispose();
        _doc = reopened;
        _source = data;
        ApplyHighlight(reopened);
    });

    /// <summary>Undoes or redoes typing in the form field that has the focus. False when there is none left.</summary>
    public Task<bool> FormUndoAsync(int page, bool redo) => Pdfium(() =>
    {
        var d = D;
        var p = d.KeptPage(page);
        if (p == IntPtr.Zero || d.Form == IntPtr.Zero) return false;
        return redo ? FORM_CanRedo(d.Form, p) != 0 && FORM_Redo(d.Form, p) != 0
                    : FORM_CanUndo(d.Form, p) != 0 && FORM_Undo(d.Form, p) != 0;
    });

    /// <summary>
    /// Whether a click at this point stays with the field being edited. Always true for a drop-down:
    /// its open list lies outside the field.
    /// </summary>
    public Task<bool> StaysInFocusedFieldAsync(int page, PdfPoint point) => Pdfium(() =>
    {
        var d = D;
        if (d.Form == IntPtr.Zero || FORM_GetFocusedAnnot(d.Form, out var focused, out var a) == 0 || a == IntPtr.Zero) return false;
        try
        {
            if (focused != page) return false;
            if (FPDFAnnot_GetFormFieldType(d.Form, a) == FPDF_FORMFIELD_COMBOBOX) return true;
            return FPDFAnnot_GetRect(a, out var r) != 0 && PdfRect.FromCorners(r.left, r.bottom, r.right, r.top).Contains(point);
        }
        finally { FPDFPage_CloseAnnot(a); }
    });
}
