using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ReaderDeck.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;
        ApplyThemeBrushes();

        var files = e.Args.Where(a => !a.StartsWith('/') && !a.StartsWith('-') && File.Exists(a)).ToList();
        if (Snapshot.Arg(e.Args, "--snapshot") is { } shot)
        {
            var sw = new MainWindow { Width = 1280, Height = 860, WindowState = WindowState.Normal };
            sw.Show();
            if (files.Count > 0) sw.OpenFile(files[0], newWindowIfBusy: false);
            Snapshot.Run(sw, e.Args, shot);
            return;
        }
        if (files.Count == 0)
        {
            new MainWindow().Show();
            return;
        }
        foreach (var f in files)
        {
            var w = new MainWindow();
            w.Show();
            w.OpenFile(f, newWindowIfBusy: false);
        }
    }

    /// <summary>Canvas / card / divider colours that suit the Windows light or dark app theme.</summary>
    private void ApplyThemeBrushes()
    {
        bool dark = false;
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            dark = k?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { /* default: light */ }
        if (!dark) return;
        Resources["CanvasBackground"] = new SolidColorBrush(Color.FromRgb(0x2A, 0x2B, 0x2E));
        Resources["CardBackground"] = new SolidColorBrush(Color.FromRgb(0x3A, 0x3B, 0x3F));
        Resources["DividerBrush"] = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.Folder);
            File.AppendAllText(Path.Combine(AppSettings.Folder, "error.log"), $"{DateTime.Now:O}\n{e.Exception}\n\n");
        }
        catch { /* best effort */ }
        MessageBox.Show($"Something went wrong:\n\n{e.Exception.Message}\n\nDetails were written to %APPDATA%\\ReaderDeck\\error.log.",
            "ReaderDeck", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
