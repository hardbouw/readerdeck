using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace ReaderDeck.App;

/// <summary>Whether double-clicked PDFs open in ReaderDeck.</summary>
public enum DefaultPdfState
{
    /// <summary>PDFs open in ReaderDeck.</summary>
    Default,
    /// <summary>ReaderDeck is registered, but PDFs open in another app.</summary>
    OtherApp,
    /// <summary>This copy was not installed (an unzipped folder), so Windows does not offer it as a PDF app.</summary>
    NotInstalled,
}

/// <summary>
/// ReaderDeck as a PDF app in Windows. The installer (windows/installer/ReaderDeck.nsi) writes and
/// removes the registration; this only reads it. Windows lets nobody but the user choose the default
/// app, so "make it the default" opens the page in Windows Settings where they do that.
/// </summary>
public static class DefaultPdfApp
{
    // Same names as in windows/installer/ReaderDeck.nsi.
    public const string ProgId = "ReaderDeck.pdf";
    public const string RegisteredName = "ReaderDeck";
    /// <summary>What Windows uses when the user picked ReaderDeck.exe itself under "Choose an app on your PC".</summary>
    public const string ExeProgId = @"Applications\ReaderDeck.exe";

    /// <summary>ReaderDeck's own page under Settings › Default apps (Windows 10 shows the whole list instead).</summary>
    public const string SettingsUri = "ms-settings:defaultapps?registeredAppUser=" + RegisteredName;

    public static DefaultPdfState State()
    {
        if (IsOurs(CurrentProgId())) return DefaultPdfState.Default;
        return IsInstalled() ? DefaultPdfState.OtherApp : DefaultPdfState.NotInstalled;
    }

    public static bool IsOurs(string? progId) =>
        string.Equals(progId, ProgId, StringComparison.OrdinalIgnoreCase) || string.Equals(progId, ExeProgId, StringComparison.OrdinalIgnoreCase);

    /// <summary>The program in a registered command line: <c>"C:\a b\x.exe" "%1"</c> gives <c>C:\a b\x.exe</c>.</summary>
    public static string ProgramOf(string? command)
    {
        var c = (command ?? "").Trim();
        if (c.StartsWith('"'))
        {
            int end = c.IndexOf('"', 1);
            return end < 0 ? c[1..] : c[1..end];
        }
        int space = c.IndexOf(' ');
        return space < 0 ? c : c[..space];
    }

    /// <summary>Opens Windows Settings where the user can choose ReaderDeck. False when Settings did not open.</summary>
    public static bool OpenSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo(SettingsUri) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>The name of the app that opens PDFs now ("Microsoft Edge"), if Windows knows one.</summary>
    public static string? CurrentAppName()
    {
        const uint friendlyAppName = 4;
        var name = new StringBuilder(260);
        uint size = (uint)name.Capacity;
        return AssocQueryString(0, friendlyAppName, ".pdf", null, name, ref size) == 0 && name.Length > 0 ? name.ToString() : null;
    }

    private static bool IsInstalled()
    {
        try
        {
            using var command = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{ProgId}\shell\open\command");
            using var apps = Registry.CurrentUser.OpenSubKey(@"Software\RegisteredApplications");
            return apps?.GetValue(RegisteredName) is string &&
                   string.Equals(ProgramOf(command?.GetValue(null) as string), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            return false;
        }
    }

    private static string? CurrentProgId()
    {
        object? reg = null;
        try
        {
            reg = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("591209c7-767b-42b2-9fba-44ee4615f2c7"))!);
            const int fileExtension = 0, effective = 1;
            return ((IApplicationAssociationRegistration)reg!).QueryCurrentDefault(".pdf", fileExtension, effective, out var id) == 0 ? id : null;
        }
        catch (Exception e) when (e is COMException or InvalidCastException)
        {
            return null;
        }
        finally
        {
            if (reg is not null) Marshal.ReleaseComObject(reg);
        }
    }

    [ComImport, Guid("4e530b0a-e611-4c77-a3ac-9031d022281b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationAssociationRegistration
    {
        [PreserveSig]
        int QueryCurrentDefault([MarshalAs(UnmanagedType.LPWStr)] string query, int queryType, int queryLevel,
            [MarshalAs(UnmanagedType.LPWStr)] out string? association);
        // the interface's other methods are not used
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, EntryPoint = "AssocQueryStringW")]
    private static extern int AssocQueryString(uint flags, uint what, string assoc, string? extra, StringBuilder result, ref uint size);
}
