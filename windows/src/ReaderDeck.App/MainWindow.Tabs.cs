using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ReaderDeck.App;

/// <summary>Tabs: every document in a window is a tab. The row of tabs shows from the second one on.</summary>
public partial class MainWindow
{
    private readonly ObservableCollection<DocTab> _tabs = [];
    private DocTab _tab = null!;  // the tab in front; set in the constructor and never null after that

    private DocumentModel _model => _tab.Model;
    internal DocumentView View => _tab.View;
    public DocumentModel Model => _model;
    internal int TabCount => _tabs.Count;

    /// <summary>The window used last: files from Explorer open there.</summary>
    internal static MainWindow? LastActive { get => _lastActive ?? All.FirstOrDefault(); private set => _lastActive = value; }
    private static MainWindow? _lastActive;

    private static IEnumerable<MainWindow> All => Application.Current.Windows.OfType<MainWindow>().Where(w => !w._closing);

    private void AddTab(DocTab t)
    {
        _tabs.Add(t);
        ViewHost.Children.Add(t.View);
        t.Model.PropertyChanged += OnModelChanged;
        t.View.LeaveFullScreen = () => { if (!IsFullScreen) return false; SetFullScreen(false); return true; };
        TabStrip.Visibility = _tabs.Count > 1 && !IsFullScreen ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RemoveTab(DocTab t)
    {
        int i = _tabs.IndexOf(t);
        if (t == _tab && _tabs.Count > 1) Activate(_tabs[i + 1 < _tabs.Count ? i + 1 : i - 1]);
        if (t == _tab) Listen(t, false);
        _tabs.Remove(t);
        ViewHost.Children.Remove(t.View);
        t.Model.PropertyChanged -= OnModelChanged;
        TabStrip.Visibility = _tabs.Count > 1 && !IsFullScreen ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Listen(DocTab t, bool on)
    {
        var m = t.Model;
        m.LayoutChanged -= RebuildSidebar;
        m.PagesChanged -= OnPagesChanged;
        m.WebLinkClicked -= OnWebLink;
        if (!on) return;
        m.LayoutChanged += RebuildSidebar;
        m.PagesChanged += OnPagesChanged;
        m.WebLinkClicked += OnWebLink;
    }

    /// <summary>Brings a tab to the front.</summary>
    private void Activate(DocTab t)
    {
        if (_tab == t) return;
        if (_tab is { } old)
        {
            old.SearchText = SearchBox.Text;
            Listen(old, false);
            old.View.Visibility = Visibility.Collapsed;
            old.View.Rest();
        }
        _tab = t;
        Listen(t, true);
        t.View.Visibility = Visibility.Visible;
        TabStrip.SelectedItem = t;
        SearchBox.Text = t.SearchText;
        PasswordInput.Clear();
        if (IsFullScreen) FitForFullScreen(t);
        UpdateAll();
        UpdateSearchResults();
        if (IsActive) FocusDocument();
    }

    private void FocusDocument()
    {
        if (_model.State == LoadState.NeedsPassword) PasswordInput.Focus();
        else View.Focus();
    }

    private void NextTab(int direction)
    {
        if (_tabs.Count > 1) Activate(_tabs[(_tabs.IndexOf(_tab) + direction + _tabs.Count) % _tabs.Count]);
    }

    private void NewTab_Click(object sender, RoutedEventArgs e)
    {
        var t = _tabs.FirstOrDefault(t => t.Model.State == LoadState.Empty);
        if (t is null) AddTab(t = new DocTab());
        Activate(t);
    }

    private void NewWindow_Click(object sender, RoutedEventArgs e) => new MainWindow().Show();

    // ---------------------------------------------------------------- closing

    /// <summary>Asks about unsaved changes. False: the user wants to keep the document open.</summary>
    private async Task<bool> MayCloseAsync(DocTab t)
    {
        if (t.Model.State != LoadState.Ready) return true;
        await t.Model.FinishPendingEditsAsync();  // a signature that still floats counts as a change
        if (!t.Model.IsDirty) return true;
        Activate(t);
        var r = MessageBox.Show(this, $"Save changes to “{t.Model.FileName}” before closing?", "ReaderDeck",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
        return r == MessageBoxResult.No || (r == MessageBoxResult.Yes && await t.Model.SaveAsync());
    }

    private bool _askingToClose;

    /// <summary>Closes one tab; with the last tab the window closes.</summary>
    private async Task CloseTabAsync(DocTab t)
    {
        if (_tabs.Count == 1) { Close(); return; }
        if (_askingToClose) return;
        _askingToClose = true;
        try
        {
            if (!await MayCloseAsync(t) || !_tabs.Contains(t)) return;
            t.Model.RememberPosition();
            RemoveTab(t);
            await t.Model.CloseAsync();
        }
        finally { _askingToClose = false; }
    }

    /// <summary>The window is closing: asks about each changed document, then closes for real.</summary>
    private async void CloseAfterAsking()
    {
        if (_askingToClose) return;
        _askingToClose = true;
        try
        {
            await System.Windows.Threading.Dispatcher.Yield();  // a window cannot be closed again from inside its Closing event
            foreach (var t in _tabs.ToList())
                if (!await MayCloseAsync(t)) return;
            _closingConfirmed = true;
        }
        finally { _askingToClose = false; }
        Close();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_closingConfirmed && _tabs.Any(t => t.Model.State == LoadState.Ready && (t.Model.IsDirty || t.Model.IsBusy || t.Model.Pending is not null)))
        {
            e.Cancel = true;
            CloseAfterAsking();
            return;
        }
        SetFullScreen(false);
        _closing = true;
        if (_lastActive == this) _lastActive = All.LastOrDefault();
        var s = AppSettings.Current;
        s.WindowMaximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal) { s.WindowWidth = Width; s.WindowHeight = Height; }
        s.SidebarVisible = Sidebar.Visibility == Visibility.Visible;
        foreach (var t in _tabs) { t.Model.RememberPosition(); _ = t.Model.CloseAsync(); }
        s.Save();
    }

    // ---------------------------------------------------------------- the row of tabs

    private static DocTab? TabOf(object sender) => (sender as FrameworkElement)?.DataContext as DocTab;

    private void TabStrip_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TabStrip.SelectedItem is DocTab t) Activate(t);
    }

    private void TabClose_Click(object sender, RoutedEventArgs e) { if (TabOf(sender) is { } t) _ = CloseTabAsync(t); }

    private void Tab_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || TabOf(sender) is not { } t) return;
        e.Handled = true;
        _ = CloseTabAsync(t);
    }

    /// <summary>Dragging a tab over another one swaps their places.</summary>
    private void Tab_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _tabs.Count < 2) return;
        double width = ((FrameworkElement)sender).ActualWidth;
        int from = _tabs.IndexOf(_tab), to = Math.Clamp((int)(e.GetPosition(TabStrip).X / Math.Max(1, width)), 0, _tabs.Count - 1);
        if (from != to) _tabs.Move(from, to);
    }

    private void TabCloseOthers_Click(object sender, RoutedEventArgs e) => CloseOthers(TabOf(sender));

    private async void CloseOthers(DocTab? keep)
    {
        foreach (var t in _tabs.Where(t => t != keep).ToList()) if (_tabs.Contains(t)) await CloseTabAsync(t);
    }

    private void TabToWindow_Click(object sender, RoutedEventArgs e)
    {
        if (TabOf(sender) is not { } t || _tabs.Count < 2) return;
        SetFullScreen(false);
        RemoveTab(t);
        new MainWindow(t) { WindowStartupLocation = WindowStartupLocation.Manual, Left = Left + 40, Top = Top + 40 }.Show();
    }

    // ---------------------------------------------------------------- full screen

    private WindowState _stateBefore;
    private bool _sidebarBefore;
    internal bool IsFullScreen { get; private set; }

    private void FullScreen_Click(object sender, RoutedEventArgs e) => SetFullScreen(!IsFullScreen);

    /// <summary>Only the pages, one row at a time. The zoom comes back afterwards.</summary>
    internal void SetFullScreen(bool on)
    {
        if (on == IsFullScreen || (on && !Ready)) return;
        IsFullScreen = on;
        var chrome = on ? Visibility.Collapsed : Visibility.Visible;
        foreach (var part in new FrameworkElement[] { MainMenu, Toolbar, StatusBar, Rail, Banners }) part.Visibility = chrome;
        TabStrip.Visibility = !on && _tabs.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (on)
        {
            _sidebarBefore = Sidebar.Visibility == Visibility.Visible;
            SetSidebarVisible(false);
            _stateBefore = WindowState;
            WindowState = WindowState.Normal;  // a maximised window keeps clear of the taskbar
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            FitForFullScreen(_tab);
            ShowFullScreenBar();
        }
        else
        {
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            WindowState = _stateBefore;
            SetSidebarVisible(_sidebarBefore);
            FullScreenBar.Visibility = Visibility.Collapsed;
            foreach (var t in _tabs)
            {
                if (t.BeforeFullScreen is not { } b) continue;
                t.BeforeFullScreen = null;
                int page = t.Model.CurrentPage;
                t.Model.Zoom = b.Zoom;
                if (b.Fit != FitMode.None) t.Model.SetFit(b.Fit);
                t.Model.GoTo(page);
            }
        }
        View.Focus();
    }

    private static void FitForFullScreen(DocTab t)
    {
        t.BeforeFullScreen ??= (t.Model.Zoom, t.Model.Fit);
        t.Model.FitPage();
    }

    private System.Windows.Threading.DispatcherTimer? _barTimer;

    /// <summary>The bar with the way out: at the start, and again when the mouse goes to the top or a finger taps there.</summary>
    private void ShowFullScreenBar()
    {
        FullScreenBar.Visibility = Visibility.Visible;
        if (_barTimer is null)
        {
            _barTimer = new() { Interval = TimeSpan.FromSeconds(3) };
            _barTimer.Tick += (_, _) => { if (FullScreenBar.IsMouseOver) return; _barTimer.Stop(); FullScreenBar.Visibility = Visibility.Collapsed; };
        }
        _barTimer.Stop();
        _barTimer.Start();
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        if (IsFullScreen && e.GetPosition(this).Y < 60) ShowFullScreenBar();
    }

    protected override void OnPreviewTouchDown(TouchEventArgs e)
    {
        base.OnPreviewTouchDown(e);
        if (IsFullScreen && e.GetTouchPoint(this).Position.Y < 100) ShowFullScreenBar();
    }

    // ---------------------------------------------------------------- links to the web

    private void OnWebLink(Engine.PdfLink link)
    {
        if (WebLink.Allowed(link.Uri) is not { } address)
        {
            _model.Status = link.Uri is { Length: > 0 } other
                ? $"ReaderDeck only opens web and e-mail links, not “{Short(other, 80)}”."
                : "This link opens another file or a program. ReaderDeck doesn't follow those.";
            return;
        }
        var question = WebLink.IsMail(address) ? "Write an e-mail to this address?" : "Open this address in your browser?";
        if (MessageBox.Show(this, $"{question}\n\n{Short(address, 400)}", "Link in the document", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(address) { UseShellExecute = true }); }
        catch (Win32Exception) { _model.Status = "Windows has no app to open this link with."; }

        static string Short(string s, int max) => s.Length <= max ? s : s[..max] + "…";
    }

    // ---------------------------------------------------------------- sideways scrolling (touchpad, tilting wheel)

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ((System.Windows.Interop.HwndSource)PresentationSource.FromVisual(this)!).AddHook((IntPtr _, int message, IntPtr w, IntPtr _, ref bool handled) =>
        {
            const int WM_MOUSEHWHEEL = 0x020E;
            if (message != WM_MOUSEHWHEEL || !View.IsMouseOver) return IntPtr.Zero;
            View.Pan((short)((long)w >> 16) / 120.0 * 48, 0);
            handled = true;
            return IntPtr.Zero;
        });
    }
}
