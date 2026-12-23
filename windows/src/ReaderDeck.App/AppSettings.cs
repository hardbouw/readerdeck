using System.IO;
using System.Text.Json;

namespace ReaderDeck.App;

/// <summary>
/// Per-user settings in %APPDATA%\ReaderDeck\settings.json: recent files and
/// the remembered page + zoom per file (macOS keeps the same in UserDefaults).
/// </summary>
public sealed class AppSettings
{
    public List<string> Recent { get; set; } = [];
    public Dictionary<string, double[]> Positions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool SidebarVisible { get; set; } = true;
    public double WindowWidth { get; set; } = 1280;
    public double WindowHeight { get; set; } = 860;
    public bool WindowMaximized { get; set; }
    /// <summary>The one offer to become the default PDF app was shown; it never comes back by itself.</summary>
    public bool DefaultAppOffered { get; set; }

    public static string Folder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ReaderDeck");

    private static string FilePath => Path.Combine(Folder, "settings.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppSettings Current { get; } = Load();

    private static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new AppSettings();
                s.Positions = new Dictionary<string, double[]>(s.Positions, StringComparer.OrdinalIgnoreCase);
                return s;
            }
        }
        catch { /* unreadable settings: start fresh */ }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { /* settings are a convenience; never fail the app over them */ }
    }

    public void NoteRecent(string path)
    {
        Recent.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        Recent.Insert(0, path);
        if (Recent.Count > 12) Recent.RemoveRange(12, Recent.Count - 12);
        Save();
    }

    public void RememberPosition(string path, int page, double zoom)
    {
        Positions[path] = [page, zoom];
        if (Positions.Count > 200) Positions.Remove(Positions.Keys.First());
        Save();
    }

    public (int Page, double Zoom)? PositionOf(string path) =>
        Positions.TryGetValue(path, out var p) && p.Length == 2 ? ((int)p[0], p[1]) : null;
}
