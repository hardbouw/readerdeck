using ReaderDeck.App;
using Xunit;

namespace ReaderDeck.Tests;

public class PageGeometryTests
{
    private static PageGeometry Make(int pages, PageArrangement a, double viewport = 1000) =>
        new(Enumerable.Range(0, pages).Select(i => (Width: 200.0, Height: i == 1 ? 400.0 : 300.0)).ToList(), viewport, a);

    [Fact]
    public void Single_pages_are_stacked_and_centred()
    {
        var g = Make(3, PageArrangement.Single);
        Assert.Equal([24, 338, 752], g.Tops);
        Assert.Equal([400, 400, 400], g.Lefts);
        Assert.Equal(752 + 300 + 24, g.TotalHeight);
        Assert.Equal((0, 1), g.Visible(0, 400));
        Assert.Equal((1, 1), g.Visible(330, 700));
    }

    [Fact]
    public void Two_pages_share_a_row()
    {
        var g = Make(5, PageArrangement.TwoPages);
        Assert.Equal(g.Tops[0], g.Tops[1]);
        Assert.Equal(g.Tops[2], g.Tops[3]);
        Assert.Equal(24 + 400 + 14, g.Tops[2]);                 // the taller page of the row counts
        Assert.Equal(214, g.Lefts[1] - g.Lefts[0]);
        Assert.Equal(400, g.Lefts[4]);                          // a last page alone is centred
        Assert.Equal((0, 3), g.Visible(100, 500));              // the left page of the top row is included
        Assert.Equal(0, g.PageAt(g.Lefts[0] + 5, 100));
        Assert.Equal(1, g.PageAt(g.Lefts[1] + 5, 100));
        Assert.Equal(414, g.RowWidth(1));
    }

    [Fact]
    public void A_cover_stands_alone_on_the_right()
    {
        var g = Make(6, PageArrangement.TwoPagesCover);
        Assert.Equal([0, 1, 1, 3, 3, 5], Enumerable.Range(0, 6).Select(g.FirstInRow));
        Assert.Equal(g.Lefts[2], g.Lefts[0]);
        Assert.NotEqual(g.Tops[0], g.Tops[1]);
        Assert.Equal(5, g.LastInRow(5));
    }

    [Theory]
    [InlineData(PageArrangement.Single, new[] { 0, 1, 2, 3, 4 })]
    [InlineData(PageArrangement.TwoPages, new[] { 0, 2, 4 })]
    [InlineData(PageArrangement.TwoPagesCover, new[] { 0, 1, 3 })]
    public void Next_and_previous_visit_every_row(PageArrangement a, int[] rows)
    {
        var g = Make(5, a);
        var forward = new List<int> { 0 };
        while (g.Step(forward[^1], 1) is var n && n != forward[^1]) forward.Add(n);
        var back = new List<int> { forward[^1] };
        while (g.Step(back[^1], -1) is var p && p != back[^1]) back.Add(p);
        Assert.Equal(rows, forward);
        Assert.Equal(rows.Reverse(), back);
    }

    [Fact]
    public void No_pages_is_fine()
    {
        var g = Make(0, PageArrangement.TwoPages);
        Assert.Equal((0, -1), g.Visible(0, 100));
        Assert.Equal(0, g.PageAt(1, 1));
        Assert.Equal(0, g.Step(0, 1));
    }
}

public class WebLinkTests
{
    [Theory]
    [InlineData("https://example.com/a?b=c", "https://example.com/a?b=c")]
    [InlineData("www.example.com", "http://www.example.com/")]
    [InlineData("mailto:someone@example.com?subject=Hi", "mailto:someone@example.com?subject=Hi")]
    [InlineData("https://ex\u0430mple.com/", "https://xn--exmple-4nf.com/")]  // a Cyrillic a
    [InlineData("file:///C:/Windows/System32/calc.exe", null)]
    [InlineData(@"C:\Windows\System32\calc.exe", null)]
    [InlineData(@"\\server\share\x.exe", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("ms-settings:defaultapps", null)]
    [InlineData("search-ms:query=x", null)]
    [InlineData("https://a.com/\r\nx", null)]
    [InlineData("page 3", null)]
    [InlineData(null, null)]
    public void Opens_only_web_and_mail(string? address, string? result) => Assert.Equal(result, WebLink.Allowed(address));
}

public class UndoHistoryTests
{
    private static string Go(UndoHistory<string> h, bool redo, ref string now)
    {
        var target = h.Peek(redo)!;
        var name = h.Moved(redo, now);
        now = target;
        return name;
    }

    [Fact]
    public void Goes_back_and_forward_and_knows_what_is_saved()
    {
        var h = new UndoHistory<string>(s => s.Length);
        string now = "a";
        h.Record("one", now); now = "b";
        h.MarkSaved();
        h.Record("two", now); now = "c";
        Assert.False(h.IsSaved);
        Assert.Equal("two", Go(h, false, ref now));
        Assert.Equal("b", now);
        Assert.True(h.IsSaved);
        Assert.Equal("one", Go(h, false, ref now));
        Assert.Equal("a", now);
        Assert.False(h.IsSaved);                 // the file has "one" in it
        Assert.Null(h.UndoName);
        Go(h, true, ref now);
        Assert.True(h.IsSaved);
        Assert.Equal("two", Go(h, true, ref now));
        Assert.Equal("c", now);
        Assert.Null(h.RedoName);
    }

    [Fact]
    public void A_new_edit_drops_redo_and_never_looks_saved_by_accident()
    {
        var h = new UndoHistory<string>(s => s.Length);
        string now = "a";
        h.Record("one", now); now = "b"; h.MarkSaved();
        Go(h, false, ref now);
        h.Record("other", now);
        Assert.Null(h.RedoName);
        Assert.False(h.IsSaved);
    }

    [Fact]
    public void Old_steps_go_when_there_are_too_many_or_too_big()
    {
        var h = new UndoHistory<string>(s => s.Length, maxSteps: 3, maxBytes: 10);
        for (int i = 0; i < 5; i++) h.Record($"{i}", "x");
        string now = ""; int n = 0;
        while (h.UndoName is not null) { Go(h, false, ref now); n++; }
        Assert.Equal(3, n);
        h.Clear();
        h.Record("big", new string('x', 50)); h.Record("big2", new string('x', 50));
        Assert.Equal("big2", h.UndoName);
        Go(h, false, ref now);
        Assert.Null(h.UndoName);                 // the newest step is always kept, whatever its size
    }
}

public class FitTests
{
    private static readonly List<(double, double)> Pages = [(800, 1000), (800, 1000), (1600, 1000), (800, 1000)];

    [Fact]
    public void Fit_page_shows_the_whole_row()
    {
        double z = PageGeometry.Fit(Pages, PageArrangement.Single, 0, 2000, 514);
        Assert.Equal(0.5, z, 6);                                                             // the height decides
        Assert.Equal(0.5, PageGeometry.Fit(Pages, PageArrangement.Single, 2, 848, 2000), 6);  // the width decides
        Assert.Equal(0.5, PageGeometry.Fit(Pages, PageArrangement.TwoPages, 1, 862, 2000), 6);
    }

    [Fact]
    public void Fit_width_uses_the_widest_row_nearby()
    {
        Assert.Equal(0.5, PageGeometry.Fit(Pages, PageArrangement.Single, 0, 848, null), 6);
        Assert.Equal(1, PageGeometry.Fit(Pages[..2], PageArrangement.Single, 0, 848, null), 6);
    }
}
