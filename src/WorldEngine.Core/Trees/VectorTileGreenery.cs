using System;
using System.Collections.Generic;
using System.Text;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Water;

namespace WorldEngine.Core.Trees
{
    /// <summary>
    /// OpenStreetMap parks and orchards from the OpenMapTiles <c>landcover</c> layer of the same
    /// vector tiles the water Layer reads (subclass <c>park</c> for leisure=park, <c>orchard</c>
    /// for landuse=orchard), filled onto a cell grid over the playable area; row 0 is the north
    /// edge. A cell is filled when its centre is inside.
    /// </summary>
    internal sealed class VectorTileGreenery
    {
        private readonly MapCoordinateContext _context;
        private readonly int _zoom, _n;
        private readonly double _half, _cell;
        private readonly TreeOrigin?[] _cells;
        private readonly BuildingFootprints? _buildings;
        private readonly List<double>[] _rows;
        private readonly HashSet<ulong> _parks = new HashSet<ulong>(), _orchards = new HashSet<ulong>();

        public VectorTileGreenery(MapCoordinateContext context, int zoom, int resolution, BuildingFootprints? buildings = null)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            if (resolution < 1) throw new ArgumentOutOfRangeException(nameof(resolution));
            _zoom = zoom;
            _buildings = zoom == 14 ? buildings : null;
            _n = resolution;
            _half = context.GeometryProfile.Cs2WidthMeters / 2d;
            _cell = context.GeometryProfile.Cs2WidthMeters / resolution;
            _cells = new TreeOrigin?[checked(resolution * resolution)];
            _rows = new List<double>[resolution];
            for (int i = 0; i < resolution; i++) _rows[i] = new List<double>();
        }

        /// <summary>Parks seen, counted once per source feature that has an id.</summary>
        public int Parks => _parks.Count;

        /// <summary>Orchards seen, counted once per source feature that has an id.</summary>
        public int Orchards => _orchards.Count;

        /// <summary>Park or orchard at a point in CS2 metres from the map centre; null elsewhere.</summary>
        public TreeOrigin? At(double x, double z)
        {
            if (x < -_half || x > _half || z < -_half || z > _half) return null;
            int column = Math.Min(_n - 1, (int)Math.Floor((x + _half) / _cell));
            int row = Math.Min(_n - 1, (int)Math.Floor((_half - z) / _cell));
            return _cells[row * _n + column];
        }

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
            bool buildingLayer = name == "building" && _buildings != null;
            if (name != "landcover" && !buildingLayer) return;
            foreach (KeyValuePair<int, int> feature in features)
                ReadFeature(b, feature.Key, feature.Value, keys, values, extent, tx, ty, buildingLayer);
        }

        private void ReadFeature(byte[] b, int start, int end, List<string> keys, List<string> values, uint extent, int tx, int ty, bool buildingLayer)
        {
            string? subclass = null;
            ulong? id = null;
            ulong geometryType = 0;
            int geometryStart = -1, geometryEnd = -1;
            int i = start;
            while (i < end)
            {
                ulong key = VectorTileWater.Varint(b, ref i);
                int field = (int)(key >> 3), wire = (int)(key & 7);
                if (field == 1 && wire == 0) { id = VectorTileWater.Varint(b, ref i); continue; }
                if (field == 3 && wire == 0) { geometryType = VectorTileWater.Varint(b, ref i); continue; }
                if (wire != 2) { VectorTileWater.Skip(b, ref i, wire); continue; }
                int length = checked((int)VectorTileWater.Varint(b, ref i)), stop = i + length;
                if (field == 2)
                {
                    while (i < stop)
                    {
                        int k = (int)VectorTileWater.Varint(b, ref i), v = (int)VectorTileWater.Varint(b, ref i);
                        if (k < keys.Count && v < values.Count && keys[k] == "subclass") subclass = values[v];
                    }
                }
                else if (field == 4) { geometryStart = i; geometryEnd = stop; }
                i = stop;
            }
            TreeOrigin origin = subclass == "orchard" ? TreeOrigin.Orchard : TreeOrigin.Park;
            if (geometryStart < 0 || (buildingLayer ? geometryType != 3 : subclass != "park" && subclass != "orchard")) return;

            var commands = new List<uint>();
            i = geometryStart;
            while (i < geometryEnd) commands.Add((uint)VectorTileWater.Varint(b, ref i));
            var rings = new List<List<Cs2HorizontalCoordinate>>();
            foreach (List<KeyValuePair<int, int>> path in VectorTileWater.Paths(commands))
            {
                var ring = new List<Cs2HorizontalCoordinate>(path.Count);
                foreach (KeyValuePair<int, int> p in path) ring.Add(ToCs2(tx + p.Key / (double)extent, ty + p.Value / (double)extent));
                rings.Add(ring);
            }
            if (buildingLayer)
            {
                _buildings!.Add(rings);
                return;
            }
            if (Fill(rings, origin) && id.HasValue) (origin == TreeOrigin.Park ? _parks : _orchards).Add(id.Value);
        }

        private Cs2HorizontalCoordinate ToCs2(double tileX, double tileY)
        {
            double latitude = Math.Max(-89.999, Math.Min(89.999, VectorTileWater.TileLatitude(tileY, _zoom)));
            double longitude = VectorTileWater.TileLongitude(tileX, _zoom);
            if (longitude < -180d) longitude += 360d; else if (longitude > 180d) longitude -= 360d;
            return _context.RealToCS2(new Wgs84Coordinate(latitude, longitude));
        }

        /// <summary>Even-odd scanline fill of a feature's rings; true when any cell was filled.</summary>
        private bool Fill(List<List<Cs2HorizontalCoordinate>> rings, TreeOrigin origin)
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
            for (int r = first; r <= last; r++)
            {
                List<double> row = _rows[r];
                row.Sort();
                for (int k = 0; k + 1 < row.Count; k += 2)
                {
                    int c0 = Math.Max(0, (int)Math.Ceiling(row[k] - 0.5)), c1 = Math.Min(_n - 1, (int)Math.Ceiling(row[k + 1] - 0.5) - 1);
                    for (int c = c0; c <= c1; c++)
                    {
                        // An orchard inside a park stays an orchard.
                        int index = r * _n + c;
                        if (_cells[index] != TreeOrigin.Orchard) _cells[index] = origin;
                        any = true;
                    }
                }
                row.Clear();
            }
            return any;
        }
    }
}
