using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;

namespace ReaderDeck.App;

/// <summary>
/// One ReaderDeck per user session. The first process owns a named mutex and
/// listens on a named pipe; a later launch (double-clicking a PDF in Explorer)
/// sends it its files and exits, so the running ReaderDeck can bring a file
/// that is already open to the front instead of opening it a second time.
/// </summary>
internal static class SingleInstance
{
    private static readonly string Id = $"ReaderDeck-{WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName}";
    private static Mutex? _mutex;  // held for the life of the first process

    /// <summary>True for the first ReaderDeck of this session.</summary>
    public static bool IsFirst()
    {
        var m = new Mutex(false, @"Local\" + Id, out bool created);
        if (created) _mutex = m;
        else m.Dispose();
        return created;
    }

    /// <summary>
    /// Hands <paramref name="files"/> (none: just show a window) to the first
    /// ReaderDeck. False when it does not answer; this process then opens them.
    /// </summary>
    public static bool SendToFirst(IEnumerable<string> files)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", Id, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            // Opening several files in Explorer starts one process per file at the same moment, and
            // they queue here while the first one is still starting.
            pipe.Connect(15000);
            // Let it take the foreground (this process has it: the user just launched it).
            if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid)) AllowSetForegroundWindow(pid);
            pipe.Write(Encoding.UTF8.GetBytes(string.Join('\n', files.Select(Path.GetFullPath))));
            pipe.Flush();
            return true;
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Receives later launches' files; <paramref name="onFiles"/> runs on the UI thread.</summary>
    public static void Listen(Dispatcher ui, Action<string[]> onFiles) => Task.Run(async () =>
    {
        while (true)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(Id, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var reader = new StreamReader(pipe, Encoding.UTF8);
                var text = await reader.ReadToEndAsync(timeout.Token);
                var files = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(File.Exists).ToArray();
                _ = ui.BeginInvoke(() => onFiles(files));
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or UnauthorizedAccessException)
            {
                await Task.Delay(1000);
            }
        }
    });

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}

/// <summary>Whether two paths are the same file (other spelling, 8.3 name, hard or symbolic link).</summary>
internal static class FileIdentity
{
    public static bool Same(string a, string b)
    {
        try
        {
            if (string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        return Id(a) is { } x && Id(b) is { } y && x == y;
    }

    /// <summary>Volume serial number and file index (follows symbolic links).</summary>
    private static (uint Volume, ulong Index)? Id(string path)
    {
        try
        {
            using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return GetFileInformationByHandle(h, out var i) ? (i.VolumeSerialNumber, ((ulong)i.FileIndexHigh << 32) | i.FileIndexLow) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>BY_HANDLE_FILE_INFORMATION (FILETIMEs as two DWORDs each, so no padding).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow, CreationTimeHigh, LastAccessTimeLow, LastAccessTimeHigh, LastWriteTimeLow, LastWriteTimeHigh;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation info);
}
