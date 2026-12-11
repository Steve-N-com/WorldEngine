using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.RateLimiting;

namespace WorldEngine.Core.Trees
{
    /// <summary>
    /// ESA WorldCover 2021 (10 m land cover, CC-BY 4.0) over the map, read from the open
    /// Cloud-Optimized GeoTIFFs on AWS with HTTP range requests: only each file's header and the
    /// internal tiles that cover the map are downloaded, each as its own request, so a recording
    /// replays exactly the ranges the plan read. File naming, the range requests and the minimal
    /// TIFF reading are adapted from Real World Maps: Overlay &amp; Builder (MapOverlay/CoverReader.cs, MIT).
    /// </summary>
    internal sealed class WorldCover
    {
        /// <summary>The WorldCover class for tree cover.</summary>
        public const byte TreeCover = 10;
        /// <summary>The WorldCover classes for built-up land and for mangroves.</summary>
        public const byte BuiltUp = 50, Mangroves = 95;

        private const string UrlTemplate = "https://esa-worldcover.s3.eu-central-1.amazonaws.com/v200/2021/map/ESA_WorldCover_10m_2021_v200_{0}_Map.tif";
        private const string UserAgent = Providers.Networking.ClientIdentity.UserAgent;
        private const int HeaderBytes = 262144, ParallelDownloads = 4, SamplesPerSide = 8;

        private static readonly ProviderDescriptor Descriptor = new ProviderDescriptor(
            new ProviderId("esa-worldcover"), new DatasetId("esa-worldcover-10m-2021"), "v200",
            new[] { ProviderLayerKind.LandCover }, ProviderCoverage.Global, null, ProviderAuthorityTier.GlobalReference, 0,
            CredentialRequirement.None,
            new RateLimitPolicy(ParallelDownloads, TimeSpan.FromMilliseconds(20), 2, TimeSpan.FromSeconds(90), 16L * 1024L * 1024L),
            new LicenseDescriptor("CC-BY-4.0", LicenseClass.AttributionRequired, "https://esa-worldcover.org/en/data-access",
                "ESA WorldCover project 2021 / Contains modified Copernicus Sentinel data (2021) processed by ESA WorldCover consortium"),
            new Dictionary<string, string> { { "format", "Cloud-Optimized GeoTIFF" } });

        private readonly Dictionary<string, Cog> _files;

        private WorldCover(Dictionary<string, Cog> files) { _files = files; }

        /// <summary>Number of internal tiles read.</summary>
        public int TilesRead => _files.Values.Sum(f => f.Tiles.Count);

        /// <summary>
        /// Downloads the land cover over the map. Throws when a download fails; a file the server
        /// does not have (open ocean) is read as no data.
        /// </summary>
        public static async Task<WorldCover> ReadAsync(MapCoordinateContext context, ISourceData source, IProgress<string>? progress, CancellationToken token)
        {
            List<Wgs84Coordinate> samples = SamplePoints(context);
            var files = new Dictionary<string, Cog>();
            foreach (Wgs84Coordinate p in samples)
            {
                string name = FileName(p.LatitudeDegrees, p.LongitudeDegrees);
                if (!files.ContainsKey(name)) files[name] = new Cog(name);
            }

            progress?.Report("Trees: reading the ESA WorldCover file headers");
            foreach (Cog cog in files.Values)
            {
                byte[]? header = await Fetch(source, cog.Name, 0, HeaderBytes, true, token).ConfigureAwait(false);
                if (header != null) cog.ParseHeader(header);
            }

            var jobs = new List<(Cog Cog, int Tile)>();
            foreach (Cog cog in files.Values)
                if (cog.Width > 0)
                    foreach (int tile in cog.TilesCovering(samples)) jobs.Add((cog, tile));

            int done = 0;
            using (var gate = new SemaphoreSlim(ParallelDownloads))
            {
                var tasks = jobs.Select(job => Task.Run(async () =>
                {
                    await gate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        long start = job.Cog.Offsets[job.Tile], length = job.Cog.Counts[job.Tile];
                        byte[] data = length == 0 ? new byte[0]
                            : await Fetch(source, job.Cog.Name, start, length, false, token).ConfigureAwait(false) ?? throw new IOException("missing tile");
                        byte[] pixels = data.Length == 0 ? new byte[job.Cog.TileWidth * job.Cog.TileHeight] : Inflate(data, job.Cog.TileWidth * job.Cog.TileHeight);
                        lock (job.Cog.Tiles) job.Cog.Tiles[job.Tile] = pixels;
                        progress?.Report("Trees: downloading ESA WorldCover tree cover (" + Interlocked.Increment(ref done) + " of " + jobs.Count + ")");
                    }
                    finally { gate.Release(); }
                }, token)).ToList();
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            return new WorldCover(files);
        }

