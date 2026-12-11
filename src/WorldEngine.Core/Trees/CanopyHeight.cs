using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.RateLimiting;
using WorldEngine.Core.Water;

namespace WorldEngine.Core.Trees
{
    /// <summary>Recorded Meta/WRI CHMv2 p95 heights, used as independent truth by the offline score.</summary>
    internal sealed class CanopyHeight
    {
        public const byte NoData = 255;
        public const string Credit = "Meta and World Resources Institute (WRI), 2026, Version 2 High Resolution Canopy Height Maps (CHMv2). Source imagery for CHM © 2016 Vantor.";
        private const string Product = "forests/v2/global/dinov3_global_chm_v2_ml3_10m_p95/chm/";
        private const string Bucket = "https://dataforgood-fb-data.s3.amazonaws.com/";
        private const int Zoom = 7, Side = 1 << Zoom, Width = 32768, Block = 512, Blocks = Width / Block;
        private const int HeaderBytes = 65536, Downloads = 4;
        private const double NorthernLimit = 70, SouthernLimit = -85.0511287798066;
        private const double WorldMetres = 40075016.68557849;

        private static readonly ProviderDescriptor Descriptor = new ProviderDescriptor(
            new ProviderId("meta-wri"), new DatasetId("global-canopy-height-10m-p95"), "v2",
            new[] { ProviderLayerKind.Vegetation }, ProviderCoverage.Global, 10d, ProviderAuthorityTier.GlobalReference, 0,
            CredentialRequirement.None,
            new RateLimitPolicy(Downloads, TimeSpan.FromMilliseconds(20), 2, TimeSpan.FromSeconds(90), 1024 * 1024),
            new LicenseDescriptor("CC-BY-4.0", LicenseClass.AttributionRequired,
                "https://registry.opendata.aws/dataforgood-fb-forestsv2/", Credit));

        private readonly Dictionary<(int X, int Y, int Tile), byte[]> _tiles = new Dictionary<(int, int, int), byte[]>();
        public int TilesRead => _tiles.Count;

        public static async Task<CanopyHeight> ReadAsync(MapCoordinateContext context, ISourceData source, CancellationToken token)
        {
            var canopy = new CanopyHeight();
            var bounds = context.ProviderQueryEnvelope;
            double south = Math.Max(SouthernLimit, bounds.SouthDegrees);
            double north = Math.Min(NorthernLimit, bounds.NorthDegrees);
            if (south > north) return canopy;

            // Work in grid indices so one bounding rectangle per longitude interval also handles the dateline.
            int top = BlockIndex(VectorTileWater.TileY(north, Zoom));
            int bottom = BlockIndex(VectorTileWater.TileY(south, Zoom));
            using var gate = new SemaphoreSlim(Downloads);
            foreach (var interval in bounds.LongitudeIntervals)
            {
                int left = BlockIndex(VectorTileWater.TileX(interval.WestDegrees, Zoom));
                int right = BlockIndex(VectorTileWater.TileX(interval.EastDegrees, Zoom));
                for (int y = top / Blocks; y <= bottom / Blocks; y++)
                    for (int x = left / Blocks; x <= right / Blocks; x++)
                    {
                        string key = Quadkey(x, y);
                        byte[] header = await Fetch(source, key, 0, HeaderBytes, token).ConfigureAwait(false);
                        (uint[] offsets, uint[] counts) = ReadHeader(header, x, y);
                        var jobs = new List<Task<(int Index, byte[] Pixels)>>();
                        for (int row = Math.Max(0, top - y * Blocks); row <= Math.Min(Blocks - 1, bottom - y * Blocks); row++)
                            for (int column = Math.Max(0, left - x * Blocks); column <= Math.Min(Blocks - 1, right - x * Blocks); column++)
                            {
                                int i = row * Blocks + column;
                                jobs.Add(ReadTile(key, i, offsets[i], counts[i]));
                            }

                        foreach (var tile in await Task.WhenAll(jobs).ConfigureAwait(false))
                            canopy._tiles.Add((x, y, tile.Index), tile.Pixels);
                    }
            }
            return canopy;

            async Task<(int Index, byte[] Pixels)> ReadTile(string key, int index, uint offset, uint count)
            {
                await gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (offset < HeaderBytes || count < 6 || count > 1024 * 1024)
                        throw new InvalidDataException("Invalid CHMv2 TIFF block range.");
                    byte[] data = await Fetch(source, key, offset, count, token).ConfigureAwait(false);
                    return (index, DecodeTile(data));
                }
                finally { gate.Release(); }
            }
        }

        public byte MetresAt(double latitude, double longitude)
        {
            // The source has a false canopy signal over polar ice and snow.
            if (latitude > NorthernLimit || latitude < SouthernLimit) return NoData;
            double x = VectorTileWater.TileX(longitude, Zoom), y = VectorTileWater.TileY(latitude, Zoom);
            int tx = Math.Min(Side - 1, (int)x), ty = Math.Min(Side - 1, (int)y);
            int column = Math.Min(Width - 1, (int)((x - tx) * Width)), row = Math.Min(Width - 1, (int)((y - ty) * Width));
            return _tiles.TryGetValue((tx, ty, row / Block * Blocks + column / Block), out byte[]? tile)
                ? tile[row % Block * Block + column % Block] : NoData;
        }

        private static int BlockIndex(double worldTile) => Math.Max(0, Math.Min(Side * Blocks - 1, (int)(worldTile * Blocks)));

