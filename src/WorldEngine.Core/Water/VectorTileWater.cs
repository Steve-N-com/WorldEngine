using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;

namespace WorldEngine.Core.Water
{
    /// <summary>What OpenStreetMap says covers a cell. Lower values win where polygons overlap.</summary>
    public enum WaterClass : byte
    {
        None = 0,
        Ocean = 1,
        /// <summary>River areas and docks.</summary>
        River = 2,
        /// <summary>Lakes and ponds.</summary>
        Lake = 3
    }

    /// <summary>
    /// The water classes over the playable area, one per square cell; row 0 is the north edge,
    /// column 0 the west edge. Cell centres sit half a cell in from the edges. Also carries the
    /// waterway lines and the water areas that are not built, so each can be reported.
    /// </summary>
    public sealed class WaterMap
    {
        public WaterMap(int resolution, double mapSizeMetres, WaterClass[] classes,
            IEnumerable<WaterLine>? lines = null, IEnumerable<SkippedWaterArea>? skippedAreas = null, int zoom = 14)
        {
            if (resolution < 1) throw new ArgumentOutOfRangeException(nameof(resolution));
            if (classes == null || classes.Length != checked(resolution * resolution))
                throw new ArgumentException("The water map must hold resolution x resolution cells.", nameof(classes));
            Resolution = resolution;
            MapSizeMetres = mapSizeMetres;
            Classes = classes;
            Lines = new List<WaterLine>(lines ?? new WaterLine[0]);
            SkippedAreas = new List<SkippedWaterArea>(skippedAreas ?? new SkippedWaterArea[0]);
            Zoom = zoom;
        }

        public int Resolution { get; }
        public double MapSizeMetres { get; }
        public double CellSizeMetres => MapSizeMetres / Resolution;
        public WaterClass[] Classes { get; }

        /// <summary>Waterway pieces (rivers, canals, streams, ditches, drains), cut at tile edges, in CS2 metres.</summary>
        public IReadOnlyList<WaterLine> Lines { get; }

        /// <summary>Water areas left out of <see cref="Classes"/> (tunnelled, intermittent, swimming pools), one per source feature.</summary>
        public IReadOnlyList<SkippedWaterArea> SkippedAreas { get; }

        /// <summary>The vector-tile zoom the data was read at; OpenMapTiles carries streams only from zoom 13.</summary>
        public int Zoom { get; }

        /// <summary>
        /// Every filled water polygon (sea, rivers, lakes) at a whole multiple of <see cref="Resolution"/>,
        /// so the coast can follow the mapped shore inside a cell; null when only the cells were read.
        /// </summary>
        public CoastMask? Fine { get; set; }
    }

    /// <summary>The OpenMapTiles <c>waterway</c> classes.</summary>
    public enum WaterwayClass
    {
        River,
        Canal,
        Stream,
        Ditch,
        Drain,
        Other
    }

    /// <summary>One waterway piece from one tile, in CS2 metres from the map centre (x east, z north).</summary>
    public sealed class WaterLine
    {
        public WaterLine(WaterwayClass kind, string name, bool tunnel, bool intermittent, IEnumerable<Cs2HorizontalCoordinate> points)
        {
            Class = kind;
            Name = name ?? string.Empty;
            Tunnel = tunnel;
            Intermittent = intermittent;
            Points = new List<Cs2HorizontalCoordinate>(points ?? throw new ArgumentNullException(nameof(points)));
        }

        public WaterwayClass Class { get; }
        public string Name { get; }
        public bool Tunnel { get; }
        public bool Intermittent { get; }
        public IReadOnlyList<Cs2HorizontalCoordinate> Points { get; }
    }

    /// <summary>A water area the Import does not build: its OpenMapTiles class, why, and a point of it inside the map.</summary>
    public sealed class SkippedWaterArea
    {
        public SkippedWaterArea(string kind, string reason, Cs2HorizontalCoordinate where)
        {
            Kind = kind ?? string.Empty;
            Reason = reason ?? string.Empty;
            Where = where;
        }

        public string Kind { get; }
        public string Reason { get; }
        public Cs2HorizontalCoordinate Where { get; }
    }

