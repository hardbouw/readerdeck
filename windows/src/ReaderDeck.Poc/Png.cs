using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using ReaderDeck.Engine;

namespace ReaderDeck.Poc;

/// <summary>Minimal RGB PNG writer (no image library needed in a console app).</summary>
internal static class Png
{
    private static readonly uint[] Crc = BuildCrc();

    public static void Write(string path, PageBitmap b)
    {
        var raw = new byte[(b.Width * 3 + 1) * b.Height];
        int o = 0;
        for (int y = 0; y < b.Height; y++)
        {
            raw[o++] = 0;  // filter: none
            int row = y * b.Stride;
            for (int x = 0; x < b.Width; x++)
            {
                int i = row + x * 4;
                raw[o++] = b.Pixels[i + 2]; raw[o++] = b.Pixels[i + 1]; raw[o++] = b.Pixels[i];
            }
        }
        using var z = new MemoryStream();
        using (var zs = new ZLibStream(z, CompressionLevel.Fastest, leaveOpen: true)) zs.Write(raw);

        using var fs = File.Create(path);
        fs.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0), b.Width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), b.Height);
        ihdr[8] = 8; ihdr[9] = 2;  // 8-bit RGB
        Chunk(fs, "IHDR", ihdr);
        Chunk(fs, "IDAT", z.ToArray());
        Chunk(fs, "IEND", []);
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        var t = Encoding.ASCII.GetBytes(type);
        s.Write(t);
        s.Write(data);
        uint c = 0xFFFFFFFF;
        foreach (var x in t) c = Crc[(c ^ x) & 0xFF] ^ (c >> 8);
        foreach (var x in data) c = Crc[(c ^ x) & 0xFF] ^ (c >> 8);
        BinaryPrimitives.WriteUInt32BigEndian(len, c ^ 0xFFFFFFFF);
        s.Write(len);
    }

    private static uint[] BuildCrc()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }
}
