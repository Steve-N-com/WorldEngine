using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.RateLimiting;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Terrain;
using WorldEngine.Core.Water;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The water Layer. Downloads OpenStreetMap water as OpenFreeMap vector tiles, whose
    /// <c>water</c> layer holds the ocean already assembled from the coastline, and turns it into a
    /// sea mask, a carved sea floor and the Import report entry. Also tells the terrain whether the
    /// place is on the coast; when the download fails the terrain falls back to its elevation guess.
    /// </summary>
    internal sealed class WaterLayer
    {
        /// <summary>Cells per side of the water mask, like the game's 2048 x 2048 water texture.</summary>
        public const int Resolution = 2048;

        /// <summary>The coast is read this many times finer than the water map (1.75 m at 1:1), so it follows the mapped shore, not the 7 m cell edges.</summary>
        public const int CoastFactor = 4;

        private const string Feature = "Sea";
        private const string TileJsonUrl = "https://tiles.openfreemap.org/planet";
        // Used when the tile address cannot be read: tiles are cached by position, not version,
        // so a recorded or cached place still loads.
        private const string FallbackTemplate = "https://tiles.openfreemap.org/planet/20261101_080013_pt/{z}/{x}/{y}.pbf";
        private const string UserAgent = Providers.Networking.ClientIdentity.UserAgent;
        private const int MaximumZoom = 14, MinimumZoom = 8, MaximumTiles = 160, ParallelDownloads = 6;

        private static readonly ProviderDescriptor Descriptor = new ProviderDescriptor(
            new ProviderId("openfreemap"), new DatasetId("openmaptiles-planet"), "rolling",
            new[] { ProviderLayerKind.Hydrography }, ProviderCoverage.Global, null, ProviderAuthorityTier.Community, 0,
            CredentialRequirement.None,
            new RateLimitPolicy(ParallelDownloads, TimeSpan.FromMilliseconds(20), 2, TimeSpan.FromSeconds(60), 32L * 1024L * 1024L),
            new LicenseDescriptor("ODbL-1.0", LicenseClass.ShareAlike, "https://www.openstreetmap.org/copyright",
                "OpenFreeMap, OpenMapTiles, data from OpenStreetMap contributors"),
            new Dictionary<string, string> { { "format", "Mapbox Vector Tile" }, { "schema", "OpenMapTiles" } });

        private const string InlandFeature = "Lakes, rivers and streams";

        private readonly bool _shape;
        private readonly WaterMap? _map;
        private readonly string _failure;
        private readonly MapCoordinateContext _context;
        private bool[]? _sea;
        private bool _carved;
        private InlandResult? _inland;
        private HeightFit? _fit;

        private WaterLayer(bool shape, WaterMap? map, string failure, MapCoordinateContext context)
        {
            _shape = shape; _map = map; _failure = failure; _context = context;
        }

        /// <summary>The terrain's vertical fit, which turns the planned real water heights into game heights.</summary>
        public void UseFit(HeightFit fit) => _fit = fit;

        /// <summary>True when the place has ocean, false when it has none, null when the water data failed.</summary>
        public bool? HasSea
        {
            get
            {
                if (_map == null) return null;
                foreach (WaterClass c in _map.Classes) if (c == WaterClass.Ocean) return true;
                return false;
            }
        }

        /// <summary>
        /// Downloads the water data. Never throws for a failed download: the layer then has no data
        /// and says why. <paramref name="shape"/> is false when the player left the water Layer off:
        /// the data then only decides the coast.
        /// </summary>
        public static async Task<WaterLayer> FetchAsync(MapCoordinateContext context, ISourceData source, bool shape, IProgress<string>? progress, CancellationToken token)
        {
            try
            {
                return new WaterLayer(shape, await Download(context, source, progress, token).ConfigureAwait(false), string.Empty, context);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new WaterLayer(shape, null, ex.Message, context);
            }
        }

        /// <summary>
        /// Shapes the sampled real heights for the water: low river mouths join the sea, its floor
        /// is carved and coastal land is lifted above it; lakes, river and canal channels and dry
        /// stream channels are carved (<see cref="InlandWater"/>). Leaves the grid as it is when the
        /// water Layer is off or the data failed.
        /// </summary>
        public TerrainGrid ShapeTerrain(TerrainGrid grid, IProgress<string>? progress)
        {
            if (!_shape || _map == null) return grid;
            int n = _map.Resolution;
            bool hasSea = HasSea == true;
            if (hasSea)
            {
                progress?.Report("Water: carving the sea floor");
                double cellsPerSample = grid.GridSpacingMeters / _map.CellSizeMetres;
                _sea = SeaShaping.MarkSea(_map.Classes, n, cell =>
                {
                    // The sample nearest the cell centre.
                    int row = Math.Min(grid.Height - 1, (int)Math.Round((cell / n + 0.5) / cellsPerSample));
                    int column = Math.Min(grid.Width - 1, (int)Math.Round((cell % n + 0.5) / cellsPerSample));
                    return grid[row, column];
                });
                _carved = true;
            }
            else _sea = new bool[n * n];
            progress?.Report("Water: planning lakes, rivers and streams");
            _inland = InlandWater.Shape(grid, _map, _sea, hasSea, _context);
            return _inland.Grid;
        }

        /// <summary>
        /// Which samples of a playable grid lie in mapped water (sea, river and dock areas, lakes);
        /// null when the water Layer is off or its data failed, so nothing will be carved.
        /// </summary>
        internal bool[]? WaterSamples(int size, double spacingMetres)
        {
            if (!_shape || _map == null) return null;
            var water = new bool[checked(size * size)];
            double half = spacingMetres * (size - 1) / 2d, mapHalf = _map.MapSizeMetres / 2d;
            CoastMask? fine = _map.Fine;
            int n = _map.Resolution;
            for (int row = 0; row < size; row++)
                for (int col = 0; col < size; col++)
                {
                    double x = -half + col * spacingMetres, z = half - row * spacingMetres;
                    if (fine != null) water[row * size + col] = fine.At(x, z, _map.MapSizeMetres);
                    else
                    {
                        int r = Math.Max(0, Math.Min(n - 1, (int)Math.Floor((mapHalf - z) / _map.CellSizeMetres)));
                        int c = Math.Max(0, Math.Min(n - 1, (int)Math.Floor((x + mapHalf) / _map.CellSizeMetres)));
                        water[row * size + col] = _map.Classes[r * n + c] != WaterClass.None;
                    }
                }
            return water;
        }

        // Keep the drainage corridor smoothed enough to hold its banks and give short coastal
        // road approaches room for their embankments, then taper into the selected surface.
        internal TerrainGrid KeepDrainageBanks(TerrainGrid smoothed, TerrainGrid bankReference, bool includeSea)
        {
            ShapeTerrain(bankReference, null);
            if (_inland == null || _map == null) return smoothed;
            int n = _map.Resolution;
            int core = includeSea ? Math.Min(64, (int)Math.Ceiling(105 / _map.CellSizeMetres)) : 8;
            int fade = includeSea ? Math.Min(32, (int)Math.Ceiling(42 / _map.CellSizeMetres)) : 4;
            var distance = new byte[n * n];
            for (int i = 0; i < distance.Length; i++)
                distance[i] = (_sea?[i] == true ? includeSea : !float.IsNaN(_inland.SeedSurfaces[i])) ? (byte)0 : (byte)(core + fade);
            for (int row = 0; row < n; row++)
                for (int col = 0; col < n; col++)
                {
                    int i = row * n + col;
                    if (row > 0) distance[i] = Math.Min(distance[i], (byte)(distance[i - n] + 1));
                    if (col > 0) distance[i] = Math.Min(distance[i], (byte)(distance[i - 1] + 1));
                }
            for (int row = n - 1; row >= 0; row--)
                for (int col = n - 1; col >= 0; col--)
                {
                    int i = row * n + col;
                    if (row + 1 < n) distance[i] = Math.Min(distance[i], (byte)(distance[i + n] + 1));
                    if (col + 1 < n) distance[i] = Math.Min(distance[i], (byte)(distance[i + 1] + 1));
                }
            float[] heights = smoothed.CloneValues();
            double scale = smoothed.GridSpacingMeters / _map.CellSizeMetres;
            for (int row = 0; row < smoothed.Height; row++)
                for (int col = 0; col < smoothed.Width; col++)
                {
                    int i = row * smoothed.Width + col;
                    int d = distance[Math.Min(n - 1, (int)(row * scale)) * n + Math.Min(n - 1, (int)(col * scale))];
                    double weight = Math.Min(1, (core + fade - d) / (double)fade);
                    if (weight > 0) heights[i] += (float)((bankReference[row, col] - heights[i]) * weight);
                }
            return new TerrainGrid(smoothed.Width, smoothed.Height, smoothed.GridSpacingMeters, heights);
        }

        /// <summary>The water plan and its report entries; null when the water data failed.</summary>
        public WaterPlan? Plan(List<ReportEntry> report)
        {
            if (_map == null)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "the water download failed, so the coast was judged from elevation alone and no sea floor was carved ("
                    + _failure + ")"));
                report.Add(new ReportEntry(Outcome.Skipped, InlandFeature, "the water download failed, so no lakes, rivers or streams were planned ("
                    + _failure + ")"));
                return null;
            }
            bool[] sea = _sea ?? SeaShaping.MarkSea(_map.Classes, _map.Resolution, null);
            var bodies = new List<WaterBody>();
            int cells = 0;
            foreach (bool s in sea) if (s) cells++;
            if (cells == 0)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "no sea within the map area"));
            }
            else
            {
                string share = ((double)cells / sea.Length).ToString("0.#%", CultureInfo.InvariantCulture);
                report.Add(_carved
                    ? new ReportEntry(Outcome.Built, Feature, "OpenStreetMap ocean covers " + share + " of the map; sea floor carved below sea level")
                    : new ReportEntry(Outcome.Approximated, Feature, "OpenStreetMap ocean covers " + share
                        + " of the map, but there is no terrain plan to carve its floor into; the game's sea fills whatever lies below sea level"));
                bodies.Add(new WaterBody(WaterBodyKind.Sea, Feature, 0d, new WaterSource[0]));
            }

            if (_inland == null || _fit == null)
            {
                report.Add(new ReportEntry(Outcome.Skipped, InlandFeature, "there is no terrain plan to carve lakes, rivers and streams into"));
                return new WaterPlan(_map.Resolution, _map.MapSizeMetres, sea, bodies);
            }

            // Real heights to game heights: the fit is linear, so depths only scale by its factor.
            HeightFit fit = _fit;
            report.AddRange(_inland.Report);
            var depths = new float[_inland.SeedDepths.Length];
            for (int i = 0; i < depths.Length; i++) depths[i] = (float)(_inland.SeedDepths[i] * fit.Factor);
            foreach (InlandBody body in _inland.Bodies)
                bodies.Add(new WaterBody(body.Kind, body.Feature, fit.Fit(body.Surface),
                    body.Sources.Select(s => new WaterSource(s.X, s.Z, s.Radius, fit.Fit(s.Bed), fit.Fit(s.Surface))),
                    body.Course.Select(p => new CoursePoint(p.X, p.Z, fit.Fit(p.Surface))),
                    CheckPoints(body.WaterCells, depths),
                      body.Kind == WaterBodyKind.Lake || body.Creek ? OutsidePoints(body.WaterCells, depths, sea) : null, body.WaterCells.Count)
                { SeedCells = body.WaterCells });
            var surfaces = new float[_inland.SeedSurfaces.Length];
            for (int i = 0; i < surfaces.Length; i++) surfaces[i] = float.IsNaN(_inland.SeedSurfaces[i]) ? float.NaN : (float)fit.Fit(_inland.SeedSurfaces[i]);
            var dryChannels = _inland.StreamLines.Select(line =>
                ((IReadOnlyList<CoursePoint>)line.Points.Select(q => new CoursePoint(q.X, q.Z, double.NaN)).ToArray(), (ReportEntry?)line.Report));
            return new WaterPlan(dryChannels, _map.Resolution, _map.MapSizeMetres, sea, bodies, depths, surfaces, _inland.FineSea);
        }

        /// <summary>Cell centres spread evenly over a body's cells, at most <see cref="WaterCoverage.MaximumPointsPerBody"/>.</summary>
        private IEnumerable<WaterCheckPoint> CheckPoints(List<int> cells, float[] depths)
        {
            WaterMap map = _map!;
            int n = map.Resolution;
            double cell = map.CellSizeMetres, half = map.MapSizeMetres / 2d;
            int count = Math.Min(cells.Count, WaterCoverage.MaximumPointsPerBody);
            for (int k = 0; k < count; k++)
            {
                int c = cells[(int)((long)k * cells.Count / count)];
                yield return new WaterCheckPoint(-half + (c % n + 0.5) * cell, half - (c / n + 0.5) * cell, depths[c]);
            }
        }

        /// <summary>Dry cells five cells (35 m at 1:1) outside a lake's cells, beyond its 3-cell bank; at most 100, spread evenly.</summary>
        private WaterCheckPoint[] OutsidePoints(List<int> cells, float[] depths, bool[] sea)
        {
            const int distance = 5, maximum = 100;
            WaterMap map = _map!;
            int n = map.Resolution;
            double cell = map.CellSizeMetres, half = map.MapSizeMetres / 2d;
            var seen = new HashSet<int>(cells);
            var front = new List<int>(cells);
            for (int step = 0; step < distance && front.Count > 0; step++)
            {
                var next = new List<int>();
                foreach (int c in front)
                {
                    int r = c / n, k = c % n;
                    if (k > 0 && seen.Add(c - 1)) next.Add(c - 1);
                    if (k < n - 1 && seen.Add(c + 1)) next.Add(c + 1);
                    if (r > 0 && seen.Add(c - n)) next.Add(c - n);
                    if (r < n - 1 && seen.Add(c + n)) next.Add(c + n);
                }
                front = next;
            }
            List<int> ring = front.Where(c => !(depths[c] > 0f) && !sea[c]).OrderBy(c => c).ToList();
            int count = Math.Min(ring.Count, maximum);
            var points = new WaterCheckPoint[count];
            for (int i = 0; i < count; i++)
            {
                int c = ring[(int)((long)i * ring.Count / count)];
                points[i] = new WaterCheckPoint(-half + (c % n + 0.5) * cell, half - (c / n + 0.5) * cell, 0d);
            }
            return points;
        }

        /// <summary>The water map at another resolution, for measuring the planned coast against the mapped one.</summary>
        internal static Task<WaterMap> ReadMapAsync(MapCoordinateContext context, ISourceData source, int resolution,
            CancellationToken token, double? rasterSizeMetres = null) =>
            Download(context, source, null, token, resolution, rasterSizeMetres);

        private static async Task<WaterMap> Download(MapCoordinateContext context, ISourceData source, IProgress<string>? progress, CancellationToken token,
            int resolution = Resolution, double? rasterSizeMetres = null)
        {
            VectorTileSet set = await DownloadTiles(context, source, progress, "Water", "water", token).ConfigureAwait(false);
            progress?.Report("Water: reading the sea from the water tiles");
            var reader = new VectorTileWater(context, set.Zoom, resolution, rasterSizeMetres == null && resolution == Resolution ? CoastFactor : 1, rasterSizeMetres);
            for (int k = 0; k < set.Count; k++)
            {
                token.ThrowIfCancellationRequested();
                reader.AddTile(set.X(k), set.Y(k), set.Bytes(k));
            }
            return reader.ToMap();
        }

        /// <summary>
        /// The OpenFreeMap vector tiles over the map. Other Layers read other layers of the same
        /// tiles (the Trees Layer reads parks and orchards); the requests are the same, so the
        /// download cache and recordings hold each tile once. Throws when a tile fails.
        /// </summary>
        internal static async Task<VectorTileSet> DownloadTiles(MapCoordinateContext context, ISourceData source, IProgress<string>? progress,
            string layer, string what, CancellationToken token)
        {
            progress?.Report(layer + ": finding the OpenStreetMap " + what + " tiles");
            string template = await TileTemplate(source, token).ConfigureAwait(false);
            TileRange range = PlanTiles(context);

            var tiles = new byte[range.Count][];
            int done = 0;
            using (var gate = new SemaphoreSlim(ParallelDownloads))
            {
                var downloads = new List<Task>();
                for (int k = 0; k < range.Count; k++)
                {
                    int index = k;
                    downloads.Add(Task.Run(async () =>
                    {
                        await gate.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            tiles[index] = await FetchTile(range, index, template, source, token).ConfigureAwait(false);
                            progress?.Report(layer + ": downloading OpenStreetMap " + what + " (" + Interlocked.Increment(ref done) + " of " + range.Count + ")");
                        }
                        finally { gate.Release(); }
                    }, token));
                }
                await Task.WhenAll(downloads).ConfigureAwait(false);
            }

            bool anyContent = false;
            foreach (byte[] tile in tiles) anyContent |= tile.Length > 0;
            // Every tile has roads, land cover or names somewhere; all empty means a stale tile set.
            if (!anyContent) throw new InvalidDataException("the tile server returned only empty tiles");
            return new VectorTileSet(range, tiles);
        }

        private static async Task<string> TileTemplate(ISourceData source, CancellationToken token)
        {
            // Read once a day, so the tile address follows the server's current tile set.
            string day = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var identity = new ProviderRequestIdentity(Descriptor, "GET", "planet tilejson", new Dictionary<string, string> { { "day", day } });
            SourceResponse response = await source.FetchAsync(new DownloadRequestSpec(identity, _ => Get(TileJsonUrl)), token).ConfigureAwait(false);
            if (!response.Succeeded) return FallbackTemplate;
            string text;
            using (var reader = new StreamReader(response.OpenRead()))
                text = await reader.ReadToEndAsync().ConfigureAwait(false);
            Match match = Regex.Match(text, "\"tiles\"\\s*:\\s*\\[\\s*\"(https://[^\"]+\\{z\\}/\\{x\\}/\\{y\\}[^\"]*)\"");
            return match.Success ? match.Groups[1].Value : FallbackTemplate;
        }

        private static async Task<byte[]> FetchTile(TileRange range, int index, string template, ISourceData source, CancellationToken token)
        {
            int z = range.Zoom, x = range.WrappedX(index), y = range.Y(index);
            string id = "planet/" + z.ToString(CultureInfo.InvariantCulture) + "/" + x.ToString(CultureInfo.InvariantCulture) + "/" + y.ToString(CultureInfo.InvariantCulture);
            var identity = new ProviderRequestIdentity(Descriptor, "GET", id, new Dictionary<string, string> { { "format", "mvt" } });
            string url = template.Replace("{z}", z.ToString(CultureInfo.InvariantCulture))
                .Replace("{x}", x.ToString(CultureInfo.InvariantCulture)).Replace("{y}", y.ToString(CultureInfo.InvariantCulture));
            SourceResponse response = await source.FetchAsync(new DownloadRequestSpec(identity, _ => Get(url)), token).ConfigureAwait(false);
            if (!response.Succeeded)
            {
                // A tile the server does not have is open land.
                if (response.StatusCode == HttpStatusCode.NotFound) return new byte[0];
                throw new IOException("OpenFreeMap tile " + id + ": " + response.Failure);
            }
            using (Stream s = response.OpenRead())
            using (var copy = new MemoryStream())
            {
                await s.CopyToAsync(copy).ConfigureAwait(false);
                return copy.ToArray();
            }
        }

        private static HttpRequestMessage Get(string url)
        {
            var message = new HttpRequestMessage(HttpMethod.Get, url);
            message.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            return message;
        }

        /// <summary>The highest zoom whose tiles over the map stay within the download budget.</summary>
        private static TileRange PlanTiles(MapCoordinateContext context)
        {
            double half = context.GeometryProfile.Cs2WidthMeters / 2d;
            var corners = new List<Wgs84Coordinate>();
            foreach (double cx in new[] { -half, half })
                foreach (double cz in new[] { -half, half })
                    corners.Add(context.CS2ToReal(new Cs2HorizontalCoordinate(cx, cz)));
            for (int z = MaximumZoom; z >= MinimumZoom; z--)
            {
                double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                double reference = corners[0].LongitudeDegrees;
                foreach (Wgs84Coordinate corner in corners)
                {
                    // Unwrap longitudes across the antimeridian relative to the first corner.
                    double longitude = corner.LongitudeDegrees;
                    if (longitude - reference > 180d) longitude -= 360d; else if (reference - longitude > 180d) longitude += 360d;
                    double tx = VectorTileWater.TileX(longitude, z), ty = VectorTileWater.TileY(corner.LatitudeDegrees, z);
                    minX = Math.Min(minX, tx); maxX = Math.Max(maxX, tx);
                    minY = Math.Min(minY, ty); maxY = Math.Max(maxY, ty);
                }
                var range = new TileRange(z, (int)Math.Floor(minX), (int)Math.Floor(minY), (int)Math.Floor(maxX), (int)Math.Floor(maxY));
                if (range.Count <= MaximumTiles) return range;
            }
            throw new InvalidOperationException("the map area needs too many water tiles");
        }

        /// <summary>Downloaded vector tiles, by index in row order; an empty tile is open land.</summary>
        internal sealed class VectorTileSet
        {
            private readonly TileRange _range;
            private readonly byte[][] _tiles;

            public VectorTileSet(TileRange range, byte[][] tiles) { _range = range; _tiles = tiles; }

            public int Zoom => _range.Zoom;
            public int Count => _range.Count;
            public int X(int index) => _range.X(index);
            public int Y(int index) => _range.Y(index);
            public byte[] Bytes(int index) => _tiles[index];
        }

        internal sealed class TileRange
        {
            public TileRange(int zoom, int x0, int y0, int x1, int y1)
            {
                Zoom = zoom; X0 = x0; Y0 = y0; Width = x1 - x0 + 1; Height = y1 - y0 + 1;
            }

            public int Zoom { get; }
            public int X0 { get; }
            public int Y0 { get; }
            public int Width { get; }
            public int Height { get; }
            public int Count => Width * Height;
            public int X(int index) => X0 + index % Width;
            public int Y(int index) => Y0 + index / Width;

            public int WrappedX(int index)
            {
                int n = 1 << Zoom;
                return ((X(index) % n) + n) % n;
            }
        }
    }
}
