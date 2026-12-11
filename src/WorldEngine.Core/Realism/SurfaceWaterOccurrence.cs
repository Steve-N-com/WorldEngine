using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.RateLimiting;

namespace WorldEngine.Core.Realism
{
    /// <summary>JRC occurrence percentages for the offline inland-water reference.</summary>
    internal sealed class SurfaceWaterOccurrence
    {
        public const byte NoData = 255;
        public const byte WetThreshold = 50;
        public const string Credit = "Source: EC JRC/Google. Pekel et al. (2016), doi:10.1038/nature20584.";
        private const string Distribution = "https://s3.waw4-1.cloudferro.com/swift/v1/global-surface-water/";
        private const string Product = "download2024/Aggregated/VER1-5/occurrence/";
        private const int HeaderSize = 65536, Block = 1024, Side = 40000, Blocks = (Side + Block - 1) / Block;
        private const int MaxBlockBytes = 2 * 1024 * 1024;
        private const double Step = 0.00025;

        private static readonly ProviderDescriptor Descriptor = new ProviderDescriptor(
            new ProviderId("ec-jrc"), new DatasetId("global-surface-water-occurrence"), "1.5 (1984-2024)",
            new[] { ProviderLayerKind.Hydrography }, ProviderCoverage.Global, 30d, ProviderAuthorityTier.GlobalReference, 0,
            CredentialRequirement.None,
            new RateLimitPolicy(2, TimeSpan.FromMilliseconds(20), 1, TimeSpan.FromSeconds(30), MaxBlockBytes),
            new LicenseDescriptor("Copernicus", LicenseClass.AttributionRequired,
                "https://global-surface-water.appspot.com/download", Credit));

        private readonly Dictionary<(int West, int North, int Block), byte[]> _blocks =
            new Dictionary<(int, int, int), byte[]>();

        public int BlocksRead => _blocks.Count;

        public static async Task<SurfaceWaterOccurrence> ReadAsync(MapCoordinateContext context, ISourceData source, CancellationToken token)
        {
            var result = new SurfaceWaterOccurrence();
            var bounds = context.ProviderQueryEnvelope;
            foreach (var interval in bounds.LongitudeIntervals)
            {
                for (int north = NorthTile(bounds.SouthDegrees); north <= NorthTile(bounds.NorthDegrees); north += 10)
                    for (int west = WestTile(interval.WestDegrees); west <= WestTile(interval.EastDegrees); west += 10)
                    {
                        string name = Coordinate(west, "W", "E") + "_" + Coordinate(north, "S", "N") + "_p41_Occurrence.tif";
                        byte[] header = await Fetch(source, name, 0, HeaderSize, token).ConfigureAwait(false);
                        (long[] offsets, int[] counts, bool horizontalPredictor) = ReadHeader(header, west, north);
                        for (int row = Pixel(north - bounds.NorthDegrees) / Block; row <= Pixel(north - bounds.SouthDegrees) / Block; row++)
                            for (int col = Pixel(interval.WestDegrees - west) / Block; col <= Pixel(interval.EastDegrees - west) / Block; col++)
                            {
                                int i = row * Blocks + col;
                                if (offsets[i] < HeaderSize || counts[i] < 6 || counts[i] > MaxBlockBytes)
                                    throw new InvalidDataException("Invalid JRC occurrence TIFF block range.");
                                if (!result._blocks.ContainsKey((west, north, i)))
                                {
                                    byte[] data = await Fetch(source, name, offsets[i], counts[i], token).ConfigureAwait(false);
                                    result._blocks.Add((west, north, i), DecodeBlock(data, horizontalPredictor));
                                }
                            }
                    }
            }
            return result;
        }

        public byte At(double latitude, double longitude)
        {
            int west = WestTile(longitude), north = NorthTile(latitude);
            int row = Pixel(north - latitude), col = Pixel(longitude - west);
            if (!_blocks.TryGetValue((west, north, row / Block * Blocks + col / Block), out byte[]? pixels))
                return NoData;
            byte value = pixels[row % Block * Block + col % Block];
            return value <= 100 ? value : NoData;
        }

        private static int WestTile(double longitude) => Math.Min(170, (int)Math.Floor(longitude / 10) * 10);
        private static int NorthTile(double latitude) => (int)Math.Ceiling(latitude / 10) * 10;
        private static int Pixel(double degrees) => Math.Max(0, Math.Min(Side - 1, (int)Math.Floor(degrees / Step)));
        private static string Coordinate(int degrees, string negative, string positive) =>
            Math.Abs(degrees).ToString(CultureInfo.InvariantCulture) + (degrees < 0 ? negative : positive);

        private static async Task<byte[]> Fetch(ISourceData source, string name, long start, int length, CancellationToken token)
        {
            long end = checked(start + length - 1);
            string range = FormattableString.Invariant($"{start}-{end}");
            string resource = Product + name;
            var identity = new ProviderRequestIdentity(Descriptor, "GET", resource, new Dictionary<string, string> { { "bytes", range } });
            SourceResponse response = await source.FetchAsync(new DownloadRequestSpec(identity, _ =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, Distribution + resource);
                request.Headers.TryAddWithoutValidation("User-Agent", ClientIdentity.UserAgent);
                request.Headers.Range = new RangeHeaderValue(start, end);
                return request;
            }), token).ConfigureAwait(false);
            if (!response.Succeeded) throw new IOException("JRC " + name + " bytes " + range + ": " + response.Failure);

