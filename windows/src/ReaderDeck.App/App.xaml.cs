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
            if (files.Count > 0) sw.OpenFile(files[0]);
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
    /// Files from the command line or a later launch: tabs in the window used last. No files: an
    /// empty window.
    /// </summary>
    private static void ShowFiles(string[] files)
    {
        var w = files.Length == 0 ? DocWindow.Empty() : DocWindow.LastActive;
        w ??= new DocWindow();
        w.BringToFront();
        foreach (var f in files) w.OpenFile(f);
    }

    /// <summary>Canvas, card, divider and banner colours that suit the Windows light or dark app theme.</summary>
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
        Banner("Signed", 0x1F3323, 0x35573B, 0xBFE5C4);
        Banner("Form", 0x1E2A44, 0x34486F, 0xC4D6FF);
        Banner("Xfa", 0x3B2F17, 0x665025, 0xFFDFA3);

        void Banner(string name, int background, int border, int text)
        {
            Resources[name + "BannerBackground"] = Solid(background);
            Resources[name + "BannerBorder"] = Solid(border);
            Resources[name + "BannerText"] = Solid(text);
        }
        static SolidColorBrush Solid(int rgb) => new(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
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
