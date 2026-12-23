using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace ReaderDeck.App;

/// <summary>
/// Developer aid for checking the real UI without driving the desktop:
///   ReaderDeck.exe file.pdf --snapshot out.png [--zoom 1.5] [--page 3] [--tool Ink] [--search text] [--delay 2500]
/// Opens the file, applies the options, waits, captures the window with
/// PrintWindow (works even when covered by other windows) and exits.
/// </summary>
internal static class Snapshot
{
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

    public static string? Arg(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    public static async void Run(MainWindow w, string[] args, string outPath)
    {
        int delay = int.TryParse(Arg(args, "--delay"), out var d) ? d : 2500;
        await Task.Delay(800);
        var m = w.Model;
        if (double.TryParse(Arg(args, "--zoom"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var z)) m.Zoom = z;
        if (int.TryParse(Arg(args, "--page"), out var p)) m.GoTo(p - 1);
        if (Arg(args, "--tool") is { } t && Enum.TryParse<Tool>(t, out var tool)) m.SetTool(tool);
        if (Arg(args, "--search") is { } q) m.RunSearch(q);
        await Task.Delay(delay);
        if (Arg(args, "--script") is { } script) await RunScript(w, script, outPath + ".script.txt");
        File.WriteAllText(outPath + ".txt",
            $"state={m.State} pages={m.PageCount} page={m.CurrentPage} zoom={m.Zoom} tool={m.Tool} dirty={m.IsDirty}\n" +
            $"title={m.Title}\nmessage={m.Message}\nstatus={m.Status}\nform={m.FormType} signed={m.IsSigned} hits={m.SearchHits.Count}\n" +
            $"windows={Application.Current.Windows.Count}\n" + w.DebugState() +
            "modules: " + string.Join(" | ", System.Diagnostics.Process.GetCurrentProcess().Modules.Cast<System.Diagnostics.ProcessModule>()
                .Where(mo => mo.ModuleName.ToLowerInvariant() is "coreclr.dll" or "hostfxr.dll" or "pdfium.dll" or "wpfgfx_cor3.dll" or "vcruntime140.dll" or "vcruntime140_cor3.dll")
                .Select(mo => mo.FileName)) + "\n");
        await Task.Delay(1000);
        File.AppendAllText(outPath + ".txt", "after 1s: " + w.DebugState());
        if (m.State == LoadState.Ready)
        {
            // raw engine render, independent of the UI
            var raw = await m.Engine.RenderPageAsync(0, 300, 400);
            int ink = 0;
            for (int i = 0; i < raw.Pixels.Length; i += 4) if (raw.Pixels[i] < 128) ink++;
            File.AppendAllText(outPath + ".txt", $"raw render 300x400 dark pixels={ink} first={raw.GetPixel(0, 0):X8}\n");
            var enc0 = new PngBitmapEncoder();
            enc0.Frames.Add(BitmapFrame.Create(DocumentModel.ToBitmapSource(raw)));
            using (var fs0 = File.Create(outPath + ".raw.png")) enc0.Save(fs0);
        }
        try
        {
            await Task.Delay(700);
            CaptureWindow(new WindowInteropHelper(w).Handle, outPath);
        }
        catch (Exception e) { File.WriteAllText(outPath + ".error.txt", e.ToString()); }
        w.DiscardOnClose();
        Application.Current.Shutdown();
    }

    /// <summary>
    /// Drives the real input handlers of DocumentView (hit testing, tools, form keys):
    /// click:P,X,Y  drag:P,X1,Y1,X2,Y2  type:TEXT  key:Tab  tool:Ink  sig:Name  save:PATH  wait:MS
    /// (P = 1-based page, X/Y = points from the page's top-left as shown).
    /// </summary>
    private static async Task RunScript(MainWindow w, string script, string log)
    {
        foreach (var step in script.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var v = w.View;  // of the tab in front
            var m = w.Model;
            int c = step.IndexOf(':');
            string op = c < 0 ? step : step[..c], arg = c < 0 ? "" : step[(c + 1)..];
            double[] N() => arg.Split(',').Select(s => double.Parse(s, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            switch (op)
            {
                case "click":
                {
                    var n = N();
                    var host = v.HostPoint((int)n[0] - 1, new Point(n[1], n[2]));
                    v.LeftDown(host, 1, false);
                    v.LeftUp(host);
                    break;
                }
                case "drag":
                {
                    var n = N();
                    int page = (int)n[0] - 1;
                    var a = v.HostPoint(page, new Point(n[1], n[2]));
                    var b = v.HostPoint(page, new Point(n[3], n[4]));
                    v.LeftDown(a, 1, false);
                    for (int i = 1; i <= 12; i++) { v.MoveTo(a + (b - a) * (i / 12.0), true); await Task.Delay(15); }
                    v.LeftUp(b);
                    break;
                }
                case "type": v.HandleText(arg); break;
                case "key": v.HandleKey(Enum.Parse<System.Windows.Input.Key>(arg), false); break;
                case "tool": m.SetTool(Enum.Parse<Tool>(arg)); break;
                case "sig":
                {
                    // temporary typed signature (not added to the user's saved signatures)
                    var img = SignatureRender.Trim(SignatureRender.Typed(arg, SignatureRender.AvailableScriptFonts().FirstOrDefault() ?? "Segoe UI")!);
                    m.Arm(new Signature("", img!));
                    break;
                }
                case "save": await m.SaveAsync(arg); break;
                case "undo": m.Undo(); break;
                case "redo": m.Redo(); break;
                case "fit": m.SetFit(Enum.Parse<FitMode>(arg)); break;
                case "pages": m.Arrangement = Enum.Parse<PageArrangement>(arg); break;
                case "full": w.SetFullScreen(arg == "on"); await Task.Delay(400); break;
                case "back": m.GoBack(); break;
                case "shot": await Task.Delay(700); CaptureWindow(new WindowInteropHelper(w).Handle, arg); break;
                case "open": w.OpenFile(arg); await Task.Delay(900); break;
                case "wait": await Task.Delay(int.Parse(arg)); break;
                case "page": m.GoTo(int.Parse(arg) - 1); break;
                case "rotate": m.Rotate(int.Parse(arg) - 1, 1); break;
                case "delpage": m.DeletePage(int.Parse(arg) - 1); break;
                case "insert": m.InsertBlankPage(int.Parse(arg) - 1); break;  // blank page after page P
                case "about":
                {
                    var about = new HBit.AboutKit.AboutWindow(typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "") { Owner = w, Topmost = true };
                    about.Show();
                    await Task.Delay(900);
                    CaptureWindow(new WindowInteropHelper(about).Handle, arg);
                    about.Close();
                    break;
                }
                case "printxps":
                {
                    // A4 paper at 96 DIP/inch, through the real print paginator
                    var paper = new Size(8.27 * 96, 11.69 * 96);
                    using var xps = new System.Windows.Xps.Packaging.XpsDocument(arg, FileAccess.ReadWrite);
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    System.Windows.Xps.Packaging.XpsDocument.CreateXpsDocumentWriter(xps)
                        .Write(Printing.CreatePaginator(m, 0, m.PageCount - 1, paper));
                    File.AppendAllText(log, $"printed {m.PageCount} pages to XPS in {sw.ElapsedMilliseconds} ms\n");
                    break;
                }
                case "zoom": m.Zoom = double.Parse(arg, System.Globalization.CultureInfo.InvariantCulture); break;
            }
            await m.DrainAsync();
            await Task.Delay(60);
            File.AppendAllText(log, $"step {step}: page={m.CurrentPage + 1} tool={m.Tool} formFocus={m.HasFormFocus} dirty={m.IsDirty} undo={m.UndoName} redo={m.RedoName} zoom={m.Zoom:F3} pages={m.PageCount} tabs={w.TabCount} " +
                $"pending={m.Pending is not null} status={m.Status} | {v.DebugScroll()}\n");
        }
        await Task.Delay(600);
    }

    /// <summary>Renders the window's client content (WPF visual tree) over an opaque background.</summary>
    private static void CaptureVisual(Window w, string outPath)
    {
        if (w.Content is not FrameworkElement root) return;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(root);
        int pw = (int)Math.Ceiling(root.ActualWidth * dpi.DpiScaleX), ph = (int)Math.Ceiling(root.ActualHeight * dpi.DpiScaleY);
        var dv = new System.Windows.Media.DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = Application.Current.Resources["CardBackground"] as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.White;
            dc.DrawRectangle(bg, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            dc.DrawRectangle(new System.Windows.Media.VisualBrush(root), null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
        }
        var rtb = new RenderTargetBitmap(pw, ph, dpi.PixelsPerInchX, dpi.PixelsPerInchY, System.Windows.Media.PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(outPath);
        enc.Save(fs);
    }

    /// <summary>Only this window, also when another one covers it.</summary>
    private static void CaptureWindow(IntPtr hwnd, string outPath)
    {
        GetWindowRect(hwnd, out var r);
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var bmp = CreateCompatibleBitmap(screen, w, h);
        var old = SelectObject(mem, bmp);
        PrintWindow(hwnd, mem, 2 /* PW_RENDERFULLCONTENT */);
        SelectObject(mem, old);
        var src = Imaging.CreateBitmapSourceFromHBitmap(bmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(src));
        using (var fs = File.Create(outPath)) enc.Save(fs);
        DeleteObject(bmp);
        DeleteDC(mem);
        ReleaseDC(IntPtr.Zero, screen);
    }
}
