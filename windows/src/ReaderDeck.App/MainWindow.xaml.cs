using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using ReaderDeck.Engine;

namespace ReaderDeck.App;

public sealed class ThumbItem(int index, double width, double height) : INotifyPropertyChanged
{
    private BitmapSource? _image;
    public int Index { get; } = index;
    public string Label => (Index + 1).ToString(CultureInfo.InvariantCulture);
    public double Width { get; } = width;
    public double Height { get; } = height;
    public BitmapSource? Image { get => _image; set { _image = value; PropertyChanged?.Invoke(this, new(nameof(Image))); } }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed record OutlineRow(string Title, Thickness Indent, int? Page);
public sealed record SearchRow(int Index, string PageLabel, string Context);

public sealed class FileNameConverter : IValueConverter
{
    public static readonly FileNameConverter Instance = new();
    public object Convert(object value, Type t, object p, CultureInfo c) => value is string s ? Path.GetFileName(s) : "";
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public partial class MainWindow : Window
{
    public static readonly RoutedCommand OpenCommand = new(), SaveCommand = new(), SaveAsCommand = new(), PrintCommand = new(),
        CloseCommand = new(), FindCommand = new(), FindNextCommand = new(), FindPreviousCommand = new(), ZoomInCommand = new(),
        ZoomOutCommand = new(), ActualSizeCommand = new(), FitWidthCommand = new(), GoToPageCommand = new(),
        UndoCommand = new(), RedoCommand = new(), BackCommand = new(), FitPageCommand = new(), FullScreenCommand = new(),
        NewTabCommand = new(), NewWindowCommand = new();

    private readonly ObservableCollection<ThumbItem> _thumbs = [];
    private readonly HashSet<ThumbItem> _thumbWanted = [];
    private bool _thumbPumping, _syncingThumbs, _syncingTool, _closingConfirmed, _closing;

    public MainWindow() : this(null) { }

    /// <param name="first">A tab from another window, or null for an empty one.</param>
    public MainWindow(DocTab? first)
    {
        InitializeComponent();
        ThumbList.ItemsSource = _thumbs;
        SignatureList.ItemsSource = SignatureStore.Shared.Signatures;
        SignatureStore.Shared.Signatures.CollectionChanged += (_, _) => UpdateSignatureLabel();
        UpdateSignatureLabel();

        foreach (var z in new[] { "Fit width", "Fit page", "Actual size", "50%", "75%", "100%", "125%", "150%", "200%", "300%", "400%" }) ZoomBox.Items.Add(z);

        Bind(OpenCommand, (_, _) => Open_Click(this, new RoutedEventArgs()));
        Bind(SaveCommand, (_, _) => Save_Click(this, new RoutedEventArgs()));
        Bind(SaveAsCommand, (_, _) => SaveAs_Click(this, new RoutedEventArgs()));
        Bind(PrintCommand, (_, _) => Print_Click(this, new RoutedEventArgs()));
        Bind(CloseCommand, (_, _) => _ = CloseTabAsync(_tab));
        Bind(FindCommand, (_, _) => Find_Click(this, new RoutedEventArgs()));
        Bind(FindNextCommand, (_, _) => _model.NextHit());
        Bind(FindPreviousCommand, (_, _) => _model.PreviousHit());
        Bind(ZoomInCommand, (_, _) => _model.ZoomIn());
        Bind(ZoomOutCommand, (_, _) => _model.ZoomOut());
        Bind(ActualSizeCommand, (_, _) => _model.ActualSize());
        Bind(FitWidthCommand, (_, _) => _model.FitWidth());
        Bind(FitPageCommand, (_, _) => _model.FitPage());
        Bind(UndoCommand, (_, _) => _model.Undo());
        Bind(RedoCommand, (_, _) => _model.Redo());
        Bind(BackCommand, (_, _) => _model.GoBack());
        Bind(FullScreenCommand, (_, _) => SetFullScreen(!IsFullScreen));
        Bind(NewTabCommand, (_, _) => NewTab_Click(this, new RoutedEventArgs()));
        Bind(NewWindowCommand, (_, _) => NewWindow_Click(this, new RoutedEventArgs()));
        Bind(GoToPageCommand, (_, _) => GoToPage_Click(this, new RoutedEventArgs()));

        TabStrip.ItemsSource = _tabs;
        AddTab(first ?? new DocTab());
        Activate(_tabs[0]);

        var s = AppSettings.Current;
        Width = s.WindowWidth;
        Height = s.WindowHeight;
        if (s.WindowMaximized) WindowState = WindowState.Maximized;
        SetSidebarVisible(s.SidebarVisible);
        Drop += OnDrop;
        Activated += (_, _) => { LastActive = this; UpdateDefaultStatus(); };  // back from Windows Settings
        SizeChanged += (_, _) => FitToolbar();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Tab || !Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
            NextTab(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
            e.Handled = true;
        };
        Closing += OnClosing;
        UpdateAll();
    }

    /// <summary>A narrow window keeps what is used most; the rest is in the View menu.</summary>
    private void FitToolbar()
    {
        ViewButtons.Visibility = ActualWidth >= 1230 ? Visibility.Visible : Visibility.Collapsed;
        SearchArea.Width = ActualWidth >= 1080 ? 240 : 150;
    }

    private void Bind(RoutedCommand cmd, ExecutedRoutedEventHandler h) => CommandBindings.Add(new CommandBinding(cmd, h));

    /// <summary>Closes without the save prompt (snapshot / test runs only).</summary>
    internal void DiscardOnClose() => _closingConfirmed = true;

    internal string DebugState() =>
        $"welcome={WelcomePanel.Visibility} message={MessagePanel.Visibility} rail={Rail.IsEnabled} pageMenu={PageMenu.IsEnabled} " +
        $"thumbs={_thumbs.Count} pageBox={PageBox.Text} view={View.ActualWidth}x{View.ActualHeight}\ncounters: {View.DebugCounters()}\n";

    // ---------------------------------------------------------------- opening

    /// <summary>
    /// Opens a file in this window: in the tab in front when that is empty, otherwise in a new one.
    /// A file that is already open is not opened twice: its tab comes to the front.
    /// </summary>
    public async void OpenFile(string path)
    {
        if (All.SelectMany(w => w._tabs, (w, t) => (w, t)).FirstOrDefault(x => x.t.Model.FilePath is { } p && FileIdentity.Same(p, path)) is { t: { } open } found)
        {
            found.w.Activate(open);
            found.w.BringToFront();
            return;
        }
        if (_model.State != LoadState.Empty)
        {
            var t = new DocTab();
            AddTab(t);
            Activate(t);
        }
        var tab = _tab;
        await tab.Model.OpenAsync(path);
        if (tab == _tab) FocusDocument();
    }

    /// <summary>An open window that shows no document, if any.</summary>
    internal static MainWindow? Empty() => All.FirstOrDefault(w => w._model.State == LoadState.Empty);

    /// <summary>Shows this window in front (restored if minimised).</summary>
    internal void BringToFront()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
        Activate();
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "PDF files (*.pdf)|*.pdf|All files (*.*)|*.*", Multiselect = true, Title = "Open PDF" };
        if (_model.FilePath is { } cur) dlg.InitialDirectory = Path.GetDirectoryName(cur);
        if (dlg.ShowDialog(this) != true) return;
        foreach (var f in dlg.FileNames) OpenFile(f);
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
            foreach (var f in files.Where(f => File.Exists(f))) OpenFile(f);
    }

