using System.IO;

namespace ReaderDeck.App;

/// <summary>The files named on ReaderDeck's command line.</summary>
public static class LaunchFiles
{
    /// <summary>
    /// Splits the arguments into files to open (once each) and names that do not exist. Anything that
    /// exists is a file, even when its name starts with a dash; other "-x" and "/x" arguments are options.
    /// </summary>
    public static (List<string> Files, List<string> Missing) Parse(IEnumerable<string> args, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        List<string> files = [], missing = [];
        foreach (var a in args)
        {
            if (string.IsNullOrWhiteSpace(a)) continue;
            if (exists(a)) { if (!files.Contains(a, StringComparer.OrdinalIgnoreCase)) files.Add(a); }
            else if (!a.StartsWith('-') && !a.StartsWith('/')) missing.Add(a);
        }
        return (files, missing);
    }
}
