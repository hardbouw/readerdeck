using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using ReaderDeck.Engine;

namespace ReaderDeck.App;

/// <summary>One page on the canvas: base render, optional sharp tile, overlays.</summary>
internal sealed class PageView : Canvas
{
    public readonly int Index;
    public readonly Image Base = new() { Stretch = Stretch.Fill };
    public readonly Image Detail = new() { Stretch = Stretch.Fill };
    public readonly Canvas Overlay = new() { IsHitTestVisible = true };
    public readonly Canvas InkLayer = new() { IsHitTestVisible = false };

    public int Generation;          // bumped when the page content changes
    public int BaseGeneration = -1;
    public double BasePxPerPt;      // scale the base was rendered at
    public int DetailGeneration = -1;
    public double DetailPxPerPt;
    public Int32Rect DetailRect;    // in full-resolution page pixels

    public PageView(int index)
    {
        Index = index;
        Background = Brushes.White;
        ClipToBounds = true;
        RenderOptions.SetBitmapScalingMode(Base, BitmapScalingMode.HighQuality);
        RenderOptions.SetBitmapScalingMode(Detail, BitmapScalingMode.NearestNeighbor);
        Children.Add(Base);
        Children.Add(Detail);
        Children.Add(Overlay);
        Children.Add(InkLayer);
    }

    public void SetSize(double w, double h)
    {
        Width = w; Height = h;
        Base.Width = w; Base.Height = h;
        Overlay.Width = w; Overlay.Height = h;
        InkLayer.Width = w; InkLayer.Height = h;
    }

    public void ReleaseImages()
    {
        Base.Source = null; Detail.Source = null;
        BaseGeneration = -1; DetailGeneration = -1;
    }
}

/// <summary>
/// The scrolling document canvas: lays pages out vertically, renders only what
/// is visible (one PDFium render at a time, nearest first), keeps zoom sharp
/// with a viewport tile, and turns mouse/keyboard input into model calls.
/// </summary>
public sealed partial class DocumentView : Grid
{
    private const double MaxFullPixels = 12_000_000;  // above: lower-res base + sharp viewport tile

    private readonly ScrollViewer _scroll;
    private readonly Canvas _host = new() { UseLayoutRounding = true };
    private readonly List<PageView> _pages = [];
    private PageGeometry _geo = new([], 0, PageArrangement.Single);
    private DocumentModel? _model;
    private bool _pumping, _suppressCurrentPage;
    internal readonly Dictionary<string, int> Counters = new();
    private void Count(string k) => Counters[k] = Counters.GetValueOrDefault(k) + 1;
    internal string DebugScroll() =>
        $"offset={_scroll.VerticalOffset:F0} extent={_scroll.ExtentHeight:F0} viewport={_scroll.ViewportHeight:F0} " +
        $"pageAtTop={(_pages.Count > 0 ? _geo.RowAt(_scroll.VerticalOffset + _scroll.ViewportHeight / 3) : -1)} suppress={_suppressCurrentPage}";
    internal string DebugCounters() => string.Join(" ", Counters.Select(kv => $"{kv.Key}={kv.Value}"));
    private double _layoutScale;