        /// <summary>The land cover class at a point, or 0 where there is no data. Safe from any thread.</summary>
        public byte ClassAt(double latitude, double longitude)
        {
            if (!_files.TryGetValue(FileName(latitude, longitude), out Cog? cog) || cog.Width == 0) return 0;
            int column = (int)Math.Floor((longitude - cog.Lon0) / cog.Sx), row = (int)Math.Floor((cog.Lat0 - latitude) / cog.Sy);
            if (column < 0 || row < 0 || column >= cog.Width || row >= cog.Height) return 0;
            int tile = row / cog.TileHeight * cog.Across + column / cog.TileWidth;
            if (!cog.Tiles.TryGetValue(tile, out byte[]? pixels)) return 0;
            return pixels[(row % cog.TileHeight) * cog.TileWidth + column % cog.TileWidth];
        }

        private static List<Wgs84Coordinate> SamplePoints(MapCoordinateContext context)
        {
            double size = context.GeometryProfile.Cs2WidthMeters;
            var points = new List<Wgs84Coordinate>();
            for (int i = 0; i <= SamplesPerSide; i++)
                for (int j = 0; j <= SamplesPerSide; j++)
                    points.Add(context.CS2ToReal(new Cs2HorizontalCoordinate(
                        (i / (double)SamplesPerSide - 0.5) * size, (j / (double)SamplesPerSide - 0.5) * size)));
            return points;
        }

        /// <summary>Files are 3 by 3 degrees, named after their south-west corner, for example N45E009.</summary>
        private static string FileName(double latitude, double longitude)
        {
            int la = (int)Math.Floor(latitude / 3) * 3, lo = (int)Math.Floor(longitude / 3) * 3;
            return (la >= 0 ? "N" : "S") + Math.Abs(la).ToString("00", CultureInfo.InvariantCulture)
                + (lo >= 0 ? "E" : "W") + Math.Abs(lo).ToString("000", CultureInfo.InvariantCulture);
        }

        /// <summary>One byte range of a file; null when the file does not exist and <paramref name="missingIsEmpty"/>.</summary>
        private static async Task<byte[]?> Fetch(ISourceData source, string name, long start, long length, bool missingIsEmpty, CancellationToken token)
        {
            string url = string.Format(CultureInfo.InvariantCulture, UrlTemplate, name);
            string range = start.ToString(CultureInfo.InvariantCulture) + "-" + (start + length - 1).ToString(CultureInfo.InvariantCulture);
            var identity = new ProviderRequestIdentity(Descriptor, "GET", "v200/2021/" + name, new Dictionary<string, string> { { "bytes", range } });
            SourceResponse response = await source.FetchAsync(new DownloadRequestSpec(identity, _ =>
            {
                var message = new HttpRequestMessage(HttpMethod.Get, url);
                message.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                message.Headers.TryAddWithoutValidation("Range", "bytes=" + range);
                return message;
            }), token).ConfigureAwait(false);
            if (!response.Succeeded)
            {
                if (missingIsEmpty && response.StatusCode == HttpStatusCode.NotFound) return null;
                throw new IOException("ESA WorldCover " + name + " bytes " + range + ": " + response.Failure);
            }
            using (Stream s = response.OpenRead())
            using (var copy = new MemoryStream())
            {
                await s.CopyToAsync(copy).ConfigureAwait(false);
                byte[] bytes = copy.ToArray();
                if (bytes.Length > length) throw new InvalidDataException("ESA WorldCover " + name + ": the server ignored the byte range");
                return bytes;
            }
        }

        /// <summary>A zlib stream: skips the 2-byte header and ignores the checksum.</summary>
        private static byte[] Inflate(byte[] data, int length)
        {
            if (data.Length < 2) throw new InvalidDataException("ESA WorldCover tile too short");
            var output = new byte[length];
            using (var stream = new DeflateStream(new MemoryStream(data, 2, data.Length - 2), CompressionMode.Decompress))
            {
                int read = 0;
                while (read < length)
                {
                    int n = stream.Read(output, read, length - read);
                    if (n <= 0) break;
                    read += n;
                }
            }
            return output;
        }

