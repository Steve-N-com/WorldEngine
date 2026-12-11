using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    internal static class StreetScores
    {
        internal const double MaximumEndMove = 10;
        /// <summary>The junction merge and the divided-road merge may move a road end this far along its street; farther is a defect.</summary>
        internal const double MaximumMergeMove = 2 * MaximumEndMove;
        private const int CellMetres = 32;

        internal static (double Along, double Sideways) EndMove(RoadPoint origin, RoadPoint unit, RoadPoint target)
        {
            double x = target.X - origin.X, z = target.Z - origin.Z;
            return (Math.Abs(x * unit.X + z * unit.Z), Math.Abs(x * unit.Z - z * unit.X));
        }

        public static string Measure(RoadsPlan plan, int crossings, int overlaps)
        {
            RoadSubmission[] ground = plan.Submissions.Where(p => p.Level == 0).ToArray();
            var ends = ground.SelectMany(p => new[] { (Id: p.StartEndpoint, Point: p.Start, Piece: p), (Id: p.EndEndpoint, Point: p.End, Piece: p) }).ToArray();
            var mapped = plan.SourceGraph!.Nodes.ToDictionary(n => n.StableId, n => plan.SourceContext!.LocalToCS2(n.Coordinate), StringComparer.Ordinal);
            int changes = 0, moved = 0;
            foreach (var node in ends.GroupBy(e => e.Id, StringComparer.Ordinal))
            {
                string id = node.Key;
                if (id.StartsWith("divided:", StringComparison.Ordinal)) id = id.Substring("divided:".Length);
                if (mapped.TryGetValue(id, out Cs2HorizontalCoordinate old))
                    moved += node.Count(e => Distance(e.Point, new RoadPoint(old.X, old.Z)) > MaximumEndMove + 1e-4);
                string[] names = node.Select(e => e.Piece.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (names.Length == 1 && names[0].Length > 0 && node.Select(e => e.Piece.PrefabId).Distinct().Skip(1).Any())
                    changes++;
            }
            double length = ground.Sum(RoadsFinish.LengthOf);
            return FormattableString.Invariant($"Street scores (plan): type changes {changes}, ground crossings {crossings}, parallel outline overlaps {overlaps}, ends moved over 10 m {moved}, pieces/km {(length > 0 ? 1000 * ground.Length / length : 0):0.00}");
        }

        // Sample the courses, then compare the parts of parallel spans that overlap longitudinally.
        // Requiring 8 m of overlap omits end-cap contact and brief overlaps at junctions.
        internal static List<(RoadSubmission A, RoadSubmission B)> ParallelOverlaps(RoadSubmission[] roads, Func<RoadSubmission, double> width)
        {
            const int steps = 8;
            var grid = new Dictionary<(int, int), List<(int Road, int Step)>>();
            var lines = roads.Select(p => Enumerable.Range(0, steps + 1).Select(i => RoadsFinish.PointAt(p, i / (double)steps)).ToArray()).ToArray();
            double[] halfWidths = roads.Select(p => width(p) / 2).ToArray();
            var spansByRoad = lines.Select((line, road) => Enumerable.Range(0, steps)
                .Select(i => new Span(line[i], line[i + 1], halfWidths[road])).ToArray()).ToArray();
            var lengths = new Dictionary<(int, int), double>();
            for (int i = 0; i < roads.Length; i++)
                for (int k = 0; k < steps; k++)
                {
                    Span a = spansByRoad[i][k];
                    for (int x = a.MinX; x <= a.MaxX; x++)
                        for (int z = a.MinZ; z <= a.MaxZ; z++)
                        {
                            if (!grid.TryGetValue((x, z), out var spans)) grid.Add((x, z), spans = new List<(int, int)>());
                            foreach (var other in spans)
                            {
                                int j = other.Road;
                                if (i == j) continue;
                                Span b = spansByRoad[j][other.Step];
                                // Each pair is considered in its first shared cell.
                                if (x != Math.Max(a.MinX, b.MinX) || z != Math.Max(a.MinZ, b.MinZ)) continue;
                                double overlap = ParallelLength(a, b, halfWidths[i] + halfWidths[j]);
                                if (overlap <= 0) continue;
                                lengths.TryGetValue((i, j), out double length);
                                if (length < 8) lengths[(i, j)] = length + overlap;
                            }
                            spans.Add((i, k));
                        }
                }
            return lengths.Where(p => p.Value >= 8).Select(p => (roads[p.Key.Item1], roads[p.Key.Item2])).ToList();
        }

        internal static bool StillOverlaps(RoadSubmission a, RoadSubmission b, double aWidth, double bWidth)
            => ParallelOverlapMetres(a, b, aWidth, bWidth, 8) >= 8;

        internal static double ParallelOverlapMetres(RoadSubmission a, RoadSubmission b, double aWidth, double bWidth, double stopAt = double.PositiveInfinity)
        {
            const int steps = 8;
            Span[] first = Sample(a), second = Sample(b);
            double overlap = 0;
            foreach (Span x in first)
                foreach (Span y in second)
                    if ((overlap += ParallelLength(x, y, (aWidth + bWidth) / 2)) >= stopAt) return overlap;
            return overlap;

            Span[] Sample(RoadSubmission s) => Enumerable.Range(0, steps)
                .Select(i => new Span(RoadsFinish.PointAt(s, i / (double)steps), RoadsFinish.PointAt(s, (i + 1) / (double)steps), 0))
                .ToArray();
        }

        private readonly struct Span
        {
            public Span(RoadPoint start, RoadPoint end, double half)
            {
                Start = start;
                End = end;
                Length = Distance(start, end);
                X = Length > 0 ? (end.X - start.X) / Length : 0;
                Z = Length > 0 ? (end.Z - start.Z) / Length : 0;
                MinX = Cell(Math.Min(start.X, end.X) - half);
                MaxX = Cell(Math.Max(start.X, end.X) + half);
                MinZ = Cell(Math.Min(start.Z, end.Z) - half);
                MaxZ = Cell(Math.Max(start.Z, end.Z) + half);
            }

            public RoadPoint Start { get; }
            public RoadPoint End { get; }
            public double Length { get; }
            public double X { get; }
            public double Z { get; }
            public int MinX { get; }
            public int MaxX { get; }
            public int MinZ { get; }
            public int MaxZ { get; }
            private static int Cell(double position) => (int)Math.Floor(position / CellMetres);
        }

        private static double ParallelLength(Span a, Span b, double width)
        {
            if (a.Length < 1e-4 || b.Length < 1e-4) return 0;
            var c = b.Start;
            var d = b.End;
            var s = a.Start;
            double x = a.X, z = a.Z;
            if (Math.Abs(x * (d.X - c.X) + z * (d.Z - c.Z)) < 0.966 * b.Length) return 0;
            double p = (c.X - s.X) * x + (c.Z - s.Z) * z, q = (d.X - s.X) * x + (d.Z - s.Z) * z;
            double lo = Math.Max(0, Math.Min(p, q)), hi = Math.Min(a.Length, Math.Max(p, q));
            if (hi <= lo) return 0;
            double t = ((lo + hi) / 2 - p) / (q - p);
            double lateral = x * (c.Z + t * (d.Z - c.Z) - s.Z) - z * (c.X + t * (d.X - c.X) - s.X);
            return Math.Abs(lateral) < width ? hi - lo : 0;
        }

        internal static double Distance(RoadPoint a, RoadPoint b)
        {
            double x = a.X - b.X, z = a.Z - b.Z;
            return Math.Sqrt(x * x + z * z);
        }
    }
}
