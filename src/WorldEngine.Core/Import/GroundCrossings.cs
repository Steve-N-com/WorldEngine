using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WorldEngine.Core.Import
{
    internal static class GroundCrossings
    {
        private const int Steps = 8;
        private const double CellMetres = 32;

        private readonly struct Span
        {
            public Span(RoadSubmission piece, RoadPoint start, RoadPoint end)
            { Piece = piece; Start = start; End = end; }

            public RoadSubmission Piece { get; }
            public RoadPoint Start { get; }
            public RoadPoint End { get; }

            public IEnumerable<(int, int)> Cells()
            {
                int Cell(double x) => (int)Math.Floor(x / CellMetres);
                for (int x = Cell(Math.Min(Start.X, End.X)); x <= Cell(Math.Max(Start.X, End.X)); x++)
                    for (int z = Cell(Math.Min(Start.Z, End.Z)); z <= Cell(Math.Max(Start.Z, End.Z)); z++)
                        yield return (x, z);
            }
        }

        // The report and the last road edits use the same sampled centre lines and junction rule.
        internal sealed class Grid
        {
            private readonly Dictionary<(int, int), List<Span>> _cells = new Dictionary<(int, int), List<Span>>();

            private readonly int _steps;

            internal Grid(int steps = Steps) => _steps = steps;

            private IEnumerable<Span> Spans(RoadSubmission piece)
            {
                if (piece.Level != 0) yield break;
                RoadPoint start = piece.Start;
                for (int step = 1; step <= _steps; step++)
                {
                    RoadPoint end = RoadsFinish.PointAt(piece, step / (double)_steps);
                    yield return new Span(piece, start, end);
                    start = end;
                }
            }

            public void Add(RoadSubmission piece)
            {
                foreach (Span span in Spans(piece))
                    foreach (var cell in span.Cells())
                    {
                        if (!_cells.TryGetValue(cell, out var seen)) _cells.Add(cell, seen = new List<Span>());
                        seen.Add(span);
                    }
            }

            public void Remove(RoadSubmission piece)
            {
                foreach (var cell in Spans(piece).SelectMany(s => s.Cells()).Distinct())
                    _cells[cell].RemoveAll(s => s.Piece == piece);
            }

            public IEnumerable<(RoadSubmission Other, RoadPoint At)> Hits(RoadSubmission piece)
            {
                foreach (Span span in Spans(piece))
                    foreach (var cell in span.Cells())
                        if (_cells.TryGetValue(cell, out var seen))
                            foreach (Span other in seen)
                                if (other.Piece != piece && Crosses(span, other, out RoadPoint at))
                                    yield return (other.Piece, at);
            }
        }

        public static int Report(IReadOnlyList<RoadSubmission> pieces, List<ReportEntry> report)
        {
            var grid = new Grid();
            var clashes = new Dictionary<string, Dictionary<string, RoadPoint>>(StringComparer.Ordinal);
            var pairs = new HashSet<(RoadSubmission, RoadSubmission)>();
            foreach (RoadSubmission piece in pieces)
            {
                foreach (var hit in grid.Hits(piece))
                {
                    pairs.Add((hit.Other, piece));
                    if (hit.Other.Feature == piece.Feature) continue;
                    Add(piece.Feature, hit.Other.Feature, hit.At);
                    Add(hit.Other.Feature, piece.Feature, hit.At);
                }
                grid.Add(piece);
            }

            for (int i = 0; i < report.Count; i++)
            {
                ReportEntry e = report[i];
                if (e.Outcome == Outcome.Skipped || !clashes.TryGetValue(e.Feature, out var others)) continue;
                string note = string.Join("; ", others.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p =>
                    string.Format(CultureInfo.InvariantCulture, "crosses {0} at ground level near ({1:0}, {2:0}) without a junction",
                        p.Key, p.Value.X, p.Value.Z)));
                report[i] = new ReportEntry(e.Outcome == Outcome.Built ? Outcome.Approximated : e.Outcome, e.Feature,
                    e.Reason.Length == 0 ? note : e.Reason + "; " + note, e.Count);
            }

            return pairs.Count;

            void Add(string feature, string other, RoadPoint at)
            {
                if (!clashes.TryGetValue(feature, out var roads))
                    clashes.Add(feature, roads = new Dictionary<string, RoadPoint>(StringComparer.Ordinal));
                if (!roads.ContainsKey(other)) roads.Add(other, at);
            }
        }

        private static bool Crosses(Span a, Span b, out RoadPoint at)
        {
            at = default;
            double ux = a.End.X - a.Start.X, uz = a.End.Z - a.Start.Z;
            double vx = b.End.X - b.Start.X, vz = b.End.Z - b.Start.Z;
            double det = ux * vz - uz * vx;
            if (Math.Abs(det) < 1e-8) return false;
            double x = b.Start.X - a.Start.X, z = b.Start.Z - a.Start.Z;
            double t = (x * vz - z * vx) / det, s = (x * uz - z * ux) / det;
            if (t < 0 || t > 1 || s < 0 || s > 1) return false;
            at = new RoadPoint(a.Start.X + t * ux, a.Start.Z + t * uz);
            return !JoinedAt(a.Piece, b.Piece, at);
        }

        private static bool JoinedAt(RoadSubmission a, RoadSubmission b, RoadPoint at) =>
            ((a.StartEndpoint == b.StartEndpoint || a.StartEndpoint == b.EndEndpoint) && Near(a.Start, at))
            || ((a.EndEndpoint == b.StartEndpoint || a.EndEndpoint == b.EndEndpoint) && Near(a.End, at));

        private static bool Near(RoadPoint a, RoadPoint b) =>
            (a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z) <= 1;
    }
}
