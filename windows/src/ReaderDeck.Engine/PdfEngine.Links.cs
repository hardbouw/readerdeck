using System.Text;
using ReaderDeck.Engine.Native;
using static ReaderDeck.Engine.Native.Pdfium;

namespace ReaderDeck.Engine;

/// <summary>
/// A clickable area on a page (page points): a place in this document (<paramref name="Page"/>, and
/// <paramref name="Top"/> in that page's points when the link names one), a web or mail address, or
/// neither (<see cref="IsUnsupported"/>: a link that opens another file or runs a program).
/// </summary>
public sealed record PdfLink(PdfRect Rect, int? Page, double? Top, string? Uri)
{
    public bool IsUnsupported => Page is null && Uri is null;
}

public sealed partial class PdfEngine
{
    /// <summary>The page's link annotations, then web addresses written as plain text that no annotation covers.</summary>
    public unsafe Task<List<PdfLink>> LinksAsync(int page) => Pdfium(() =>
    {
        var d = D;
        var links = new List<PdfLink>();
        var p = d.KeptPage(page);
        if (p == IntPtr.Zero) return links;

        int position = 0;
        while (links.Count < 5000 && FPDFLink_Enumerate(p, ref position, out var link) != 0)
        {
            if (FPDFLink_GetAnnotRect(link, out var r) == 0) continue;
            var rect = PdfRect.FromCorners(r.left, r.bottom, r.right, r.top);
            var dest = FPDFLink_GetDest(d.Doc, link);
            var action = FPDFLink_GetAction(link);
            uint type = action == IntPtr.Zero ? 0 : FPDFAction_GetType(action);
            if (dest == IntPtr.Zero && type == PDFACTION_GOTO) dest = FPDFAction_GetDest(d.Doc, action);
            int target = dest == IntPtr.Zero ? -1 : FPDFDest_GetDestPageIndex(d.Doc, dest);
            if (target >= 0)
            {
                bool located = FPDFDest_GetLocationInPage(dest, out _, out int hasY, out _, out _, out float y, out _) != 0;
                links.Add(new PdfLink(rect, target, located && hasY != 0 ? y : null, null));
            }
            else links.Add(new PdfLink(rect, null, null, type == PDFACTION_URI ? UriOf(d.Doc, action) : null));
        }

        int annotated = links.Count;
        var text = d.TextPage(page);
        var web = text == IntPtr.Zero ? IntPtr.Zero : FPDFLink_LoadWebLinks(text);
        if (web == IntPtr.Zero) return links;
        try
        {
            for (int i = 0, n = FPDFLink_CountWebLinks(web); i < n; i++)
            {
                int length = FPDFLink_GetURL(web, i, null, 0);
                if (length < 2) continue;
                var buffer = new char[length];
                fixed (char* b = buffer) FPDFLink_GetURL(web, i, b, length);
                var uri = new string(buffer).TrimEnd('\0');
                for (int k = 0, m = FPDFLink_CountRects(web, i); k < m; k++)
                {
                    if (FPDFLink_GetRect(web, i, k, out var left, out var top, out var right, out var bottom) == 0) continue;
                    var rect = PdfRect.FromCorners(left, bottom, right, top);
                    if (!links.Take(annotated).Any(l => l.Rect.Contains(rect.Center))) links.Add(new PdfLink(rect, null, null, uri));
                }
            }
        }
        finally { FPDFLink_CloseWebLinks(web); }
        return links;
    });

    private static unsafe string? UriOf(IntPtr doc, IntPtr action)
    {
        uint n = FPDFAction_GetURIPath(doc, action, null, 0);
        if (n < 2) return null;
        var buffer = new byte[n];
        fixed (byte* b = buffer) FPDFAction_GetURIPath(doc, action, b, n);
        return Encoding.UTF8.GetString(buffer).TrimEnd('\0');
    }
}