    public DocumentView()
    {
        Focusable = true;
        FocusVisualStyle = null;
        SetResourceReference(BackgroundProperty, "CanvasBackground");
        _scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _host,
            Focusable = false,
            CanContentScroll = false,
            PanningMode = PanningMode.None,  // panning and pinching are in DocumentView.Touch.cs
        };
        Children.Add(_scroll);
        SizeChanged += (_, _) => ApplyFit();
        SetUpTouch();
        _scroll.ScrollChanged += (_, e) =>
        {
            Count(e.ViewportWidthChange != 0 ? "scrollVW" : "scroll");
            if (e.ViewportWidthChange != 0 && _model is not null && _pages.Count > 0) RelayoutKeepingAnchor(null);
            UpdateCurrentPage();
            Pump();
        };
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        foreach (var p in _pages) { p.BaseGeneration = -1; p.DetailGeneration = -1; }
        Layout();
        Pump();
    }

    public DocumentModel? Model
    {
        get => _model;
        set
        {
            if (_model is not null)
            {
                _model.PropertyChanged -= OnModelChanged;
                _model.PagesChanged -= OnPagesChanged;
                _model.LayoutChanged -= Rebuild;
                _model.OverlaysChanged -= RedrawOverlays;
                _model.ScrollRequested -= ScrollTo;
                _model.GoToIfHidden -= ShowIfHidden;
            }
            _model = value;
            if (_model is not null)
            {
                _model.PropertyChanged += OnModelChanged;
                _model.PagesChanged += OnPagesChanged;
                _model.LayoutChanged += Rebuild;
                _model.OverlaysChanged += RedrawOverlays;
                _model.ScrollRequested += ScrollTo;
                _model.GoToIfHidden += ShowIfHidden;
            }
            Rebuild();
        }
    }

    private double PixelsPerDip => VisualTreeHelper.GetDpi(this).PixelsPerDip;
    /// <summary>DIPs per PDF point at the current zoom (100% = actual size).</summary>
    private double Scale => (_model?.Zoom ?? 1) * 96.0 / 72.0;

    // ---------------------------------------------------------------- layout

    private void Rebuild()
    {
        _host.Children.Clear();
        _pages.Clear();
        if (_model is null || _model.State != LoadState.Ready) { _host.Width = _host.Height = 0; return; }
        for (int i = 0; i < _model.PageCount; i++)
        {
            var pv = new PageView(i);
            _pages.Add(pv);
            _host.Children.Add(pv);
        }
        _layoutScale = 0;
        Layout();
        RedrawOverlays();
        Pump();
    }

    private void Layout()
    {
        if (_model is null) return;
        double s = Scale, ppd = PixelsPerDip;
        double Snap(double v) => Math.Round(v * ppd) / ppd;
        var sizes = new (double, double)[_pages.Count];
        for (int i = 0; i < sizes.Length; i++) sizes[i] = (_model.PageSizes[i].Width * s, _model.PageSizes[i].Height * s);
        _geo = new PageGeometry(sizes, _scroll.ViewportWidth, _model.Arrangement, Snap);
        for (int i = 0; i < sizes.Length; i++)
        {
            var pv = _pages[i];
            pv.SetSize(_geo.Widths[i], _geo.Heights[i]);
            SetLeft(pv, _geo.Lefts[i]);
            SetTop(pv, _geo.Tops[i]);
        }
        _host.Width = _geo.TotalWidth;
        _host.Height = _geo.TotalHeight;
        if (Math.Abs(_layoutScale - s) > 1e-9)
        {
            foreach (var p in _pages) { p.Detail.Source = null; p.DetailGeneration = -1; }
            _layoutScale = s;
        }
    }

    private static void SetLeft(UIElement e, double v) => Canvas.SetLeft(e, v);
    private static void SetTop(UIElement e, double v) => Canvas.SetTop(e, v);

    /// <summary>
    /// Re-lays out after zoom/size changes keeping the point under <paramref name="anchor"/> (viewport coords)
    /// still, or moving it to <paramref name="target"/> (fingers that pinch and move at the same time).
    /// </summary>
    private void RelayoutKeepingAnchor(Point? anchor, Point? target = null)
    {
        Count("relayout");
        if (_model is null || _pages.Count == 0) { Layout(); return; }
        var a = anchor ?? new Point(_scroll.ViewportWidth / 2, Math.Min(_scroll.ViewportHeight / 3, 120));
        double hostX = _scroll.HorizontalOffset + a.X, hostY = _scroll.VerticalOffset + a.Y;
        int page = _geo.PageAt(hostX, hostY);
        var to = target ?? a;
        double fx = (hostX - _geo.Lefts[page]) / Math.Max(1, _pages[page].Width);
        double fy = (hostY - _geo.Tops[page]) / Math.Max(1, _pages[page].Height);
        Layout();
        _host.UpdateLayout();
        _scroll.UpdateLayout();
        if (_scrollTarget is { } t) ApplyScroll(t);  // an explicit jump wins over the anchor
        else
        {
            _scroll.ScrollToHorizontalOffset(_geo.Lefts[page] + fx * _pages[page].Width - to.X);
            _scroll.ScrollToVerticalOffset(_geo.Tops[page] + fy * _pages[page].Height - to.Y);
        }
        RedrawOverlays();
        Pump();
    }

    private (int First, int Last) VisibleRange() =>
        _pages.Count == 0 ? (0, -1) : _geo.Visible(_scroll.VerticalOffset, _scroll.VerticalOffset + Math.Max(1, _scroll.ViewportHeight));

    private void UpdateCurrentPage()
    {
        if (_model is null || _pages.Count == 0 || _suppressCurrentPage) return;
        int p = _geo.RowAt(_scroll.VerticalOffset + _scroll.ViewportHeight / 3);
        // in the two-page view the right page stays the current one while its row does
        if (_model.CurrentPage < _pages.Count && _geo.FirstInRow(_model.CurrentPage) != p) _model.CurrentPage = p;
    }

    /// <summary>
    /// An explicit jump (go to page, bookmark, search hit, restored position).
    /// ScrollViewer applies offsets lazily, so a zoom relayout queued in the same
    /// turn could otherwise override it: the target is kept until layout has
    /// settled and applied again then.
    /// </summary>
    private ScrollTarget? _scrollTarget;

    private void ScrollTo(ScrollTarget target)
    {
        if (target.Page < 0 || target.Page >= _pages.Count) return;
        _scrollTarget = target;
        _suppressCurrentPage = true;
        _scroll.UpdateLayout();
        ApplyScroll(target);
        Dispatcher.BeginInvoke(() =>
        {
            if (_scrollTarget is { } t) ApplyScroll(t);
            _scrollTarget = null;
            Dispatcher.BeginInvoke(() => { _suppressCurrentPage = false; UpdateCurrentPage(); }, System.Windows.Threading.DispatcherPriority.Background);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
        Pump();
    }

    private void ApplyScroll(ScrollTarget target)
    {
        var (page, rect, top) = target;
        if (page < 0 || page >= _pages.Count) return;
        double s = Scale;
        if (rect is { } r)
        {
            double y = _geo.Tops[page] + r.Top * s, x = _geo.Lefts[page] + r.Left * s;
            bool visibleY = y >= _scroll.VerticalOffset + 20 && y + r.Height * s <= _scroll.VerticalOffset + _scroll.ViewportHeight - 20;
            if (!visibleY) _scroll.ScrollToVerticalOffset(y - _scroll.ViewportHeight / 3);
            if (x < _scroll.HorizontalOffset || x + r.Width * s > _scroll.HorizontalOffset + _scroll.ViewportWidth)
                _scroll.ScrollToHorizontalOffset(x - _scroll.ViewportWidth / 3);
        }
        else
        {
            _scroll.ScrollToVerticalOffset(_geo.Tops[page] - PageGeometry.Gap / 2 + (top is { } y ? Math.Clamp(y * s, 0, _geo.Heights[page]) : 0));
            // the other page of the row may be the one in view when zoomed in
            if (_scroll.ScrollableWidth > 0 && _geo.LastInRow(page) != _geo.FirstInRow(page))
                _scroll.ScrollToHorizontalOffset(_geo.Lefts[page] - PageGeometry.Pad);
        }
    }

    /// <summary>The place at the top of the view, to come back to after following a link.</summary>
    private ScrollTarget Here()
    {
        double y = _scroll.VerticalOffset + PageGeometry.Gap / 2;
        int page = _geo.RowAt(y);
        return new ScrollTarget(page, null, Math.Max(0, (y - _geo.Tops[page]) / Scale));
    }

    private void ShowIfHidden(int page)
    {
        var (first, last) = VisibleRange();
        if (page < first || page > last) _model?.GoTo(page);
    }

    /// <summary>Goes one page (or one pair of pages) on or back.</summary>
    internal void StepPage(int direction)
    {
        if (_model is not null && _pages.Count > 0) _model.GoTo(_geo.Step(Math.Min(_model.CurrentPage, _pages.Count - 1), direction));
    }

    /// <summary>One whole row fills the window, so paging moves a row at a time.</summary>
    private bool RowFits => _model is not null && _model.CurrentPage < _pages.Count
        && _geo.RowHeight(_model.CurrentPage) is var h && h <= _scroll.ViewportHeight && h > _scroll.ViewportHeight / 2;

    /// <summary>Works out the zoom for "fit width" and "fit page"; again whenever the window changes size.</summary>
    private void ApplyFit()
    {
        if (_model is null || _model.Fit == FitMode.None || _model.State != LoadState.Ready || _pages.Count == 0) return;
        double width = ActualWidth - SystemParameters.VerticalScrollBarWidth, height = ActualHeight;
        if (width < 80 || height < 80) return;  // not laid out yet
        int page = Math.Clamp(_model.CurrentPage, 0, _pages.Count - 1);
        var sizes = _model.PageSizes.Select(p => (p.Width * 96 / 72, p.Height * 96 / 72)).ToList();
        _model.SetFittedZoom(PageGeometry.Fit(sizes, _model.Arrangement, page, width, _model.Fit == FitMode.Page ? height : null));
        if (_model.Fit == FitMode.Page && _scrollTarget is null) ScrollTo(new ScrollTarget(page));
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DocumentModel.Zoom))
        {
            if (Math.Abs(_layoutScale - Scale) > 1e-9) RelayoutKeepingAnchor(_zoomAnchor, _zoomTarget);
            _zoomAnchor = _zoomTarget = null;
        }
        else if (e.PropertyName == nameof(DocumentModel.Fit)) ApplyFit();
        else if (e.PropertyName == nameof(DocumentModel.Arrangement))
        {
            RelayoutKeepingAnchor(null);
            ApplyFit();
            _model?.GoTo(_model.CurrentPage);
        }
        else if (e.PropertyName == nameof(DocumentModel.State)) Rebuild();
        else if (e.PropertyName == nameof(DocumentModel.Tool)) { UpdateCursor(null); }
    }

    private Point? _zoomAnchor, _zoomTarget;

    private void OnPagesChanged(IReadOnlyCollection<int> pages)
    {
        foreach (var i in pages) if (i >= 0 && i < _pages.Count) _pages[i].Generation++;
        Pump();
    }

    // ---------------------------------------------------------------- rendering

    private async void Pump()
    {
        if (_pumping || _model is null) return;
        _pumping = true;
        try
        {
            while (_model is not null && _model.State == LoadState.Ready && NextJob() is { } job)
            {
                Count("job");
                try { await job(); }
                catch (PdfEngineException ex) { Count("jobfail:" + ex.Message); /* page vanished (structural edit); next pass re-plans */ }
            }
        }
        finally { _pumping = false; }
    }

    private Func<Task>? NextJob()
    {
        var (first, last) = VisibleRange();
        if (last < first) return null;
        double pxPerPt = Scale * PixelsPerDip;
        double center = _scroll.VerticalOffset + _scroll.ViewportHeight / 2;
        var visible = Enumerable.Range(first, last - first + 1).OrderBy(i => Math.Abs(_geo.Tops[i] + _pages[i].Height / 2 - center)).ToList();

        foreach (var i in visible)
        {
            var pv = _pages[i];
            if (_model!.CachedTransform(i) is null) return async () => { await _model.TransformAsync(i); RedrawOverlays(); };
            if (_model.FormType != FormType.None && _model.CachedFields(i) is null) return () => _model.LoadFieldsAsync(i);
            double basePx = BaseScale(i, pxPerPt);
            // while fingers pinch, a stretched page is good enough; only pages without a picture are drawn
            if (_pinching ? pv.Base.Source is null : pv.BaseGeneration != pv.Generation || Math.Abs(pv.BasePxPerPt - basePx) / basePx > 0.01)
                return () => RenderBase(pv, basePx);
        }
        if (_pinching) return null;
        foreach (var i in visible)
            if (!_model!.LinksLoaded(i)) return () => _model.LoadLinksAsync(i);
        foreach (var i in visible)
        {
            if (BaseScale(i, pxPerPt) < pxPerPt * 0.999 && DetailJob(_pages[i], pxPerPt) is { } dj) return dj;
        }
        // prefetch neighbours, then free far pages
        foreach (var i in new[] { last + 1, first - 1, last + 2 })
        {
            if (i < 0 || i >= _pages.Count) continue;
            var pv = _pages[i];
            double basePx = BaseScale(i, pxPerPt);
            if (pv.BaseGeneration != pv.Generation || Math.Abs(pv.BasePxPerPt - basePx) / basePx > 0.01) return () => RenderBase(pv, basePx);
        }
        for (int i = 0; i < _pages.Count; i++)
            if ((i < first - 5 || i > last + 5) && _pages[i].Base.Source is not null) _pages[i].ReleaseImages();
        return null;
    }

    private double BaseScale(int i, double pxPerPt)
    {
        var s = _model!.PageSizes[i];
        double full = s.Width * pxPerPt * s.Height * pxPerPt;
        return full <= MaxFullPixels ? pxPerPt : pxPerPt * Math.Sqrt(MaxFullPixels / full);
    }

    private async Task RenderBase(PageView pv, double pxPerPt)
    {
        var s = _model!.PageSizes[pv.Index];
        int w = Math.Max(1, (int)Math.Round(s.Width * pxPerPt)), h = Math.Max(1, (int)Math.Round(s.Height * pxPerPt));
        int gen = pv.Generation;
        var bmp = await _model.Engine.RenderPageAsync(pv.Index, w, h);
        if (pv.Index >= _pages.Count || _pages[pv.Index] != pv) return;
        pv.Base.Source = DocumentModel.ToBitmapSource(bmp);
        pv.BaseGeneration = gen;
        pv.BasePxPerPt = pxPerPt;
        if (pv.DetailGeneration != gen) pv.Detail.Source = null;
    }

    private Func<Task>? DetailJob(PageView pv, double pxPerPt)
    {
        var s = _model!.PageSizes[pv.Index];
        int fullW = (int)Math.Round(s.Width * pxPerPt), fullH = (int)Math.Round(s.Height * pxPerPt);
        double ppd = PixelsPerDip;
        // visible part of the page, in page DIPs, grown by a margin
        double vx = _scroll.HorizontalOffset - _geo.Lefts[pv.Index], vy = _scroll.VerticalOffset - _geo.Tops[pv.Index];
        double mx = _scroll.ViewportWidth * 0.25, my = _scroll.ViewportHeight * 0.25;
        int x0 = (int)Math.Max(0, (vx - mx) * ppd), y0 = (int)Math.Max(0, (vy - my) * ppd);
        int x1 = (int)Math.Min(fullW, (vx + _scroll.ViewportWidth + mx) * ppd), y1 = (int)Math.Min(fullH, (vy + _scroll.ViewportHeight + my) * ppd);
        if (x1 <= x0 || y1 <= y0) return null;
        var want = new Int32Rect(x0, y0, x1 - x0, y1 - y0);
        // the visible core must be inside the current tile
        int cx0 = (int)Math.Max(0, vx * ppd), cy0 = (int)Math.Max(0, vy * ppd);
        int cx1 = (int)Math.Min(fullW, (vx + _scroll.ViewportWidth) * ppd), cy1 = (int)Math.Min(fullH, (vy + _scroll.ViewportHeight) * ppd);
        var d = pv.DetailRect;
        bool covered = pv.DetailGeneration == pv.Generation && Math.Abs(pv.DetailPxPerPt - pxPerPt) < 1e-9 && pv.Detail.Source is not null
            && cx0 >= d.X && cy0 >= d.Y && cx1 <= d.X + d.Width && cy1 <= d.Y + d.Height;
        if (covered) return null;
        return async () =>
        {
            int gen = pv.Generation;
            var tile = new PageBitmap(want.Width, want.Height);
            await _model.Engine.RenderAsync(pv.Index, tile, fullW, fullH, want.X, want.Y);
            if (Math.Abs(Scale * PixelsPerDip - pxPerPt) > 1e-9) return;  // zoom changed meanwhile
            pv.Detail.Source = DocumentModel.ToBitmapSource(tile);
            pv.Detail.Width = want.Width / ppd;
            pv.Detail.Height = want.Height / ppd;
            Canvas.SetLeft(pv.Detail, want.X / ppd);
            Canvas.SetTop(pv.Detail, want.Y / ppd);
            pv.DetailRect = want;
            pv.DetailPxPerPt = pxPerPt;
            pv.DetailGeneration = gen;
        };
    }

    /// <summary>This document went to the background (another tab): keep only the pictures of the pages in view.</summary>
    internal void Rest()
    {
        var (first, last) = VisibleRange();
        for (int i = 0; i < _pages.Count; i++) if (i < first || i > last) _pages[i].ReleaseImages();
    }

    // ---------------------------------------------------------------- overlays

    private static readonly Brush HitBrush = Frozen(Color.FromArgb(0x55, 0xFF, 0xD4, 0x00));
    private static readonly Brush CurrentHitBrush = Frozen(Color.FromArgb(0x88, 0xFF, 0x8C, 0x00));
    private static readonly Brush SelectionBrush = Frozen(Color.FromArgb(0x55, 0x33, 0x88, 0xFF));
    private static readonly Brush AccentBrush = Frozen(Color.FromRgb(0x1E, 0x6B, 0xE6));

    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    private void RedrawOverlays()
    {
        if (_model is null) return;
        double s = Scale;
        foreach (var pv in _pages) pv.Overlay.Children.Clear();
        if (_pages.Count == 0) return;
        void AddRect(PageView pv, Rect r, Brush fill)
        {
            var e = new Rectangle { Width = Math.Max(1, r.Width * s), Height = Math.Max(1, r.Height * s), Fill = fill, IsHitTestVisible = false };
            Canvas.SetLeft(e, r.X * s);
            Canvas.SetTop(e, r.Y * s);
            pv.Overlay.Children.Add(e);
        }
        foreach (var pv in _pages)
        {
            var (all, current) = _model.HitRects(pv.Index);
            foreach (var r in all) AddRect(pv, r, HitBrush);
            foreach (var r in current) AddRect(pv, r, CurrentHitBrush);
        }
        if (_model.Selection is { } sel && sel.Page < _pages.Count)
            foreach (var r in _model.SelectionRects) AddRect(_pages[sel.Page], r, SelectionBrush);
        if (_model.Pending is { } p && p.Page < _pages.Count) AddPendingSignature(_pages[p.Page], p, s);
    }

    private void AddPendingSignature(PageView pv, PendingSignature p, double s)
    {
        var r = p.Rect;
        var frame = new Grid { Width = r.Width * s, Height = r.Height * s };
        frame.Children.Add(new Image { Source = p.Signature.Image, Stretch = Stretch.Fill });
        var move = new Thumb { Cursor = Cursors.SizeAll, Opacity = 0, ToolTip = "Drag to move. Enter places it, Esc removes it." };
        frame.Children.Add(move);
        frame.Children.Add(new Border { BorderBrush = AccentBrush, BorderThickness = new Thickness(1.5), IsHitTestVisible = false });
        var resize = new Thumb
        {
            Width = 14, Height = 14, Cursor = Cursors.SizeNWSE, Background = AccentBrush,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -7, -7), ToolTip = "Drag to resize",
        };
        frame.Children.Add(resize);
        Canvas.SetLeft(frame, r.X * s);
        Canvas.SetTop(frame, r.Y * s);
        pv.Overlay.Children.Add(frame);

        // small action bar above the signature
        var bar = new StackPanel { Orientation = Orientation.Horizontal };
        Button Btn(string glyph, string tip, Action a)
        {
            var b = new Button
            {
                Content = new TextBlock { Text = glyph, FontFamily = Icons.Font, FontSize = 13 },
                ToolTip = tip, Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(0, 0, 4, 0), Focusable = false,
            };
            b.Click += (_, _) => { a(); Focus(); };
            return b;
        }
        bar.Children.Add(Btn(Icons.Accept, "Place signature (Enter)", () => _model!.CommitPendingSignature()));
        bar.Children.Add(Btn(Icons.Cancel, "Remove (Esc)", () => _model!.DiscardPendingSignature()));
        Canvas.SetLeft(bar, r.X * s);
        Canvas.SetTop(bar, Math.Max(0, r.Y * s - 34));
        pv.Overlay.Children.Add(bar);

        // live drag (model updated on completion, so the overlay is not rebuilt mid-drag)
        double dx = 0, dy = 0, dw = 0, dh = 0;
        double aspect = r.Height / Math.Max(1, r.Width);
        move.DragDelta += (_, e) =>
        {
            dx += e.HorizontalChange; dy += e.VerticalChange;
            Canvas.SetLeft(frame, r.X * s + dx); Canvas.SetTop(frame, r.Y * s + dy);
            Canvas.SetLeft(bar, r.X * s + dx); Canvas.SetTop(bar, Math.Max(0, r.Y * s + dy - 34));
        };
        move.DragCompleted += (_, _) => _model!.MovePendingSignature(new Rect(r.X + dx / s, r.Y + dy / s, r.Width, r.Height));
        resize.DragDelta += (_, e) =>
        {
            dw = Math.Max(20 * s - r.Width * s, dw + e.HorizontalChange);
            dh = dw * aspect;  // keep the signature's proportions
            frame.Width = r.Width * s + dw; frame.Height = r.Height * s + dh;
        };
        resize.DragCompleted += (_, _) => _model!.MovePendingSignature(new Rect(r.X, r.Y, r.Width + dw / s, r.Height + dh / s));
    }

    // ---------------------------------------------------------------- mouse

    private int _dragPage = -1;
    private Polyline? _ink;
    private List<Point>? _inkPoints;
    private Point _lastDrag, _downAt;
    private PdfLink? _downLink;

    /// <summary>Page under a point (host coordinates) and the display-point position on it.</summary>
    private (int Page, Point Display)? Hit(Point host, bool clampToPage = false)
    {
        if (_pages.Count == 0 || _model is null) return null;
        int i = _geo.PageAt(host.X, host.Y);
        var pv = _pages[i];
        double x = host.X - _geo.Lefts[i], y = host.Y - _geo.Tops[i];
        if (!clampToPage && (x < 0 || y < 0 || x > pv.Width || y > pv.Height)) return null;
        double s = Scale;
        return (i, new Point(Math.Clamp(x, 0, pv.Width) / s, Math.Clamp(y, 0, pv.Height) / s));
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        Focus();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.OriginalSource is DependencyObject d && FindParent<Thumb>(d) is not null) return;
        if (e.OriginalSource is DependencyObject d2 && FindParent<Button>(d2) is not null) return;
        if (LeftDown(e.GetPosition(_host), e.ClickCount, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))) e.Handled = true;
    }

    // ---- input entry points shared by real events and test scripts (host = canvas coordinates)

    /// <summary>Canvas coordinates of a display point on a page.</summary>
    internal Point HostPoint(int page, Point display) => new(_geo.Lefts[page] + display.X * Scale, _geo.Tops[page] + display.Y * Scale);

    internal bool LeftDown(Point host, int clickCount, bool shift)
    {
        if (_model is null || _model.State != LoadState.Ready || _pinching) return false;
        var hit = Hit(host);
        if (_model.Pending is not null) _model.CommitPendingSignature();  // a click outside places it
        if (hit is not { } h) return false;
        switch (_model.Tool)
        {
            case Tool.Select or Tool.Highlight or Tool.Underline or Tool.StrikeOut:
                _dragPage = h.Page;
                _lastDrag = _downAt = host;
                _downLink = _model.Tool == Tool.Select && clickCount == 1 && !shift ? _model.LinkAt(h.Page, h.Display) : null;
                CaptureMouse();
                _model.MouseDown(h.Page, h.Display, clickCount, shift);
                break;
            case Tool.Ink:
                _dragPage = h.Page;
                _inkPoints = [h.Display];
                _ink = new Polyline { Stroke = new SolidColorBrush(Color.FromRgb(0x14, 0x3C, 0xC8)), StrokeThickness = 2 * Scale, StrokeLineJoin = PenLineJoin.Round };
                _ink.Points.Add(new Point(h.Display.X * Scale, h.Display.Y * Scale));
                _pages[h.Page].InkLayer.Children.Add(_ink);
                CaptureMouse();
                break;
            case Tool.Note:
            {
                var text = Prompt.Text(Window.GetWindow(this), "Add note", "Note text:", multiline: true);
                if (text is not null) _model.AddNote(h.Page, h.Display, text);
                break;
            }
            case Tool.Text:
            {
                var r = Prompt.TextWithSize(Window.GetWindow(this), "Add text", "Text to place on the page (new lines allowed):");
                if (r is { } t) _model.AddText(h.Page, h.Display, t.Text, t.Size);
                break;
            }
            case Tool.Signature:
                _model.PlaceArmedSignature(h.Page, h.Display);
                break;
        }
        return true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        MoveTo(e.GetPosition(_host), e.LeftButton == MouseButtonState.Pressed, e.GetPosition(_scroll));
    }

    internal void MoveTo(Point host, bool leftPressed, Point? inScroll = null)
    {
        if (_model is null) return;
        if (_dragPage >= 0 && leftPressed)
        {
            var pv = _pages[_dragPage];
            double s = Scale;
            var display = new Point(Math.Clamp(host.X - _geo.Lefts[_dragPage], 0, pv.Width) / s, Math.Clamp(host.Y - _geo.Tops[_dragPage], 0, pv.Height) / s);
            if (_ink is not null && _inkPoints is not null)
            {
                _inkPoints.Add(display);
                _ink.Points.Add(new Point(display.X * s, display.Y * s));
            }
            else if ((host - _lastDrag).Length >= 2)
            {
                _lastDrag = host;
                _model.MouseDragged(_dragPage, display);
            }
            if (inScroll is { } sp) AutoScroll(sp);
            return;
        }
        UpdateCursor(Hit(host));
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_model is not null) _model.HoverAddress = null;
    }

    /// <summary>Drops the line being drawn (a second finger came down to pinch).</summary>
    private void CancelDrag()
    {
        if (_ink is not null && _dragPage >= 0) _pages[_dragPage].InkLayer.Children.Remove(_ink);
        else _model?.ClearSelection();
        _ink = null;
        _inkPoints = null;
        _downLink = null;
        _dragPage = -1;
        ReleaseMouseCapture();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        LeftUp(e.GetPosition(_host));
    }

    internal void LeftUp(Point host)
    {
        if (_model is null || _dragPage < 0) return;
        var pv = _pages[_dragPage];
        double s = Scale;
        var display = new Point(Math.Clamp(host.X - _geo.Lefts[_dragPage], 0, pv.Width) / s, Math.Clamp(host.Y - _geo.Tops[_dragPage], 0, pv.Height) / s);
        if (_ink is not null && _inkPoints is not null)
        {
            if (_inkPoints.Count > 1) _model.AddInk(_dragPage, [_inkPoints.ToList()]);
            var layer = pv.InkLayer;
            var stroke = _ink;
            // keep the stroke visible until the re-render lands
            Dispatcher.BeginInvoke(async () => { await Task.Delay(400); layer.Children.Remove(stroke); });
            _ink = null;
            _inkPoints = null;
        }
        else
        {
            _model.MouseUp(_dragPage, display);
            // a click, not a drag over the link's text to select it
            if (_downLink is { } link && (host - _downAt).Length < 5) _model.Follow(link, Here());
            _downLink = null;
        }
        _dragPage = -1;
        ReleaseMouseCapture();
    }

    private void AutoScroll(Point inScroll)
    {
        const double edge = 24, step = 18;
        if (inScroll.Y < edge) _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset - step);
        else if (inScroll.Y > _scroll.ViewportHeight - edge) _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset + step);
    }

    private void UpdateCursor((int Page, Point Display)? hit)
    {
        if (_model is null) return;
        var link = _model.Tool == Tool.Select && hit is { } h ? _model.LinkAt(h.Page, h.Display) : null;
        _model.HoverAddress = link?.Uri;
        Cursor = _model.Tool switch
        {
            Tool.Highlight or Tool.Underline or Tool.StrikeOut => Cursors.IBeam,
            Tool.Ink => Cursors.Pen,
            Tool.Note or Tool.Text or Tool.Signature => Cursors.Cross,
            _ => link is not null ? Cursors.Hand : FieldCursor(hit),
        };
    }

    private Cursor? FieldCursor((int Page, Point Display)? hit)
    {
        if (hit is not { } h || _model?.CachedFields(h.Page) is not { } fields) return null;
        foreach (var (rect, type) in fields)
            if (rect.Contains(h.Display))
                return type is FieldType.Text or FieldType.ComboBox ? Cursors.IBeam : Cursors.Hand;
        return null;
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        if (_model is null || Hit(e.GetPosition(_host)) is not { } h) return;
        e.Handled = true;
        _ = ShowContextMenu(h.Page, h.Display);
    }

    private async Task ShowContextMenu(int page, Point display)
    {
        var model = _model!;
        var menu = new ContextMenu();
        MenuItem Item(string header, Action a, string? gesture = null)
        {
            var mi = new MenuItem { Header = header, InputGestureText = gesture ?? "" };
            mi.Click += (_, _) => a();
            menu.Items.Add(mi);
            return mi;
        }
        if (model.Selection is not null)
        {
            Item("Copy", model.CopySelection, "Ctrl+C");
            Item("Highlight", () => model.MarkupSelection(MarkupKind.Highlight));
            Item("Underline", () => model.MarkupSelection(MarkupKind.Underline));
            Item("Strike out", () => model.MarkupSelection(MarkupKind.StrikeOut));
            menu.Items.Add(new Separator());
        }
        if (model.LinkAt(page, display)?.Uri is { } address)
        {
            Item("Copy link address", () => Clipboard.SetText(address));
            menu.Items.Add(new Separator());
        }
        if (await model.AnnotationAtAsync(page, display) is { } annot)
        {
            Item("Delete annotation", () => model.DeleteAnnotation(page, annot.Index));
            menu.Items.Add(new Separator());
        }
        Item("Rotate page right", () => model.Rotate(page, 1));
        Item("Rotate page left", () => model.Rotate(page, -1));
        var del = Item("Delete page", () => model.DeletePage(page));
        del.IsEnabled = model.PageCount > 1;
        menu.PlacementTarget = this;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    /// <summary>
    /// A mouse wheel turns in steps of 120. Touchpads send many small ones, and a pinch on a touchpad
    /// arrives as a wheel with Ctrl held, so every step counts for its size.
    /// </summary>
    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        base.OnPreviewMouseWheel(e);
        if (_model is null || _pages.Count == 0) return;
        e.Handled = true;
        double steps = e.Delta / 120.0;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) ZoomAt(e.GetPosition(_scroll), Math.Pow(1.1, steps));
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) Pan(-steps * 48, 0);
        else
        {
            int lines = SystemParameters.WheelScrollLines;  // -1: a screen at a time
            Pan(0, -steps * (lines < 0 ? _scroll.ViewportHeight * 0.9 : lines * 16));
        }
    }

    /// <summary>Zooms by a factor with the point under the mouse or fingers staying where it is.</summary>
    private void ZoomAt(Point at, double factor, Point? movedTo = null)
    {
        if (_model is null) return;
        double before = _model.Zoom;
        _zoomAnchor = at;
        _zoomTarget = movedTo;
        _model.Zoom *= factor;
        _zoomAnchor = _zoomTarget = null;
        if (movedTo is { } to && _model.Zoom == before) Pan(at.X - to.X, at.Y - to.Y);  // at the zoom limit
    }

    /// <summary>Scrolls by a distance. The scroll viewer moves late, so earlier moves are applied first.</summary>
    internal void Pan(double dx, double dy)
    {
        _scroll.UpdateLayout();
        if (dx != 0) _scroll.ScrollToHorizontalOffset(_scroll.HorizontalOffset + dx);
        if (dy != 0) _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset + dy);
    }

    // ---------------------------------------------------------------- keyboard

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) return;  // Alt+Left goes back; the rest is the menu's
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (HandleKey(key, Keyboard.Modifiers.HasFlag(ModifierKeys.Control))) e.Handled = true;
    }

    /// <summary>Set by the window: leaves full screen and returns true when it was on.</summary>
    internal Func<bool>? LeaveFullScreen { get; set; }

    internal bool HandleKey(Key key, bool ctrl)
    {
        if (_model is null || _model.State != LoadState.Ready) return false;
        if (_model.Pending is not null)
        {
            if (key == Key.Enter) { _model.CommitPendingSignature(); return true; }
            if (key is Key.Escape or Key.Delete or Key.Back) { _model.DiscardPendingSignature(); return true; }
        }
        if (_model.HasFormFocus)
        {
            FormKey? fk = key switch
            {
                Key.Back => FormKey.Backspace, Key.Delete => FormKey.Delete, Key.Enter => FormKey.Enter,
                Key.Tab => FormKey.Tab, Key.Left => FormKey.Left, Key.Right => FormKey.Right,
                Key.Home => FormKey.Home, Key.End => FormKey.End, _ => null,
            };
            if (fk is { } k && !ctrl) { _model.Key(k); return true; }
            if (key == Key.Escape) { _model.LeaveForm(); return true; }
            if (ctrl && key == Key.V && Clipboard.ContainsText())
            {
                _model.TypeText(Clipboard.GetText().Replace("\r\n", "\r").Replace('\n', '\r'));
                return true;
            }
            if (!ctrl && key is Key.Up or Key.Down) return true;  // keep focus in the field
        }
        if (ctrl && key == Key.C) { _model.CopySelection(); return true; }
        if (ctrl && key == Key.A) { _model.SelectAllOnPage(); return true; }
        if (ctrl && key is not (Key.Home or Key.End)) return false;
        switch (key)
        {
            case Key.Escape when LeaveFullScreen?.Invoke() == true: return true;
            case Key.Escape:
                if (_model.Selection is not null) _model.ClearSelection();
                else if (_model.Tool != Tool.Select) _model.SetTool(Tool.Select);
                else _model.ClearSearch();
                return true;
            case Key.Down: _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset + 48); return true;
            case Key.Up: _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset - 48); return true;
            case Key.Right when _scroll.ScrollableWidth <= 0: StepPage(1); return true;
            case Key.Left when _scroll.ScrollableWidth <= 0: StepPage(-1); return true;
            case Key.Right: _scroll.ScrollToHorizontalOffset(_scroll.HorizontalOffset + 48); return true;
            case Key.Left: _scroll.ScrollToHorizontalOffset(_scroll.HorizontalOffset - 48); return true;
            case Key.PageDown or Key.Space when RowFits: StepPage(1); return true;
            case Key.PageUp when RowFits: StepPage(-1); return true;
            case Key.PageDown or Key.Space: _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset + _scroll.ViewportHeight * 0.9); return true;
            case Key.PageUp: _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset - _scroll.ViewportHeight * 0.9); return true;
            case Key.Home: _model.GoTo(0); return true;
            case Key.End: _model.GoTo(_model.PageCount - 1); return true;
        }
        return false;
    }

    protected override void OnPreviewTextInput(TextCompositionEventArgs e)
    {
        base.OnPreviewTextInput(e);
        if (HandleText(e.Text)) e.Handled = true;
    }

    internal bool HandleText(string input)
    {
        if (_model is null || !_model.HasFormFocus) return false;
        var text = new string(input.Where(c => c >= ' ' && c != '\x7f').ToArray());
        if (text.Length == 0) return false;
        _model.TypeText(text);
        return true;
    }

    private static T? FindParent<T>(DependencyObject d) where T : DependencyObject
    {
        for (var p = d; p is not null; p = p is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(p) : LogicalTreeHelper.GetParent(p))
            if (p is T t) return t;
        return null;
    }
}

/// <summary>Segoe Fluent Icons (Windows 11) with the Segoe MDL2 Assets fallback (Windows 10).</summary>
public static class Icons
{
    public static readonly FontFamily Font = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    public const string Open = "", Save = "", Print = "", ZoomIn = "", ZoomOut = "",
        Search = "", Up = "", Down = "", Rotate = "", Delete = "", Add = "",
        Edit = "", Highlight = "", Underline = "", Font_ = "", Note = "", Nav = "",
        FitPage = "", Select = "", Ink = "", Copy = "", Lock = "", Info = "",
        Strike = "", Cancel = "", Accept = "", Pen = "";
}
