using System.Text;
using ReaderDeck.Engine;
using Xunit;

namespace ReaderDeck.Tests;

/// <summary>Runs only when READERDECK_PDFIUM names a PDFium for this machine.</summary>
public sealed class PdfiumFactAttribute : FactAttribute
{
    public PdfiumFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("READERDECK_PDFIUM"))) Skip = "READERDECK_PDFIUM is not set";
    }
}

public sealed class PdfiumTheoryAttribute : TheoryAttribute
{
    public PdfiumTheoryAttribute() => Skip = new PdfiumFactAttribute().Skip;
}

public class EngineTests
{
    /// <summary>A small made-up PDF: numbered objects, with a correct cross-reference table.</summary>
    private static byte[] Pdf(params string[] objects)
    {
        var s = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (int i = 0; i < objects.Length; i++) { offsets.Add(s.Length); s.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n"); }
        int xref = s.Length;
        s.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) s.Append($"{o:D10} 00000 n \n");
        s.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(s.ToString());
    }

    private static string Stream(string content) => $"<< /Length {content.Length} >>\nstream\n{content}\nendstream";

    private static byte[] LinkPdf() => Pdf(
        "<< /Type /Catalog /Pages 2 0 R >>",
        "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>",
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 600 800] /Contents 5 0 R /Resources << /Font << /F 6 0 R >> >> /Annots [7 0 R 8 0 R 9 0 R 10 0 R] >>",
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 600 800] >>",
        Stream("BT /F 12 Tf 50 100 Td (See https://plain.example.com/page now) Tj ET"),
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        "<< /Type /Annot /Subtype /Link /Rect [50 700 150 720] /Dest [4 0 R /XYZ 0 500 0] >>",
        "<< /Type /Annot /Subtype /Link /Rect [50 650 150 670] /A << /S /URI /URI (https://example.com/a) >> >>",
        "<< /Type /Annot /Subtype /Link /Rect [50 600 150 620] /A << /S /GoTo /D [4 0 R /Fit] >> >>",
        "<< /Type /Annot /Subtype /Link /Rect [50 550 150 570] /A << /S /Launch /F (calc.exe) >> >>");

    private static byte[] FormPdf() => Pdf(
        "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R 6 0 R] /DR << /Font << /Helv 5 0 R >> >> /DA (/Helv 12 Tf 0 g) >> >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 600 800] /Annots [4 0 R 6 0 R] >>",
        "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /V () /Rect [50 700 250 720] /P 3 0 R /F 4 /DA (/Helv 12 Tf 0 g) >>",
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        "<< /Type /Annot /Subtype /Widget /FT /Tx /T (second) /V () /Rect [50 600 250 620] /P 3 0 R /F 4 /DA (/Helv 12 Tf 0 g) >>");

    private static async Task<PdfEngine> Open(byte[] data)
    {
        var e = new PdfEngine();
        Assert.True((await e.OpenAsync(data)).IsOk);
        return e;
    }

    [PdfiumFact]
    public async Task Finds_every_kind_of_link()
    {
        await using var e = await Open(LinkPdf());
        var l = await e.LinksAsync(0);
        Assert.Equal(5, l.Count);
        Assert.Equal((1, 500.0), (l[0].Page!.Value, l[0].Top!.Value));
        Assert.Equal(new PdfRect(50, 700, 150, 720), l[0].Rect);
        Assert.Equal("https://example.com/a", l[1].Uri);
        Assert.Equal((1, null), (l[2].Page!.Value, l[2].Top));
        Assert.True(l[3].IsUnsupported);
        Assert.Equal("https://plain.example.com/page", l[4].Uri);
        Assert.InRange(l[4].Rect.CenterY, 98, 112);
        Assert.Empty(await e.LinksAsync(1));
    }

    private static async Task<int> Markup(PdfEngine e) => (await e.AnnotationsAsync(0)).Count(a => a.IsMarkup);

    [PdfiumFact]
    public async Task Goes_back_and_forward_through_edits()
    {
        await using var e = await Open(LinkPdf());
        var opened = await e.SnapshotAsync(untouched: true);
        Assert.Equal(0, opened.Size);
        await e.AddNoteAsync(0, new PdfPoint(100, 400), "first");
        var one = await e.SnapshotAsync(false);
        await e.AddMarkupAsync(MarkupKind.Highlight, 0, [new PdfRect(50, 98, 120, 112)]);
        await e.RotatePageAsync(1, 1);
        await e.DeletePageAsync(0);
        var edited = await e.SnapshotAsync(false);
        Assert.Equal(1, await e.PageCountAsync());

        await e.RestoreAsync(one);
        Assert.Equal((2, 1, 0), (await e.PageCountAsync(), await Markup(e), await e.RotationAsync(1)));
        await e.RestoreAsync(opened);
        Assert.Equal((2, 0), (await e.PageCountAsync(), await Markup(e)));
        await e.RestoreAsync(edited);
        Assert.Equal((1, 90), (await e.PageCountAsync(), await e.RotationAsync(0)));

        // what was restored can be edited, recorded and saved again
        await e.InsertBlankPageAsync(1);
        var more = await e.SnapshotAsync(false);
        await e.RestoreAsync(edited);
        await e.RestoreAsync(more);
        await using var saved = await Open(await e.SaveDataAsync(incremental: false));
        Assert.Equal((2, 90), (await saved.PageCountAsync(), await saved.RotationAsync(0)));
    }

    [PdfiumFact]
    public async Task Form_typing_is_part_of_the_snapshot()
    {
        await using var e = await Open(FormPdf());
        async Task<string> Value() => (await e.ListFormFieldsAsync(0))[0].Value;
        var before = await e.SnapshotAsync(true);
        var at = new PdfPoint(100, 710);
        Assert.False(await e.StaysInFocusedFieldAsync(0, at));
        await e.FormMouseAsync(0, FormMouse.Move, at);
        await e.FormMouseAsync(0, FormMouse.Down, at);
        await e.FormMouseAsync(0, FormMouse.Up, at);
        Assert.True(await e.StaysInFocusedFieldAsync(0, at));
        Assert.False(await e.StaysInFocusedFieldAsync(0, new PdfPoint(100, 300)));
        await e.FormTypeTextAsync(0, "Thandi");
        Assert.True(await e.FormUndoAsync(0, redo: false));
        Assert.True(await e.FormUndoAsync(0, redo: true));
        var typed = await e.SnapshotAsync(false);   // also writes the value
        Assert.Equal("Thandi", await Value());
        await e.RestoreAsync(before);
        Assert.Equal("", await Value());
        await e.RestoreAsync(typed);
        Assert.Equal("Thandi", await Value());
    }

    /// <summary>Recording the state while a field has the focus must not disturb the field.</summary>
    [PdfiumTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Typing_goes_on_after_a_snapshot(bool snapshot, bool list)
    {
        await using var e = await Open(FormPdf());
        async Task Between()
        {
            if (snapshot) await e.SnapshotAsync(false, endFormEditing: false);
            if (list) await e.ListFormFieldsAsync(0);
        }
        var at = new PdfPoint(100, 710);
        foreach (var m in new[] { FormMouse.Move, FormMouse.Down, FormMouse.Up }) await e.FormMouseAsync(0, m, at);
        await e.FormTypeTextAsync(0, "one");
        await e.FormKeyAsync(0, FormKey.Tab);
        await Between();
        Assert.Equal(0, await e.FocusedPageAsync());
        await e.FormTypeTextAsync(0, "two");
        await e.SnapshotAsync(false);
        Assert.Equal(["one", "two"], (await e.ListFormFieldsAsync(0)).Select(f => f.Value));
    }

    /// <summary>Uses the generated corpus (tools/make_corpus.sh), which is not in git.</summary>
    [PdfiumFact]
    public async Task Undo_keeps_signed_and_encrypted_files_intact()
    {
        var corpus = Environment.GetEnvironmentVariable("READERDECK_CORPUS");
        if (string.IsNullOrEmpty(corpus) || !Directory.Exists(corpus)) return;

        var original = await File.ReadAllBytesAsync(Path.Combine(corpus, "signed.pdf"));
        await using (var e = await Open(original))
        {
            var opened = await e.SnapshotAsync(true);
            await e.AddNoteAsync(0, new PdfPoint(100, 100), "x");
            var noted = await e.SnapshotAsync(false);
            await e.RestoreAsync(opened);
            Assert.Equal(original, await e.SaveDataAsync(incremental: true));
            await e.RestoreAsync(noted);
            var saved = await e.SaveDataAsync(incremental: true);
            Assert.True(saved.AsSpan().StartsWith(original));   // the signed bytes stay as they were
            Assert.InRange(saved.Length - original.Length, 1, 20_000);
            await using var again = await Open(saved);
            Assert.Equal(1, await Markup(again));
        }

        var passwords = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(corpus, "passwords.json"))).RootElement.ToString();
        var user = System.Text.RegularExpressions.Regex.Matches(passwords, "\"([^\"]+)\"").Select(m => m.Groups[1].Value).Distinct();
        var locked = await File.ReadAllBytesAsync(Path.Combine(corpus, "enc_aes_256_r6.pdf"));
        foreach (var password in user)
        {
            await using var e = new PdfEngine();
            if (!(await e.OpenAsync(locked, password)).IsOk) continue;
            var opened = await e.SnapshotAsync(true);
            await e.AddNoteAsync(0, new PdfPoint(100, 100), "x");
            var noted = await e.SnapshotAsync(false);
            await e.RestoreAsync(opened);
            Assert.Equal(0, await Markup(e));
            await e.RestoreAsync(noted);
            Assert.Equal(1, await Markup(e));
            await using var e2 = new PdfEngine();
            Assert.IsType<OpenResult.PasswordRequired>(await e2.OpenAsync(await e.SaveDataAsync(false)));
            return;
        }
        Assert.Fail("no password in passwords.json opened the encrypted file");
    }
}
