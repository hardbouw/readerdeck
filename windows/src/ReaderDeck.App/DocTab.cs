using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace ReaderDeck.App;

/// <summary>One open document in a window: its model, its view, and what the window shows for it.</summary>
public sealed class DocTab : INotifyPropertyChanged
{
    public DocumentModel Model { get; } = new();
    internal DocumentView View { get; }

    /// <summary>The search box, kept while another tab is in front.</summary>
    internal string SearchText = "", LastQuery = "";
    /// <summary>The zoom to go back to when full screen ends.</summary>
    internal (double Zoom, FitMode Fit)? BeforeFullScreen;

    public DocTab()
    {
        View = new DocumentView { Model = Model, Visibility = Visibility.Collapsed };
        System.Windows.Automation.AutomationProperties.SetName(View, "Document");
        Model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(DocumentModel.FileName) or nameof(DocumentModel.IsDirty) or nameof(DocumentModel.State))
            {
                PropertyChanged?.Invoke(this, new(nameof(Header)));
                PropertyChanged?.Invoke(this, new(nameof(Tip)));
            }
        };
    }

    public string Header => Model.State == LoadState.Empty ? "New tab" : (Model.IsDirty ? "• " : "") + Model.FileName;
    public string Tip => Model.FilePath ?? Header;
    public override string ToString() => Header;  // the name a screen reader gives the tab
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Lays tabs out in one row: at most 220 wide, and narrower together when there are many.</summary>
public sealed class TabRow : Panel
{
    private const double Widest = 220;
    private double Each(double available) =>
        InternalChildren.Count == 0 ? 0 : double.IsInfinity(available) ? Widest : Math.Min(Widest, available / InternalChildren.Count);

    protected override Size MeasureOverride(Size available)
    {
        double w = Each(available.Width), h = 0;
        foreach (UIElement c in InternalChildren) { c.Measure(new Size(w, available.Height)); h = Math.Max(h, c.DesiredSize.Height); }
        return new Size(w * InternalChildren.Count, h);
    }

    protected override Size ArrangeOverride(Size final)
    {
        double w = Each(final.Width), x = 0;
        foreach (UIElement c in InternalChildren) { c.Arrange(new Rect(x, 0, w, final.Height)); x += w; }
        return final;
    }
}
