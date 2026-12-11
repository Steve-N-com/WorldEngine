using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Geometry;

namespace WorldEngine.Core.Trees
{
    /// <summary>Mapped building polygons that mapped trees keep clear of.</summary>
    internal sealed class BuildingFootprints
    {
        private const double CoverageCellMetres = 64d;
        private readonly double _cell;
        private readonly Dictionary<(int X, int Z), List<Footprint>> _cells = new Dictionary<(int, int), List<Footprint>>();

        public BuildingFootprints(double scale)
        {
            _cell = CoverageCellMetres * scale;
        }

        public void Add(List<List<Cs2HorizontalCoordinate>> rings)
        {
            var valid = rings.Where(r => r.Count >= 3).ToArray();
            if (valid.Length == 0) return;
            var footprint = new Footprint(valid);
            var points = valid.SelectMany(r => r);
            int x0 = Cell(points.Min(p => p.X)), x1 = Cell(points.Max(p => p.X));
            int z0 = Cell(points.Min(p => p.Z)), z1 = Cell(points.Max(p => p.Z));
            for (int x = x0; x <= x1; x++)
                for (int z = z0; z <= z1; z++)
                {
                    var key = (x, z);
                    if (!_cells.TryGetValue(key, out var list)) _cells[key] = list = new List<Footprint>();
                    list.Add(footprint);
                }
        }

        public bool BlocksMappedTree(double x, double z) =>
            _cells.TryGetValue((Cell(x), Cell(z)), out var footprints) &&
            footprints.Any(f => f.Contains(x, z, 0d));

        private int Cell(double metres) => (int)Math.Floor(metres / _cell);

        private sealed class Footprint
        {
            public Footprint(List<Cs2HorizontalCoordinate>[] rings) { Rings = rings; }

            private List<Cs2HorizontalCoordinate>[] Rings { get; }

            public bool Contains(double x, double z, double margin)
            {
                bool inside = false;
                foreach (List<Cs2HorizontalCoordinate> ring in Rings)
                    for (int i = 0, last = ring.Count - 1; i < ring.Count; last = i++)
                    {
                        Cs2HorizontalCoordinate a = ring[last], b = ring[i];
                        double dx = b.X - a.X, dz = b.Z - a.Z;
                        if ((a.Z > z) != (b.Z > z) && x < a.X + dx * (z - a.Z) / dz)
                            inside = !inside;
                        double length = dx * dx + dz * dz;
                        double t = length == 0 ? 0 : Math.Max(0, Math.Min(1, ((x - a.X) * dx + (z - a.Z) * dz) / length));
                        double ex = a.X + t * dx - x, ez = a.Z + t * dz - z;
                        if (ex * ex + ez * ez <= margin * margin) return true;
                    }
                return inside;
            }
        }
    }
}
