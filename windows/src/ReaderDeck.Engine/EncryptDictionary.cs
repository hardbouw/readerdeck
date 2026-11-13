using System.Globalization;
using System.Text;

namespace ReaderDeck.Engine;

/// <summary>
/// Reads the /Encrypt dictionary straight from the file bytes. Port of
/// macos EncryptDictionary.swift / android EncryptDictionary.kt: PDFium exposes
/// neither the filter name nor the key length, and nothing at all for files it
/// refuses (Adobe.APS / Adobe.PubSec).
/// </summary>
public static class EncryptDictionary
{
    public static SecurityInfo? Parse(byte[] data)
    {
        var range = Locate(data);
        if (range is null) return null;
        var top = new Dictionary<string, Tok>();
        string? cfm = null;
        var tok = new Tokenizer(data, range.Value.Start, range.Value.End);
        int depth = 0;
        string? pendingKey = null, lastName = null;
        while (true)
        {
            var t = tok.Next();
            if (t is null) break;
            switch (t)
            {
                case Tok.DictOpen: depth++; if (depth > 1) pendingKey = null; break;
                case Tok.DictClose: depth--; break;
                case Tok.Name n:
                    if (lastName == "CFM" && cfm is null) cfm = n.V;
                    if (depth == 1)
                    {
                        if (pendingKey is not null) { top[pendingKey] = n; pendingKey = null; }
                        else pendingKey = n.V;
                    }
                    lastName = n.V;
                    continue;
                default:
                    if (depth == 1 && pendingKey is not null) { top[pendingKey] = t; pendingKey = null; }
                    break;
            }
            lastName = null;
            if (depth <= 0) break;
        }
        string? Name(string k) => top.GetValueOrDefault(k) is Tok.Name n ? n.V : null;
        int? Int(string k) => top.GetValueOrDefault(k) is Tok.Num n ? (int)n.V : null;
        var filterName = Name("Filter");
        if (filterName is null) return null;
        var v = Int("V");
        var filter = filterName switch
        {
            "Standard" => SecurityFilter.Standard,
            "Adobe.APS" => SecurityFilter.AdobeAps,
            "Adobe.PubSec" => SecurityFilter.AdobePubSec,
            _ => SecurityFilter.Other,
        };
        return new SecurityInfo(filter, filterName, Name("SubFilter"), v, Int("R"),
            Int("Length") ?? (v == 1 ? 40 : null), cfm, Int("P"));
    }

    private static (int Start, int End)? Locate(byte[] b)
    {
        var key = "/Encrypt"u8.ToArray();
        int end = b.Length, keyPos = -1;
        while (true)
        {
            int p = LastIndexOf(b, key, end);
            if (p < 0) break;
            int after = p + key.Length;
            if (after >= b.Length || IsWhite(b[after]) || IsDelim(b[after])) { keyPos = p; break; }
            end = p + key.Length - 1;
        }
        if (keyPos < 0) return null;
        var tok = new Tokenizer(b, keyPos + key.Length, Math.Min(b.Length, keyPos + 200));
        var t = tok.Next();
        if (t is Tok.DictOpen) return Extent(b, tok.Pos - 2);
        if (t is not Tok.Num num) return null;
        if (tok.Next() is not Tok.Num gen) return null;
        if (tok.Next() is not Tok.Ref) return null;
        var header = Encoding.ASCII.GetBytes($"{(int)num.V} {(int)gen.V} obj");
        int search = b.Length;
        while (true)
        {
            int p = LastIndexOf(b, header, search);
            if (p < 0) return null;
            if (p == 0 || IsWhite(b[p - 1]))
            {
                var t2 = new Tokenizer(b, p + header.Length, Math.Min(b.Length, p + header.Length + 64));
                return t2.Next() is Tok.DictOpen ? Extent(b, t2.Pos - 2) : null;
            }
            search = p;
        }
    }

    private static (int, int)? Extent(byte[] b, int start)
    {
        var tok = new Tokenizer(b, start, Math.Min(b.Length, start + 65536));
        int depth = 0;
        while (true)
        {
            switch (tok.Next())
            {
                case null: return null;
                case Tok.DictOpen: depth++; break;
                case Tok.DictClose: depth--; if (depth == 0) return (start, tok.Pos); break;
            }
        }
    }

    private static int LastIndexOf(byte[] hay, byte[] needle, int before)
    {
        for (int i = before - needle.Length; i >= 0; i--)
            if (hay.AsSpan(i, needle.Length).SequenceEqual(needle)) return i;
        return -1;
    }

    internal static bool IsWhite(byte c) => c is 0 or 9 or 10 or 12 or 13 or 32;
    internal static bool IsDelim(byte c) => "()<>[]{}/%".IndexOf((char)c) >= 0;

    private abstract record Tok
    {
        public sealed record DictOpen : Tok;
        public sealed record DictClose : Tok;
        public sealed record Ref : Tok;
        public sealed record Other : Tok;
        public sealed record Name(string V) : Tok;
        public sealed record Num(double V) : Tok;
    }

    private sealed class Tokenizer(byte[] b, int pos, int end)
    {
        public int Pos => pos;

        public Tok? Next()
        {
            while (pos < end)
            {
                byte c = b[pos];
                if (IsWhite(c)) { pos++; continue; }
                if (c == '%') { while (pos < end && b[pos] != 10 && b[pos] != 13) pos++; continue; }
                break;
            }
            if (pos >= end) return null;
            switch ((char)b[pos])
            {
                case '<':
                    if (pos + 1 < end && b[pos + 1] == '<') { pos += 2; return new Tok.DictOpen(); }
                    while (pos < end && b[pos] != '>') pos++;
                    pos++; return new Tok.Other();
                case '>':
                    if (pos + 1 < end && b[pos + 1] == '>') { pos += 2; return new Tok.DictClose(); }
                    pos++; return new Tok.Other();
                case '[': case ']': pos++; return new Tok.Other();
                case '(':
                {
                    int depth = 0;
                    while (pos < end)
                    {
                        char d = (char)b[pos];
                        if (d == '\\') { pos += 2; continue; }
                        if (d == '(') depth++;
                        if (d == ')') { depth--; if (depth == 0) { pos++; break; } }
                        pos++;
                    }
                    return new Tok.Other();
                }
                case '/':
                {
                    pos++;
                    int s = pos;
                    while (pos < end && !IsWhite(b[pos]) && !IsDelim(b[pos])) pos++;
                    return new Tok.Name(Encoding.Latin1.GetString(b, s, pos - s));
                }
                default:
                {
                    int s = pos;
                    while (pos < end && !IsWhite(b[pos]) && !IsDelim(b[pos])) pos++;
                    if (pos == s) { pos++; return new Tok.Other(); }
                    var word = Encoding.Latin1.GetString(b, s, pos - s);
                    if (word == "R") return new Tok.Ref();
                    return double.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
                        ? new Tok.Num(v) : new Tok.Other();
                }
            }
        }
    }
}
