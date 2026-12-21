using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The sizes a parking lot is laid out with, in metres. The defaults are an assumption (a common
    /// 2.5 m by 5 m stall on a 6 m two-way aisle) until the game's own stall decal has been measured.
    /// </summary>
    public sealed class ParkingSpec
    {
        public double StallWidth = 2.5d;
        public double StallDepth = 5d;
        public double AisleWidth = 6d;
        /// <summary>Clear strip kept between the lot's outline and anything laid inside it.</summary>
        public double Edge = 0.5d;
        /// <summary>A lot with fewer stalls than this is not worth an aisle and is left to the report.</summary>
        public int MinimumStalls = 4;
        /// <summary>How far a stall's closed end may reach past the lot's outline: mapped outlines are drawn tight, and a stall that is a little deeper than the real one would otherwise not fit.</summary>
        public double Overhang;
        /// <summary>How far the closed ends of two back-to-back rows may reach into each other, for stalls deeper than the cars in them.</summary>
        public double RowOverlap;
    }

    /// <summary>One stall: its centre and the direction a car drives into it (unit vector, away from the aisle).</summary>
    public readonly struct ParkingStall
    {
        public ParkingStall(RoadPoint centre, double headingX, double headingZ, double reach)
        {
            Centre = centre; HeadingX = headingX; HeadingZ = headingZ; Reach = reach;
        }
        /// <summary>Distance from this stall's centre to the centre of its own aisle.</summary>
        public double Reach { get; }
        public RoadPoint Centre { get; }
        public double HeadingX { get; }
        public double HeadingZ { get; }
    }

    /// <summary>A drive lane inside a lot, as a straight piece.</summary>
    public readonly struct ParkingAisle
    {
        public ParkingAisle(RoadPoint a, RoadPoint b, bool mapped, double width = 0) { A = a; B = b; Mapped = mapped; Width = width; }
        public double Width { get; }
        public RoadPoint A { get; }
        public RoadPoint B { get; }
        /// <summary>True when the aisle is a mapped one, false when the layout drew it.</summary>
        public bool Mapped { get; }
    }

    /// <summary>A lot laid out: its outline, aisles and stalls, or why nothing was laid out.</summary>
    public sealed class ParkingLotLayout
    {
        internal ParkingLotLayout(IReadOnlyList<RoadPoint> outline, IReadOnlyList<ParkingAisle> aisles, IReadOnlyList<ParkingStall> stalls, string skipped)
        {
            Outline = outline; Aisles = aisles; Stalls = stalls; Skipped = skipped;
        }

        public IReadOnlyList<RoadPoint> Outline { get; }
        public IReadOnlyList<ParkingAisle> Aisles { get; }
        public IReadOnlyList<ParkingStall> Stalls { get; }
        /// <summary>Empty when the lot was laid out; otherwise the reason it was not.</summary>
        public string Skipped { get; }
    }

    /// <summary>
    /// Lays a mapped parking area (OpenStreetMap amenity=parking, any shape) out as aisles with stalls on
    /// both sides, the way a surface car park is built: the mapped aisles when the area has them, otherwise
    /// parallel aisles along the area's longest side, joined at their ends. The rows of a lot are parallel and share
    /// one stall grid, the main rows are laid first, and a bend in an aisle ends a row; every stall lies inside the outline
    /// (but for the allowances of the sizes) and clear of every other aisle and every other stall. Independent of the game.
    /// </summary>
    public static class ParkingLots
    {
        public static ParkingLotLayout Layout(IReadOnlyList<RoadPoint> outline, IReadOnlyList<IReadOnlyList<RoadPoint>>? mappedAisles = null,
            ParkingSpec? spec = null, Func<RoadPoint, RoadPoint, double>? driveWidth = null)
        {
            spec ??= new ParkingSpec();
            RoadPoint[] ring = Ring(outline);
            if (ring.Length < 3) return Skip(outline, "its outline is not a closed shape");

            // The lines stalls are laid along: the mapped aisles, or the aisles drawn for a lot that has none mapped.
            var lines = new List<IReadOnlyList<RoadPoint>>();
            bool mapped = false;
            if (mappedAisles != null)
                foreach (IReadOnlyList<RoadPoint> line in mappedAisles)
                    for (int i = 1; i < line.Count; i++)
                        if (Distance(line[i - 1], line[i]) > MinimumPiece && (Inside(ring, line[i - 1]) || Inside(ring, line[i]))) { lines.Add(line); mapped = true; break; }
            if (!mapped)
                foreach (ParkingAisle drawn in DrawAisles(ring, spec)) lines.Add(new[] { drawn.A, drawn.B });

            // Runs: consecutive pieces of one line, inside the lot, that keep one direction. A run is one straight row of stalls
            // each side, however many mapped pieces it is made of.
            var aisles = new List<ParkingAisle>();
            var runs = new List<List<ParkingAisle>>();
            foreach (IReadOnlyList<RoadPoint> line in lines)
            {
                var run = new List<ParkingAisle>();
                for (int i = 1; i < line.Count; i++)
                {
                    RoadPoint a = line[i - 1], b = line[i];
                    if (Distance(a, b) <= MinimumPiece) continue;
                    if (!Inside(ring, a) && !Inside(ring, b))
                    {
                        if (run.Count != 0) { runs.Add(run); run = new List<ParkingAisle>(); }
                        continue;
                    }
                    // A wide entrance or through road must not set the width of every row in the lot.
                    double width = mapped && driveWidth != null ? Math.Max(spec.AisleWidth, driveWidth(a, b)) : spec.AisleWidth;
                    var piece = new ParkingAisle(a, b, mapped, width);
                    if (run.Count != 0 && (width != run[0].Width || Math.Abs(Turn(Angle(piece) - Angle(run[0]), 2d * Math.PI)) > RunBend))
                    {
                        runs.Add(run);
                        run = new List<ParkingAisle>();
                    }
                    run.Add(piece);
                    aisles.Add(piece);
                }
                if (run.Count != 0) runs.Add(run);
            }
            if (aisles.Count == 0) return Skip(outline, "it is too small or too narrow for an aisle with stalls");

            // The lot's axis: the direction most of its aisle length runs in, taken modulo a right angle. Rows within a few
            // degrees of it are laid exactly along it, so the rows of a lot are parallel though its aisles are mapped a little askew.
            double axis = GridDirection(aisles.Select(p => (p.A, p.B, Distance(p.A, p.B))));

            // The main rows first: the direction that carries the most aisle length, then the others; in a direction, the longest
            // run first. A cross aisle then only gets the stalls the main rows leave room for.
            double Chord(List<ParkingAisle> r) => Math.Atan2(r[r.Count - 1].B.Z - r[0].A.Z, r[r.Count - 1].B.X - r[0].A.X);
            double Length(List<ParkingAisle> r) => r.Sum(x => Distance(x.A, x.B));
            int Class(List<ParkingAisle> r) => (int)(((long)Math.Round(Turn(Chord(r) - axis, Math.PI) / (Math.PI / 12d)) % 12 + 12) % 12);
            Dictionary<int, double> carried = runs.GroupBy(Class).ToDictionary(g => g.Key, g => g.Sum(Length));
            List<List<ParkingAisle>> ordered = runs.Select((r, i) => (r, i)).OrderByDescending(x => carried[Class(x.r)]).ThenByDescending(x => Length(x.r)).ThenBy(x => x.i).Select(x => x.r).ToList();

            var rows = new List<List<ParkingStall>>();
            var stalls = new List<ParkingStall>();
            var grids = new List<(double Angle, RoadPoint Origin)>();
            foreach (List<ParkingAisle> run in ordered)
            {
                RoadPoint first = run[0].A, last = run[run.Count - 1].B;
                if (Distance(first, last) < MinimumRunStalls * spec.StallWidth) continue;
                double angle = Chord(run), off = Turn(angle - axis, Math.PI / 2d);
                if (Math.Abs(off) <= AxisSnap) angle -= off;
                // Measured from a direction already laid out, a run a little askew is squared to it below where that moves its row little.
                int near = grids.FindIndex(g => Math.Abs(Turn(angle - g.Angle, Math.PI)) <= GridSnap);
                if (near >= 0) angle -= Turn(angle - grids[near].Angle, Math.PI);
                double ux = Math.Cos(angle), uz = Math.Sin(angle);
                RoadPoint[] points = new[] { first }.Concat(run.Select(x => x.B)).ToArray();
                double[] along = points.Select(q => q.X * ux + q.Z * uz).ToArray();
                bool forward = true;
                for (int i = 1; i < along.Length; i++) forward &= along[i] > along[i - 1] + 1e-6;
                if (!forward) continue;

                // The run's own stalls, centred on it; a row in a direction already laid out takes that direction's grid instead (below).
                double span = along[along.Length - 1] - along[0];
                double phase = along[0] + (span - Math.Floor(span / spec.StallWidth) * spec.StallWidth) / 2d;
                phase -= Math.Floor(phase / spec.StallWidth) * spec.StallWidth;
                // The row is straight: it follows the line fitted through the run (least squares over its length), not each
                // wobble of a hand-traced aisle, which made the rows wavy (Health Sciences Drive, Davis, 2026-12-07).
                // A run that really bends (a curved lot) is split where it leaves a straight line by more than the tolerance, and each
                // part gets its own straight row.
                List<(double End, double A, double B)> fits = StraightParts(points, along, ux, uz);
                for (int side = -1; side <= 1; side += 2)
                {
                    var row = new List<ParkingStall>();
                    // One more place at each end: a stall moved onto a shared grid may fit there (the stall's own check below).
                    for (long k = (long)Math.Ceiling((along[0] - phase) / spec.StallWidth - 1e-9) - 1; phase + k * spec.StallWidth <= along[along.Length - 1] + 1e-9; k++)
                    {
                        double target = phase + (k + 0.5d) * spec.StallWidth;
                        (double _, double fitA, double fitB) = fits.First(f => target <= f.End || f.Equals(fits[fits.Count - 1]));
                        // The stall is square to its own straight row: where the aisle runs a little askew of the lot's axis, a stall
                        // square to the axis stepped sideways at each neighbour, a saw-tooth row.
                        double len = Math.Sqrt(1d + fitB * fitB), rx = (ux - fitB * uz) / len, rz = (uz + fitB * ux) / len;
                        double nx = -rz * side, nz = rx * side;
                        double reach = run[0].Width / 2d + spec.StallDepth / 2d;
                        // Near-parallel rows share one grid of stalls, so back-to-back rows of neighbouring aisles line up stripe to stripe.
                        // The longest run of a direction sets it. A grid is a point its lines pass through, read along the row itself (r):
                        // a row traced the other way or a degree askew still lands on lines square to it. With a grid per exact run
                        // direction (to 0.1 degree) the stripes of back-to-back rows stood out of step and crossed (Isla Mujeres, 2026-12-07).
                        double rowAngle = Math.Atan2(rz, rx);
                        int grid = grids.FindIndex(g => Math.Abs(Turn(rowAngle - g.Angle, Math.PI)) <= GridSnap);
                        if (grid < 0)
                        {
                            // A point on one of the run's grid lines beside the run's start, not near the map's origin kilometres away,
                            // where rows a fraction of a degree apart would drift out of step.
                            double lineAt = phase + Math.Floor((along[0] - phase) / spec.StallWidth) * spec.StallWidth, sideways = -first.X * uz + first.Z * ux;
                            grids.Add((rowAngle, new RoadPoint(ux * lineAt - uz * sideways, uz * lineAt + ux * sideways)));
                            grid = grids.Count - 1;
                        }
                        RoadPoint origin = grids[grid].Origin;
                        // Along r the centre lies at at * len + fitB * fitA / len (the reach is square to r).
                        double gridAt = origin.X * rx + origin.Z * rz, onRow = target * len + fitB * fitA / len;
                        double slot = gridAt + (Math.Floor((onRow - gridAt) / spec.StallWidth) + 0.5d) * spec.StallWidth;
                        double at = (slot - fitB * fitA / len) / len;
                        // Moved onto the shared grid, the stall still lies beside its own aisle, not past its end.
                        if (at - spec.StallWidth / 2d < along[0] - 1e-6 || at + spec.StallWidth / 2d > along[along.Length - 1] + 1e-6) continue;
                        double across = fitA + fitB * at;
                        var centre = new RoadPoint(ux * at - uz * across + nx * reach, uz * at + ux * across + nz * reach);
                        if (!StallFits(ring, centre, rx, rz, nx, nz, spec)) continue;
                        if (TouchesAisle(aisles, run, centre, rx, rz, nx, nz, spec)) continue;
                        if (stalls.Any(s => Overlaps(s, centre, rx, rz, spec))) continue;
                        var stall = new ParkingStall(centre, nx, nz, reach);
                        row.Add(stall);
                        stalls.Add(stall);
                    }
                    if (row.Count != 0) rows.Add(row);
                }
            }
            // A lot of some size has no rows of one or two stalls: those are leftovers at an aisle's end, not rows.
            if (stalls.Count >= 12)
                foreach (List<ParkingStall> row in rows)
                    if (row.Count < MinimumRunStalls) stalls.RemoveAll(row.Contains);
            if (stalls.Count < spec.MinimumStalls)
                return Skip(outline, "fewer than " + spec.MinimumStalls + " stalls fit inside it");
            return new ParkingLotLayout(ring, aisles, stalls, string.Empty);
        }

        internal static double GridDirection(IEnumerable<(RoadPoint A, RoadPoint B, double Weight)> pieces)
        {
            double x = 0d, z = 0d;
            foreach (var (a, b, weight) in pieces)
            {
                double turn = 4d * Math.Atan2(b.Z - a.Z, b.X - a.X);
                x += weight * Math.Cos(turn);
                z += weight * Math.Sin(turn);
            }
            return Math.Atan2(z, x) / 4d;
        }

        /// <summary>Mapped pieces shorter than this (metres) are joints, not aisle.</summary>
        private const double MinimumPiece = 0.5d;
        /// <summary>A piece turning more than this from the first piece of its run starts a new run.</summary>
        private const double RunBend = 8d * Math.PI / 180d;
        /// <summary>A run within this of the lot's axis (or square to it) is laid exactly along it.</summary>
        private const double AxisSnap = 3d * Math.PI / 180d;
        /// <summary>A run within this of a direction already laid out shares that direction and its grid of stalls.</summary>
        private const double GridSnap = 3d * Math.PI / 180d;
        /// <summary>A run shorter than this many stalls gets none, and in a lot of some size neither does a row of fewer.</summary>
        private const int MinimumRunStalls = 3;

        /// <summary>How far (metres) a mapped aisle may leave a straight line before it counts as a bend, not a wobble of the tracing.</summary>
        private const double StraightTolerance = 0.6d;

        /// <summary>How far (metres) a row may stand off its aisle's fitted line to be laid exactly parallel to the lot's other rows.</summary>
        private const double ParallelTolerance = 0.3d;

        /// <summary>
        /// The run as straight parts: a part whose mapped points all lie within <see cref="StraightTolerance"/> of the line fitted
        /// through it (<see cref="FitAcross"/>) is one straight row; otherwise it is split at its interior point furthest from its
        /// chord, as a line simplification does. Returns each part's end along the row direction and its line, in order.
        /// </summary>
        private static List<(double End, double A, double B)> StraightParts(RoadPoint[] points, double[] along, double ux, double uz)
        {
            double[] across = points.Select(q => -q.X * uz + q.Z * ux).ToArray();
            (double A, double B) Fit(int i0, int i1) => FitAcross(points.Skip(i0).Take(i1 - i0 + 1).ToArray(), along.Skip(i0).Take(i1 - i0 + 1).ToArray(), ux, uz);
            var parts = new SortedDictionary<int, (double End, double A, double B)>();
            var open = new Stack<(int, int)>();
            open.Push((0, points.Length - 1));
            while (open.Count != 0)
            {
                (int i0, int i1) = open.Pop();
                (double a, double b) = Fit(i0, i1);
                bool straight = true;
                for (int i = i0; i <= i1 && straight; i++) straight = Math.Abs(across[i] - (a + b * along[i])) <= StraightTolerance;
                int worst = -1; double far = -1d;
                if (!straight)
                    for (int i = i0 + 1; i < i1; i++)
                    {
                        double t = (along[i] - along[i0]) / (along[i1] - along[i0]);
                        double d = Math.Abs(across[i] - (across[i0] + (across[i1] - across[i0]) * t));
                        if (d > far) { far = d; worst = i; }
                    }
                    // A part that runs nearly along the row direction is laid exactly along it, so its row is parallel to the lot's other
                // rows: when that keeps it within ParallelTolerance of the fitted line along the whole part.
                if (worst < 0 && Math.Abs(b) * (along[i1] - along[i0]) <= 2d * ParallelTolerance) { a += b * (along[i0] + along[i1]) / 2d; b = 0d; }
                if (worst < 0) { parts[i0] = (along[i1], a, b); continue; }
                open.Push((i0, worst));
                open.Push((worst, i1));
            }
            return parts.Values.ToList();
        }

        /// <summary>
        /// The straight line through a run, as its offset across the row direction (u) at a distance along it: across = a + b * along,
        /// fitted by least squares to the run sampled every metre of its length.
        /// </summary>
        private static (double A, double B) FitAcross(RoadPoint[] points, double[] along, double ux, double uz)
        {
            // Sums taken from the run's start (along[0]) and its first point's offset, so map coordinates do not cost precision.
            double a0 = along[0], c00 = -points[0].X * uz + points[0].Z * ux;
            double n = 0d, sa = 0d, sc = 0d, saa = 0d, sac = 0d;
            for (int i = 1; i < points.Length; i++)
            {
                double c0 = -points[i - 1].X * uz + points[i - 1].Z * ux - c00, c1 = -points[i].X * uz + points[i].Z * ux - c00;
                double span = along[i] - along[i - 1];
                int steps = Math.Max(1, (int)Math.Ceiling(span));
                for (int s = 0; s < steps; s++)
                {
                    double f = (s + 0.5d) / steps, w = span / steps, a = along[i - 1] - a0 + span * f, c = c0 + (c1 - c0) * f;
                    n += w; sa += w * a; sc += w * c; saa += w * a * a; sac += w * a * c;
                }
            }
            if (n <= 0d) return (c00, 0d);
            double den = n * saa - sa * sa, b = Math.Abs(den) < 1e-9 * Math.Max(1d, n * saa) ? 0d : (n * sac - sa * sc) / den;
            // across = c00 + (sc - b * sa) / n + b * (along - a0)
            return (c00 + (sc - b * sa) / n - b * a0, b);
        }

        private static double Angle(ParkingAisle piece) => Math.Atan2(piece.B.Z - piece.A.Z, piece.B.X - piece.A.X);

        /// <summary>The smallest signed turn equal to the angle modulo the period.</summary>
        private static double Turn(double angle, double period)
        {
            double d = angle - Math.Floor(angle / period) * period;
            return d > period / 2d ? d - period : d;
        }

        private static ParkingLotLayout Skip(IReadOnlyList<RoadPoint> outline, string reason) =>
            new ParkingLotLayout(outline, Array.Empty<ParkingAisle>(), Array.Empty<ParkingStall>(), reason);

        /// <summary>
        /// The parallel aisles of a lot, one list per row: along the direction given (radians) or the lot's longest side, at
        /// the cross offset given and every module from it, or centred. Each aisle is cut to where its width lies inside the outline.
        /// </summary>
        internal static List<List<ParkingAisle>> GridAisles(RoadPoint[] ring, ParkingSpec spec, double? angle = null, double? anchor = null)
        {
            double ux = 1d, uz = 0d, longest = 0d;
            for (int i = 0; i < ring.Length; i++)
            {
                RoadPoint p = ring[i], q = ring[(i + 1) % ring.Length];
                double d = Distance(p, q);
                if (d > longest) { longest = d; ux = (q.X - p.X) / d; uz = (q.Z - p.Z) / d; }
            }
            if (angle.HasValue) { ux = Math.Cos(angle.Value); uz = Math.Sin(angle.Value); }
            double vx = -uz, vz = ux;
            double vMin = ring.Min(p => p.X * vx + p.Z * vz), vMax = ring.Max(p => p.X * vx + p.Z * vz);
            // The outer rows may reach past the outline by the overhang. Drawn aisles are a whole module apart, so back-to-back rows
            // share one back line: reaching into each other (the overlap allowed between mapped aisles) the game's markings drew two
            // back lines with the stripes crossing both (Isla Mujeres, 2026-12-07).
            double full = spec.AisleWidth + 2d * spec.StallDepth, module = full;
            double inset = spec.Edge + spec.AisleWidth / 2d;
            double margin = spec.Edge - spec.Overhang;
            double width = vMax - vMin - 2d * margin;

            // As many whole modules as fit, centred; a lot narrower than a module but wide enough for an
            // aisle with one row of stalls still gets one aisle along its middle.
            int rows = (int)Math.Floor(width / module);
            var offsets = new List<double>();
            if (anchor.HasValue)
            {
                double low = vMin + spec.Edge + spec.AisleWidth / 2d, high = vMax - spec.Edge - spec.AisleWidth / 2d;
                for (double v = anchor.Value - Math.Floor((anchor.Value - low) / module) * module; v <= high; v += module) offsets.Add(v);
            }
            else if (rows >= 1)
            {
                // Room left for an aisle with one row: it goes on, its row back to back with the last module's.
                double single = spec.AisleWidth + spec.StallDepth;
                bool extra = width - rows * module >= single;
                double used = rows * module + (extra ? single : 0d);
                double first = vMin + margin + (width - used) / 2d + full / 2d;
                for (int r = 0; r < rows + (extra ? 1 : 0); r++) offsets.Add(first + r * module);
            }
            else if (width >= spec.AisleWidth + spec.StallDepth) offsets.Add(vMin + spec.Edge + spec.AisleWidth / 2d);

            var rowsOut = new List<List<ParkingAisle>>();
            foreach (double v in offsets)
            {
                var row = new List<ParkingAisle>();
                List<double> cuts = Crossings(ring, ux, uz, vx, vz, v);
                for (int i = 0; i + 1 < cuts.Count; i += 2)
                {
                    double from = cuts[i] + inset, to = cuts[i + 1] - inset;
                    // The aisle's own width has to fit as well: both edges are sampled along it, and it runs where they are inside.
                    double start = double.NaN;
                    int steps = Math.Max(1, (int)Math.Ceiling((to - from) / 1d));
                    for (int k = 0; k <= steps + 1; k++)
                    {
                        double at = from + (to - from) * k / steps;
                        bool inside = k <= steps && to > from;
                        for (int side = -1; side <= 1 && inside; side++)
                            inside = Inside(ring, new RoadPoint(ux * at + vx * (v + side * spec.AisleWidth / 2d), uz * at + vz * (v + side * spec.AisleWidth / 2d)));
                        if (inside) { if (double.IsNaN(start)) start = at; continue; }
                        if (double.IsNaN(start)) continue;
                        double end = from + (to - from) * (k - 1) / steps;
                        if (end - start >= 2d * spec.StallWidth)
                            row.Add(new ParkingAisle(new RoadPoint(ux * start + vx * v, uz * start + vz * v), new RoadPoint(ux * end + vx * v, uz * end + vz * v), false));
                        start = double.NaN;
                    }
                }
                rowsOut.Add(row);
            }
            return rowsOut;
        }

        /// <summary>
        /// Parallel aisles along the longest side, one module (aisle and a stall row each side) apart, cut to
        /// the outline; neighbouring aisles are joined across their ends where the join stays inside the lot.
        /// </summary>
        private static List<ParkingAisle> DrawAisles(RoadPoint[] ring, ParkingSpec spec)
        {
            double module = spec.AisleWidth + 2d * spec.StallDepth;
            List<List<ParkingAisle>> rowsOut = GridAisles(ring, spec);

            var result = rowsOut.SelectMany(r => r).ToList();
            for (int r = 0; r + 1 < rowsOut.Count; r++)
                foreach (ParkingAisle lower in rowsOut[r])
                {
                    // Join to the nearest aisle of the next row at whichever end pair gives a join inside the lot.
                    ParkingAisle? best = null;
                    double bestLength = double.MaxValue;
                    foreach (ParkingAisle upper in rowsOut[r + 1])
                        foreach (ParkingAisle join in new[] { new ParkingAisle(lower.A, upper.A, false), new ParkingAisle(lower.B, upper.B, false) })
                        {
                            double d = Distance(join.A, join.B);
                            if (d < bestLength && d <= 2d * module && CorridorInside(ring, join.A, join.B, spec.AisleWidth / 2d)) { best = join; bestLength = d; }
                        }
                    if (best.HasValue) result.Add(best.Value);
                }
            return result;
        }

        /// <summary>Where the line at cross offset v meets the outline, as sorted along-distances (pairs are inside spans).</summary>
        private static List<double> Crossings(RoadPoint[] ring, double ux, double uz, double vx, double vz, double v)
        {
            var cuts = new List<double>();
            for (int i = 0; i < ring.Length; i++)
            {
                RoadPoint p = ring[i], q = ring[(i + 1) % ring.Length];
                double pv = p.X * vx + p.Z * vz - v, qv = q.X * vx + q.Z * vz - v;
                if ((pv < 0d) == (qv < 0d)) continue;
                double t = pv / (pv - qv);
                double x = p.X + (q.X - p.X) * t, z = p.Z + (q.Z - p.Z) * t;
                cuts.Add(x * ux + z * uz);
            }
            cuts.Sort();
            return cuts;
        }

        private static bool CorridorInside(RoadPoint[] ring, RoadPoint a, RoadPoint b, double half)
        {
            double length = Distance(a, b);
            if (length < 1e-6) return false;
            double ux = (b.X - a.X) / length, uz = (b.Z - a.Z) / length, nx = -uz, nz = ux;
            int steps = Math.Max(1, (int)Math.Ceiling(length / 2d));
            for (int i = 0; i <= steps; i++)
            {
                double along = length * i / steps;
                for (int side = -1; side <= 1; side++)
                    if (!Inside(ring, new RoadPoint(a.X + ux * along + nx * half * side, a.Z + uz * along + nz * half * side))) return false;
            }
            return true;
        }

        private static bool StallFits(RoadPoint[] ring, RoadPoint centre, double ux, double uz, double nx, double nz, ParkingSpec spec)
        {
            double hw = spec.StallWidth / 2d, hd = spec.StallDepth / 2d;
            for (int i = -1; i <= 1; i++)
                for (int j = -1; j <= 1; j++)
                {
                    double deep = j == 1 ? Math.Max(0d, hd - spec.Overhang) : hd * j; // the closed end (away from the aisle) may overhang
                    if (!Inside(ring, new RoadPoint(centre.X + ux * hw * i + nx * deep, centre.Z + uz * hw * i + nz * deep))) return false;
                }
            return true;
        }

        /// <summary>True when the stall's rectangle reaches into the drive width of an aisle that is not of its own run.</summary>
        private static bool TouchesAisle(List<ParkingAisle> aisles, List<ParkingAisle> own, RoadPoint centre, double ux, double uz, double nx, double nz, ParkingSpec spec)
        {
            double hw = spec.StallWidth / 2d, hd = spec.StallDepth / 2d;
            foreach (ParkingAisle aisle in aisles)
            {
                bool mine = false;
                foreach (ParkingAisle piece in own) mine |= piece.A.X == aisle.A.X && piece.A.Z == aisle.A.Z && piece.B.X == aisle.B.X && piece.B.Z == aisle.B.Z;
                if (mine) continue;
                double clear = aisle.Width / 2d - 0.01d;
                for (int i = -1; i <= 1; i++)
                    for (int j = -1; j <= 1; j++)
                    {
                        var p = new RoadPoint(centre.X + ux * hw * i + nx * hd * j, centre.Z + uz * hw * i + nz * hd * j);
                        if (DistanceToSegment(p, aisle.A, aisle.B) < clear) return true;
                    }
            }
            return false;
        }

        /// <summary>Two stalls overlap when their rectangles do; checked in the new stall's frame, which is exact for parallel rows.</summary>
        private static bool Overlaps(ParkingStall other, RoadPoint centre, double ux, double uz, ParkingSpec spec)
        {
            double dx = other.Centre.X - centre.X, dz = other.Centre.Z - centre.Z;
            if (dx * dx + dz * dz >= spec.StallDepth * spec.StallDepth + spec.StallWidth * spec.StallWidth) return false;
            double along = Math.Abs(dx * ux + dz * uz), across = Math.Abs(-dx * uz + dz * ux);
            // The other stall's half extents seen in this frame (it may be turned).
            double cos = Math.Abs(other.HeadingX * -uz + other.HeadingZ * ux), sin = Math.Sqrt(Math.Max(0d, 1d - cos * cos));
            double otherAlong = spec.StallWidth / 2d * cos + spec.StallDepth / 2d * sin, otherAcross = spec.StallDepth / 2d * cos + spec.StallWidth / 2d * sin;
            return along < spec.StallWidth / 2d + otherAlong - 0.01d && across < spec.StallDepth / 2d + otherAcross - 0.01d - spec.RowOverlap;
        }

        private static RoadPoint[] Ring(IReadOnlyList<RoadPoint> outline)
        {
            var ring = new List<RoadPoint>();
            foreach (RoadPoint p in outline)
                if (ring.Count == 0 || Distance(ring[ring.Count - 1], p) > 1e-6) ring.Add(p);
            if (ring.Count > 1 && Distance(ring[0], ring[ring.Count - 1]) <= 1e-6) ring.RemoveAt(ring.Count - 1);
            return ring.ToArray();
        }

        internal static bool Inside(RoadPoint[] ring, RoadPoint p)
        {
            bool inside = false;
            for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
                if ((ring[i].Z > p.Z) != (ring[j].Z > p.Z)
                    && p.X < (ring[j].X - ring[i].X) * (p.Z - ring[i].Z) / (ring[j].Z - ring[i].Z) + ring[i].X) inside = !inside;
            return inside;
        }

        private static double DistanceToSegment(RoadPoint p, RoadPoint a, RoadPoint b)
        {
            double dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
            double t = l2 < 1e-12 ? 0d : Math.Max(0d, Math.Min(1d, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2));
            return Distance(p, new RoadPoint(a.X + dx * t, a.Z + dz * t));
        }

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
    }
}
