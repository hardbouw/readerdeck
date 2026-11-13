using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ReaderDeck.Engine;

/// <summary>
/// Drops objects PDFium re-wrote unchanged from its incremental update
/// section, so signature validators only see real edits. Port of
/// macos/ReaderDeckEngine/IncrementalPruner.swift and the Android
/// IncrementalPruner.kt (see there for the why). Returns null when the input
/// is not in the expected shape; the caller then keeps PDFium's unpruned output.
/// </summary>
public static partial class IncrementalPruner
{
    public sealed record Section(Dictionary<int, (int Gen, byte[] Bytes)> Objects, byte[] Trailer);

    private static readonly Encoding Latin1 = Encoding.Latin1;

    public static byte[]? Prune(byte[] original, byte[] output, byte[] reference)
    {
        if (output.Length <= original.Length || !StartsWith(output, original)) return null;
        if (reference.Length < original.Length || !StartsWith(reference, original)) return null;
        var outSec = ParseSection(output, original.Length);
        var refSec = ParseSection(reference, original.Length);
        if (outSec is null || refSec is null) return null;
        var originalSize = LastSize(original);
        if (originalSize is null) return null;

        var kept = outSec.Objects.Where(kv =>
        {
            var (num, obj) = (kv.Key, kv.Value);
            return num >= originalSize || !refSec.Objects.TryGetValue(num, out var r) || r.Gen != obj.Gen
                || !Trim(r.Bytes).AsSpan().SequenceEqual(Trim(obj.Bytes));
        }).ToDictionary(kv => kv.Key, kv => kv.Value);
        if (kept.Count == 0) return original;
        if (kept.Count == outSec.Objects.Count) return output;

        using var result = new MemoryStream();
        result.Write(original);
        if (original.Length > 0 && original[^1] != (byte)'\n' && original[^1] != (byte)'\r') result.WriteByte((byte)'\n');
        var offsets = new List<(int Num, int Gen, long Offset)>();
        foreach (var num in kept.Keys.Order())
        {
            var (gen, bytes) = kept[num];
            offsets.Add((num, gen, result.Length));
            result.Write(Trim(bytes));
            result.WriteByte((byte)'\n');
        }
        long xrefOffset = result.Length;
        var xref = new StringBuilder("xref\n");
        int i = 0;
        while (i < offsets.Count)
        {
            int j = i;
            while (j + 1 < offsets.Count && offsets[j + 1].Num == offsets[j].Num + 1) j++;
            xref.Append(CultureInfo.InvariantCulture, $"{offsets[i].Num} {j - i + 1}\n");
            for (int k = i; k <= j; k++)
                xref.Append(CultureInfo.InvariantCulture, $"{offsets[k].Offset:D10} {offsets[k].Gen:D5} n\r\n");
            i = j + 1;
        }
        result.Write(Latin1.GetBytes(xref.ToString()));
        result.Write("trailer\n"u8);
        result.Write(outSec.Trailer);
        result.Write(Latin1.GetBytes($"\nstartxref\n{xrefOffset}\n%%EOF\n"));
        return result.ToArray();
    }

    public static Section? ParseSection(byte[] data, int start)
    {
        var xrefPos = LastToken("xref"u8, data, start);
        if (xrefPos is null) return null;
        var trailerPos = LastToken("trailer"u8, data, xrefPos.Value);
        if (trailerPos is null) return null;
        var lines = Latin1.GetString(data, xrefPos.Value + 4, trailerPos.Value - xrefPos.Value - 4)
            .Split('\n', '\r').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var entries = new List<(int Num, int Offset, int Gen)>();
        int li = 0;
        while (li < lines.Count)
        {
            var header = lines[li++].Split(' ');
            if (header.Length != 2 || !int.TryParse(header[0], out var first) || !int.TryParse(header[1], out var count)) return null;
            for (int k = 0; k < count; k++)
            {
                if (li >= lines.Count) return null;
                var f = lines[li++].Split(' ');
                if (f.Length != 3 || !int.TryParse(f[0], out var off) || !int.TryParse(f[1], out var gen)) return null;
                switch (f[2])
                {
                    case "n": entries.Add((first + k, off, gen)); break;
                    case "f": if (first + k != 0) return null; break;
                    default: return null;
                }
            }
        }
        if (entries.Count == 0 || entries.Any(e => e.Offset < start || e.Offset >= xrefPos)) return null;
        var sorted = entries.OrderBy(e => e.Offset).ToList();
        var objects = new Dictionary<int, (int, byte[])>();
        for (int k = 0; k < sorted.Count; k++)
        {
            var e = sorted[k];
            int end = k + 1 < sorted.Count ? sorted[k + 1].Offset : xrefPos.Value;
            var chunk = data[e.Offset..end];
            var head = Latin1.GetString(chunk, 0, Math.Min(32, chunk.Length));
            if (!head.StartsWith($"{e.Num} {e.Gen} obj", StringComparison.Ordinal)) return null;
            objects[e.Num] = (e.Gen, chunk);
        }
        // trailer dictionary
        int p = trailerPos.Value + 7;
        while (p < data.Length && data[p] != (byte)'<') p++;
        int depth = 0, q = p;
        while (q + 1 < data.Length)
        {
            if (data[q] == '<' && data[q + 1] == '<') { depth++; q += 2; continue; }
            if (data[q] == '>' && data[q + 1] == '>') { depth--; q += 2; if (depth == 0) break; continue; }
            q++;
        }
        if (depth != 0 || q <= p) return null;
        return new Section(objects, data[p..q]);
    }

    public static int? LastSize(byte[] data)
    {
        int from = Math.Max(0, data.Length - 262_144);
        var text = Latin1.GetString(data, from, data.Length - from);
        var m = SizeRegex().Matches(text);
        return m.Count > 0 && int.TryParse(m[^1].Groups[1].Value, out var v) ? v : null;
    }

    [GeneratedRegex(@"/Size\s+(\d+)")]
    private static partial Regex SizeRegex();

    private static int? LastToken(ReadOnlySpan<byte> t, byte[] b, int from)
    {
        for (int i = b.Length - t.Length; i >= from; i--)
        {
            if (b.AsSpan(i, t.Length).SequenceEqual(t) && (i == 0 || b[i - 1] == '\n' || b[i - 1] == '\r')) return i;
        }
        return null;
    }

    private static bool StartsWith(byte[] a, byte[] prefix) => a.AsSpan().StartsWith(prefix);

    private static byte[] Trim(byte[] d)
    {
        static bool Ws(byte b) => b is 10 or 13 or 32 or 9;
        int s = 0, e = d.Length;
        while (e > s && Ws(d[e - 1])) e--;
        while (s < e && Ws(d[s])) s++;
        return d[s..e];
    }
}
