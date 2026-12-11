using System;
using System.Collections.Generic;
using System.Text;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Water;

namespace WorldEngine.Core.Ground
{
    /// <summary>
    /// OpenStreetMap land use and natural cover from the OpenMapTiles <c>landcover</c> layer of the
    /// tiles the water Layer reads (classes farmland, rock, sand, wetland, wood, grass), filled onto
    /// a cell grid over the playable area as ground classes (<see cref="GroundPaintTable.FromOpenStreetMap"/>);
    /// row 0 is the north edge. A cell is filled when its centre is inside; where features overlap
    /// the higher <see cref="GroundPaintTable.Rank"/> wins.
    /// </summary>
    internal sealed class VectorTileLandcover
    {
        private readonly MapCoordinateContext _context;
        private readonly int _zoom, _n;
        private readonly double _half, _cell;
        private readonly byte[] _cells; // 0 = no feature, else 1 + GroundClass
        private readonly bool[] _fieldEdges;
        private readonly List<double>[] _rows;

        public VectorTileLandcover(MapCoordinateContext context, int zoom, int resolution, bool previewMappedPaint)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            if (resolution < 1) throw new ArgumentOutOfRangeException(nameof(resolution));
            _zoom = zoom;
            _n = resolution;
            _half = context.GeometryProfile.Cs2WidthMeters / 2d;
            _cell = context.GeometryProfile.Cs2WidthMeters / resolution;
            _cells = new byte[checked(resolution * resolution)];
            _fieldEdges = new bool[_cells.Length];
            if (previewMappedPaint) MappedPaintSlots = new byte[_cells.Length];
            _rows = new List<double>[resolution];
            for (int i = 0; i < resolution; i++) _rows[i] = new List<double>();
        }

        /// <summary>Features that filled at least one cell.</summary>
        public int Features { get; private set; }

        /// <summary>Preview slot of each winning polygon, or zero for the usual paint.</summary>
        public byte[]? MappedPaintSlots { get; }

        /// <summary>The OpenStreetMap ground class of a cell (row 0 north), or null where no feature lies.</summary>
        public GroundClass? At(int row, int column)
        {
            byte v = _cells[row * _n + column];
            return v == 0 ? (GroundClass?)null : (GroundClass)(v - 1);
        }

        /// <summary>
        /// True where the outline of a mapped farmland polygon crosses the cell: a real field edge.
        /// Edges made by cutting the polygon at a tile border are not field edges and are left out.
        /// </summary>
        public bool IsFieldEdge(int row, int column) => _fieldEdges[row * _n + column];

        /// <summary>Adds one tile, given as its (possibly gzip-compressed) bytes; an empty tile has nothing.</summary>
        public void AddTile(int x, int y, byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return;
            byte[] b = VectorTileWater.Unzip(bytes);
            int i = 0;
            while (i < b.Length)
            {
                ulong key = VectorTileWater.Varint(b, ref i);
                if ((key & 7) != 2) { VectorTileWater.Skip(b, ref i, (int)(key & 7)); continue; }
                int length = checked((int)VectorTileWater.Varint(b, ref i));
                if (key >> 3 == 3) ReadLayer(b, i, i + length, x, y);
                i += length;
            }
        }

        private void ReadLayer(byte[] b, int start, int end, int tx, int ty)
        {
            string? name = null;
            uint extent = 4096;
            var keys = new List<string>();
            var values = new List<string>();
            var features = new List<KeyValuePair<int, int>>();
            int i = start;
            while (i < end)
            {
                ulong key = VectorTileWater.Varint(b, ref i);
                int field = (int)(key >> 3), wire = (int)(key & 7);
                if (field == 5 && wire == 0) { extent = (uint)VectorTileWater.Varint(b, ref i); continue; }
                if (wire != 2) { VectorTileWater.Skip(b, ref i, wire); continue; }
                int length = checked((int)VectorTileWater.Varint(b, ref i));
                if (field == 1) name = Encoding.UTF8.GetString(b, i, length);
                else if (field == 2) features.Add(new KeyValuePair<int, int>(i, i + length));
                else if (field == 3) keys.Add(Encoding.UTF8.GetString(b, i, length));
                else if (field == 4) values.Add(VectorTileWater.ReadValue(b, i, i + length));
                i += length;
            }
            if (name != "landcover") return;
            foreach (KeyValuePair<int, int> feature in features) ReadFeature(b, feature.Key, feature.Value, keys, values, extent, tx, ty);
        }