    /// <summary>
    /// Reads the OpenMapTiles <c>water</c> and <c>waterway</c> layers from Mapbox Vector Tiles (as
    /// served by OpenFreeMap). Water polygons are filled onto a <see cref="WaterMap"/>; the ocean
    /// comes pre-assembled from the OpenStreetMap coastline, so no special tags are needed.
    /// Waterway lines are cut at the tile edges so the pieces meet end to end. Decoding, the
    /// scanline fill and the line clipping are adapted from Real World Maps: Overlay &amp; Builder
    /// (MapOverlay/OsmWater.cs, MIT).
    /// </summary>
    public sealed class VectorTileWater
    {
        private readonly MapCoordinateContext _context;
        private readonly int _zoom;
        private readonly WaterClass[] _classes;
        private readonly int _n;
        private readonly double _half, _cell;
        private readonly List<double>[] _rows;
        private readonly List<WaterLine> _lines = new List<WaterLine>();
        private readonly List<SkippedWaterArea> _skipped = new List<SkippedWaterArea>();
        private readonly HashSet<ulong> _skippedIds = new HashSet<ulong>();

        private readonly CoastMask? _fine;
        private readonly int _fineFactor;
        private readonly List<double>[]? _fineRows;

        /// <param name="fineFactor">Above 1, the water polygons are also filled onto a <see cref="WaterMap.Fine"/> mask this many times finer than the cells.</param>
        public VectorTileWater(MapCoordinateContext context, int zoom, int resolution, int fineFactor = 1)
            : this(context, zoom, resolution, fineFactor, null)
        {
        }

        internal VectorTileWater(MapCoordinateContext context, int zoom, int resolution, int fineFactor, double? rasterSizeMetres)
        {
            if (fineFactor < 1) throw new ArgumentOutOfRangeException(nameof(fineFactor));
            _fineFactor = fineFactor;
            if (fineFactor > 1)
            {
                _fine = new CoastMask(checked(resolution * fineFactor));
                _fineRows = new List<double>[_fine.Resolution];
                for (int i = 0; i < _fineRows.Length; i++) _fineRows[i] = new List<double>();
            }
            _context = context ?? throw new ArgumentNullException(nameof(context));
            if (zoom < 0 || zoom > 22) throw new ArgumentOutOfRangeException(nameof(zoom));
            if (resolution < 1) throw new ArgumentOutOfRangeException(nameof(resolution));
            _zoom = zoom;
            _n = resolution;
            _classes = new WaterClass[checked(resolution * resolution)];
            double size = rasterSizeMetres ?? context.GeometryProfile.Cs2WidthMeters;
            _half = size / 2d;
            _cell = size / resolution;
            _rows = new List<double>[resolution];
            for (int i = 0; i < resolution; i++) _rows[i] = new List<double>();
        }

        /// <summary>Number of tiles that held any water polygon.</summary>
        public int TilesWithWater { get; private set; }

        public WaterMap ToMap() => new WaterMap(_n, _half * 2d, _classes, _lines, _skipped, _zoom) { Fine = _fine };

        /// <summary>The water map of a place at another resolution than the water Layer's, for measuring the planned coast against the mapped one.</summary>
        public static System.Threading.Tasks.Task<WaterMap> ReadAsync(MapCoordinateContext context, Import.ISourceData source, int resolution, System.Threading.CancellationToken token) =>
            Import.WaterLayer.ReadMapAsync(context, source, resolution, token);

        /// <summary>Adds one tile, given as its (possibly gzip-compressed) bytes; an empty tile is land.</summary>
        public void AddTile(int x, int y, byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return;
            byte[] b = Unzip(bytes);
            bool water = false;
            int i = 0;
            while (i < b.Length)
            {
                ulong key = Varint(b, ref i);
                if ((key & 7) != 2) { Skip(b, ref i, (int)(key & 7)); continue; }
                int length = checked((int)Varint(b, ref i));
                if (key >> 3 == 3) water |= ReadLayer(b, i, i + length, x, y);
                i += length;
            }
            if (water) TilesWithWater++;
        }

        // ---- Web Mercator tile maths ----------------------------------------------------------

        public static double TileX(double longitude, int zoom) => (longitude + 180d) / 360d * (1 << zoom);

        public static double TileY(double latitude, int zoom)
        {
            double phi = latitude * Math.PI / 180d;
            return (1d - Math.Log(Math.Tan(phi) + 1d / Math.Cos(phi)) / Math.PI) / 2d * (1 << zoom);
        }

        internal static double TileLongitude(double x, int zoom) => x / (1 << zoom) * 360d - 180d;

        internal static double TileLatitude(double y, int zoom) =>
            Math.Atan(Math.Sinh(Math.PI * (1d - 2d * y / (1 << zoom)))) * 180d / Math.PI;

        // ---- Mapbox Vector Tile (protobuf): only what the water layers need --------------------