        private static string Quadkey(int x, int y)
        {
            var digits = new char[Zoom];
            for (int bit = 0; bit < Zoom; bit++)
                digits[Zoom - bit - 1] = (char)('0' + ((x >> bit) & 1) + 2 * ((y >> bit) & 1));
            return new string(digits);
        }

        private static async Task<byte[]> Fetch(ISourceData source, string key, long start, long length, CancellationToken token)
        {
            string resource = Product + key + ".tif";
            string range = start.ToString(CultureInfo.InvariantCulture) + "-" + (start + length - 1).ToString(CultureInfo.InvariantCulture);
            var identity = new ProviderRequestIdentity(Descriptor, "GET", resource, new Dictionary<string, string> { { "bytes", range } });
            SourceResponse response = await source.FetchAsync(new DownloadRequestSpec(identity, _ =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, Bucket + resource);
                request.Headers.TryAddWithoutValidation("User-Agent", ClientIdentity.UserAgent);
                request.Headers.TryAddWithoutValidation("Range", "bytes=" + range);
                return request;
            }), token).ConfigureAwait(false);
            if (!response.Succeeded)
                throw new IOException("CHMv2 " + key + " bytes " + range + ": " + response.Failure);
            using Stream stream = response.OpenRead();
            using var reader = new BinaryReader(stream);
            byte[] data = reader.ReadBytes(checked((int)length));
            if (data.LongLength != length || stream.ReadByte() != -1)
                throw new InvalidDataException("CHMv2 " + key + " did not return the requested range " + range + ".");
            return data;
        }

        private static (uint[] Offsets, uint[] Counts) ReadHeader(byte[] header, int x, int y)
        {
            // The p95 derivative is a little-endian classic TIFF with 8-bit unsigned samples,
            // deflate and predictor 2. Verify its layout and georeferencing before interpreting bytes.
            using var stream = new MemoryStream(header);
            using var reader = new BinaryReader(stream);
            if (reader.ReadUInt32() != 0x002a4949) throw new InvalidDataException("Unsupported CHMv2 TIFF signature.");
            stream.Position = reader.ReadUInt32();
            int count = reader.ReadUInt16();
            var tags = new Dictionary<int, (int Type, uint Count, long At)>();
            for (int i = 0; i < count; i++)
            {
                int tag = reader.ReadUInt16(), type = reader.ReadUInt16();
                uint n = reader.ReadUInt32();
                long value = stream.Position;
                uint offset = reader.ReadUInt32();
                int size = type == 2 ? 1 : type == 3 ? 2 : type == 12 ? 8 : 4;
                tags.Add(tag, (type, n, n * (long)size <= 4 ? value : offset));
            }

            if (Short(256) != Width || Short(257) != Width || Short(258) != 8 || Short(259) != 8 ||
                Short(277) != 1 || Short(317) != 2 || Short(322) != Block || Short(323) != Block ||
                Short(339) != 1 || !ReadNoData())
                throw new InvalidDataException("Unsupported CHMv2 TIFF layout.");

            Seek(33550, 12, 3);
            double expectedStep = WorldMetres / (Side * Width);
            if (!Near(reader.ReadDouble(), expectedStep) || !Near(reader.ReadDouble(), expectedStep))
                throw new InvalidDataException("Unexpected CHMv2 pixel size.");
            Seek(33922, 12, 6);
            if (reader.ReadDouble() != 0 || reader.ReadDouble() != 0 || reader.ReadDouble() != 0 ||
                !Near(reader.ReadDouble(), WorldMetres * (x / (double)Side - 0.5)) ||
                !Near(reader.ReadDouble(), WorldMetres * (0.5 - y / (double)Side)))
                throw new InvalidDataException("Unexpected CHMv2 tile position.");
            return (Table(324), Table(325));

            bool ReadNoData()
            {
                Seek(42113, 2, 4);
                return reader.ReadUInt32() == 0x00353532; // ASCII '255' and its terminator.
            }

            ushort Short(int tag)
            {
                Seek(tag, 3, 1);
                return reader.ReadUInt16();
            }

            uint[] Table(int tag)
            {
                Seek(tag, 4, Blocks * Blocks);
                var values = new uint[Blocks * Blocks];
                for (int i = 0; i < values.Length; i++) values[i] = reader.ReadUInt32();
                return values;
            }

            void Seek(int tag, int type, uint length)
            {
                if (!tags.TryGetValue(tag, out var value) || value.Type != type || value.Count != length)
                    throw new InvalidDataException("Missing or unexpected CHMv2 TIFF tag " + tag + ".");
                stream.Position = value.At;
            }

            bool Near(double value, double expected) => Math.Abs(value - expected) < 1e-5;
        }

        private static byte[] DecodeTile(byte[] data)
        {
            var output = new byte[Block * Block];
            using var stream = new DeflateStream(new MemoryStream(data, 2, data.Length - 6), CompressionMode.Decompress);
            int offset = 0;
            while (offset < output.Length)
            {
                int n = stream.Read(output, offset, output.Length - offset);
                if (n == 0) throw new InvalidDataException("Short CHMv2 block.");
                offset += n;
            }
            if (stream.ReadByte() != -1) throw new InvalidDataException("Oversized CHMv2 block.");
            for (int row = 0; row < output.Length; row += Block)
                for (int i = row + 1; i < row + Block; i++)
                    output[i] = unchecked((byte)(output[i] + output[i - 1]));
            return output;
        }
    }
}