        private sealed class Cog
        {
            public Cog(string name) { Name = name; }
            public string Name { get; }
            public int Width, Height, TileWidth, TileHeight, Across;
            public long[] Offsets = new long[0], Counts = new long[0];
            public double Lon0, Lat0, Sx, Sy;
            public readonly Dictionary<int, byte[]> Tiles = new Dictionary<int, byte[]>();

            /// <summary>Internal tiles inside the map's bounding box, with a one-pixel margin.</summary>
            public IEnumerable<int> TilesCovering(List<Wgs84Coordinate> samples)
            {
                double minC = double.MaxValue, minR = double.MaxValue, maxC = double.MinValue, maxR = double.MinValue;
                foreach (Wgs84Coordinate p in samples)
                {
                    double c = (p.LongitudeDegrees - Lon0) / Sx, r = (Lat0 - p.LatitudeDegrees) / Sy;
                    minC = Math.Min(minC, c); maxC = Math.Max(maxC, c);
                    minR = Math.Min(minR, r); maxR = Math.Max(maxR, r);
                }
                if (maxC < 0 || minC >= Width || maxR < 0 || minR >= Height) yield break;
                int down = (Height + TileHeight - 1) / TileHeight;
                int c0 = Math.Max(0, (int)Math.Floor(minC - 1) / TileWidth), c1 = Math.Min(Across - 1, (int)Math.Floor(maxC + 1) / TileWidth);
                int r0 = Math.Max(0, (int)Math.Floor(minR - 1) / TileHeight), r1 = Math.Min(down - 1, (int)Math.Floor(maxR + 1) / TileHeight);
                for (int ty = r0; ty <= r1; ty++)
                    for (int tx = c0; tx <= c1; tx++)
                        yield return ty * Across + tx;
            }

            /// <summary>Just enough TIFF for these files: little-endian classic TIFF, tiled, deflate, one band.</summary>
            public void ParseHeader(byte[] h)
            {
                if (h.Length < 8 || h[0] != 'I' || h[1] != 'I' || BitConverter.ToUInt16(h, 2) != 42)
                    throw new InvalidDataException("ESA WorldCover " + Name + " is not a little-endian TIFF");
                int ifd = (int)BitConverter.ToUInt32(h, 4);
                int count = BitConverter.ToUInt16(h, ifd);
                var tags = new Dictionary<int, double[]>();
                for (int i = 0; i < count; i++)
                {
                    int e = ifd + 2 + i * 12;
                    int tag = BitConverter.ToUInt16(h, e);
                    int type = BitConverter.ToUInt16(h, e + 2);
                    int n = (int)BitConverter.ToUInt32(h, e + 4);
                    int size = type == 3 ? 2 : type == 12 || type == 16 ? 8 : type == 1 || type == 2 ? 1 : 4;
                    int at = size * n <= 4 ? e + 8 : (int)BitConverter.ToUInt32(h, e + 8);
                    if (tag != 256 && tag != 257 && tag != 259 && tag != 322 && tag != 323 && tag != 324 && tag != 325
                        && tag != 33550 && tag != 33922) continue;
                    if (at + size * n > h.Length) throw new InvalidDataException("ESA WorldCover " + Name + ": header larger than expected");
                    var values = new double[n];
                    for (int k = 0; k < n; k++)
                    {
                        int p = at + k * size;
                        values[k] = type == 3 ? BitConverter.ToUInt16(h, p) : type == 12 ? BitConverter.ToDouble(h, p)
                            : type == 16 ? BitConverter.ToUInt64(h, p) : type == 1 ? h[p] : BitConverter.ToUInt32(h, p);
                    }
                    tags[tag] = values;
                }
                foreach (int required in new[] { 256, 257, 259, 322, 323, 324, 325, 33550, 33922 })
                    if (!tags.ContainsKey(required)) throw new InvalidDataException("ESA WorldCover " + Name + ": TIFF tag " + required + " missing");
                if (tags[259][0] != 8 && tags[259][0] != 32946) throw new InvalidDataException("ESA WorldCover " + Name + " is not deflate-compressed");
                Width = (int)tags[256][0];
                Height = (int)tags[257][0];
                TileWidth = (int)tags[322][0];
                TileHeight = (int)tags[323][0];
                Across = (Width + TileWidth - 1) / TileWidth;
                Offsets = Array.ConvertAll(tags[324], v => (long)v);
                Counts = Array.ConvertAll(tags[325], v => (long)v);
                Sx = tags[33550][0];
                Sy = tags[33550][1];
                Lon0 = tags[33922][3];
                Lat0 = tags[33922][4];
            }
        }
    }
}
