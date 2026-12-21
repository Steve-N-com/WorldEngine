using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Fits the mapped centre line of one road piece between two junctions with as few cubic
    /// curves as the game can build: one curve wherever a single cubic follows the line within
    /// <see cref="ToleranceMetres"/>, bends no tighter than the road's half width (a tighter bend
    /// folds the road's outline, which the game refuses as an invalid shape:
    /// Game.Net.ValidationHelpers.CheckSegmentShape, 1.6.4f1) and is at most
    /// <see cref="MaximumLengthMetres"/> long. Where the line turns sharply at a mapped point the
    /// curves meet at a corner there, as a player would draw it; elsewhere neighbouring curves
    /// share their direction at the point where they meet.
    /// </summary>
    internal static class RoadCurveFit
    {
        /// <summary>How far a fitted curve may stray from the mapped centre line.</summary>
        public const double ToleranceMetres = 2d;

        /// <summary>
        /// The game's longest road edge: NetInitializeSystem sets NetGeometryData.m_EdgeLengthRange.max
        /// = 200 for every road (1.6.4f1), and the net tool splits longer courses at it
        /// (CourseSplitSystem). Longer curves are cut into equal parts that share their direction.
        /// </summary>
        public const double MaximumLengthMetres = 200d;

        /// <summary>A mapped point turning the line by this much or more is kept as a corner.</summary>
        public const double CornerDegrees = 35d;

        // The direction at a piece end is taken towards the first mapped point at least this far
        // away, so a tiny first segment cannot point the road's end the wrong way.
        private const double TangentReachMetres = 2d;

        public readonly struct Cubic
        {
            public Cubic(RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d) { A = a; B = b; C = c; D = d; }
            public RoadPoint A { get; }
            public RoadPoint B { get; }
            public RoadPoint C { get; }
            public RoadPoint D { get; }
        }

        /// <summary>
        /// The curves of a line from its first to its last point, in order; the first starts and
        /// the last ends exactly at those points. <paramref name="minimumRadius"/> is the tightest
        /// bend allowed (half the road's width).
        /// </summary>
        public static List<Cubic> Fit(IReadOnlyList<RoadPoint> line, double minimumRadius)
        {
            var points = new List<RoadPoint>(line.Count);
            foreach (RoadPoint p in line)
                if (points.Count == 0 || Distance(points[points.Count - 1], p) > 1e-6) points.Add(p);
            if (points.Count == 1) points.Add(line[line.Count - 1]);
            var result = new List<Cubic>();
            if (points.Count < 2) return result;

            // Runs between corners.
            int start = 0;
            for (int i = 1; i < points.Count; i++)
            {
                bool corner = i < points.Count - 1 && TurnDegrees(points[i - 1], points[i], points[i + 1]) >= CornerDegrees;
                if (!corner && i < points.Count - 1) continue;
                FitRun(points, start, i, EndDirection(points, start, i, true), EndDirection(points, start, i, false), minimumRadius, result, 0);
                start = i;
            }

            var limited = new List<Cubic>(result.Count);
            foreach (Cubic c in result) limited.AddRange(SplitLong(c));
            return limited;
        }

        // Direction leaving the run at its start (forward) or arriving at its end.
        private static RoadPoint EndDirection(List<RoadPoint> p, int start, int end, bool atStart)
        {
            if (atStart)
            {
                int j = start + 1;
                while (j < end && Distance(p[start], p[j]) < TangentReachMetres) j++;
                return Unit(p[start], p[j]);
            }
            int k = end - 1;
            while (k > start && Distance(p[k], p[end]) < TangentReachMetres) k--;
            return Unit(p[k], p[end]);
        }

        private static void FitRun(List<RoadPoint> p, int start, int end, RoadPoint t0, RoadPoint t1, double minimumRadius, List<Cubic> output, int depth)
        {
            if (end == start + 1 || depth > 24)
            {
                // Keep the directions shared with the neighbouring curves where a curve with them
                // still follows the straight segment closely enough; otherwise a straight line.
                Cubic bent = WithHandles(p[start], p[end], t0, t1, Distance(p[start], p[end]) / 3);
                output.Add(Error(bent, p, start, end) <= ToleranceMetres / 4 && MinimumRadius(bent) >= minimumRadius ? bent : Straight(p[start], p[end]));
                return;
            }
            Cubic candidate = LeastSquares(p, start, end, t0, t1);
            if (Error(candidate, p, start, end) <= ToleranceMetres && MinimumRadius(candidate) >= minimumRadius)
            {
                output.Add(candidate);
                return;
            }
            int split = WorstPoint(candidate, p, start, end);
            RoadPoint tangent = Unit(p[split - 1], p[split + 1]);
            FitRun(p, start, split, t0, tangent, minimumRadius, output, depth + 1);
            FitRun(p, split, end, tangent, t1, minimumRadius, output, depth + 1);
        }

        // Schneider's least-squares handle lengths with chord-length parameters; falls back to a
        // third of the chord when the fit asks for handles pointing backwards.
        private static Cubic LeastSquares(List<RoadPoint> p, int start, int end, RoadPoint t0, RoadPoint t1)
        {
            RoadPoint a = p[start], d = p[end];
            double total = 0;
            var u = new double[end - start + 1];
            for (int i = start + 1; i <= end; i++) { total += Distance(p[i - 1], p[i]); u[i - start] = total; }
            for (int i = 0; i < u.Length; i++) u[i] /= total;
            double c00 = 0, c01 = 0, c11 = 0, x0 = 0, x1 = 0;
            for (int i = 0; i < u.Length; i++)
            {
                double t = u[i], s = 1 - t;
                double b0 = s * s * s, b1 = 3 * s * s * t, b2 = 3 * s * t * t, b3 = t * t * t;
                RoadPoint a1 = Scale(t0, b1), a2 = Scale(t1, -b2);
                c00 += Dot(a1, a1); c01 += Dot(a1, a2); c11 += Dot(a2, a2);
                RoadPoint rest = new RoadPoint(p[start + i].X - (a.X * (b0 + b1) + d.X * (b2 + b3)), p[start + i].Z - (a.Z * (b0 + b1) + d.Z * (b2 + b3)));
                x0 += Dot(a1, rest); x1 += Dot(a2, rest);
            }
            double det = c00 * c11 - c01 * c01;
            double chord = Distance(a, d);
            double alpha = chord / 3, beta = chord / 3;
            if (Math.Abs(det) > 1e-12)
            {
                double al = (x0 * c11 - x1 * c01) / det, be = (c00 * x1 - c01 * x0) / det;
                if (al > chord * 1e-3 && be > chord * 1e-3 && al < total && be < total) { alpha = al; beta = be; }
            }
            return new Cubic(a, new RoadPoint(a.X + t0.X * alpha, a.Z + t0.Z * alpha), new RoadPoint(d.X - t1.X * beta, d.Z - t1.Z * beta), d);
        }

        private static Cubic WithHandles(RoadPoint a, RoadPoint d, RoadPoint t0, RoadPoint t1, double handle) =>
            new Cubic(a, new RoadPoint(a.X + t0.X * handle, a.Z + t0.Z * handle), new RoadPoint(d.X - t1.X * handle, d.Z - t1.Z * handle), d);

        private static Cubic Straight(RoadPoint a, RoadPoint d) =>
            new Cubic(a, new RoadPoint(a.X + (d.X - a.X) / 3, a.Z + (d.Z - a.Z) / 3), new RoadPoint(a.X + 2 * (d.X - a.X) / 3, a.Z + 2 * (d.Z - a.Z) / 3), d);

        // The larger of: the farthest mapped point (and segment middle) from the curve, and the
        // farthest curve point from the mapped line.
        private static double Error(Cubic c, List<RoadPoint> p, int start, int end)
        {
            RoadPoint[] curve = Samples(c, 48);
            var line = p.GetRange(start, end - start + 1).ToArray();
            double worst = 0;
            for (int i = start; i <= end; i++)
            {
                worst = Math.Max(worst, DistanceToPolyline(p[i], curve));
                if (i > start) worst = Math.Max(worst, DistanceToPolyline(Mid(p[i - 1], p[i]), curve));
            }
            foreach (RoadPoint s in curve) worst = Math.Max(worst, DistanceToPolyline(s, line));
            return worst;
        }

        private static int WorstPoint(Cubic c, List<RoadPoint> p, int start, int end)
        {
            RoadPoint[] curve = Samples(c, 48);
            int best = start + (end - start) / 2; double worst = -1;
            for (int i = start + 1; i < end; i++)
            {
                double d = DistanceToPolyline(p[i], curve);
                if (d > worst) { worst = d; best = i; }
            }
            return best;
        }

        /// <summary>The tightest radius of a cubic, sampled; 0 where it stops (a cusp).</summary>
        public static double MinimumRadius(RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d) => MinimumRadius(new Cubic(a, b, c, d));

        private static double MinimumRadius(Cubic c)
        {
            double best = double.MaxValue;
            for (int i = 0; i <= 64; i++)
            {
                double t = i / 64d, u = 1 - t;
                double vx = 3 * u * u * (c.B.X - c.A.X) + 6 * u * t * (c.C.X - c.B.X) + 3 * t * t * (c.D.X - c.C.X);
                double vz = 3 * u * u * (c.B.Z - c.A.Z) + 6 * u * t * (c.C.Z - c.B.Z) + 3 * t * t * (c.D.Z - c.C.Z);
                double ax = 6 * u * (c.C.X - 2 * c.B.X + c.A.X) + 6 * t * (c.D.X - 2 * c.C.X + c.B.X);
                double az = 6 * u * (c.C.Z - 2 * c.B.Z + c.A.Z) + 6 * t * (c.D.Z - 2 * c.C.Z + c.B.Z);
                double speed = Math.Sqrt(vx * vx + vz * vz), cross = Math.Abs(vx * az - vz * ax);
                if (speed < 1e-9) return 0;
                if (cross > 1e-12) best = Math.Min(best, speed * speed * speed / cross);
            }
            return best;
        }

        // Cuts a curve longer than the game's longest edge into equal lengths (De Casteljau, so the
        // parts share their direction where they meet).
        /// <summary>Cuts a curve longer than <see cref="MaximumLengthMetres"/> into equal lengths.</summary>
        public static IEnumerable<Cubic> SplitLong(Cubic c)
        {
            double length = Length(c);
            int parts = (int)Math.Ceiling(length / MaximumLengthMetres - 1e-9);
            if (parts <= 1) { yield return c; yield break; }
            // Arc-length table.
            const int steps = 256;
            var lengths = new double[steps + 1];
            RoadPoint prev = c.A;
            for (int i = 1; i <= steps; i++) { RoadPoint q = Evaluate(c, i / (double)steps); lengths[i] = lengths[i - 1] + Distance(prev, q); prev = q; }
            var cuts = new List<double> { 0 };
            for (int k = 1; k < parts; k++)
            {
                double target = lengths[steps] * k / parts;
                int j = Array.FindIndex(lengths, l => l >= target);
                double t0 = (j - 1) / (double)steps, t1 = j / (double)steps;
                double f = (target - lengths[j - 1]) / Math.Max(1e-12, lengths[j] - lengths[j - 1]);
                cuts.Add(t0 + (t1 - t0) * f);
            }
            cuts.Add(1);
            Cubic rest = c;
            double consumed = 0;
            for (int k = 1; k < cuts.Count; k++)
            {
                if (k == cuts.Count - 1) { yield return rest; break; }
                double local = (cuts[k] - consumed) / (1 - consumed);
                (Cubic left, Cubic right) = Divide(rest, local);
                yield return left;
                rest = right;
                consumed = cuts[k];
            }
        }

        private static (Cubic, Cubic) Divide(Cubic c, double t)
        {
            RoadPoint ab = Lerp(c.A, c.B, t), bc = Lerp(c.B, c.C, t), cd = Lerp(c.C, c.D, t);
            RoadPoint abc = Lerp(ab, bc, t), bcd = Lerp(bc, cd, t), m = Lerp(abc, bcd, t);
            return (new Cubic(c.A, ab, abc, m), new Cubic(m, bcd, cd, c.D));
        }

        public static double Length(Cubic c)
        {
            double length = 0; RoadPoint prev = c.A;
            for (int i = 1; i <= 64; i++) { RoadPoint q = Evaluate(c, i / 64d); length += Distance(prev, q); prev = q; }
            return length;
        }

        private static RoadPoint[] Samples(Cubic c, int steps)
        {
            var s = new RoadPoint[steps + 1];
            for (int i = 0; i <= steps; i++) s[i] = Evaluate(c, i / (double)steps);
            return s;
        }

        public static RoadPoint Evaluate(Cubic c, double t)
        {
            double u = 1 - t, w0 = u * u * u, w1 = 3 * u * u * t, w2 = 3 * u * t * t, w3 = t * t * t;
            return new RoadPoint(w0 * c.A.X + w1 * c.B.X + w2 * c.C.X + w3 * c.D.X, w0 * c.A.Z + w1 * c.B.Z + w2 * c.C.Z + w3 * c.D.Z);
        }

        /// <summary>The part of a cubic between two parameters, in the direction from the first to the second.</summary>
        public static Cubic Slice(Cubic c, double from, double to)
        {
            if (from > to)
            {
                Cubic reversed = Slice(c, to, from);
                return new Cubic(reversed.D, reversed.C, reversed.B, reversed.A);
            }
            if (to == 0) return new Cubic(c.A, c.A, c.A, c.A);
            Cubic head = to == 1 ? c : Divide(c, to).Item1;
            return from == 0 ? head : Divide(head, from / to).Item2;
        }

        private static double TurnDegrees(RoadPoint a, RoadPoint b, RoadPoint c)
        {
            RoadPoint u = Unit(a, b), v = Unit(b, c);
            return Math.Acos(Math.Max(-1, Math.Min(1, Dot(u, v)))) * 180 / Math.PI;
        }

        internal static double DistanceToPolyline(RoadPoint p, RoadPoint[] line) => DistanceToPolyline(p, line, out _);

        internal static double DistanceToPolyline(RoadPoint p, RoadPoint[] line, out RoadPoint closest)
        {
            closest = line.Length == 0 ? default : line[0];
            double best = double.MaxValue;
            for (int i = 1; i < line.Length; i++)
            {
                RoadPoint a = line[i - 1], b = line[i];
                double dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
                double t = l2 <= 0 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2));
                var at = new RoadPoint(a.X + dx * t, a.Z + dz * t);
                double distance = Distance(p, at);
                if (distance < best) { best = distance; closest = at; }
            }
            return line.Length == 1 ? Distance(p, line[0]) : best;
        }

        private static RoadPoint Unit(RoadPoint a, RoadPoint b)
        {
            double d = Distance(a, b);
            return d < 1e-12 ? new RoadPoint(1, 0) : new RoadPoint((b.X - a.X) / d, (b.Z - a.Z) / d);
        }

        private static RoadPoint Lerp(RoadPoint a, RoadPoint b, double t) => new RoadPoint(a.X + (b.X - a.X) * t, a.Z + (b.Z - a.Z) * t);
        private static RoadPoint Mid(RoadPoint a, RoadPoint b) => Lerp(a, b, 0.5);
        private static RoadPoint Scale(RoadPoint a, double s) => new RoadPoint(a.X * s, a.Z * s);
        private static double Dot(RoadPoint a, RoadPoint b) => a.X * b.X + a.Z * b.Z;
        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
    }
}
