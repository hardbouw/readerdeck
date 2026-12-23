using System.Text.Json;
using System.Text.RegularExpressions;
using ReaderDeck.App;
using Xunit;

namespace ReaderDeck.Tests;

public class DefaultPdfAppTests
{
    [Theory]
    [InlineData("ReaderDeck.pdf", true)]
    [InlineData("readerdeck.PDF", true)]
    [InlineData(@"Applications\ReaderDeck.exe", true)]
    [InlineData("MSEdgePDF", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Knows_its_own_registration(string? progId, bool ours) => Assert.Equal(ours, DefaultPdfApp.IsOurs(progId));

    [Theory]
    [InlineData("\"C:\\Users\\Zoë B\\AppData\\Local\\Programs\\ReaderDeck\\ReaderDeck.exe\" \"%1\"", @"C:\Users\Zoë B\AppData\Local\Programs\ReaderDeck\ReaderDeck.exe")]
    [InlineData(@"C:\Apps\ReaderDeck.exe %1", @"C:\Apps\ReaderDeck.exe")]
    [InlineData(@"C:\Apps\ReaderDeck.exe", @"C:\Apps\ReaderDeck.exe")]
    [InlineData("\"C:\\broken", @"C:\broken")]
    [InlineData(null, "")]
    public void Reads_the_program_from_a_command(string? command, string program) => Assert.Equal(program, DefaultPdfApp.ProgramOf(command));
}

/// <summary>The app reads what the installer writes, so the names must be the same in both.</summary>
public class InstallerTests
{
    private static readonly string Script = File.ReadAllText(Find("installer/ReaderDeck.nsi"));

    private static string Find(string relative)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, relative))) return Path.Combine(d.FullName, relative);
        throw new FileNotFoundException(relative);
    }

    [Fact]
    public void Uses_the_names_the_app_looks_for()
    {
        Assert.Contains($"!define PROGID \"{DefaultPdfApp.ProgId}\"", Script);
        Assert.Contains($"!define APP \"{DefaultPdfApp.RegisteredName}\"", Script);
        Assert.Contains("\"Software\\RegisteredApplications\" \"${APP}\"", Script);
        Assert.Equal(DefaultPdfApp.ExeProgId, @"Applications\" + Regex.Match(Script, "!define EXE \"(.+)\"").Groups[1].Value);
    }

    [Fact]
    public void Uninstall_removes_every_key_that_install_writes()
    {
        int split = Script.IndexOf("Section \"Uninstall\"", StringComparison.Ordinal);
        string install = Script[..split], uninstall = Script[split..];
        var removedKeys = Regex.Matches(uninstall, "DeleteRegKey HKCU \"(.+?)\"").Select(m => m.Groups[1].Value).ToList();
        var removedValues = Regex.Matches(uninstall, "DeleteRegValue HKCU \"(.+?)\" \"(.+?)\"").Select(m => m.Groups[1].Value + "|" + m.Groups[2].Value).ToList();
        var written = Regex.Matches(install, "WriteReg\\w+ HKCU \"(.+?)\" \"(.*?)\"").ToList();
        Assert.True(written.Count > 20);
        foreach (Match w in written)
        {
            string key = w.Groups[1].Value, value = w.Groups[2].Value;
            Assert.True(removedKeys.Any(k => key == k || key.StartsWith(k + "\\", StringComparison.Ordinal)) || removedValues.Contains(key + "|" + value),
                $"not removed: {key} [{value}]");
        }
    }

    [Fact]
    public void Never_writes_the_users_choice() => Assert.DoesNotContain("UserChoice", Script);
}

public class LaunchFilesTests
{
    private static (List<string> Files, List<string> Missing) Parse(string[] args, params string[] existing) =>
        LaunchFiles.Parse(args, existing.Contains);

    [Fact]
    public void Keeps_spaces_and_other_alphabets()
    {
        string[] names = [@"C:\My files\Q3 report (final).pdf", @"C:\Ünïcödé\日本語 файл.pdf", @"\\server\share\a.pdf"];
        Assert.Equal(names, Parse(names, names).Files);
    }

    [Fact]
    public void Opens_a_file_named_twice_once() => Assert.Equal(["a.pdf"], Parse(["a.pdf", "A.pdf"], "a.pdf", "A.pdf").Files);

    [Fact]
    public void Tells_missing_files_from_options()
    {
        var (files, missing) = Parse(["-x", "/y", "gone.pdf", "", "-odd name.pdf"], "-odd name.pdf");
        Assert.Equal(["-odd name.pdf"], files);
        Assert.Equal(["gone.pdf"], missing);
    }
}

public class SettingsTests
{
    [Fact]
    public void Settings_from_an_older_version_still_get_the_one_offer()
    {
        var s = JsonSerializer.Deserialize<AppSettings>("""{"Recent":["C:\\a.pdf"],"SidebarVisible":false}""")!;
        Assert.False(s.DefaultAppOffered);
        Assert.False(s.SidebarVisible);
        Assert.Equal([@"C:\a.pdf"], s.Recent);
        s.DefaultAppOffered = true;
        Assert.True(JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(s))!.DefaultAppOffered);
    }
}