        private bool ReadLayer(byte[] b, int start, int end, int tx, int ty)
        {
            string? name = null;
            uint extent = 4096;
            var keys = new List<string>();
            var values = new List<string>();
            var features = new List<KeyValuePair<int, int>>();
            int i = start;
            while (i < end)
            {
                ulong key = Varint(b, ref i);
                int field = (int)(key >> 3), wire = (int)(key & 7);
                if (field == 5 && wire == 0) { extent = (uint)Varint(b, ref i); continue; }
                if (wire != 2) { Skip(b, ref i, wire); continue; }
                int length = checked((int)Varint(b, ref i));
                if (field == 1) name = Encoding.UTF8.GetString(b, i, length);
                else if (field == 2) features.Add(new KeyValuePair<int, int>(i, i + length));
                else if (field == 3) keys.Add(Encoding.UTF8.GetString(b, i, length));
                else if (field == 4) values.Add(ReadValue(b, i, i + length));
                i += length;
            }
            bool polygons = name == "water", lines = name == "waterway";
            if (!polygons && !lines) return false;
            bool any = false;
            foreach (KeyValuePair<int, int> feature in features)
                any |= ReadFeature(b, feature.Key, feature.Value, keys, values, polygons, extent, tx, ty);
            return any && polygons;
        }

        /// <summary>A protobuf Value as text: strings as they are, integers in decimal, booleans as true/false.</summary>
        internal static string ReadValue(byte[] b, int start, int end)
        {
            int i = start;
            while (i < end)
            {
                ulong key = Varint(b, ref i);
                int field = (int)(key >> 3), wire = (int)(key & 7);
                if (wire == 2)
                {
                    int length = checked((int)Varint(b, ref i));
                    return field == 1 ? Encoding.UTF8.GetString(b, i, length) : string.Empty;
                }
                if (wire == 0)
                {
                    ulong v = Varint(b, ref i);
                    if (field == 6) return ((long)(v >> 1) ^ -(long)(v & 1)).ToString(CultureInfo.InvariantCulture);
                    if (field == 7) return v != 0 ? "true" : "false";
                    return field == 4 ? ((long)v).ToString(CultureInfo.InvariantCulture) : v.ToString(CultureInfo.InvariantCulture);
                }
                if (wire == 5 && field == 2 && i + 4 <= end)
                {
                    float f = BitConverter.ToSingle(b, i);
                    i += 4;
                    return f.ToString("R", CultureInfo.InvariantCulture);
                }
                if (wire == 1 && field == 3 && i + 8 <= end)
                {
                    double d = BitConverter.ToDouble(b, i);
                    i += 8;
                    return d.ToString("R", CultureInfo.InvariantCulture);
                }
                Skip(b, ref i, wire);
            }
            return string.Empty;
        }

        private bool ReadFeature(byte[] b, int start, int end, List<string> keys, List<string> values, bool polygons, uint extent, int tx, int ty)
        {
            string? kind = null, brunnel = null, intermittent = null, name = null;
            ulong? id = null;
            var commands = new List<uint>();
            int i = start;
            while (i < end)
            {
                ulong key = Varint(b, ref i);
                int field = (int)(key >> 3), wire = (int)(key & 7);
                if (field == 1 && wire == 0) { id = Varint(b, ref i); continue; }
                if (wire != 2) { Skip(b, ref i, wire); continue; }
                int length = checked((int)Varint(b, ref i)), stop = i + length;
                if (field == 2)
                {
                    while (i < stop)
                    {
                        int k = (int)Varint(b, ref i), v = (int)Varint(b, ref i);
                        if (k >= keys.Count || v >= values.Count) continue;
                        if (keys[k] == "class") kind = values[v];
                        else if (keys[k] == "brunnel") brunnel = values[v];
                        else if (keys[k] == "intermittent") intermittent = values[v];
                        else if (keys[k] == "name") name = values[v];
                    }
                }
                else if (field == 4)
                {
                    while (i < stop) commands.Add((uint)Varint(b, ref i));
                }
                i = stop;
            }
            bool tunnel = brunnel == "tunnel";
            bool dry = intermittent == "1" || intermittent == "true";

            if (!polygons)
            {
                WaterwayClass line = kind == "river" ? WaterwayClass.River
                    : kind == "canal" ? WaterwayClass.Canal
                    : kind == "stream" ? WaterwayClass.Stream
                    : kind == "ditch" ? WaterwayClass.Ditch
                    : kind == "drain" ? WaterwayClass.Drain
                    : WaterwayClass.Other;
                foreach (List<KeyValuePair<int, int>> path in Paths(commands))
                    AddClipped(path, extent, tx, ty, line, name ?? string.Empty, tunnel, dry);
                return true;
            }

            WaterClass value = kind == "ocean" ? WaterClass.Ocean
                : kind == "river" || kind == "dock" ? WaterClass.River
                : kind == "lake" || kind == "pond" ? WaterClass.Lake
                : WaterClass.None;
            var rings = new List<List<Cs2HorizontalCoordinate>>();
            foreach (List<KeyValuePair<int, int>> path in Paths(commands))
            {
                var ring = new List<Cs2HorizontalCoordinate>(path.Count);
                foreach (KeyValuePair<int, int> p in path) ring.Add(ToCs2(tx + p.Key / (double)extent, ty + p.Value / (double)extent));
                rings.Add(ring);
            }
            if (tunnel || dry || value == WaterClass.None)
            {
                string reason = tunnel ? "runs in a tunnel or culvert"
                    : dry ? "intermittent: dry for part of the year"
                    : kind == "swimming_pool" ? "swimming pools are left to the player"
                    : "not a lake, river or sea";
                RecordSkipped(id, kind ?? "water", reason, rings);
                return false;
            }
            Fill(rings, value);
            return true;
        }