            using Stream stream = response.OpenRead();
            using var reader = new BinaryReader(stream);
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length || stream.ReadByte() != -1)
                throw new InvalidDataException("JRC " + name + " did not return the requested range " + range + ".");
            return bytes;
        }

        private static (long[] Offsets, int[] Counts, bool HorizontalPredictor) ReadHeader(byte[] header, int west, int north)
        {
            using var stream = new MemoryStream(header);
            using var reader = new BinaryReader(stream);
            uint signature = reader.ReadUInt32();
            bool bigTiff = signature == 0x002b4949;
            if (bigTiff && reader.ReadUInt32() != 8 || !bigTiff && signature != 0x002a4949)
                throw new InvalidDataException("Unsupported JRC occurrence TIFF signature.");
            stream.Position = checked((long)ReadOffset());
            ulong count = bigTiff ? reader.ReadUInt64() : reader.ReadUInt16();
            if (count > 128) throw new InvalidDataException("Unsupported JRC occurrence TIFF directory.");
            var tags = new Dictionary<int, (int Type, ulong Count, long At)>();
            int inlineSize = bigTiff ? 8 : 4;
            for (ulong i = 0; i < count; i++)
            {
                int tag = reader.ReadUInt16(), type = reader.ReadUInt16();
                ulong length = ReadOffset();
                long inline = stream.Position;
                ulong offset = ReadOffset();
                tags.Add(tag, (type, length, length <= ((ulong)inlineSize / (ulong)TypeSize(type)) ? inline : checked((long)offset)));
            }

            int predictor = Short(317);
            if (Short(256) != Side || Short(257) != Side || Short(258) != 8 || Short(259) != 8 ||
                Short(277) != 1 || Short(322) != Block || Short(323) != Block || Short(339) != 1 ||
                (predictor != 1 && predictor != 2))
                throw new InvalidDataException("Unsupported JRC occurrence TIFF layout.");

            Seek(34735, 3, 32);
            if (reader.ReadUInt16() != 1 || reader.ReadUInt16() != 1 || reader.ReadUInt16() != 0 || reader.ReadUInt16() != 7 ||
                !GeoKey(1024, 2) || !GeoKey(1025, 1) || !GeoKey(2048, 4326))
                throw new InvalidDataException("JRC occurrence TIFF must use WGS84 pixel areas.");
            Seek(33550, 12, 3);
            if (!Near(reader.ReadDouble(), Step) || !Near(reader.ReadDouble(), Step))
                throw new InvalidDataException("Unexpected JRC occurrence TIFF pixel size.");
            Seek(33922, 12, 6);
            if (reader.ReadDouble() != 0 || reader.ReadDouble() != 0 || reader.ReadDouble() != 0 ||
                !Near(reader.ReadDouble(), west) || !Near(reader.ReadDouble(), north))
                throw new InvalidDataException("Unexpected JRC occurrence TIFF tile position.");

            var offsets = new long[Blocks * Blocks];
            var counts = new int[offsets.Length];
            Seek(324, bigTiff ? 16 : 4, offsets.Length);
            for (int i = 0; i < offsets.Length; i++) offsets[i] = checked((long)ReadOffset());
            Seek(325, 4, counts.Length);
            for (int i = 0; i < counts.Length; i++) counts[i] = checked((int)reader.ReadUInt32());
            return (offsets, counts, predictor == 2);

            ulong ReadOffset() => bigTiff ? reader.ReadUInt64() : reader.ReadUInt32();
            bool GeoKey(int key, int value) => reader.ReadUInt16() == key && reader.ReadUInt16() == 0 &&
                reader.ReadUInt16() == 1 && reader.ReadUInt16() == value;
            int Short(int tag)
            {
                Seek(tag, 3, 1);
                return reader.ReadUInt16();
            }
            void Seek(int tag, int type, int length)
            {
                if (!tags.TryGetValue(tag, out var entry) || entry.Type != type || entry.Count != (ulong)length ||
                    entry.At < 0 || entry.At > header.Length - (TypeSize(type) * length))
                    throw new InvalidDataException("Missing or unexpected JRC occurrence TIFF tag " + tag + ".");
                stream.Position = entry.At;
            }
        }

        private static int TypeSize(int type) => type switch { 1 or 2 => 1, 3 => 2, 4 => 4, 12 or 16 => 8, _ => 1 };
        private static bool Near(double actual, double expected) => Math.Abs(actual - expected) < 1e-9;

        private static byte[] DecodeBlock(byte[] data, bool horizontalPredictor)
        {
            var pixels = new byte[Block * Block];
            using var stream = new DeflateStream(new MemoryStream(data, 2, data.Length - 6), CompressionMode.Decompress);
            int filled = 0;
            while (filled < pixels.Length)
            {
                int count = stream.Read(pixels, filled, pixels.Length - filled);
                if (count == 0) throw new InvalidDataException("Short JRC occurrence TIFF block.");
                filled += count;
            }
            if (stream.ReadByte() != -1) throw new InvalidDataException("Oversized JRC occurrence TIFF block.");
            if (horizontalPredictor)
                for (int row = 0; row < pixels.Length; row += Block)
                    for (int i = row + 1; i < row + Block; i++)
                        pixels[i] = unchecked((byte)(pixels[i] + pixels[i - 1]));
            return pixels;
        }
    }
}
