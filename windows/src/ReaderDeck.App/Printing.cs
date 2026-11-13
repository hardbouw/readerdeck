using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using ReaderDeck.Engine;

namespace ReaderDeck.App;

/// <summary>
/// Printing: each page is rendered by PDFium with FPDF_PRINTING (form fields
/// as printed, no field tint) at up to 300 dpi and scaled to fit the paper.
/// Pages are produced one at a time, so long documents do not pile up in memory.
/// </summary>
public static class Printing
{
    public static async Task PrintAsync(Window owner, DocumentModel model)
    {
        await model.FinishPendingEditsAsync();
        var dlg = new PrintDialog { UserPageRangeEnabled = true, MinPage = 1, MaxPage = (uint)model.PageCount };
        dlg.PageRange = new PageRange(1, model.PageCount);
        if (dlg.ShowDialog() != true) return;
        int from = 1, to = model.PageCount;
        if (dlg.PageRangeSelection == PageRangeSelection.UserPages)
        {
            from = Math.Clamp(dlg.PageRange.PageFrom, 1, model.PageCount);
            to = Math.Clamp(dlg.PageRange.PageTo, from, model.PageCount);
        }
        else if (dlg.PageRangeSelection == PageRangeSelection.CurrentPage)
        {
            from = to = model.CurrentPage + 1;
        }
        model.Status = "Printing…";
        await model.Engine.SetFieldHighlightAsync(null);
        try
        {
            var paper = new Size(dlg.PrintableAreaWidth, dlg.PrintableAreaHeight);
            var paginator = new Paginator(model, from - 1, to - 1, paper);
            dlg.PrintDocument(paginator, model.FileName.Length > 0 ? model.FileName : "ReaderDeck");
            model.Status = $"Sent {to - from + 1} page{(to == from ? "" : "s")} to the printer.";
        }
        catch (Exception e)
        {
            model.Status = $"Printing failed: {e.Message}";
        }
        finally
        {
            await model.Engine.SetFieldHighlightAsync(0xCCD7FF, 90);
        }
    }

    /// <summary>The same paginator the printer gets (used by the snapshot test to print to XPS).</summary>
    internal static DocumentPaginator CreatePaginator(DocumentModel model, int first, int last, Size paper) =>
        new Paginator(model, first, last, paper);

    private sealed class Paginator(DocumentModel model, int first, int last, Size paper) : DocumentPaginator
    {
        public override bool IsPageCountValid => true;
        public override int PageCount => last - first + 1;
        public override Size PageSize { get => paper; set { } }
        public override IDocumentPaginatorSource? Source => null;

        public override DocumentPage GetPage(int pageNumber)
        {
            int index = first + pageNumber;
            var pt = model.PageSizes[index];
            // landscape pages on portrait paper: rotate 90 degrees for a better fit
            bool rotate = (pt.Width > pt.Height) != (paper.Width > paper.Height);
            double pw = rotate ? pt.Height : pt.Width, ph = rotate ? pt.Width : pt.Height;
            double fit = Math.Min(paper.Width / (pw * 96 / 72), paper.Height / (ph * 96 / 72));
            fit = Math.Min(fit, 1.0) <= 0 ? 1 : Math.Min(fit, 1.0);   // shrink to fit, never enlarge
            double dipW = pt.Width * 96 / 72 * fit, dipH = pt.Height * 96 / 72 * fit;
            double dpi = 300;
            double px = dipW / 96 * dpi * dipH / 96 * dpi;
            if (px > 40_000_000) dpi *= Math.Sqrt(40_000_000 / px);
            int w = Math.Max(1, (int)(dipW / 96 * dpi)), h = Math.Max(1, (int)(dipH / 96 * dpi));
            // DocumentPaginator is synchronous; the render runs on the PDFium thread and is awaited here
            var bmp = model.Engine.RenderPageAsync(index, w, h, printing: true).GetAwaiter().GetResult();
            var src = DocumentModel.ToBitmapSource(bmp);

            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                double ox = (paper.Width - (rotate ? dipH : dipW)) / 2, oy = (paper.Height - (rotate ? dipW : dipH)) / 2;
                dc.PushTransform(new TranslateTransform(ox, oy));
                if (rotate)
                {
                    dc.PushTransform(new TranslateTransform(dipH, 0));
                    dc.PushTransform(new RotateTransform(90));
                }
                dc.DrawImage(src, new Rect(0, 0, dipW, dipH));
            }
            return new DocumentPage(dv, paper, new Rect(paper), new Rect(paper));
        }
    }
}