        private void ReadFeature(byte[] b, int start, int end, List<string> keys, List<string> values, uint extent, int tx, int ty)
        {
            string? landClass = null, subclass = null;
            int geometryStart = -1, geometryEnd = -1;
            int i = start;
            while (i < end)
            {
                ulong key = VectorTileWater.Varint(b, ref i);
                int field = (int)(key >> 3), wire = (int)(key & 7);
                if (wire != 2) { VectorTileWater.Skip(b, ref i, wire); continue; }
                int length = checked((int)VectorTileWater.Varint(b, ref i)), stop = i + length;
                if (field == 2)
                {
                    while (i < stop)
                    {
                        int k = (int)VectorTileWater.Varint(b, ref i), v = (int)VectorTileWater.Varint(b, ref i);
                        if (k >= keys.Count || v >= values.Count) continue;
                        if (keys[k] == "class") landClass = values[v];
                        else if (keys[k] == "subclass") subclass = values[v];
                    }
                }
                else if (field == 4) { geometryStart = i; geometryEnd = stop; }
                i = stop;
            }
            GroundClass? kind = GroundPaintTable.FromOpenStreetMap(landClass, subclass);
            if (kind == null || geometryStart < 0) return;

            var commands = new List<uint>();
            i = geometryStart;
            while (i < geometryEnd) commands.Add((uint)VectorTileWater.Varint(b, ref i));
            var rings = new List<List<Cs2HorizontalCoordinate>>();
            bool isField = kind.Value == GroundClass.Cropland;
            foreach (List<KeyValuePair<int, int>> path in VectorTileWater.Paths(commands))
            {
                var ring = new List<Cs2HorizontalCoordinate>(path.Count);
                foreach (KeyValuePair<int, int> p in path) ring.Add(ToCs2(tx + p.Key / (double)extent, ty + p.Value / (double)extent));
                rings.Add(ring);
                if (!isField) continue;
                for (int k = 0; k < path.Count; k++)
                {
                    KeyValuePair<int, int> from = path[k], to = path[(k + 1) % path.Count];
                    if (OnTileBorder(from, to, (int)extent)) continue;
                    MarkEdge(ring[k], ring[(k + 1) % path.Count]);
                }
            }
            if (Fill(rings, kind.Value, GroundPaintTable.MappedPaintSlot(landClass, subclass))) Features++;
        }

        /// <summary>True for an edge along or beyond one side of the tile: where the tile cut the polygon.</summary>
        private static bool OnTileBorder(KeyValuePair<int, int> a, KeyValuePair<int, int> b, int extent) =>
            (a.Key <= 0 && b.Key <= 0) || (a.Key >= extent && b.Key >= extent) || (a.Value <= 0 && b.Value <= 0) || (a.Value >= extent && b.Value >= extent);

        private void MarkEdge(Cs2HorizontalCoordinate a, Cs2HorizontalCoordinate b)
        {
            double length = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Z - a.Z) * (b.Z - a.Z));
            int steps = Math.Max(1, (int)Math.Ceiling(length / (_cell * 0.5)));
            if (steps > 4 * _n) return; // far outside the map
            for (int s = 0; s <= steps; s++)
            {
                double t = s / (double)steps;
                int column = (int)Math.Floor((a.X + (b.X - a.X) * t + _half) / _cell), row = (int)Math.Floor((_half - (a.Z + (b.Z - a.Z) * t)) / _cell);
                if (row >= 0 && row < _n && column >= 0 && column < _n) _fieldEdges[row * _n + column] = true;
            }
        }

        private Cs2HorizontalCoordinate ToCs2(double tileX, double tileY)
        {
            double latitude = Math.Max(-89.999, Math.Min(89.999, VectorTileWater.TileLatitude(tileY, _zoom)));
            double longitude = VectorTileWater.TileLongitude(tileX, _zoom);
            if (longitude < -180d) longitude += 360d; else if (longitude > 180d) longitude -= 360d;
            return _context.RealToCS2(new Wgs84Coordinate(latitude, longitude));
        }

        /// <summary>Even-odd scanline fill of a feature's rings; true when any cell was filled.</summary>
        private bool Fill(List<List<Cs2HorizontalCoordinate>> rings, GroundClass kind, byte mappedPaintSlot)
        {
            int first = _n, last = -1;
            foreach (List<Cs2HorizontalCoordinate> ring in rings)
            {
                int count = ring.Count;
                if (count < 3) continue;
                for (int i = 0; i < count; i++)
                {
                    Cs2HorizontalCoordinate a = ring[i], c = ring[(i + 1) % count];
                    double ac = (a.X + _half) / _cell, ar = (_half - a.Z) / _cell;
                    double bc = (c.X + _half) / _cell, br = (_half - c.Z) / _cell;
                    if (ar == br) continue;
                    double low = Math.Min(ar, br), high = Math.Max(ar, br);
                    int r0 = Math.Max(0, (int)Math.Ceiling(low - 0.5)), r1 = Math.Min(_n - 1, (int)Math.Ceiling(high - 0.5) - 1);
                    for (int r = r0; r <= r1; r++) _rows[r].Add(ac + (r + 0.5 - ar) / (br - ar) * (bc - ac));
                    if (r0 <= r1) { first = Math.Min(first, r0); last = Math.Max(last, r1); }
                }
            }
            bool any = false;
            byte value = (byte)(1 + (int)kind);
            int rank = GroundPaintTable.Rank(kind);
            for (int r = first; r <= last; r++)
            {
                List<double> row = _rows[r];
                row.Sort();
                for (int k = 0; k + 1 < row.Count; k += 2)
                {
                    int c0 = Math.Max(0, (int)Math.Ceiling(row[k] - 0.5)), c1 = Math.Min(_n - 1, (int)Math.Ceiling(row[k + 1] - 0.5) - 1);
                    for (int c = c0; c <= c1; c++)
                    {
                        int index = r * _n + c;
                        byte old = _cells[index];
                        if (old == 0 || GroundPaintTable.Rank((GroundClass)(old - 1)) <= rank)
                        {
                            _cells[index] = value;
                            if (MappedPaintSlots != null) MappedPaintSlots[index] = mappedPaintSlot;
                        }
                        any = true;
                    }
                }
                row.Clear();
            }
            return any;
        }
    }
}
