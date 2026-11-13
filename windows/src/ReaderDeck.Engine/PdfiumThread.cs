using System.Collections.Concurrent;
using ReaderDeck.Engine.Native;

namespace ReaderDeck.Engine;

/// <summary>
/// Every PDFium call runs on this ONE thread (PDFium is not thread-safe),
/// shared by all engines: the Windows counterpart of the Swift PDFiumActor
/// and the Kotlin PdfiumDispatcher.
/// </summary>
public static class PdfiumThread
{
    private static readonly BlockingCollection<Action> Queue = new();
    private static readonly Thread Worker;
    private static bool _initialized;

    static PdfiumThread()
    {
        Worker = new Thread(() => { foreach (var work in Queue.GetConsumingEnumerable()) work(); })
        {
            IsBackground = true,
            Name = "pdfium",
        };
        Worker.Start();
    }

    public static bool IsCurrent => Thread.CurrentThread == Worker;

    /// <summary>Runs <paramref name="block"/> on the PDFium thread (inline when already on it).</summary>
    public static Task<T> Run<T>(Func<T> block)
    {
        if (IsCurrent)
        {
            try { EnsureInit(); return Task.FromResult(block()); }
            catch (Exception e) { return Task.FromException<T>(e); }
        }
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Queue.Add(() =>
        {
            try { EnsureInit(); tcs.SetResult(block()); }
            catch (Exception e) { tcs.SetException(e); }
        });
        return tcs.Task;
    }

    public static Task Run(Action block) => Run<bool>(() => { block(); return true; });

    /// <summary>True when the loaded pdfium.dll is the V8 (+XFA) build.</summary>
    public static bool IsV8 => Run(() => PdfiumLibrary.IsV8).GetAwaiter().GetResult();

    private static unsafe void EnsureInit()
    {
        if (_initialized) return;
        // FPDF_LIBRARY_CONFIG v2: { int version; const char** user_font_paths; void* isolate; unsigned v8_slot; }
        var config = stackalloc byte[64];
        new Span<byte>(config, 64).Clear();
        *(int*)config = 2;
        Pdfium.FPDF_InitLibraryWithConfig(config);
        _initialized = true;
    }
}