        /// <summary>Records a skipped area once per source feature, when part of it lies inside the map.</summary>
        private void RecordSkipped(ulong? id, string kind, string reason, List<List<Cs2HorizontalCoordinate>> rings)
        {
            if (id.HasValue && _skippedIds.Contains(id.Value)) return;
            foreach (List<Cs2HorizontalCoordinate> ring in rings)
                foreach (Cs2HorizontalCoordinate p in ring)
                {
                    if (Math.Abs(p.X) >= _half || Math.Abs(p.Z) >= _half) continue;
                    if (id.HasValue) _skippedIds.Add(id.Value);
                    _skipped.Add(new SkippedWaterArea(kind, reason, p));
                    return;
                }
        }

        private Cs2HorizontalCoordinate ToCs2(double tileX, double tileY)
        {
            double latitude = TileLatitude(tileY, _zoom);
            double longitude = TileLongitude(tileX, _zoom);
            if (longitude < -180d) longitude += 360d; else if (longitude > 180d) longitude -= 360d;
            latitude = Math.Max(-89.999, Math.Min(89.999, latitude));
            return _context.RealToCS2(new Wgs84Coordinate(latitude, longitude));
        }

        /// <summary>
        /// Tile lines carry a margin that overlaps the next tile: cuts them at the tile's edge so the
        /// pieces meet end to end and can be joined again.
        /// </summary>
        private void AddClipped(List<KeyValuePair<int, int>> path, uint extent, int tx, int ty, WaterwayClass kind, string name, bool tunnel, bool dry)
        {
            var pieces = new List<List<Cs2HorizontalCoordinate>>();
            List<Cs2HorizontalCoordinate>? current = null;
            for (int i = 0; i + 1 < path.Count; i++)
            {
                double x0 = path[i].Key, y0 = path[i].Value, x1 = path[i + 1].Key, y1 = path[i + 1].Value;
                double t0 = 0, t1 = 1, dx = x1 - x0, dy = y1 - y0;
                bool inside = Clip(-dx, x0, ref t0, ref t1) && Clip(dx, extent - x0, ref t0, ref t1)
                    && Clip(-dy, y0, ref t0, ref t1) && Clip(dy, extent - y0, ref t0, ref t1);
                if (!inside)
                {
                    current = null;
                    continue;
                }
                if (current == null)
                {
                    current = new List<Cs2HorizontalCoordinate>();
                    pieces.Add(current);
                    current.Add(ToCs2(tx + (x0 + dx * t0) / extent, ty + (y0 + dy * t0) / extent));
                }
                current.Add(ToCs2(tx + (x0 + dx * t1) / extent, ty + (y0 + dy * t1) / extent));
                if (t1 < 1) current = null;
            }
            foreach (List<Cs2HorizontalCoordinate> piece in pieces)
                if (piece.Count >= 2) _lines.Add(new WaterLine(kind, name, tunnel, dry, piece));
        }

        /// <summary>Liang-Barsky: narrows [t0, t1] to the part of a segment on the inner side of one edge.</summary>
        private static bool Clip(double p, double q, ref double t0, ref double t1)
        {
            if (p == 0) return q >= 0;
            double r = q / p;
            if (p < 0)
            {
                if (r > t1) return false;
                if (r > t0) t0 = r;
            }
            else
            {
                if (r < t0) return false;
                if (r < t1) t1 = r;
            }
            return true;
        }

