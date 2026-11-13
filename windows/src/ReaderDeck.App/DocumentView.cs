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
public sealed class DocumentView : Grid
{
    private const double Gap = 14, Pad = 24;
    private const double MaxFullPixels = 12_000_000;  // above: lower-res base + sharp viewport tile

    private readonly ScrollViewer _scroll;
    private readonly Canvas _host = new() { UseLayoutRounding = true };
    private readonly List<PageView> _pages = [];
    private double[] _tops = [];
    private double[] _lefts = [];
    private DocumentModel? _model;
    private bool _pumping, _suppressCurrentPage;
    internal readonly Dictionary<string, int> Counters = new();
    private void Count(string k) => Counters[k] = Counters.GetValueOrDefault(k) + 1;
    internal string DebugScroll() =>
        $"offset={_scroll.VerticalOffset:F0} extent={_scroll.ExtentHeight:F0} viewport={_scroll.ViewportHeight:F0} " +
        $"pageAtTop={(_tops.Length > 0 ? PageAtY(_scroll.VerticalOffset + _scroll.ViewportHeight / 3) : -1)} suppress={_suppressCurrentPage}";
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
            PanningMode = PanningMode.Both,
        };
        Children.Add(_scroll);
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
                _model.FitWidthRequested -= FitWidth;
            }
            _model = value;
            if (_model is not null)
            {
                _model.PropertyChanged += OnModelChanged;
                _model.PagesChanged += OnPagesChanged;
                _model.LayoutChanged += Rebuild;
                _model.OverlaysChanged += RedrawOverlays;
                _model.ScrollRequested += ScrollTo;
                _model.FitWidthRequested += FitWidth;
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
        int n = _pages.Count;
        _tops = new double[n];
        _lefts = new double[n];
        double maxW = 0;
        for (int i = 0; i < n; i++) maxW = Math.Max(maxW, Snap(_model.PageSizes[i].Width * s));
        double contentW = Math.Max(maxW + 2 * Pad, _scroll.ViewportWidth);
        double y = Pad;
        for (int i = 0; i < n; i++)
        {
            double w = Snap(_model.PageSizes[i].Width * s), h = Snap(_model.PageSizes[i].Height * s);
            _tops[i] = Snap(y);
            _lefts[i] = Snap(Math.Max(Pad, (contentW - w) / 2));
            var pv = _pages[i];
            pv.SetSize(w, h);
            SetLeft(pv, _lefts[i]);
            SetTop(pv, _tops[i]);
            y += h + Gap;
        }
        _host.Width = contentW;
        _host.Height = y - Gap + Pad;
        if (Math.Abs(_layoutScale - s) > 1e-9)
        {
            foreach (var p in _pages) { p.Detail.Source = null; p.DetailGeneration = -1; }
            _layoutScale = s;
        }
    }

    private static void SetLeft(UIElement e, double v) => Canvas.SetLeft(e, v);
    private static void SetTop(UIElement e, double v) => Canvas.SetTop(e, v);

    /// <summary>Re-lays out after zoom/size changes keeping the point under <paramref name="anchor"/> (viewport coords) still.</summary>
    private void RelayoutKeepingAnchor(Point? anchor)
    {
        Count("relayout");
        if (_model is null || _pages.Count == 0) { Layout(); return; }
        var a = anchor ?? new Point(_scroll.ViewportWidth / 2, Math.Min(_scroll.ViewportHeight / 3, 120));
        double hostX = _scroll.HorizontalOffset + a.X, hostY = _scroll.VerticalOffset + a.Y;
        int page = PageAtY(hostY);
        double fx = (hostX - _lefts[page]) / Math.Max(1, _pages[page].Width);
        double fy = (hostY - _tops[page]) / Math.Max(1, _pages[page].Height);
        Layout();
        _host.UpdateLayout();
        _scroll.UpdateLayout();
        if (_scrollTarget is { } t) ApplyScroll(t.Page, t.Rect);  // an explicit jump wins over the anchor
        else
        {
            _scroll.ScrollToHorizontalOffset(_lefts[page] + fx * _pages[page].Width - a.X);
            _scroll.ScrollToVerticalOffset(_tops[page] + fy * _pages[page].Height - a.Y);
        }
        RedrawOverlays();
        Pump();
    }

    private int PageAtY(double hostY)
    {
        if (_tops.Length == 0) return 0;
        int lo = 0, hi = _tops.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (_tops[mid] <= hostY) lo = mid; else hi = mid - 1;
        }
        return lo;
    }

    private (int First, int Last) VisibleRange()
    {
        if (_pages.Count == 0) return (0, -1);
        double top = _scroll.VerticalOffset, bottom = top + Math.Max(1, _scroll.ViewportHeight);
        int first = PageAtY(top);
        if (first < _pages.Count - 1 && _tops[first] + _pages[first].Height < top) first++;
        int last = PageAtY(bottom);
        return (first, Math.Max(first, last));
    }

    private void UpdateCurrentPage()
    {
        if (_model is null || _pages.Count == 0 || _suppressCurrentPage) return;
        int p = PageAtY(_scroll.VerticalOffset + _scroll.ViewportHeight / 3);
        if (p != _model.CurrentPage) _model.CurrentPage = p;
    }

    /// <summary>
    /// An explicit jump (go to page, bookmark, search hit, restored position).
    /// ScrollViewer applies offsets lazily, so a zoom relayout queued in the same
    /// turn could otherwise override it: the target is kept until layout has
    /// settled and applied again then.
    /// </summary>
    private (int Page, Rect? Rect)? _scrollTarget;

    private void ScrollTo(int page, Rect? rect)
    {
        if (page < 0 || page >= _pages.Count) return;
        _scrollTarget = (page, rect);
        _suppressCurrentPage = true;
        _scroll.UpdateLayout();
        ApplyScroll(page, rect);
        Dispatcher.BeginInvoke(() =>
        {
            if (_scrollTarget is { } t) ApplyScroll(t.Page, t.Rect);
            _scrollTarget = null;
            Dispatcher.BeginInvoke(() => { _suppressCurrentPage = false; UpdateCurrentPage(); }, System.Windows.Threading.DispatcherPriority.Background);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
        Pump();
    }

    private void ApplyScroll(int page, Rect? rect)
    {
        if (page < 0 || page >= _pages.Count) return;
        double s = Scale;
        if (rect is { } r)
        {
            double y = _tops[page] + r.Top * s, x = _lefts[page] + r.Left * s;
            bool visibleY = y >= _scroll.VerticalOffset + 20 && y + r.Height * s <= _scroll.VerticalOffset + _scroll.ViewportHeight - 20;
            if (!visibleY) _scroll.ScrollToVerticalOffset(y - _scroll.ViewportHeight / 3);
            if (x < _scroll.HorizontalOffset || x + r.Width * s > _scroll.HorizontalOffset + _scroll.ViewportWidth)
                _scroll.ScrollToHorizontalOffset(x - _scroll.ViewportWidth / 3);
        }
        else
        {
            _scroll.ScrollToVerticalOffset(_tops[page] - Gap / 2);
        }
    }

    private void FitWidth()
    {
        if (_model is null || _model.PageCount == 0) return;
        double maxPt = Enumerable.Range(Math.Max(0, _model.CurrentPage - 2), Math.Min(5, _model.PageCount))
            .Where(i => i < _model.PageCount).Max(i => _model.PageSizes[i].Width);
        double avail = _scroll.ViewportWidth - 2 * Pad;
        if (avail > 50) _model.Zoom = avail / (maxPt * 96.0 / 72.0);
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DocumentModel.Zoom) && Math.Abs(_layoutScale - Scale) > 1e-9) RelayoutKeepingAnchor(_zoomAnchor);
        else if (e.PropertyName == nameof(DocumentModel.State)) Rebuild();
        else if (e.PropertyName == nameof(DocumentModel.Tool)) { UpdateCursor(null); }
        _zoomAnchor = null;
    }

    private Point? _zoomAnchor;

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
        var visible = Enumerable.Range(first, last - first + 1).OrderBy(i => Math.Abs(_tops[i] + _pages[i].Height / 2 - center)).ToList();

        foreach (var i in visible)
        {
            var pv = _pages[i];
            if (_model!.CachedTransform(i) is null) return async () => { await _model.TransformAsync(i); RedrawOverlays(); };
            if (_model.FormType != FormType.None && _model.CachedFields(i) is null) return () => _model.LoadFieldsAsync(i);
            double basePx = BaseScale(i, pxPerPt);
            if (pv.BaseGeneration != pv.Generation || Math.Abs(pv.BasePxPerPt - basePx) / basePx > 0.01)
                return () => RenderBase(pv, basePx);
        }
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
        double vx = _scroll.HorizontalOffset - _lefts[pv.Index], vy = _scroll.VerticalOffset - _tops[pv.Index];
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
    private Point _lastDrag;

    /// <summary>Page under a point (host coordinates) and the display-point position on it.</summary>
    private (int Page, Point Display)? Hit(Point host, bool clampToPage = false)
    {
        if (_pages.Count == 0 || _model is null) return null;
        int i = PageAtY(host.Y);
        if (i > 0 && host.Y < _tops[i]) i--;
        var pv = _pages[i];
        double x = host.X - _lefts[i], y = host.Y - _tops[i];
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
    internal Point HostPoint(int page, Point display) => new(_lefts[page] + display.X * Scale, _tops[page] + display.Y * Scale);

    internal bool LeftDown(Point host, int clickCount, bool shift)
    {
        if (_model is null || _model.State != LoadState.Ready) return false;
        var hit = Hit(host);
        if (_model.Pending is not null) _model.CommitPendingSignature();  // a click outside places it
        if (hit is not { } h) return false;
        switch (_model.Tool)
        {
            case Tool.Select or Tool.Highlight or Tool.Underline or Tool.StrikeOut:
                _dragPage = h.Page;
                _lastDrag = host;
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
            var display = new Point(Math.Clamp(host.X - _lefts[_dragPage], 0, pv.Width) / s, Math.Clamp(host.Y - _tops[_dragPage], 0, pv.Height) / s);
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
        var display = new Point(Math.Clamp(host.X - _lefts[_dragPage], 0, pv.Width) / s, Math.Clamp(host.Y - _tops[_dragPage], 0, pv.Height) / s);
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
        Cursor = _model.Tool switch
        {
            Tool.Highlight or Tool.Underline or Tool.StrikeOut => Cursors.IBeam,
            Tool.Ink => Cursors.Pen,
            Tool.Note or Tool.Text or Tool.Signature => Cursors.Cross,
            _ => FieldCursor(hit),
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

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        base.OnPreviewMouseWheel(e);
        if (_model is null || !Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        e.Handled = true;
        _zoomAnchor = e.GetPosition(_scroll);
        _model.Zoom *= e.Delta > 0 ? 1.1 : 1 / 1.1;
    }

    // ---------------------------------------------------------------- keyboard

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (HandleKey(key, Keyboard.Modifiers.HasFlag(ModifierKeys.Control))) e.Handled = true;
    }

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
        switch (key)
        {
            case Key.Escape:
                if (_model.Selection is not null) _model.ClearSelection();
                else if (_model.Tool != Tool.Select) _model.SetTool(Tool.Select);
                else _model.ClearSearch();
                return true;
            case Key.Down: _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset + 48); return true;
            case Key.Up: _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset - 48); return true;
            case Key.Right when _scroll.ScrollableWidth <= 0: _model.GoTo(_model.CurrentPage + 1); return true;
            case Key.Left when _scroll.ScrollableWidth <= 0: _model.GoTo(_model.CurrentPage - 1); return true;
            case Key.Right: _scroll.ScrollToHorizontalOffset(_scroll.HorizontalOffset + 48); return true;
            case Key.Left: _scroll.ScrollToHorizontalOffset(_scroll.HorizontalOffset - 48); return true;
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
