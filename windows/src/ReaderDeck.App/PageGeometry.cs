namespace ReaderDeck.App;

/// <summary>How pages are placed next to each other.</summary>
public enum PageArrangement
{
    /// <summary>One page per row.</summary>
    Single,
    /// <summary>Pages 1-2, 3-4, ...</summary>
    TwoPages,
    /// <summary>A cover alone, then 2-3, 4-5, ... as in a printed book.</summary>
    TwoPagesCover,
}

/// <summary>
/// Where every page lies on the scrolling canvas. No WPF here, so it can be tested anywhere.
/// Pages of one row share their top; rows are centred.
/// </summary>
public sealed class PageGeometry
{
    public const double Gap = 14, Pad = 24;

    private readonly PageArrangement _arrangement;
    public double[] Tops { get; }
    public double[] Lefts { get; }
    public double[] Widths { get; }
    public double[] Heights { get; }
    public double TotalWidth { get; }
    public double TotalHeight { get; }
    public int PageCount => Tops.Length;

    /// <param name="sizes">Page sizes at the current zoom.</param>
    /// <param name="snap">Rounds to whole device pixels.</param>
    public PageGeometry(IReadOnlyList<(double Width, double Height)> sizes, double viewportWidth, PageArrangement arrangement, Func<double, double>? snap = null)
    {
        snap ??= v => v;
        _arrangement = arrangement;
        int n = sizes.Count;
        Tops = new double[n]; Lefts = new double[n]; Widths = new double[n]; Heights = new double[n];
        double widest = 0;
        for (int i = 0; i < n; i++) { Widths[i] = snap(sizes[i].Width); Heights[i] = snap(sizes[i].Height); }
        for (int f = 0; f < n; f = LastInRow(f) + 1) widest = Math.Max(widest, RowWidth(f));
        TotalWidth = Math.Max(widest + 2 * Pad, viewportWidth);
        double y = Pad;
        for (int f = 0; f < n; f = LastInRow(f) + 1)
        {
            int last = LastInRow(f);
            double x = Math.Max(Pad, (TotalWidth - RowWidth(f)) / 2), height = 0;
            // the cover sits on the right, where a book's first page is
            if (arrangement == PageArrangement.TwoPagesCover && f == 0 && n > 1) x += (Widths[0] + Gap) / 2;
            for (int i = f; i <= last; i++)
            {
                Tops[i] = snap(y);
                Lefts[i] = snap(x);
                x += Widths[i] + Gap;
                height = Math.Max(height, Heights[i]);
            }
            y += height + Gap;
        }
        TotalHeight = n == 0 ? 0 : y - Gap + Pad;
    }

    /// <summary>
    /// The zoom at which the row of <paramref name="page"/> fits: its width, and its height too when
    /// <paramref name="height"/> is given.
    /// </summary>
    /// <param name="sizes">Page sizes at 100%.</param>
    public static double Fit(IReadOnlyList<(double Width, double Height)> sizes, PageArrangement arrangement, int page, double width, double? height)
    {
        var g = new PageGeometry(sizes, 0, arrangement);
        double Zoom(int p)
        {
            double gaps = (g.LastInRow(p) - g.FirstInRow(p)) * Gap;
            return (width - 2 * Pad - gaps) / Math.Max(1, g.RowWidth(p) - gaps);
        }
        if (height is { } h) return Math.Min(Zoom(page), (h - Gap) / Math.Max(1, g.RowHeight(page)));
        // the widest of the rows around it, so scrolling on does not run off the side
        double zoom = double.MaxValue;
        for (int p = Math.Max(0, page - 2); p <= Math.Min(sizes.Count - 1, page + 2); p++) zoom = Math.Min(zoom, Zoom(p));
        return zoom;
    }

    public int FirstInRow(int page) => _arrangement switch
    {
        PageArrangement.TwoPages => page / 2 * 2,
        PageArrangement.TwoPagesCover => page == 0 ? 0 : (page - 1) / 2 * 2 + 1,
        _ => page,
    };

    public int LastInRow(int page)
    {
        int first = FirstInRow(page);
        bool pair = _arrangement == PageArrangement.TwoPages || (_arrangement == PageArrangement.TwoPagesCover && first > 0);
        return Math.Min(PageCount - 1, pair ? first + 1 : first);
    }

    public double RowWidth(int page)
    {
        int first = FirstInRow(page), last = LastInRow(page);
        double w = (last - first) * Gap;
        for (int i = first; i <= last; i++) w += Widths[i];
        return w;
    }

    public double RowHeight(int page)
    {
        double h = 0;
        for (int i = FirstInRow(page); i <= LastInRow(page); i++) h = Math.Max(h, Heights[i]);
        return h;
    }

    /// <summary>First page of the row at this height (the row above when it falls in a gap).</summary>
    public int RowAt(double y)
    {
        int lo = 0, hi = PageCount - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (Tops[mid] <= y) lo = mid; else hi = mid - 1;
        }
        return PageCount == 0 ? 0 : FirstInRow(lo);
    }

    /// <summary>The page nearest to a point: in its row, the one it is on or closest to.</summary>
    public int PageAt(double x, double y)
    {
        int first = RowAt(y), last = PageCount == 0 ? 0 : LastInRow(first);
        return last > first && x > Lefts[last] - Gap / 2 ? last : first;
    }

    /// <summary>Pages that touch the band from <paramref name="top"/> to <paramref name="bottom"/>.</summary>
    public (int First, int Last) Visible(double top, double bottom)
    {
        if (PageCount == 0) return (0, -1);
        int first = RowAt(top);
        if (Tops[first] + RowHeight(first) < top && LastInRow(first) < PageCount - 1) first = LastInRow(first) + 1;
        return (first, Math.Max(LastInRow(first), LastInRow(RowAt(bottom))));
    }

    /// <summary>The first page of the next (or previous) row; the same row at the ends.</summary>
    public int Step(int page, int direction)
    {
        if (PageCount == 0) return 0;
        if (direction > 0) { int next = LastInRow(page) + 1; return next < PageCount ? next : FirstInRow(page); }
        int first = FirstInRow(page);
        return first == 0 ? 0 : FirstInRow(first - 1);
    }
}
