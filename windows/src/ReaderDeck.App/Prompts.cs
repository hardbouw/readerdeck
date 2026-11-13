using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ReaderDeck.App;

/// <summary>Small modal input dialogs (note text, text stamp), built in code.</summary>
public static class Prompt
{
    public static string? Text(Window owner, string title, string message, bool multiline = false, string initial = "")
    {
        var r = Show(owner, title, message, multiline, initial, withSize: false);
        return r?.Text;
    }

    public static (string Text, double Size)? TextWithSize(Window owner, string title, string message)
    {
        var r = Show(owner, title, message, multiline: true, "", withSize: true);
        return r is null ? null : (r.Value.Text, r.Value.Size);
    }

    private static (string Text, double Size)? Show(Window owner, string title, string message, bool multiline, string initial, bool withSize)
    {
        var w = new Window
        {
            Title = title, Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            MinWidth = 380,
        };
        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock { Text = message, Margin = new Thickness(0, 0, 0, 10), TextWrapping = TextWrapping.Wrap, MaxWidth = 420 });
        var box = new TextBox
        {
            Text = initial, MinWidth = 360, AcceptsReturn = multiline, TextWrapping = TextWrapping.Wrap,
            MinHeight = multiline ? 90 : 0, VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
        };
        root.Children.Add(box);
        ComboBox? size = null;
        if (withSize)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
            row.Children.Add(new TextBlock { Text = "Font size", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) });
            size = new ComboBox { Width = 90, ItemsSource = new[] { 8, 9, 10, 11, 12, 14, 16, 18, 24, 32 }, SelectedItem = 12 };
            row.Children.Add(size);
            root.Children.Add(row);
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var ok = new Button { Content = withSize ? "Place" : "OK", IsDefault = !multiline, MinWidth = 88, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 88 };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        if (multiline)
            root.Children.Add(new TextBlock { Text = "Ctrl+Enter to confirm", Opacity = 0.6, FontSize = 11, Margin = new Thickness(0, 6, 0, 0) });
        w.Content = root;
        ok.Click += (_, _) => w.DialogResult = true;
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { w.DialogResult = true; e.Handled = true; }
        };
        w.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        if (w.ShowDialog() != true || string.IsNullOrWhiteSpace(box.Text)) return null;
        return (box.Text, size?.SelectedItem is int s ? s : 12);
    }
}