        /// <summary>Geometry commands to point lists; ClosePath just ends the ring, which is closed anyway.</summary>
        internal static List<List<KeyValuePair<int, int>>> Paths(List<uint> commands)
        {
            var paths = new List<List<KeyValuePair<int, int>>>();
            List<KeyValuePair<int, int>>? current = null;
            int x = 0, y = 0, i = 0;
            while (i < commands.Count)
            {
                uint command = commands[i++];
                uint op = command & 7, count = command >> 3;
                if (op == 7) continue;
                for (uint k = 0; k < count && i + 1 < commands.Count; k++)
                {
                    x += ZigZag(commands[i++]);
                    y += ZigZag(commands[i++]);
                    if (op == 1)
                    {
                        current = new List<KeyValuePair<int, int>>();
                        paths.Add(current);
                    }
                    current?.Add(new KeyValuePair<int, int>(x, y));
                }
            }
            return paths;
        }

        /// <summary>
        /// Scanline fill of a feature's rings (even-odd, so holes stay open) onto the cell grid.
        /// A cell is filled when its centre is inside.
        /// </summary>
        private void Fill(List<List<Cs2HorizontalCoordinate>> rings, WaterClass value)
        {
            Scan(rings, _n, _cell, _rows, (r, c0, c1) =>
            {
                int offset = r * _n;
                for (int c = c0; c <= c1; c++)
                {
                    WaterClass old = _classes[offset + c];
                    if (old == WaterClass.None || value < old) _classes[offset + c] = value;
                }
            });
            if (_fine != null) Scan(rings, _fine.Resolution, _cell / _fineFactor, _fineRows!, _fine.SetSpan);
        }

        /// <summary>Scanline fill over an n x n grid of <paramref name="cell"/>-metre cells: calls <paramref name="span"/> with each row's runs of filled cells.</summary>
        private void Scan(List<List<Cs2HorizontalCoordinate>> rings, int n, double cell, List<double>[] rows, Action<int, int, int> span)
        {
            int first = n, last = -1;
            foreach (List<Cs2HorizontalCoordinate> ring in rings)
            {
                int count = ring.Count;
                if (count < 3) continue;
                for (int i = 0; i < count; i++)
                {
                    Cs2HorizontalCoordinate a = ring[i], b = ring[(i + 1) % count];
                    // Fractional cell coordinates: column from the west edge, row from the north edge.
                    double ac = (a.X + _half) / cell, ar = (_half - a.Z) / cell;
                    double bc = (b.X + _half) / cell, br = (_half - b.Z) / cell;
                    if (ar == br) continue;
                    double low = Math.Min(ar, br), high = Math.Max(ar, br);
                    // Rows whose centre (r + 0.5) lies in [low, high).
                    int r0 = Math.Max(0, (int)Math.Ceiling(low - 0.5)), r1 = Math.Min(n - 1, (int)Math.Ceiling(high - 0.5) - 1);
                    for (int r = r0; r <= r1; r++)
                        rows[r].Add(ac + (r + 0.5 - ar) / (br - ar) * (bc - ac));
                    if (r0 <= r1)
                    {
                        first = Math.Min(first, r0);
                        last = Math.Max(last, r1);
                    }
                }
            }
            for (int r = first; r <= last; r++)
            {
                List<double> row = rows[r];
                row.Sort();
                for (int k = 0; k + 1 < row.Count; k += 2)
                {
                    int c0 = Math.Max(0, (int)Math.Ceiling(row[k] - 0.5)), c1 = Math.Min(n - 1, (int)Math.Ceiling(row[k + 1] - 0.5) - 1);
                    if (c0 <= c1) span(r, c0, c1);
                }
                row.Clear();
            }
        }

        internal static byte[] Unzip(byte[] bytes)
        {
            if (bytes.Length < 2 || bytes[0] != 0x1f || bytes[1] != 0x8b) return bytes;
            using (var input = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                input.CopyTo(output);
                return output.ToArray();
            }
        }

        internal static int ZigZag(uint v) => (int)(v >> 1) ^ -(int)(v & 1);

        internal static ulong Varint(byte[] b, ref int i)
        {
            ulong value = 0;
            int shift = 0;
            while (true)
            {
                if (i >= b.Length || shift > 63) throw new InvalidDataException("truncated vector tile");
                byte c = b[i++];
                value |= (ulong)(c & 127) << shift;
                if (c < 128) return value;
                shift += 7;
            }
        }

        internal static void Skip(byte[] b, ref int i, int wire)
        {
            if (wire == 0) Varint(b, ref i);
            else if (wire == 1) i += 8;
            else if (wire == 2) { int length = checked((int)Varint(b, ref i)); i += length; }
            else if (wire == 5) i += 4;
            else throw new InvalidDataException("unknown protobuf field type in a vector tile");
        }
    }
}
