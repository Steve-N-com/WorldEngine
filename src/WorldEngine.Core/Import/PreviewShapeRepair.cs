using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>Candidate geometry for a course refused by the live road preview.</summary>
    public static class PreviewShapeRepair
    {
        public const double MaximumMoveMetres = 10d;
        private const double ShallowRadians = 35d * Math.PI / 180d;
        private static readonly double[] WiderAngles = { 25d, 35d, 45d, 55d };

        // Keep the mapped junction and the other end. Only the lesser arm may give way.
        internal static RoadAlternative? TurnShallowJoin(RoadSubmission piece, bool start, IReadOnlyList<RoadSubmission> arms,
            Func<RoadSubmission, double> width, Func<RoadSubmission, int> rank, IReadOnlyList<RoadPoint> mapped,
            Func<RoadSubmission, bool>? fits = null) =>
            ShallowTurns(piece, start, arms, width, rank, mapped, WiderAngles, fits).LastOrDefault();

        internal static IEnumerable<RoadAlternative> ShallowTurns(RoadSubmission piece, bool start, IReadOnlyList<RoadSubmission> arms,
            Func<RoadSubmission, double> width, Func<RoadSubmission, int> rank, IReadOnlyList<RoadPoint> mapped,
            IEnumerable<double> angles, Func<RoadSubmission, bool>? fits = null)
        {
            string node = start ? piece.StartEndpoint : piece.EndEndpoint;
            RoadPoint pivot = start ? piece.Start : piece.End;
            RoadPoint h = start ? piece.Control1 : piece.Control2;
            var heading = new RoadPoint(h.X - pivot.X, h.Z - pivot.Z);
            if (mapped.Count < 2 || Distance(pivot, h) < RoadsRetry.LengthToleranceMetres || piece.StartEndpoint == piece.EndEndpoint) yield break;
            var near = arms.Where(a => a != piece && a.SourceId != piece.SourceId && Meets(a, node))
                .Select(a => (Road: a, Angle: Angle(heading, Away(a, node))))
                .OrderBy(a => Math.Abs(a.Angle)).FirstOrDefault();
            if (near.Road == null || rank(piece) <= rank(near.Road) || Math.Abs(near.Angle) >= ShallowRadians) yield break;

            string far = start ? piece.EndEndpoint : piece.StartEndpoint;
            double own = width(piece), other = width(near.Road);
            double farTrim = arms.Where(a => a != piece && Meets(a, far)).Select(a =>
                ShapeModel.Cut(own / 2, width(a) / 2, Math.Abs(Angle(Away(piece, far), Away(a, far))))).DefaultIfEmpty(0d).Max();
            double before = DivergeStems.OutlineOverlapMetres(near.Road, piece, other, own);
            var armAngles = arms.Where(a => a != piece && Meets(a, node)).Select(a => Angle(heading, Away(a, node))).ToArray();
            double side = near.Angle == 0 ? Math.Sign(Angle(Away(near.Road, node),
                new RoadPoint((start ? piece.End.X : piece.Start.X) - pivot.X, (start ? piece.End.Z : piece.Start.Z) - pivot.Z)))
                : -Math.Sign(near.Angle);
            if (side == 0) yield break;
            double leastOverlap = before - Clearance.SampleMetres;
            foreach (double degrees in angles)
            {
                double radians = side * (degrees * Math.PI / 180d - Math.Abs(near.Angle));
                if (side * radians <= 0) continue;
                var target = new RoadPoint(pivot.X + heading.X * Math.Cos(radians) - heading.Z * Math.Sin(radians),
                    pivot.Z + heading.X * Math.Sin(radians) + heading.Z * Math.Cos(radians));
                double fraction = Math.Min(1d, (MaximumMoveMetres - RoadsRetry.LengthToleranceMetres) * 9d / (4d * Distance(h, target)));
                var handle = new RoadPoint(h.X + (target.X - h.X) * fraction, h.Z + (target.Z - h.Z) * fraction);
                double turn = Angle(heading, new RoadPoint(handle.X - pivot.X, handle.Z - pivot.Z));
                // A repair cannot swing across another arm of the junction.
                if (armAngles.Any(a => side * a > 1e-6 && side * a <= side * turn)) continue;
                RoadSubmission candidate = ShapeRepair.Reshaped(piece, start ? handle : piece.Control1, start ? piece.Control2 : handle);
                candidate.RetryOf = piece.RetryOf;
                double overlap = SharedOutlineRun(candidate, start, near.Road, (own + other) / 2d);
                if (overlap >= leastOverlap || !FitsTrim(RoadsFinish.LengthOf(candidate), piece.MinimumLengthMetres, overlap, farTrim)
                    || RoadCurveFit.MinimumRadius(candidate.Start, candidate.Control1, candidate.Control2, candidate.End) < own / 2
                    || !WithinMappedCourse(new RoadCurveFit.Cubic(candidate.Start, candidate.Control1, candidate.Control2, candidate.End), mapped)
                    || fits?.Invoke(candidate) == false) continue;
                leastOverlap = overlap;
                string at = start ? "start" : "end";
                double moved = Distance(h, handle) * 4d / 9d;
                string neighbour = near.Road.Name.Length == 0 ? near.Road.Feature : near.Road.Name;
                yield return new RoadAlternative(piece, candidate, FormattableString.Invariant(
                    $"turns its {at} {Math.Abs(turn) * 180d / Math.PI:0.#} degrees away from {neighbour}, moving its course up to {moved:0.0} m to make room at the junction"));
            }
        }

        private static double SharedOutlineRun(RoadSubmission piece, bool start, RoadSubmission neighbour, double reach)
        {
            int steps = Math.Max(8, (int)Math.Ceiling(RoadsFinish.LengthOf(piece) / Clearance.SampleMetres));
            RoadPoint At(double t) => RoadsFinish.PointAt(piece, start ? t : 1d - t);
            RoadPoint previous = At(0);
            double overlap = 0;
            bool separated = false;
            for (int i = 1; i <= steps; i++)
            {
                RoadPoint next = At(i / (double)steps), mid = At((i - 0.5) / steps);
                if (ErrorBlame.DistanceToPiece(neighbour, mid.X, mid.Z) < reach)
                {
                    if (separated) return double.PositiveInfinity;
                    overlap += Distance(previous, next);
                }
                else separated = true;
                previous = next;
            }
            return separated ? overlap : double.PositiveInfinity;
        }

        // Each segment's ten-metre corridor is convex. Its enclosing control hull certifies
        // a whole cubic (or sub-curve), including the points between the visible samples.
        internal static bool WithinMappedCourse(RoadCurveFit.Cubic curve, IReadOnlyList<RoadPoint> mapped)
        {
            double cap = MaximumMoveMetres * MaximumMoveMetres;
            return Inside(curve, 0);

            bool Inside(RoadCurveFit.Cubic c, int depth)
            {
                bool a = false, d = false;
                for (int i = 1; i < mapped.Count; i++)
                {
                    RoadPoint x = mapped[i - 1], y = mapped[i];
                    bool aHere = DistanceSquared(c.A, x, y) <= cap, dHere = DistanceSquared(c.D, x, y) <= cap;
                    if (aHere && dHere && DistanceSquared(c.B, x, y) <= cap && DistanceSquared(c.C, x, y) <= cap) return true;
                    a |= aHere;
                    d |= dHere;
                }
                return a && d && depth < 8 && Inside(RoadCurveFit.Slice(c, 0, 0.5), depth + 1)
                    && Inside(RoadCurveFit.Slice(c, 0.5, 1), depth + 1);
            }
        }

        private static double DistanceSquared(RoadPoint p, RoadPoint a, RoadPoint b)
        {
            double x = b.X - a.X, z = b.Z - a.Z, dx = p.X - a.X, dz = p.Z - a.Z;
            double sum = x * x + z * z;
            double t = sum == 0d ? 0d : Math.Max(0d, Math.Min(1d, (dx * x + dz * z) / sum));
            return (dx - t * x) * (dx - t * x) + (dz - t * z) * (dz - t * z);
        }

        private static bool Meets(RoadSubmission piece, string endpoint) => piece.StartEndpoint == endpoint || piece.EndEndpoint == endpoint;

        private static RoadPoint Away(RoadSubmission piece, string endpoint) => piece.StartEndpoint == endpoint
            ? new RoadPoint(piece.Control1.X - piece.Start.X, piece.Control1.Z - piece.Start.Z)
            : new RoadPoint(piece.Control2.X - piece.End.X, piece.Control2.Z - piece.End.Z);

        private static double Angle(RoadPoint a, RoadPoint b) => Math.Atan2(a.X * b.Z - a.Z * b.X, a.X * b.X + a.Z * b.Z);

        /// <summary>Turns just the offending end away from a close arm, or pulls its handle towards the chord.</summary>
        public static RoadSubmission? PullTangent(RoadSubmission piece, bool start, RoadPoint? neighbour = null) =>
            AdjustEnd(piece, start, straighten: false, neighbour);

        /// <summary>Aligns the handle at the offending end with the chord if it fits inside the move cap.</summary>
        public static RoadSubmission? StraightenEnd(RoadSubmission piece, bool start) => AdjustEnd(piece, start, straighten: true);

        private static RoadSubmission? AdjustEnd(RoadSubmission piece, bool start, bool straighten, RoadPoint? neighbour = null)
        {
            RoadPoint end = start ? piece.Start : piece.End, other = start ? piece.End : piece.Start;
            RoadPoint handle = start ? piece.Control1 : piece.Control2;
            double length = Distance(end, other);
            if (length < RoadsRetry.LengthToleranceMetres) return null;
            double fraction = Math.Min(1d / 3d, Distance(end, handle) / length);
            var target = new RoadPoint(end.X + (other.X - end.X) * fraction, end.Z + (other.Z - end.Z) * fraction);
            bool turn = !straighten && neighbour is RoadPoint arm
                && (handle.X - end.X) * arm.X + (handle.Z - end.Z) * arm.Z > 0d;
            if (turn)
            {
                RoadPoint direction = neighbour.GetValueOrDefault();
                double x = handle.X - end.X, z = handle.Z - end.Z;
                double angle = (x * direction.Z - z * direction.X > 0d ? -1d : 1d) * Math.PI / 12d;
                target = new RoadPoint(end.X + x * Math.Cos(angle) - z * Math.Sin(angle),
                    end.Z + x * Math.Sin(angle) + z * Math.Cos(angle));
            }
            double move = Distance(handle, target);
            if (move < RoadsRetry.LengthToleranceMetres || (straighten && move > MaximumMoveMetres)) return null;
            double amount = straighten ? 1d : Math.Min(turn ? 1d : 0.5d, MaximumMoveMetres / (2d * move));
            var adjusted = new RoadPoint(handle.X + (target.X - handle.X) * amount, handle.Z + (target.Z - handle.Z) * amount);
            var course = ShapeRepair.Reshaped(piece, start ? adjusted : piece.Control1, start ? piece.Control2 : adjusted);
            course.RetryOf = piece.RetryOf;
            return RoadsFinish.LengthOf(course) + RoadsRetry.LengthToleranceMetres >= piece.MinimumLengthMetres ? course : null;
        }

        /// <summary>Length on the centreline consumed by the two corners measured from a preview.</summary>
        public static bool FitsTrim(double length, double minimum, double startTrim, double endTrim) =>
            length + RoadsRetry.LengthToleranceMetres >= minimum && length > startTrim + endTrim + RoadsRetry.LengthToleranceMetres;

        /// <summary>Finds one new cut by balancing the lengths remaining after the observed outer corners.</summary>
        public static (RoadSubmission First, RoadSubmission Last, double Parameter)? Resplit(
            RoadSubmission piece, double startTrim, double endTrim, double? previousCut, string joint)
        {
            double length = RoadsFinish.LengthOf(piece);
            double startMin = Math.Max(piece.MinimumLengthMetres, startTrim + RoadsRetry.LengthToleranceMetres);
            double endMin = Math.Max(piece.MinimumLengthMetres, endTrim + RoadsRetry.LengthToleranceMetres);
            if (length <= startMin + endMin || piece.StartEndpoint == piece.EndEndpoint) return null;

            double goal = (startMin + length - endMin) / 2d;
            if (previousCut is double old && old > 0d && old < 1d)
            {
                double reach = MaximumMoveMetres - RoadsRetry.LengthToleranceMetres;
                double oldLength = RoadsFinish.Length(piece, 0d, old);
                goal = Math.Max(oldLength - reach, Math.Min(oldLength + reach, goal));
                if (Math.Abs(goal - oldLength) < RoadsRetry.LengthToleranceMetres)
                {
                    // A balanced native cut has already failed. Try the side with more space.
                    double forward = length - endMin - oldLength, back = oldLength - startMin;
                    goal = oldLength + (forward >= back ? 1d : -1d) * Math.Min(reach, Math.Max(forward, back) / 2d);
                }
                if (Math.Abs(goal - oldLength) < RoadsRetry.LengthToleranceMetres || goal <= startMin || goal >= length - endMin)
                    return null;
            }
            double lo = 0d, hi = 1d;
            for (int i = 0; i < 20; i++)
            {
                double mid = (lo + hi) / 2d;
                if (RoadsFinish.Length(piece, 0d, mid) < goal) lo = mid;
                else hi = mid;
            }
            double t = (lo + hi) / 2d;
            var first = RoadsFinish.Segment(piece, 0d, t, piece.StartEndpoint, joint);
            var last = RoadsFinish.Segment(piece, t, 1d, joint, piece.EndEndpoint);
            if (!FitsTrim(RoadsFinish.LengthOf(first), piece.MinimumLengthMetres, startTrim, 0d)
                || !FitsTrim(RoadsFinish.LengthOf(last), piece.MinimumLengthMetres, 0d, endTrim)
                || (previousCut is double prior && Distance(RoadsFinish.PointAt(piece, prior), first.End) > MaximumMoveMetres))
                return null;
            foreach (RoadSubmission part in new[] { first, last })
            {
                part.RetryOf = piece.Planned;
                part.TramTracks = piece.TramTracks;
                part.Crossings = piece.Crossings;
                part.MinimumLengthMetres = piece.MinimumLengthMetres;
            }
            return (first, last, t);
        }

        private static double Distance(RoadPoint a, RoadPoint b)
        {
            double x = a.X - b.X, z = a.Z - b.Z;
            return Math.Sqrt(x * x + z * z);
        }
    }
}
