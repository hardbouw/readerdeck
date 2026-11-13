using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ReaderDeck.App;

/// <summary>A saved signature: a trimmed PNG with a transparent background.</summary>
public sealed class Signature(string path, BitmapSource image)
{
    public string Path { get; } = path;
    public BitmapSource Image { get; } = image;
    public string Id => System.IO.Path.GetFileNameWithoutExtension(Path);

    /// <summary>Straight (non-premultiplied) BGRA pixels for PdfEngine.AddImageAsync.</summary>
    public (byte[] Bgra, int Width, int Height) StraightBgra()
    {
        var src = Image.Format == PixelFormats.Bgra32 ? Image : new FormatConvertedBitmap(Image, PixelFormats.Bgra32, null, 0);
        int w = src.PixelWidth, h = src.PixelHeight;
        var px = new byte[w * h * 4];
        src.CopyPixels(px, w * 4, 0);
        return (px, w, h);
    }
}

/// <summary>Saved signatures in %APPDATA%\ReaderDeck\Signatures (one PNG each).</summary>
public sealed class SignatureStore
{
    public static SignatureStore Shared { get; } = new();

    public ObservableCollection<Signature> Signatures { get; } = [];

    private static string Folder => System.IO.Path.Combine(AppSettings.Folder, "Signatures");

    private SignatureStore() => Reload();

    public void Reload()
    {
        Signatures.Clear();
        if (!Directory.Exists(Folder)) return;
        foreach (var f in Directory.GetFiles(Folder, "*.png").OrderBy(File.GetCreationTimeUtc))
        {
            try { Signatures.Add(new Signature(f, Load(f))); } catch { /* skip unreadable */ }
        }
    }

    private static BitmapSource Load(string path)
    {
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;  // do not keep the file open
        bi.UriSource = new Uri(path);
        bi.EndInit();
        bi.Freeze();
        return bi;
    }

    public Signature? Add(BitmapSource image)
    {
        var trimmed = SignatureRender.Trim(image);
        if (trimmed is null) return null;
        Directory.CreateDirectory(Folder);
        var path = System.IO.Path.Combine(Folder, $"sig-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(trimmed));
        using (var fs = File.Create(path)) enc.Save(fs);
        var sig = new Signature(path, Load(path));
        Signatures.Add(sig);
        return sig;
    }

    public void Delete(Signature sig)
    {
        try { File.Delete(sig.Path); } catch { /* already gone */ }
        Signatures.Remove(sig);
    }
}

/// <summary>Draw / type / upload renderers (same three sources as macOS and Android).</summary>
public static class SignatureRender
{
    /// <summary>Handwriting fonts that ship with Windows (others are offered when installed).</summary>
    public static readonly string[] ScriptFonts = ["Segoe Script", "Ink Free", "Lucida Handwriting", "Segoe Print", "Brush Script MT", "Freestyle Script", "Mistral"];

    public static IEnumerable<string> AvailableScriptFonts()
    {
        var installed = Fonts.SystemFontFamilies.Select(f => f.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ScriptFonts.Where(installed.Contains);
    }

    public static BitmapSource? Typed(string text, string fontFamily, double size = 96)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily(fontFamily), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
            size, new SolidColorBrush(Color.FromRgb(0x10, 0x1E, 0x5A)), 1.0);
        int w = (int)Math.Ceiling(ft.WidthIncludingTrailingWhitespace + size), h = (int)Math.Ceiling(ft.Height + size / 2);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen()) dc.DrawText(ft, new Point(size / 2, size / 4));
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        return rtb;
    }

    /// <summary>Renders InkCanvas strokes at 2x for a crisp stamp.</summary>
    public static BitmapSource? Drawn(StrokeCollection strokes)
    {
        if (strokes.Count == 0) return null;
        var b = strokes.GetBounds();
        const double scale = 2;
        int w = (int)Math.Ceiling((b.Width + 20) * scale), h = (int)Math.Ceiling((b.Height + 20) * scale);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(scale, scale));
            dc.PushTransform(new TranslateTransform(-b.Left + 10, -b.Top + 10));
            strokes.Draw(dc);
        }
        var rtb = new RenderTargetBitmap(Math.Max(1, w), Math.Max(1, h), 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        return rtb;
    }

    /// <summary>Loads an image file; optionally turns a white/near-white background transparent (scanned signatures).</summary>
    public static BitmapSource? Uploaded(string path, bool removeWhite)
    {
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.UriSource = new Uri(path);
        bi.EndInit();
        BitmapSource src = new FormatConvertedBitmap(bi, PixelFormats.Bgra32, null, 0);
        // keep stamps a reasonable size
        double max = 1600;
        if (src.PixelWidth > max || src.PixelHeight > max)
        {
            double s = max / Math.Max(src.PixelWidth, src.PixelHeight);
            src = new FormatConvertedBitmap(new TransformedBitmap(src, new ScaleTransform(s, s)), PixelFormats.Bgra32, null, 0);
        }
        if (!removeWhite) return src;
        int w = src.PixelWidth, h = src.PixelHeight;
        var px = new byte[w * h * 4];
        src.CopyPixels(px, w * 4, 0);
        for (int i = 0; i < px.Length; i += 4)
        {
            int lum = (px[i] + px[i + 1] + px[i + 2]) / 3;
            if (lum > 225) px[i + 3] = 0;
            else if (lum > 160) px[i + 3] = (byte)Math.Min(px[i + 3], (225 - lum) * 255 / 65);
        }
        return BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4);
    }

    /// <summary>Crops transparent margins; returns a frozen straight-alpha Bgra32 bitmap, or null when empty.</summary>
    public static BitmapSource? Trim(BitmapSource img)
    {
        var src = new FormatConvertedBitmap(img, PixelFormats.Bgra32, null, 0);
        int w = src.PixelWidth, h = src.PixelHeight;
        var px = new byte[w * h * 4];
        src.CopyPixels(px, w * 4, 0);
        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (px[(y * w + x) * 4 + 3] > 8)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
        if (maxX < 0) return null;
        int pad = 4;
        minX = Math.Max(0, minX - pad); minY = Math.Max(0, minY - pad);
        maxX = Math.Min(w - 1, maxX + pad); maxY = Math.Min(h - 1, maxY + pad);
        var crop = new CroppedBitmap(src, new Int32Rect(minX, minY, maxX - minX + 1, maxY - minY + 1));
        var outBmp = new FormatConvertedBitmap(crop, PixelFormats.Bgra32, null, 0);
        outBmp.Freeze();
        return outBmp;
    }
}
