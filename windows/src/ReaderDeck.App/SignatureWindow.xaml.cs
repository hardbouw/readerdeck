using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace ReaderDeck.App;

/// <summary>Saved signatures: draw, type or upload (same three sources as macOS / Android).</summary>
public partial class SignatureWindow : Window
{
    private string? _imagePath;

    /// <summary>The signature the user chose with "Use" (armed for placement by the caller).</summary>
    public Signature? Chosen { get; private set; }

    public SignatureWindow()
    {
        InitializeComponent();
        var store = SignatureStore.Shared;
        SavedList.ItemsSource = store.Signatures;
        store.Signatures.CollectionChanged += (_, _) => UpdateNone();
        UpdateNone();
        foreach (var f in SignatureRender.AvailableScriptFonts()) FontChoice.Items.Add(f);
        if (FontChoice.Items.Count == 0) FontChoice.Items.Add("Segoe UI");
        FontChoice.SelectedIndex = 0;
    }

    private void UpdateNone() => NoneText.Visibility = SignatureStore.Shared.Signatures.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void Saved(Signature? sig, string what)
    {
        if (sig is null) { MessageBox.Show(this, $"The {what} signature is empty.", "Signatures"); return; }
        SavedList.ScrollIntoView(sig);
    }

    private void ClearInk_Click(object sender, RoutedEventArgs e) => Pad.Strokes.Clear();

    private void SaveInk_Click(object sender, RoutedEventArgs e)
    {
        var img = SignatureRender.Drawn(Pad.Strokes);
        Saved(img is null ? null : SignatureStore.Shared.Add(img), "drawn");
        if (img is not null) Pad.Strokes.Clear();
    }

    private BitmapSource? RenderTyped() =>
        FontChoice.SelectedItem is string font ? SignatureRender.Typed(TypedName.Text, font) : null;

    private void Typed_Changed(object sender, RoutedEventArgs e)
    {
        if (TypedPreview is null) return;
        TypedPreview.Source = RenderTyped();
    }

    private void SaveTyped_Click(object sender, RoutedEventArgs e)
    {
        var img = RenderTyped();
        Saved(img is null ? null : SignatureStore.Shared.Add(img), "typed");
    }

    private BitmapSource? LoadImage()
    {
        if (_imagePath is null) return null;
        try { return SignatureRender.Uploaded(_imagePath, RemoveWhite.IsChecked == true); }
        catch (Exception ex) { MessageBox.Show(this, $"Could not read the image: {ex.Message}", "Signatures"); return null; }
    }

    private void ChooseImage_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff|All files|*.*", Title = "Choose a signature image" };
        if (dlg.ShowDialog(this) != true) return;
        _imagePath = dlg.FileName;
        ImagePreview.Source = LoadImage();
    }

    private void RemoveWhite_Changed(object sender, RoutedEventArgs e)
    {
        if (ImagePreview is not null && _imagePath is not null) ImagePreview.Source = LoadImage();
    }

    private void SaveImage_Click(object sender, RoutedEventArgs e)
    {
        var img = LoadImage();
        if (img is null) { MessageBox.Show(this, "Choose an image first.", "Signatures"); return; }
        Saved(SignatureStore.Shared.Add(img), "image");
    }

    private void Use_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Signature sig }) { Chosen = sig; Close(); }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Signature sig } &&
            MessageBox.Show(this, "Delete this saved signature?", "Signatures", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
            SignatureStore.Shared.Delete(sig);
    }

    private void Done_Click(object sender, RoutedEventArgs e) => Close();
}