    private void RecentMenu_Opened(object sender, RoutedEventArgs e)
    {
        RecentMenu.Items.Clear();
        var recent = AppSettings.Current.Recent.Where(File.Exists).ToList();
        if (recent.Count == 0) { RecentMenu.Items.Add(new MenuItem { Header = "(none)", IsEnabled = false }); return; }
        foreach (var r in recent)
        {
            var mi = new MenuItem { Header = r.Replace("_", "__"), ToolTip = r };
            mi.Click += (_, _) => OpenFile(r);
            RecentMenu.Items.Add(mi);
        }
        RecentMenu.Items.Add(new Separator());
        var clear = new MenuItem { Header = "Clear list" };
        clear.Click += (_, _) => { AppSettings.Current.Recent.Clear(); AppSettings.Current.Save(); UpdateWelcome(); };
        RecentMenu.Items.Add(clear);
    }

    private void RecentItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: string path })
        {
            if (File.Exists(path)) OpenFile(path);
            else { MessageBox.Show(this, $"The file no longer exists:\n{path}", "ReaderDeck"); AppSettings.Current.Recent.Remove(path); UpdateWelcome(); }
        }
    }

    private async void PasswordOpen_Click(object sender, RoutedEventArgs e)
    {
        await _model.RetryAsync(PasswordInput.Password);
        PasswordInput.Clear();
        if (_model.State == LoadState.Ready) View.Focus();
        else PasswordInput.Focus();
    }

    private void PasswordInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) PasswordOpen_Click(sender, e);
    }

    private void Adobe_Click(object sender, RoutedEventArgs e) => _model.OpenInAdobe();

    // ---------------------------------------------------------------- save / print / close

    private bool Ready => _model.State == LoadState.Ready;

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!Ready) return;
        await _model.SaveAsync();
    }

    private async void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        if (!Ready) return;
        var dlg = new SaveFileDialog
        {
            Filter = "PDF files (*.pdf)|*.pdf", FileName = _model.FileName, DefaultExt = ".pdf", Title = "Save a copy as",
            InitialDirectory = Path.GetDirectoryName(_model.FilePath) ?? "",
        };
        if (dlg.ShowDialog(this) == true) await _model.SaveAsync(dlg.FileName);
    }

    private async void Print_Click(object sender, RoutedEventArgs e)
    {
        if (Ready) await Printing.PrintAsync(this, _model);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => _ = CloseTabAsync(_tab);

    // ---------------------------------------------------------------- model -> UI

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender != _model) return;  // a tab in the background; its header follows by itself
        switch (e.PropertyName)
        {
            case nameof(DocumentModel.UndoName): UpdateUndo(); break;
            case nameof(DocumentModel.CanGoBack): BackMenu.IsEnabled = _model.CanGoBack; break;
            case nameof(DocumentModel.Arrangement): UpdateArrangement(); break;
            case nameof(DocumentModel.HoverAddress): StatusText.Text = _model.HoverAddress ?? StatusLine(); break;
            case nameof(DocumentModel.State): UpdateAll(); break;
            case nameof(DocumentModel.Title) or nameof(DocumentModel.IsDirty): UpdateTitle(); break;
            case nameof(DocumentModel.CurrentPage) or nameof(DocumentModel.PageCount): UpdatePage(); break;
            case nameof(DocumentModel.Zoom): UpdateZoom(); break;
            case nameof(DocumentModel.Status): StatusText.Text = _model.Status ?? ""; break;
            case nameof(DocumentModel.Tool): SyncTool(); break;
            case nameof(DocumentModel.SearchHits): UpdateSearchResults(); break;
            case nameof(DocumentModel.SearchSummary) or nameof(DocumentModel.CurrentHit): UpdateSearchCount(); break;
            case nameof(DocumentModel.IsSearching): if (_model.IsSearching) SearchCount.Text = "…"; break;
            case nameof(DocumentModel.Outline): RebuildOutline(); break;
            case nameof(DocumentModel.IsSigned) or nameof(DocumentModel.FormType) or nameof(DocumentModel.SecurityDescription): UpdateBanners(); break;
        }
    }

    private void UpdateAll()
    {
        UpdateTitle();
        UpdatePage();
        UpdateZoom();
        UpdateBanners();
        UpdateStatePanels();
        UpdateWelcome();
        SyncTool();
        bool ready = Ready;
        foreach (var c in new UIElement[] { SaveButton, PrintButton, PageBox, ZoomBox, SearchBox, Rail, PageMenu, SaveMenu, SaveAsMenu, PrintMenu, PropertiesMenu, FullScreenMenu, ViewButtons })
            c.IsEnabled = ready;
        AdobeMenu.IsEnabled = DocumentModel.AdobeReaderPath is not null && _model.FilePath is not null;
        UpdateUndo();
        UpdateArrangement();
        BackMenu.IsEnabled = _model.CanGoBack;
        RebuildSidebar();
    }

    private void UpdateUndo()
    {
        string? undo = Ready ? _model.UndoName : null, redo = Ready ? _model.RedoName : null;
        UndoMenu.IsEnabled = UndoButton.IsEnabled = undo is not null;
        RedoMenu.IsEnabled = RedoButton.IsEnabled = redo is not null;
        UndoMenu.Header = undo is null ? "_Undo" : $"_Undo {undo}";
        RedoMenu.Header = redo is null ? "_Redo" : $"_Redo {redo}";
        UndoButton.ToolTip = (undo is null ? "Undo" : $"Undo {undo}") + " (Ctrl+Z)";
        RedoButton.ToolTip = (redo is null ? "Redo" : $"Redo {redo}") + " (Ctrl+Y)";
    }

    private void UpdateArrangement()
    {
        var a = _model.Arrangement;
        OnePageMenu.IsChecked = a == PageArrangement.Single;
        TwoPagesMenu.IsChecked = a == PageArrangement.TwoPages;
        CoverMenu.IsChecked = a == PageArrangement.TwoPagesCover;
        TwoPagesButton.IsChecked = a != PageArrangement.Single;
    }

    private void Arrangement_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } && Enum.TryParse<PageArrangement>(tag, out var a)) _model.Arrangement = a;
        UpdateArrangement();
    }

    private void TwoPages_Click(object sender, RoutedEventArgs e) =>
        _model.Arrangement = _model.Arrangement == PageArrangement.Single ? PageArrangement.TwoPages : PageArrangement.Single;

    private void Undo_Click(object sender, RoutedEventArgs e) => _model.Undo();
    private void Redo_Click(object sender, RoutedEventArgs e) => _model.Redo();
    private void Back_Click(object sender, RoutedEventArgs e) => _model.GoBack();
    private void FitPage_Click(object sender, RoutedEventArgs e) => _model.FitPage();

    private void UpdateTitle() =>
        Title = _model.State == LoadState.Empty ? "ReaderDeck" : $"{(_model.IsDirty ? "• " : "")}{_model.Title} — ReaderDeck";

    private void UpdatePage()
    {
        PageBox.Text = _model.PageCount == 0 ? "" : (_model.CurrentPage + 1).ToString(CultureInfo.InvariantCulture);
        PageCountText.Text = _model.PageCount == 0 ? "" : $"of {_model.PageCount}";
        SyncThumbSelection();
    }

    private void UpdateZoom()
    {
        var text = $"{Math.Round(_model.Zoom * 100)}%";
        if (!ZoomBox.IsKeyboardFocusWithin && ZoomBox.Text != text)
        {
            // setting the text of an editable ComboBox can select a matching item;
            // that must not feed back into ZoomBox_SelectionChanged
            _updatingZoom = true;
            try { ZoomBox.SelectedIndex = -1; ZoomBox.Text = text; }
            finally { _updatingZoom = false; }
        }
        ZoomText.Text = Ready ? text : "";
    }

    private bool _updatingZoom;

    private void UpdateBanners()
    {
        bool ready = Ready;
        SignedBanner.Visibility = ready && _model.IsSigned ? Visibility.Visible : Visibility.Collapsed;
        FormBanner.Visibility = ready && _model.FormType == FormType.AcroForm && !_model.IsSigned ? Visibility.Visible : Visibility.Collapsed;
        XfaBanner.Visibility = ready && _model.FormType is FormType.XfaFull ? Visibility.Visible : Visibility.Collapsed;
        XfaAdobeButton.Visibility = DocumentModel.AdobeReaderPath is not null ? Visibility.Visible : Visibility.Collapsed;
        SecurityText.Text = ready && _model.SecurityDescription.Length > 0 ? $"Encrypted: {_model.SecurityDescription}" : "";
    }

    private void UpdateStatePanels()
    {
        var st = _model.State;
        WelcomePanel.Visibility = st == LoadState.Empty ? Visibility.Visible : Visibility.Collapsed;
        MessagePanel.Visibility = st is LoadState.Loading or LoadState.NeedsPassword or LoadState.UnsupportedSecurity or LoadState.Failed
            ? Visibility.Visible : Visibility.Collapsed;
        PasswordPanel.Visibility = st == LoadState.NeedsPassword ? Visibility.Visible : Visibility.Collapsed;
        bool adobe = DocumentModel.AdobeReaderPath is not null;
        MessageAdobeButton.Visibility = st == LoadState.UnsupportedSecurity && adobe ? Visibility.Visible : Visibility.Collapsed;
        switch (st)
        {
            case LoadState.Loading:
                MessageIcon.Text = Icons.Open; MessageTitle.Text = "Opening…"; MessageBody.Text = _model.FileName; break;
            case LoadState.NeedsPassword:
                MessageIcon.Text = Icons.Lock;
                MessageTitle.Text = _model.WrongPassword ? "Wrong password" : "This document is password protected";
                MessageBody.Text = _model.WrongPassword ? "Try again." : $"Enter the password to open “{_model.FileName}”.";
                break;
            case LoadState.UnsupportedSecurity:
                MessageIcon.Text = Icons.Lock;
                MessageTitle.Text = "This document uses security ReaderDeck cannot open";
                MessageBody.Text = $"It is protected with {FilterDescription(_model.UnsupportedFilter)}. " +
                    (adobe ? "Adobe Reader can open it." : "Open it in Adobe Acrobat Reader.");
                break;
            case LoadState.Failed:
                MessageIcon.Text = Icons.Info; MessageTitle.Text = "Could not open the document"; MessageBody.Text = _model.Message; break;
        }
    }

    private static string FilterDescription(string f) => f switch
    {
        "Adobe.APS" => "Adobe rights management (Adobe.APS)",
        "Adobe.PubSec" => "certificate encryption (Adobe.PubSec)",
        _ => $"the “{f}” security handler",
    };

    private void UpdateWelcome()
    {
        UpdateDefaultStatus();
        var recent = AppSettings.Current.Recent.Where(File.Exists).Take(8).ToList();
        RecentList.ItemsSource = recent;
        RecentHeader.Visibility = recent.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SyncTool()
    {
        _syncingTool = true;
        try
        {
            foreach (var rb in RailPanel.Children.OfType<RadioButton>())
                rb.IsChecked = rb.Tag as string == (_model.Tool == Tool.Signature ? "-" : _model.Tool.ToString());
        }
        finally { _syncingTool = false; }
        StatusText.Text = StatusLine();
    }

    private string StatusLine() => _model.Tool switch
        {
            Tool.Signature => "Click on the page where the signature goes.",
            Tool.Note => "Click on the page to add a note.",
            Tool.Text => "Click on the page where the text should start.",
            Tool.Ink => "Draw on the page with the mouse, pen or a finger.",
            Tool.Highlight or Tool.Underline or Tool.StrikeOut => "Drag over text to mark it.",
            _ => _model.Status ?? "",
        };

    private void UpdateSignatureLabel() =>
        ManageSignaturesLabel.Text = SignatureStore.Shared.Signatures.Count == 0 ? "New signature" : "Manage";

    // ---------------------------------------------------------------- sidebar: thumbnails

    private void RebuildSidebar()
    {
        _thumbWanted.Clear();
        _thumbs.Clear();
        for (int i = 0; i < _model.PageCount; i++)
        {
            var s = _model.PageSizes[i];
            double w = 150, h = 150 * s.Height / Math.Max(1, s.Width);
            if (h > 210) { w = w * 210 / h; h = 210; }
            _thumbs.Add(new ThumbItem(i, w, h));
        }
        RebuildOutline();
        SyncThumbSelection();
        UpdatePage();
    }

    private void OnPagesChanged(IReadOnlyCollection<int> pages)
    {
        bool any = false;
        foreach (var p in pages)
            if (p >= 0 && p < _thumbs.Count && _thumbWanted.Contains(_thumbs[p])) { _thumbs[p].Image = null; any = true; }
        if (any) _ = Dispatcher.BeginInvoke(PumpThumbs, System.Windows.Threading.DispatcherPriority.Background);
    }

    private void Thumb_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ThumbItem t }) { _thumbWanted.Add(t); PumpThumbs(); }
    }

    private void Thumb_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ThumbItem t }) _thumbWanted.Remove(t);
    }

    private async void PumpThumbs()
    {
        if (_thumbPumping) return;
        _thumbPumping = true;
        try
        {
            while (Ready && _thumbWanted.Where(t => t.Image is null).OrderBy(t => Math.Abs(t.Index - _model.CurrentPage)).FirstOrDefault() is { } t)
            {
                var img = await _model.ThumbnailAsync(t.Index);
                if (img is null) { _thumbWanted.Remove(t); continue; }
                t.Image = img;
            }
        }
        finally { _thumbPumping = false; }
    }

    private void SyncThumbSelection()
    {
        if (_thumbs.Count == 0 || _model.CurrentPage >= _thumbs.Count) return;
        _syncingThumbs = true;
        try { ThumbList.SelectedIndex = _model.CurrentPage; }
        finally { _syncingThumbs = false; }
        // a virtualized list scrolls reliably only once layout has settled; coalesce rapid page changes
        if (_thumbScrollQueued) return;
        _thumbScrollQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _thumbScrollQueued = false;
            if (ThumbList.IsVisible && ThumbList.SelectedItem is { } item) ThumbList.ScrollIntoView(item);
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private bool _thumbScrollQueued;

    private void ThumbList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingThumbs && ThumbList.SelectedItem is ThumbItem t && t.Index != _model.CurrentPage) _model.GoTo(t.Index);
    }

    private int ThumbPage => (ThumbList.SelectedItem as ThumbItem)?.Index ?? _model.CurrentPage;

    private void ThumbMenu_Opened(object sender, RoutedEventArgs e) => ThumbDeleteItem.IsEnabled = _model.PageCount > 1;
    private void ThumbRotateRight_Click(object sender, RoutedEventArgs e) => _model.Rotate(ThumbPage, 1);
    private void ThumbRotateLeft_Click(object sender, RoutedEventArgs e) => _model.Rotate(ThumbPage, -1);
    private void ThumbMoveUp_Click(object sender, RoutedEventArgs e) => _model.MovePage(ThumbPage, -1);
    private void ThumbMoveDown_Click(object sender, RoutedEventArgs e) => _model.MovePage(ThumbPage, 1);
    private void ThumbInsertBlank_Click(object sender, RoutedEventArgs e) => _model.InsertBlankPage(ThumbPage);
    private void ThumbInsertFile_Click(object sender, RoutedEventArgs e) => InsertFrom(ThumbPage);
    private void ThumbExtract_Click(object sender, RoutedEventArgs e) => ExtractPage(ThumbPage);
    private void ThumbDelete_Click(object sender, RoutedEventArgs e) => ConfirmDelete(ThumbPage);

    // ---------------------------------------------------------------- sidebar: outline & search

    private void RebuildOutline()
    {
        var rows = _model.Outline.Select(o => new OutlineRow(o.Title.Length == 0 ? "(untitled)" : o.Title, new Thickness(o.Depth * 14, 2, 0, 2), o.PageIndex)).ToList();
        OutlineList.ItemsSource = rows;
        NoOutlineText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OutlineList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OutlineList.SelectedItem is OutlineRow { Page: { } p }) { _model.GoTo(p); View.Focus(); }
    }

    private void UpdateSearchResults()
    {
        SearchResults.ItemsSource = _model.SearchHits.Select((h, i) => new SearchRow(i, $"Page {h.Page + 1}", h.Context.Trim())).ToList();
        UpdateSearchCount();
    }

    private void UpdateSearchCount()
    {
        SearchCount.Text = _model.SearchSummary;
        if (_model.CurrentHit is { } c && SearchResults.Items.Count > c)
        {
            SearchResults.SelectionChanged -= SearchResults_SelectionChanged;
            SearchResults.SelectedIndex = c;
            SearchResults.ScrollIntoView(SearchResults.SelectedItem);
            SearchResults.SelectionChanged += SearchResults_SelectionChanged;
        }
    }

    private void SearchResults_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SearchResults.SelectedItem is SearchRow r) _model.ShowHit(r.Index);
    }

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { SearchBox.Clear(); _model.ClearSearch(); _tab.LastQuery = ""; View.Focus(); return; }
        if (e.Key != Key.Enter) return;
        var q = SearchBox.Text.Trim();
        if (q.Length == 0) { _model.ClearSearch(); return; }
        if (q == _tab.LastQuery && _model.SearchHits.Count > 0)
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) _model.PreviousHit(); else _model.NextHit();
            return;
        }
        _tab.LastQuery = q;
        _model.RunSearch(q);
        if (Sidebar.Visibility == Visibility.Visible) SearchTab.IsSelected = true;
    }

    private void Find_Click(object sender, RoutedEventArgs e)
    {
        if (!Ready) return;
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void FindNext_Click(object sender, RoutedEventArgs e) => _model.NextHit();
    private void FindPrev_Click(object sender, RoutedEventArgs e) => _model.PreviousHit();

    // ---------------------------------------------------------------- tools & signatures

    private void RailTool_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingTool || sender is not RadioButton { Tag: string tag } || !Enum.TryParse<Tool>(tag, out var t)) return;
        _model.SetTool(t);
        View.Focus();
    }

    private void ToolMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } && Enum.TryParse<Tool>(tag, out var t)) _model.SetTool(t);
    }

    private void Signature_Click(object sender, RoutedEventArgs e)
    {
        if (Ready && sender is FrameworkElement { DataContext: Signature sig }) { _model.Arm(sig); View.Focus(); }
    }

    private void ManageSignatures_Click(object sender, RoutedEventArgs e)
    {
        var w = new SignatureWindow { Owner = this };
        w.ShowDialog();
        if (w.Chosen is { } sig && Ready) { _model.Arm(sig); View.Focus(); }
    }

    // ---------------------------------------------------------------- navigation & zoom

    private void PrevPage_Click(object sender, RoutedEventArgs e) => View.StepPage(-1);
    private void NextPage_Click(object sender, RoutedEventArgs e) => View.StepPage(1);

    private void PageBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (int.TryParse(PageBox.Text, out var p)) _model.GoTo(p - 1);
        UpdatePage();
        View.Focus();
    }

    private void GoToPage_Click(object sender, RoutedEventArgs e)
    {
        if (!Ready) return;
        var t = Prompt.Text(this, "Go to page", $"Page number (1–{_model.PageCount}):", initial: (_model.CurrentPage + 1).ToString(CultureInfo.InvariantCulture));
        if (int.TryParse(t, out var p)) _model.GoTo(p - 1);
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => _model.ZoomIn();
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => _model.ZoomOut();
    private void ActualSize_Click(object sender, RoutedEventArgs e) => _model.ActualSize();
    private void FitWidth_Click(object sender, RoutedEventArgs e) => _model.FitWidth();

    /// <summary>Only a choice the user made in the drop-down applies (programmatic text changes are ignored).</summary>
    private void ZoomBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingZoom || !ZoomBox.IsDropDownOpen || ZoomBox.SelectedItem is not string s) return;
        ApplyZoomText(s);
        ZoomBox.IsDropDownOpen = false;
        Dispatcher.BeginInvoke(() =>
        {
            _updatingZoom = true;
            try { ZoomBox.SelectedIndex = -1; } finally { _updatingZoom = false; }
            View.Focus();
            UpdateZoom();
        });
    }

    private void ZoomBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        ApplyZoomText(ZoomBox.Text);
        View.Focus();
        UpdateZoom();
    }

    private void ApplyZoomText(string s)
    {
        if (s == "Fit width") _model.FitWidth();
        else if (s == "Fit page") _model.FitPage();
        else if (s == "Actual size") _model.ActualSize();
        else if (double.TryParse(s.Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.CurrentCulture, out var z) && z > 0) _model.Zoom = z / 100;
    }

    private void SidebarToggle_Click(object sender, RoutedEventArgs e) => SetSidebarVisible(Sidebar.Visibility != Visibility.Visible);
    private void SidebarMenu_Click(object sender, RoutedEventArgs e) => SetSidebarVisible(SidebarMenu.IsChecked);

    private void SetSidebarVisible(bool visible)
    {
        Sidebar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        SidebarSplitter.Visibility = Sidebar.Visibility;
        SidebarColumn.Width = visible ? new GridLength(Math.Max(180, AppSettings.Current.SidebarVisible ? 230 : 230)) : new GridLength(0);
        SidebarColumn.MinWidth = visible ? 140 : 0;
        SidebarMenu.IsChecked = visible;
        if (visible) SyncThumbSelection();
    }

    // ---------------------------------------------------------------- default PDF app

    private enum DefaultBannerKind { None, Offer, Steps, Done }
    private DefaultBannerKind _defaultBanner;

    /// <summary>Shows once, on the first start of an installed ReaderDeck that is not the default PDF app.</summary>
    internal void OfferDefaultOnce()
    {
        if (AppSettings.Current.DefaultAppOffered || DefaultPdfApp.State() != DefaultPdfState.OtherApp) return;
        AppSettings.Current.DefaultAppOffered = true;
        AppSettings.Current.Save();
        ShowDefaultBanner(DefaultBannerKind.Offer);
    }

    private void ShowDefaultBanner(DefaultBannerKind kind)
    {
        _defaultBanner = kind;
        DefaultBanner.Visibility = kind == DefaultBannerKind.None ? Visibility.Collapsed : Visibility.Visible;
        DefaultYesButton.Visibility = kind is DefaultBannerKind.Offer or DefaultBannerKind.Steps ? Visibility.Visible : Visibility.Collapsed;
        DefaultYesButton.Content = kind == DefaultBannerKind.Steps ? "Open Settings again" : "Make default";
        DefaultNoButton.Content = kind == DefaultBannerKind.Offer ? "No thanks" : "Close";
        DefaultText.Text = kind switch
        {
            DefaultBannerKind.Offer => $"Open PDFs in ReaderDeck when you double-click them? They open in {DefaultPdfApp.CurrentAppName() ?? "another app"} now.",
            DefaultBannerKind.Steps => "In Windows Settings, click the app shown for .pdf, choose ReaderDeck, then click Set default.",
            DefaultBannerKind.Done => "ReaderDeck is now your default PDF app.",
            _ => "",
        };
    }

    /// <summary>The status on the welcome page, and the banner once the user has made the change in Settings.</summary>
    private void UpdateDefaultStatus()
    {
        bool waiting = _defaultBanner is DefaultBannerKind.Offer or DefaultBannerKind.Steps;
        if (!waiting && _model.State != LoadState.Empty) return;
        var state = DefaultPdfApp.State();
        if (waiting && state == DefaultPdfState.Default) ShowDefaultBanner(DefaultBannerKind.Done);
        DefaultStatus.Text = state switch
        {
            DefaultPdfState.Default => "ReaderDeck is your default PDF app.",
            DefaultPdfState.OtherApp => $"PDFs open in {DefaultPdfApp.CurrentAppName() ?? "another app"}. To change that, use Tools › Make ReaderDeck the default PDF app.",
            _ => "",
        };
    }

    private void ToolsMenu_Opened(object sender, RoutedEventArgs e)
    {
        bool isDefault = DefaultPdfApp.State() == DefaultPdfState.Default;
        DefaultMenu.Header = isDefault ? "ReaderDeck is the default _PDF app" : "Make ReaderDeck the default _PDF app…";
        DefaultMenu.IsChecked = isDefault;
    }

    private void MakeDefault_Click(object sender, RoutedEventArgs e)
    {
        switch (DefaultPdfApp.State())
        {
            case DefaultPdfState.Default:
                ShowDefaultBanner(DefaultBannerKind.Done);
                break;
            case DefaultPdfState.NotInstalled:
                MessageBox.Show(this, "This copy of ReaderDeck runs from a folder and isn't installed, so Windows can't use it as the default PDF app.\n\n" +
                    "Install ReaderDeck with its setup program, then try again.", "ReaderDeck", MessageBoxButton.OK, MessageBoxImage.Information);
                break;
            default:
                ShowDefaultBanner(DefaultBannerKind.Steps);
                if (!DefaultPdfApp.OpenSettings())
                    DefaultText.Text = "Open Windows Settings › Apps › Default apps › ReaderDeck, then choose ReaderDeck for .pdf.";
                break;
        }
    }

    private void DefaultNo_Click(object sender, RoutedEventArgs e) => ShowDefaultBanner(DefaultBannerKind.None);

    // ---------------------------------------------------------------- edit menu

    private void Copy_Click(object sender, RoutedEventArgs e) => _model.CopySelection();
    private void SelectAll_Click(object sender, RoutedEventArgs e) => _model.SelectAllOnPage();

    // ---------------------------------------------------------------- page menu

    private void RotateRight_Click(object sender, RoutedEventArgs e) { if (Ready) _model.Rotate(_model.CurrentPage, 1); }
    private void RotateLeft_Click(object sender, RoutedEventArgs e) { if (Ready) _model.Rotate(_model.CurrentPage, -1); }
    private void MoveUp_Click(object sender, RoutedEventArgs e) => _model.MovePage(_model.CurrentPage, -1);
    private void MoveDown_Click(object sender, RoutedEventArgs e) => _model.MovePage(_model.CurrentPage, 1);
    private void InsertBlank_Click(object sender, RoutedEventArgs e) => _model.InsertBlankPage(_model.CurrentPage);
    private void InsertFile_Click(object sender, RoutedEventArgs e) => InsertFrom(_model.CurrentPage);
    private void Extract_Click(object sender, RoutedEventArgs e) => ExtractPage(_model.CurrentPage);
    private void DeletePage_Click(object sender, RoutedEventArgs e) => ConfirmDelete(_model.CurrentPage);

    private void InsertFrom(int after)
    {
        var dlg = new OpenFileDialog { Filter = "PDF files (*.pdf)|*.pdf", Title = "Insert pages from" };
        if (dlg.ShowDialog(this) == true) _model.InsertPages(dlg.FileName, after);
    }

    private void ExtractPage(int page)
    {
        var dlg = new SaveFileDialog
        {
            Filter = "PDF files (*.pdf)|*.pdf", DefaultExt = ".pdf", Title = "Extract page to",
            FileName = $"{Path.GetFileNameWithoutExtension(_model.FileName)} - page {page + 1}.pdf",
        };
        if (dlg.ShowDialog(this) == true) _model.ExtractPages([page], dlg.FileName);
    }

    private void ConfirmDelete(int page)
    {
        if (_model.PageCount <= 1) return;
        if (MessageBox.Show(this, $"Delete page {page + 1}?", "Delete page", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
            _model.DeletePage(page);
    }

    // ---------------------------------------------------------------- info dialogs

    private async void Properties_Click(object sender, RoutedEventArgs e)
    {
        if (!Ready) return;
        var e1 = _model.Engine;
        string Line(string k, string? v) => string.IsNullOrWhiteSpace(v) ? "" : $"{k}: {v}\n";
        var size = _model.FilePath is { } p && File.Exists(p) ? $"{new FileInfo(p).Length / 1024.0:N0} KB" : "";
        var text = Line("File", _model.FilePath) + Line("Size", size) + Line("Pages", _model.PageCount.ToString(CultureInfo.InvariantCulture)) +
                   Line("Title", await e1.MetadataAsync("Title")) + Line("Author", await e1.MetadataAsync("Author")) +
                   Line("Subject", await e1.MetadataAsync("Subject")) + Line("Creator", await e1.MetadataAsync("Creator")) +
                   Line("Producer", await e1.MetadataAsync("Producer")) +
                   Line("Forms", _model.FormType == FormType.None ? "none" : _model.FormType.ToString()) +
                   Line("Signed", _model.IsSigned ? "yes" : "no") +
                   Line("Security", _model.SecurityDescription.Length > 0 ? _model.SecurityDescription : "none");
        MessageBox.Show(this, text, "Document properties", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // Help › About ReaderDeck: the shared About page (AboutKit, synced into AboutKit\ by
    // aboutkit.py sync; ReaderDeck's changelog and licences are in about-page.json at the repo root).
    private void About_Click(object sender, RoutedEventArgs e) =>
        HBit.AboutKit.AboutWindow.Show(this, typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "");

    // Help › Open licenses folder: the third-party licence texts shipped next to ReaderDeck.exe
    // (PDFium's and the libraries inside it; see the csproj). Was a button in the old About window.
    private void Licenses_Click(object sender, RoutedEventArgs e)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "licenses");
        if (Directory.Exists(dir))
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") { ArgumentList = { dir }, UseShellExecute = false });
        else MessageBox.Show(this, "The licenses folder was not found next to ReaderDeck.exe.", "ReaderDeck");
    }

    private void Shortcuts_Click(object sender, RoutedEventArgs e) =>
        MessageBox.Show(this,
            "Ctrl+O  Open   Ctrl+T  New tab   Ctrl+N  New window\nCtrl+Tab / Ctrl+Shift+Tab  Next / previous tab   Ctrl+W  Close tab\n" +
            "Ctrl+S  Save   Ctrl+Shift+S  Save a copy   Ctrl+P  Print\n\n" +
            "Ctrl+Z  Undo   Ctrl+Y  Redo\nCtrl+C  Copy selected text   Ctrl+A  Select all text on the page\nEsc  Back to the Select tool\n\n" +
            "Ctrl+F  Find   F3 / Shift+F3  Next / previous match\nCtrl+G  Go to page   Alt+Left  Back after following a link\nPage Up / Page Down, Home / End  Navigate\n\n" +
            "Ctrl + mouse wheel, Ctrl+ / Ctrl-  Zoom\nCtrl+0  Actual size   Ctrl+1  Fit page   Ctrl+2  Fit width\nF11  Full screen (Esc leaves it)\n\n" +
            "Forms: click a field, type; Tab moves to the next field; Ctrl+V pastes.\n" +
            "Signature: Enter places it, Esc / Delete removes it.\n\n" +
            "Touch: one finger scrolls, two fingers zoom; hold for the menu.",
            "Keyboard shortcuts", MessageBoxButton.OK, MessageBoxImage.Information);
}
