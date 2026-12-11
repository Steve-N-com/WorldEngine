using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace WorldEngine.Core.Providers.National
{
    /// <summary>Reads GSI's 256px, non-interlaced RGB elevation tiles.</summary>
    internal static class GsiElevationPng
    {
        internal const int Size = 256;
        private const int BytesPerRow = Size * 3;
        private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };

        internal static float[] Read(Stream png)
        {
            using var input = new BinaryReader(png, Encoding.ASCII, true);
            if (!input.ReadBytes(Signature.Length).SequenceEqual(Signature) || ReadUInt(input) != 13 || ReadType(input) != "IHDR")
                throw new InvalidDataException("Invalid GSI elevation PNG header.");
            if (ReadUInt(input) != Size || ReadUInt(input) != Size ||
                !input.ReadBytes(5).SequenceEqual(new byte[] { 8, 2, 0, 0, 0 }))
                throw new InvalidDataException("GSI elevation PNG must be a 256px, RGB8, non-interlaced tile.");
            input.ReadUInt32(); // IHDR CRC.

            using var compressed = new MemoryStream();
            while (true)
            {
                uint length = ReadUInt(input);
                string type = ReadType(input);
                const int maxCompressedBytes = 1024 * 1024;
                if (length > maxCompressedBytes || compressed.Length + length > maxCompressedBytes)
                    throw new InvalidDataException("Oversize GSI elevation PNG.");
                byte[] payload = input.ReadBytes((int)length);
                if (payload.Length != length) throw new EndOfStreamException("Truncated GSI elevation PNG.");
                input.ReadUInt32(); // Chunk CRC.
                if (type == "IEND") break;
                if (type == "IDAT") compressed.Write(payload, 0, payload.Length);
            }

            byte[] bytes = compressed.ToArray();
            if (bytes.Length < 6 || (bytes[0] & 15) != 8 || (bytes[1] & 32) != 0 || ((bytes[0] << 8) + bytes[1]) % 31 != 0)
                throw new InvalidDataException("Invalid GSI elevation PNG zlib stream.");
            // DeflateStream reads the deflate payload, without the zlib header and checksum.
            using var deflate = new DeflateStream(new MemoryStream(bytes, 2, bytes.Length - 6, false), CompressionMode.Decompress);
            using var pixels = new BinaryReader(deflate);
            var values = new float[Size * Size];
            var previous = new byte[BytesPerRow];
            uint a = 1, b = 0;
            for (int row = 0; row < Size; row++)
            {
                byte filter = pixels.ReadByte();
                byte[] scanline = pixels.ReadBytes(BytesPerRow);
                if (filter > 4 || scanline.Length != BytesPerRow)
                    throw new InvalidDataException("Invalid GSI elevation PNG row.");
                a += filter;
                b += a;
                for (int i = 0; i < scanline.Length; i++)
                {
                    a += scanline[i];
                    b += a;
                    int left = i >= 3 ? scanline[i - 3] : 0;
                    int above = previous[i];
                    int diagonal = i >= 3 ? previous[i - 3] : 0;
                    int predictor = filter switch
                    {
                        1 => left,
                        2 => above,
                        3 => (left + above) / 2,
                        4 => Paeth(left, above, diagonal),
                        _ => 0
                    };
                    scanline[i] = unchecked((byte)(scanline[i] + predictor));
                }
                a %= 65521;
                b %= 65521;
                for (int i = 0; i < Size; i++)
                {
                    int value = (scanline[i * 3] << 16) | (scanline[i * 3 + 1] << 8) | scanline[i * 3 + 2];
                    // Signed 24-bit centimetres, with the most negative number reserved for NoData.
                    values[row * Size + i] = value == 0x800000 ? float.NaN :
                        (value < 0x800000 ? value : value - 0x1000000) * 0.01f;
                }
                previous = scanline;
            }

            uint checksum = (b << 16) | a;
            using var trailer = new BinaryReader(new MemoryStream(bytes, bytes.Length - 4, 4, false));
            if (deflate.ReadByte() != -1 || checksum != ReadUInt(trailer))
                throw new InvalidDataException("Corrupt GSI elevation PNG data.");
            return values;
        }

        private static int Paeth(int left, int above, int diagonal)
        {
            int p = left + above - diagonal;
            int dl = Math.Abs(p - left), da = Math.Abs(p - above), dd = Math.Abs(p - diagonal);
            return dl <= da && dl <= dd ? left : da <= dd ? above : diagonal;
        }

        private static string ReadType(BinaryReader input) => Encoding.ASCII.GetString(input.ReadBytes(4));

        private static uint ReadUInt(BinaryReader input) =>
            ((uint)input.ReadByte() << 24) | ((uint)input.ReadByte() << 16) |
            ((uint)input.ReadByte() << 8) | input.ReadByte();
    }
}
