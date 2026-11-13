using System.Diagnostics;
using System.IO;
using System.Windows;
using ReaderDeck.Engine;
using ReaderDeck.Engine.Native;

namespace ReaderDeck.App;

/// <summary>Help › About: version, the ReaderDeck story and what it is built on.</summary>
public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        var v = typeof(AboutWindow).Assembly.GetName().Version;
        VersionText.Text = $"Version {v?.ToString(3)} for Windows";
        bool v8 = PdfiumThread.IsV8;
        TechText.Text =
            $"PDF engine: PDFium 159.0.8138 ({(v8 ? "V8 build: form JavaScript and XFA" : "plain build")}).\n" +
            $"App: WPF on .NET {Environment.Version}, self-contained, so nothing else needs to be installed.\n" +
            "Your settings and saved signatures stay on this PC in %APPDATA%\\ReaderDeck.\n" +
            "Third-party licenses are in the \"licenses\" folder next to ReaderDeck.exe.";
    }

    private void Licenses_Click(object sender, RoutedEventArgs e)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "licenses");
        if (Directory.Exists(dir)) Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { dir }, UseShellExecute = false });
        else MessageBox.Show(this, "The licenses folder was not found next to ReaderDeck.exe.", "ReaderDeck");
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
