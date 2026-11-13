using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ReaderDeck.Engine;

namespace ReaderDeck.App;

public enum Tool { Select, Highlight, Underline, StrikeOut, Ink, Note, Text, Signature }

public enum LoadState { Empty, Loading, NeedsPassword, UnsupportedSecurity, Failed, Ready }

/// <summary>Text selection: char indices on one page.</summary>
public readonly record struct TextSelection(int Page, int Anchor, int Focus)
{
    public int Start => Math.Min(Anchor, Focus);
    public int Count => Math.Abs(Focus - Anchor) + 1;
}

/// <summary>A placed-but-not-yet-written signature (movable, resizable overlay).</summary>
public sealed record PendingSignature(Signature Signature, int Page, Rect Rect);

/// <summary>
/// One open PDF (port of macOS DocumentModel.swift). UI state lives here; every
/// PDFium call goes through <see cref="Engine"/> (serialised on the PDFium
/// thread). Input events are processed in order through <see cref="Enqueue"/>.
///
/// Geometry: "display points" = PDF points of the page as shown (rotation
/// applied), origin top-left. The view multiplies by its zoom scale.
/// </summary>
public sealed class DocumentModel : INotifyPropertyChanged
{
    public PdfEngine Engine { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;
    /// <summary>Page pixels changed: re-render these pages.</summary>
    public event Action<IReadOnlyCollection<int>>? PagesChanged;
    /// <summary>Page count / sizes changed: rebuild the layout.</summary>
    public event Action? LayoutChanged;
    /// <summary>Selection, search hits, pending signature changed: redraw overlays.</summary>
    public event Action? OverlaysChanged;
    /// <summary>Scroll so that the page (and optionally a display rect on it) is visible.</summary>
    public event Action<int, Rect?>? ScrollRequested;
    public event Action? FitWidthRequested;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    // ---------------------------------------------------------------- state

    private string? _path, _password;
    private LoadState _state = LoadState.Empty;
    private string _message = "";
    private string _title = "ReaderDeck";
    private double _zoom = 1.0;
    private int _currentPage;
    private Tool _tool = Tool.Select;
    private bool _isDirty, _isSearching;
    private string? _status;
    private FormType _formType;
    private bool _isSigned;
    private string _securityDescription = "";
    private string _unsupportedFilter = "";
    private bool _wrongPassword;

    public string? FilePath { get => _path; private set { Set(ref _path, value); Raise(nameof(FileName)); } }
    public string FileName => _path is null ? "" : Path.GetFileName(_path);
    public LoadState State { get => _state; private set => Set(ref _state, value); }
    public string Message { get => _message; private set => Set(ref _message, value); }
    public string Title { get => _title; private set => Set(ref _title, value); }
    public double Zoom { get => _zoom; set => Set(ref _zoom, Math.Clamp(value, 0.1, 8)); }
    public int CurrentPage { get => _currentPage; set { Set(ref _currentPage, value); Raise(nameof(PageLabel)); } }
    public Tool Tool { get => _tool; private set => Set(ref _tool, value); }
    public bool IsDirty { get => _isDirty; private set => Set(ref _isDirty, value); }
    public string? Status { get => _status; set => Set(ref _status, value); }
    public FormType FormType { get => _formType; private set => Set(ref _formType, value); }
    public bool IsSigned { get => _isSigned; private set => Set(ref _isSigned, value); }
    public string SecurityDescription { get => _securityDescription; private set => Set(ref _securityDescription, value); }
    public string UnsupportedFilter { get => _unsupportedFilter; private set => Set(ref _unsupportedFilter, value); }
    public bool WrongPassword { get => _wrongPassword; private set => Set(ref _wrongPassword, value); }
    public bool IsSearching { get => _isSearching; private set => Set(ref _isSearching, value); }

    public PdfSize[] PageSizes { get; private set; } = [];
    public int PageCount => PageSizes.Length;
    public string PageLabel => PageCount == 0 ? "" : $"{CurrentPage + 1} / {PageCount}";
    public IReadOnlyList<OutlineItem> Outline { get; private set; } = [];

    public Size DisplaySize(int page) =>
        page >= 0 && page < PageSizes.Length ? new Size(PageSizes[page].Width, PageSizes[page].Height) : new Size(612, 792);

    // ---------------------------------------------------------------- serial queue

    private Task _tail = Task.CompletedTask;

    /// <summary>Runs <paramref name="work"/> on the UI thread after all previously enqueued work.</summary>
    public void Enqueue(Func<Task> work)
    {
        var previous = _tail;
        _tail = Run();
        async Task Run()
        {
            try { await previous; } catch { /* reported by its own run */ }
            try { await work(); }
            catch (Exception e) { Status = e is PdfEngineException ? e.Message : $"Error: {e.Message}"; }
        }
    }

    /// <summary>Waits until everything queued so far has run (does not commit a pending signature).</summary>
    public Task DrainAsync() => _tail;

    /// <summary>Commits pending work and waits until everything queued has run (save and print).</summary>
    public async Task FinishPendingEditsAsync()
    {
        CommitPendingSignature();
        await _tail;
    }

    // ---------------------------------------------------------------- open

    public async Task OpenAsync(string path, string? password = null)
    {
        FilePath = Path.GetFullPath(path);
        _password = password;
        Title = Path.GetFileName(path);
        State = LoadState.Loading;
        var result = await Engine.OpenAsync(FilePath, password);
        switch (result)
        {
            case OpenResult.Ok:
                await LoadDocumentInfoAsync();
                State = LoadState.Ready;
                AppSettings.Current.NoteRecent(FilePath);
                RestorePosition();
                break;
            case OpenResult.PasswordRequired:
                WrongPassword = false; State = LoadState.NeedsPassword; break;
            case OpenResult.WrongPassword:
                WrongPassword = true; State = LoadState.NeedsPassword; break;
            case OpenResult.UnsupportedSecurity u:
                UnsupportedFilter = u.Filter ?? "unknown"; State = LoadState.UnsupportedSecurity; break;
            case OpenResult.Corrupt:
                Message = "The file is damaged or is not a PDF."; State = LoadState.Failed; break;
            case OpenResult.Other o:
                Message = o.Code == 2 ? "The file could not be read." : $"Could not open the file (PDFium error {o.Code})."; State = LoadState.Failed; break;
        }
    }

    public Task RetryAsync(string password) => FilePath is null ? Task.CompletedTask : OpenAsync(FilePath, password);

    private async Task LoadDocumentInfoAsync()
    {
        PageSizes = await Engine.PageSizesAsync();
        _transforms.Clear();
        _fields.Clear();
        _thumbs.Clear();
        FormType = await Engine.FormTypeAsync();
        IsSigned = await Engine.IsSignedAsync();
        Outline = await Engine.OutlineAsync();
        var sec = await Engine.SecurityInfoAsync();
        SecurityDescription = sec.Filter == SecurityFilter.None ? "" : $"{sec.FilterName} {sec.CipherDescription}";
        var t = await Engine.MetadataAsync("Title");
        Title = string.IsNullOrWhiteSpace(t) ? FileName : $"{FileName} — {t}";
        await Engine.SetFieldHighlightAsync(0xCCD7FF, 90);  // Acrobat-style field tint
        CurrentPage = 0;
        Raise(nameof(PageCount));
        Raise(nameof(Outline));
        LayoutChanged?.Invoke();
    }

    public Task CloseAsync() => Engine.CloseAsync();

    private void RestorePosition()
    {
        if (FilePath is null || AppSettings.Current.PositionOf(FilePath) is not { } pos) return;
        Zoom = pos.Zoom;
        GoTo(pos.Page);
    }

    public void RememberPosition()
    {
        if (FilePath is not null && State == LoadState.Ready) AppSettings.Current.RememberPosition(FilePath, CurrentPage, Zoom);
    }

    // ---------------------------------------------------------------- coordinates

    private readonly Dictionary<int, PageTransform> _transforms = new();

    /// <summary>Page transform (cached; captures rotation and box origin).</summary>
    public async Task<PageTransform> TransformAsync(int page)
    {
        if (_transforms.TryGetValue(page, out var t)) return t;
        t = await Engine.PageTransformAsync(page);
        _transforms[page] = t;
        return t;
    }

    public PageTransform? CachedTransform(int page) => _transforms.TryGetValue(page, out var t) ? t : null;

    public async Task<PdfPoint> ToPageAsync(int page, Point display)
    {
        var s = DisplaySize(page);
        return (await TransformAsync(page)).ToPage(display.X / s.Width, display.Y / s.Height);
    }

    public Rect ToDisplay(int page, PageTransform t, PdfRect r)
    {
        var s = DisplaySize(page);
        var (u1, v1) = t.ToDevice(new PdfPoint(r.Left, r.Top));
        var (u2, v2) = t.ToDevice(new PdfPoint(r.Right, r.Bottom));
        return new Rect(new Point(u1 * s.Width, v1 * s.Height), new Point(u2 * s.Width, v2 * s.Height));
    }

    public async Task<Rect> ToDisplayAsync(int page, PdfRect r) => ToDisplay(page, await TransformAsync(page), r);

    // ---------------------------------------------------------------- render bookkeeping

    private void MarkDirty(IReadOnlyCollection<int> pages) => PagesChanged?.Invoke(pages);

    private void PagesEdited(params int[] pages)
    {
        foreach (var p in pages) { _thumbs.Remove(p); _fields.Remove(p); }
        IsDirty = true;
        MarkDirty(pages);
    }

    private readonly Dictionary<int, BitmapSource> _thumbs = new();

    /// <summary>Sidebar thumbnail, 150 px wide (cached until the page changes).</summary>
    public async Task<BitmapSource?> ThumbnailAsync(int page)
    {
        if (_thumbs.TryGetValue(page, out var t)) return t;
        if (page >= PageCount || State != LoadState.Ready) return null;
        var size = PageSizes[page];
        int w = 150, h = Math.Max(1, (int)(150 * size.Height / Math.Max(size.Width, 1)));
        try
        {
            var bmp = await Engine.RenderPageAsync(page, w, h);
            var src = ToBitmapSource(bmp);
            _thumbs[page] = src;
            return src;
        }
        catch (PdfEngineException) { return null; }
    }

    public static BitmapSource ToBitmapSource(PageBitmap b)
    {
        var s = BitmapSource.Create(b.Width, b.Height, 96, 96, PixelFormats.Bgr32, null, b.Pixels, b.Stride);
        s.Freeze();
        return s;
    }

    // ---------------------------------------------------------------- form fields (cursor hints)

    private readonly Dictionary<int, List<(Rect Rect, FieldType Type)>> _fields = new();

    public List<(Rect Rect, FieldType Type)>? CachedFields(int page) => _fields.GetValueOrDefault(page);

    public async Task LoadFieldsAsync(int page)
    {
        if (FormType == FormType.None || _fields.ContainsKey(page) || State != LoadState.Ready) return;
        _fields[page] = [];
        var t = await TransformAsync(page);
        var list = await Engine.ListFormFieldsAsync(page);
        _fields[page] = list.Where(f => !f.IsReadOnly).Select(f => (ToDisplay(page, t, f.Bounds), f.Type)).ToList();
    }

    // ---------------------------------------------------------------- navigation & zoom

    public void GoTo(int page, Rect? rect = null)
    {
        if (PageCount == 0) return;
        int p = Math.Clamp(page, 0, PageCount - 1);
        CurrentPage = p;
        ScrollRequested?.Invoke(p, rect);
    }

    public void ZoomIn() => Zoom *= 1.25;
    public void ZoomOut() => Zoom /= 1.25;
    public void ActualSize() => Zoom = 1;
    public void FitWidth() => FitWidthRequested?.Invoke();

    // ---------------------------------------------------------------- forms & selection

    private bool _formMouseActive;
    private int? _focusedPage;
    /// <summary>A form field has keyboard focus (keys go to PDFium).</summary>
    public bool HasFormFocus => _focusedPage is not null;

    private TextSelection? _selection;
    public TextSelection? Selection => _selection;
    public IReadOnlyList<Rect> SelectionRects { get; private set; } = [];

    private async Task RefreshFocusAsync() => _focusedPage = await Engine.FocusedPageAsync();

    public void MouseDown(int page, Point display, int clickCount, bool shift)
    {
        Enqueue(async () =>
        {
            var pt = await ToPageAsync(page, display);
            switch (Tool)
            {
                case Tool.Select:
                    if (FormType != FormType.None && await Engine.FieldAtAsync(page, pt) is not null)
                    {
                        ClearSelection();
                        await Engine.FormMouseAsync(page, FormMouse.Move, pt);
                        await Engine.FormMouseAsync(page, clickCount >= 2 ? FormMouse.DoubleClick : FormMouse.Down, pt);
                        _formMouseActive = true;
                        MarkDirty([page]);
                        return;
                    }
                    if (_focusedPage is { } fp)
                    {
                        await Engine.KillFormFocusAsync();
                        _focusedPage = null;
                        PagesEdited(fp);  // the field's value may have been committed
                    }
                    await BeginSelectionAsync(page, pt);
                    break;
                case Tool.Highlight or Tool.Underline or Tool.StrikeOut:
                    await BeginSelectionAsync(page, pt);
                    break;
            }
        });
    }

    public void MouseDragged(int page, Point display)
    {
        Enqueue(async () =>
        {
            var pt = await ToPageAsync(page, display);
            if (_formMouseActive)
            {
                await Engine.FormMouseAsync(page, FormMouse.Move, pt);
                MarkDirty([page]);
            }
            else if (_selection is { } sel && sel.Page == page && await Engine.CharIndexAtAsync(page, pt, 20) is { } idx)
            {
                await SetSelectionAsync(sel with { Focus = idx });
            }
        });
    }

    public void MouseUp(int page, Point display)
    {
        Enqueue(async () =>
        {
            var pt = await ToPageAsync(page, display);
            if (_formMouseActive)
            {
                _formMouseActive = false;
                await Engine.FormMouseAsync(page, FormMouse.Up, pt);
                await RefreshFocusAsync();
                PagesEdited(page);
                return;
            }
            if (MarkupKindOf(Tool) is { } kind && _selection is { } sel)
            {
                var rects = await Engine.TextRectsAsync(sel.Page, sel.Start, sel.Count);
                if (rects.Count > 0)
                {
                    await Engine.AddMarkupAsync(kind, sel.Page, rects);
                    PagesEdited(sel.Page);
                }
                ClearSelection();
            }
        });
    }

    public static MarkupKind? MarkupKindOf(Tool t) => t switch
    {
        Tool.Highlight => MarkupKind.Highlight,
        Tool.Underline => MarkupKind.Underline,
        Tool.StrikeOut => MarkupKind.StrikeOut,
        _ => null,
    };

    /// <summary>Applies highlight / underline / strike-out to the current selection.</summary>
    public void MarkupSelection(MarkupKind kind)
    {
        if (_selection is not { } sel) return;
        Enqueue(async () =>
        {
            var rects = await Engine.TextRectsAsync(sel.Page, sel.Start, sel.Count);
            if (rects.Count == 0) return;
            await Engine.AddMarkupAsync(kind, sel.Page, rects);
            ClearSelection();
            PagesEdited(sel.Page);
        });
    }

    private async Task BeginSelectionAsync(int page, PdfPoint pt)
    {
        if (await Engine.CharIndexAtAsync(page, pt, 6) is { } idx) await SetSelectionAsync(new TextSelection(page, idx, idx));
        else ClearSelection();
    }

    private async Task SetSelectionAsync(TextSelection sel)
    {
        _selection = sel;
        var t = await TransformAsync(sel.Page);
        SelectionRects = (await Engine.TextRectsAsync(sel.Page, sel.Start, sel.Count)).Select(r => ToDisplay(sel.Page, t, r)).ToList();
        OverlaysChanged?.Invoke();
    }

    public void ClearSelection()
    {
        if (_selection is null) return;
        _selection = null;
        SelectionRects = [];
        OverlaysChanged?.Invoke();
    }

    public void SelectAllOnPage()
    {
        int page = CurrentPage;
        Enqueue(async () =>
        {
            int n = await Engine.CharCountAsync(page);
            if (n > 0) await SetSelectionAsync(new TextSelection(page, 0, n - 1));
        });
    }

    public void CopySelection()
    {
        if (_selection is not { } sel) return;
        Enqueue(async () =>
        {
            var text = await Engine.TextAsync(sel.Page, sel.Start, sel.Count);
            if (text.Length > 0) Clipboard.SetText(text.Replace("\r\n", "\n").Replace("\n", Environment.NewLine));
        });
    }

    /// <summary>Keyboard input for the focused form field.</summary>
    public void Key(FormKey key)
    {
        Enqueue(async () =>
        {
            if (await Engine.FocusedPageAsync() is not { } p) { _focusedPage = null; return; }
            bool handled = await Engine.FormKeyAsync(p, key);
            await RefreshFocusAsync();
            if (handled && key is FormKey.Backspace or FormKey.Delete or FormKey.Enter) PagesEdited(p);
            else MarkDirty([p]);
            if (key == FormKey.Tab && _focusedPage is { } np && np != p) { PagesEdited(p); MarkDirty([np]); }
        });
    }

    public void TypeText(string text)
    {
        Enqueue(async () =>
        {
            if (await Engine.FocusedPageAsync() is not { } p) { _focusedPage = null; return; }
            if (await Engine.FormTypeTextAsync(p, text)) PagesEdited(p);
        });
    }

    public void LeaveForm()
    {
        if (_focusedPage is not { } fp) return;
        Enqueue(async () =>
        {
            await Engine.KillFormFocusAsync();
            _focusedPage = null;
            PagesEdited(fp);
        });
    }

    // ---------------------------------------------------------------- annotations & stamps

    public void AddInk(int page, IReadOnlyList<IReadOnlyList<Point>> strokes)
    {
        Enqueue(async () =>
        {
            var s = DisplaySize(page);
            var t = await TransformAsync(page);
            var pageStrokes = strokes.Select(st => (IReadOnlyList<PdfPoint>)st.Select(p => t.ToPage(p.X / s.Width, p.Y / s.Height)).ToList()).ToList();
            await Engine.AddInkAsync(page, pageStrokes);
            PagesEdited(page);
        });
    }

    public void AddNote(int page, Point display, string text)
    {
        Enqueue(async () =>
        {
            await Engine.AddNoteAsync(page, await ToPageAsync(page, display), text);
            PagesEdited(page);
        });
    }

    public void AddText(int page, Point display, string text, double fontSize)
    {
        Enqueue(async () =>
        {
            // click point = top-left of the text; the first baseline is ~0.8 font size lower
            var pt = await ToPageAsync(page, new Point(display.X, display.Y + fontSize * 0.8));
            await Engine.AddTextAsync(page, text, pt, fontSize);
            PagesEdited(page);
        });
    }

    // Signature placement (same rules as macOS / Android): clicking a saved
    // signature arms ONE placement; the next page click drops it as a pending
    // movable/resizable overlay; Enter, a click outside it, a tool change,
    // save or print writes it; Delete/Esc discards it.

    private Signature? _armed;
    private PendingSignature? _pending;
    public Signature? ArmedSignature => _armed;
    public PendingSignature? Pending => _pending;

    public void Arm(Signature sig)
    {
        CommitPendingSignature();
        ClearSelection();
        _armed = sig;
        Tool = Tool.Signature;
        Raise(nameof(ArmedSignature));
        OverlaysChanged?.Invoke();
    }

    public void SetTool(Tool t)
    {
        CommitPendingSignature();
        _armed = null;
        if (t != Tool.Select) LeaveForm();
        Tool = t;
        Raise(nameof(ArmedSignature));
        OverlaysChanged?.Invoke();
    }

    /// <summary>Drops the armed signature centred on <paramref name="display"/>, 160 pt wide.</summary>
    public void PlaceArmedSignature(int page, Point display, double width = 160)
    {
        if (_armed is not { } sig) { Status = "Choose a signature in the tool rail first."; return; }
        double h = width * sig.Image.PixelHeight / Math.Max(1, sig.Image.PixelWidth);
        _pending = new PendingSignature(sig, page, Clamp(new Rect(display.X - width / 2, display.Y - h / 2, width, h), page));
        _armed = null;
        Tool = Tool.Select;  // further clicks do not place another one
        Raise(nameof(ArmedSignature));
        OverlaysChanged?.Invoke();
    }

    public void MovePendingSignature(Rect rect)
    {
        if (_pending is null) return;
        _pending = _pending with { Rect = Clamp(rect, _pending.Page) };
        OverlaysChanged?.Invoke();
    }

    public void DiscardPendingSignature()
    {
        if (_pending is null) return;
        _pending = null;
        OverlaysChanged?.Invoke();
    }

    /// <summary>Writes the pending signature into the PDF as an image stamp.</summary>
    public void CommitPendingSignature()
    {
        if (_pending is not { } p) return;
        _pending = null;
        OverlaysChanged?.Invoke();
        var (bgra, w, h) = p.Signature.StraightBgra();
        Enqueue(async () =>
        {
            var a = await ToPageAsync(p.Page, p.Rect.TopLeft);
            var b = await ToPageAsync(p.Page, p.Rect.BottomRight);
            await Engine.AddImageAsync(p.Page, w, h, bgra, PdfRect.FromCorners(a.X, a.Y, b.X, b.Y));
            PagesEdited(p.Page);
        });
    }

    private Rect Clamp(Rect r, int page)
    {
        var s = DisplaySize(page);
        double w = Math.Min(Math.Max(r.Width, 20), s.Width), h = Math.Min(Math.Max(r.Height, 8), s.Height);
        return new Rect(Math.Clamp(r.X, 0, s.Width - w), Math.Clamp(r.Y, 0, s.Height - h), w, h);
    }

    /// <summary>Markup annotation (not a widget/link/popup) under a display point.</summary>
    public async Task<AnnotationInfo?> AnnotationAtAsync(int page, Point display)
    {
        var pt = await ToPageAsync(page, display);
        var list = await Engine.AnnotationsAsync(page);
        return list.LastOrDefault(a => a.IsMarkup &&
            new PdfRect(a.Rect.Left - 3, a.Rect.Bottom - 3, a.Rect.Right + 3, a.Rect.Top + 3).Contains(pt));
    }

    public void DeleteAnnotation(int page, int index)
    {
        Enqueue(async () =>
        {
            await Engine.RemoveAnnotationAsync(page, index);
            PagesEdited(page);
        });
    }

    // ---------------------------------------------------------------- search

    public IReadOnlyList<SearchHit> SearchHits { get; private set; } = [];
    private Dictionary<int, List<(int Hit, List<Rect> Rects)>> _hitRects = new();
    private int? _currentHit;
    public int? CurrentHit => _currentHit;
    public string SearchSummary => SearchHits.Count == 0 ? "" : $"{(_currentHit ?? 0) + 1} of {SearchHits.Count}";

    public void RunSearch(string query, bool matchCase = false)
    {
        Enqueue(async () =>
        {
            if (string.IsNullOrWhiteSpace(query)) { ClearSearch(); return; }
            IsSearching = true;
            try
            {
                var hits = await Engine.SearchAsync(query.Trim(), matchCase);
                var rects = new Dictionary<int, List<(int, List<Rect>)>>();
                for (int i = 0; i < hits.Count; i++)
                {
                    var h = hits[i];
                    var t = await TransformAsync(h.Page);
                    if (!rects.TryGetValue(h.Page, out var list)) rects[h.Page] = list = [];
                    list.Add((i, h.Rects.Select(r => ToDisplay(h.Page, t, r)).ToList()));
                }
                SearchHits = hits;
                _hitRects = rects;
                _currentHit = hits.Count == 0 ? null : 0;
                Status = hits.Count == 0 ? $"No matches for “{query.Trim()}”." : null;
                Raise(nameof(SearchHits));
                Raise(nameof(SearchSummary));
                if (hits.Count > 0) ShowHit(FirstHitFrom(CurrentPage));
                OverlaysChanged?.Invoke();
            }
            finally { IsSearching = false; }
        });
    }

    private int FirstHitFrom(int page)
    {
        for (int i = 0; i < SearchHits.Count; i++) if (SearchHits[i].Page >= page) return i;
        return 0;
    }

    public void ShowHit(int i)
    {
        if (SearchHits.Count == 0) return;
        int idx = (i % SearchHits.Count + SearchHits.Count) % SearchHits.Count;
        _currentHit = idx;
        var hit = SearchHits[idx];
        Rect? rect = _hitRects.TryGetValue(hit.Page, out var l) ? l.FirstOrDefault(x => x.Hit == idx).Rects?.FirstOrDefault() : null;
        GoTo(hit.Page, rect);
        Raise(nameof(CurrentHit));
        Raise(nameof(SearchSummary));
        OverlaysChanged?.Invoke();
    }

    public void NextHit() => ShowHit((_currentHit ?? -1) + 1);
    public void PreviousHit() => ShowHit((_currentHit ?? 0) - 1);

    /// <summary>All hit rects on a page, and the current hit's rects.</summary>
    public (List<Rect> All, List<Rect> Current) HitRects(int page)
    {
        if (!_hitRects.TryGetValue(page, out var perHit)) return ([], []);
        var current = perHit.FirstOrDefault(x => x.Hit == _currentHit).Rects ?? [];
        return (perHit.SelectMany(x => x.Rects).ToList(), current);
    }

    public void ClearSearch()
    {
        SearchHits = [];
        _hitRects = new();
        _currentHit = null;
        Raise(nameof(SearchHits));
        Raise(nameof(SearchSummary));
        OverlaysChanged?.Invoke();
    }

    // ---------------------------------------------------------------- page tools

    public void Rotate(int page, int quarterTurns) => Structural(() => Engine.RotatePageAsync(page, quarterTurns));

    public void DeletePage(int page) => Structural(() => Engine.DeletePageAsync(page));

    public void MovePage(int page, int delta)
    {
        int dest = page + delta;
        if (dest < 0 || dest >= PageCount) return;
        Structural(async () => { await Engine.MovePagesAsync([page], dest); CurrentPage = dest; });
    }

    public void InsertBlankPage(int after)
    {
        var size = after >= 0 && after < PageCount ? PageSizes[after] : new PdfSize(595.28, 841.89);
        Structural(() => Engine.InsertBlankPageAsync(after + 1, size.Width, size.Height));
    }

    public void InsertPages(string file, int after) =>
        Structural(async () =>
        {
            var data = await File.ReadAllBytesAsync(file);
            int n = await Engine.ImportPagesAsync(data, at: after + 1);
            Status = $"Inserted {n} page{(n == 1 ? "" : "s")}.";
        });

    public void ExtractPages(int[] pages, string target) =>
        Enqueue(async () =>
        {
            var data = await Engine.ExtractPagesAsync(pages);
            await File.WriteAllBytesAsync(target, data);
            Status = $"Extracted to {Path.GetFileName(target)}.";
        });

    private void Structural(Func<Task> op)
    {
        CommitPendingSignature();
        Enqueue(async () =>
        {
            await op();
            ClearSearch();
            ClearSelection();
            _focusedPage = null;
            PageSizes = await Engine.PageSizesAsync();
            _transforms.Clear();
            _fields.Clear();
            _thumbs.Clear();
            Outline = await Engine.OutlineAsync();
            CurrentPage = Math.Min(CurrentPage, Math.Max(0, PageCount - 1));
            IsDirty = true;
            Raise(nameof(PageCount));
            Raise(nameof(Outline));
            Raise(nameof(PageLabel));
            LayoutChanged?.Invoke();
        });
    }

    // ---------------------------------------------------------------- save

    /// <summary>
    /// Signed documents are always saved incrementally (pruned to the real
    /// edits) so existing signatures stay valid; other files are rewritten.
    /// </summary>
    public async Task<bool> SaveAsync(string? target = null)
    {
        var dest = target ?? FilePath;
        if (dest is null || State != LoadState.Ready) return false;
        await FinishPendingEditsAsync();
        try
        {
            await Engine.KillFormFocusAsync();
            _focusedPage = null;
            await Engine.SaveToFileAsync(dest, incremental: IsSigned);
            IsDirty = false;
            if (target is not null)
            {
                FilePath = Path.GetFullPath(target);
                Title = FileName;
                AppSettings.Current.NoteRecent(FilePath);
            }
            Status = IsSigned ? "Saved incrementally (signatures preserved)." : "Saved.";
            return true;
        }
        catch (Exception e)
        {
            Status = $"Save failed: {e.Message}";
            return false;
        }
    }

    // ---------------------------------------------------------------- Adobe hand-off

    /// <summary>Adobe Acrobat / Reader, for files PDFium cannot open (Adobe.APS, PubSec, XFA).</summary>
    public static string? AdobeReaderPath
    {
        get
        {
            foreach (var exe in new[] { "Acrobat.exe", "AcroRd32.exe" })
                foreach (var hive in new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser })
                {
                    using var k = hive.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exe}");
                    if (k?.GetValue(null) is string p && File.Exists(p.Trim('"'))) return p.Trim('"');
                }
            return null;
        }
    }

    public void OpenInAdobe()
    {
        if (FilePath is null || AdobeReaderPath is not { } exe) return;
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { ArgumentList = { FilePath }, UseShellExecute = false });
    }
}
