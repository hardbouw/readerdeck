using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
// Application.MainWindow (a property) hides the MainWindow class in member access.
using DocWindow = ReaderDeck.App.MainWindow;

namespace ReaderDeck.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;
        ApplyThemeBrushes();

        var (files, missing) = LaunchFiles.Parse(e.Args);
        if (Snapshot.Arg(e.Args, "--snapshot") is { } shot)
        {
            var sw = new MainWindow { Width = 1280, Height = 860, WindowState = WindowState.Normal };
            sw.Show();
            if (files.Count > 0) sw.OpenFile(files[0], newWindowIfBusy: false);
            Snapshot.Run(sw, e.Args, shot);
            return;
        }
        if (missing.Count > 0)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;  // closing this message must not end the app
            MessageBox.Show($"ReaderDeck can't find:\n\n{string.Join('\n', missing)}", "ReaderDeck", MessageBoxButton.OK, MessageBoxImage.Warning);
            ShutdownMode = ShutdownMode.OnLastWindowClose;
        }
        // One ReaderDeck per session: a later launch hands its files to the first one and exits.
        if (SingleInstance.IsFirst()) SingleInstance.Listen(Dispatcher, ShowFiles);
        else if (SingleInstance.SendToFirst(files))
        {
            Shutdown();
            return;
        }
        ShowFiles([.. files]);
        Windows.OfType<DocWindow>().FirstOrDefault()?.OfferDefaultOnce();
    }

    /// <summary>
    /// Files from the command line or a later launch, each in an empty or new window.
    /// A file that is already open is not opened twice: its window comes to the front.
    /// No files: an empty window.
    /// </summary>
    private static void ShowFiles(string[] files)
    {
        if (files.Length == 0)
        {
            (DocWindow.Empty() ?? new DocWindow()).BringToFront();
            return;
        }
        foreach (var f in files)
        {
            var w = DocWindow.Showing(f) ?? DocWindow.Empty() ?? new DocWindow();
            w.BringToFront();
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
