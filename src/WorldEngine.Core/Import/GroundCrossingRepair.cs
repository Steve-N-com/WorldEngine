using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>Separate ground curves that cross after junction cleanup. Neither end moves.</summary>
    internal static class GroundCrossingRepair
    {
        // Eight chords can hide a second crossing just beyond a shared node.
        // Index just the arms leaving a junction in nearly the same direction
        // for the denser scan, without storing 64 spans for every road in town.
        private static HashSet<RoadSubmission> CloseArms(IReadOnlyList<RoadSubmission> pieces)
        {
            var result = new HashSet<RoadSubmission>();
            var arms = new Dictionary<string, List<(RoadSubmission Road, double X, double Z)>>(StringComparer.Ordinal);
            foreach (var p in pieces)
            {
                if (p.Level != 0) continue;
                Add(p, p.StartEndpoint, p.Start, p.Control1);
                Add(p, p.EndEndpoint, p.End, p.Control2);
            }
            return result;

            void Add(RoadSubmission p, string id, RoadPoint end, RoadPoint handle)
            {
                if (!arms.TryGetValue(id, out var others)) arms.Add(id, others = new List<(RoadSubmission, double, double)>());
                double x = handle.X - end.X, z = handle.Z - end.Z;
                foreach (var other in others)
                {
                    // Within 45 degrees. Only an actual intersection is a repair target.
                    if (x * other.X + z * other.Z <= Math.Abs(x * other.Z - z * other.X)) continue;
                    result.Add(p);
                    result.Add(other.Road);
                }
                others.Add((p, x, z));
            }
        }

        internal static void Apply(RoadsPlan plan, IReadOnlyDictionary<string, RoadType> types, GroundCrossings.Grid grid,
            Func<RoadSubmission, RoadPoint[]> mapped, Func<double, double, double>? ground, WaterPlan? water, List<ReportEntry>? report)
        {
            var pieces = plan.Submissions;
            const int fineSteps = 64;
            var arms = CloseArms(pieces);
            var forks = new GroundCrossings.Grid(fineSteps);
            foreach (var arm in arms) forks.Add(arm);
            var targets = new List<(int Index, int Count)>();
            for (int i = 0; i < pieces.Count; i++)
            {
                var adjacent = grid.Hits(pieces[i]).Select(h => h.Other);
                if (arms.Contains(pieces[i])) adjacent = adjacent.Concat(forks.Hits(pieces[i]).Select(h => h.Other));
                int count = adjacent.Distinct().Count();
                if (count != 0) targets.Add((i, count));
            }
            if (targets.Count == 0) return;
            var changed = new HashSet<string>(StringComparer.Ordinal);
            var protectedEnds = new HashSet<string>(pieces.Where(s => s.Level != 0).SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }));
            double Width(RoadSubmission s) => types.TryGetValue(s.PrefabId, out var t) ? t.WidthMeters : 8d;
            double widest = types.Values.Select(t => t.WidthMeters).DefaultIfEmpty(8).Max();
            foreach (var target in targets.OrderByDescending(t => t.Count))
            {
                var s = pieces[target.Index];
                if (s.Level != 0 || s.RetryOf != null || s.TramTracks != RoadTramTracks.None || s.UnmappedCrossing != null
                    || s.StartEndpoint == s.EndEndpoint || s.Crossings.Count != 0
                    || plan.SourceLevels.ContainsKey(s.SourceId) || !types.TryGetValue(s.PrefabId, out var type) || type.Highway) continue;
                var coarseHits = new HashSet<RoadSubmission>(grid.Hits(s).Select(h => h.Other));
                var hits = new HashSet<RoadSubmission>(coarseHits);
                if (arms.Contains(s)) hits.UnionWith(forks.Hits(s).Select(h => h.Other));
                if (hits.Count == 0) continue;
                // A ground approach to a portal keeps its tangent. At a common
                // junction two crossing surface arms can instead fan apart, but
                // neither can swing past any other arm (including a ramp).
                bool Shared(string id) => hits.Any(h => h.StartEndpoint == id || h.EndEndpoint == id);
                bool fixedStart = protectedEnds.Contains(s.StartEndpoint) && !Shared(s.StartEndpoint);
                bool fixedEnd = protectedEnds.Contains(s.EndEndpoint) && !Shared(s.EndEndpoint);
                if (fixedStart && fixedEnd) continue;
                var route = mapped(s);
                if (route.Length < 2) continue;
                double dx = s.End.X - s.Start.X, dz = s.End.Z - s.Start.Z;
                double chord = Math.Sqrt(dx * dx + dz * dz);
                if (chord < 1) continue;

                // A cubic stays inside the bounds of its four controls. Include neighbours
                // within the full sideways allowance plus both road half widths.
                var nearby = new List<RoadSubmission> { s };
                var box = Bounds(s);
                double reach = PreviewShapeRepair.MaximumMoveMetres + (widest + Width(s)) / 2;
                var fine = new GroundCrossings.Grid(fineSteps);
                foreach (var other in pieces)
                {
                    if (other == s) continue;
                    var bounds = Bounds(other);
                    if (bounds.Left > box.Right + reach || bounds.Right < box.Left - reach
                        || bounds.Bottom > box.Top + reach || bounds.Top < box.Bottom - reach) continue;
                    nearby.Add(other);
                    fine.Add(other);
                }
                var fineHits = new HashSet<RoadSubmission>(fine.Hits(s).Select(h => h.Other));
                var touching = new HashSet<int>(Contacts());
                if (touching.Any(i => nearby[i].Level != 0)) continue;

                var a = s.Control1; var b = s.Control2;
                double fitted = s.FittedLengthMetres;
                int best = hits.Count;
                double cost = double.MaxValue;
                var first = a; var second = b;
                var original = Enumerable.Range(0, 33).Select(k => RoadsFinish.PointAt(s, k / 32d)).ToArray();
                grid.Remove(s);
                if (arms.Contains(s)) forks.Remove(s);
                // With both controls displaced by d, the shift is 3t(1-t)d, at
                // most 3d/4. Moving only one gives at most 4d/9.
                // Keep the original bend where possible. Long handles on a hairpin
                // sometimes send it straight back across a third arm. Try a refit from
                // the chord too, retaining the tangent at protected approaches.
                Sweep(a, b);
                if (best != 0)
                    foreach (double fraction in new[] { 1d / 3, 1d / 4 })
                        Sweep(new RoadPoint(s.Start.X + dx * fraction, s.Start.Z + dz * fraction),
                            new RoadPoint(s.End.X - dx * fraction, s.End.Z - dz * fraction));
                s.Control1 = first; s.Control2 = second;
                s.FittedLengthMetres = best == hits.Count ? fitted : double.NaN;
                grid.Add(s);
                if (arms.Contains(s)) forks.Add(s);
                if (best < hits.Count)
                {
                    if (!plan.BeforeSpread.ContainsKey(s))
                    {
                        var before = s.CopyGeometry();
                        before.Control1 = a;
                        before.Control2 = b;
                        before.FittedLengthMetres = fitted;
                        plan.BeforeSpread.Add(s, before);
                    }
                    RoadSpread.Recut(s, target.Index, ground);
                    changed.Add(s.Feature);
                }

                IEnumerable<int> Contacts() => Clearance.Overlaps(nearby, Width, ground ?? ((x, z) => 0), focus: 0, anchor: i => true).Select(o => o.B);

                void Sweep(RoadPoint start, RoadPoint end)
                {
                    RoadPoint Offset(RoadPoint p, double m) => new RoadPoint(p.X - dz * m / chord, p.Z + dx * m / chord);
                    for (int metres = 1; metres <= PreviewShapeRepair.MaximumMoveMetres; metres++)
                        foreach (int sign in new[] { -1, 1 })
                        {
                            double both = sign * metres * 4d / 3, one = sign * metres * 9d / 4;
                            if (!fixedStart && !fixedEnd) Try(Offset(start, both), Offset(end, both));
                            if (!fixedStart) Try(Offset(start, one), fixedEnd ? b : end);
                            if (!fixedEnd) Try(fixedStart ? a : start, Offset(end, one));
                        }
                }

                bool PassesArm(string id, RoadPoint end, RoadPoint before, RoadPoint after)
                {
                    if (!protectedEnds.Contains(id) || !Shared(id) || before.X == after.X && before.Z == after.Z) return false;
                    foreach (var arm in nearby)
                    {
                        if (arm == s || hits.Contains(arm) || arm.StartEndpoint != id && arm.EndEndpoint != id) continue;
                        var control = arm.StartEndpoint == id ? arm.Control1 : arm.Control2;
                        double Side(RoadPoint p) => (control.X - end.X) * (p.Z - end.Z) - (control.Z - end.Z) * (p.X - end.X);
                        if (Side(before) * Side(after) <= 0) return true;
                    }
                    return false;
                }

                void Try(RoadPoint one, RoadPoint two)
                {
                    if (PassesArm(s.StartEndpoint, s.Start, a, one) || PassesArm(s.EndEndpoint, s.End, b, two)) return;
                    s.Control1 = one;
                    s.Control2 = two;
                    s.FittedLengthMetres = double.NaN;
                    var left = new HashSet<RoadSubmission>(grid.Hits(s).Select(h => h.Other));
                    if (left.Count >= hits.Count || left.Count > best || !left.IsSubsetOf(coarseHits)) return;
                    foreach (var hit in fine.Hits(s))
                    {
                        if (!fineHits.Contains(hit.Other)) return;
                        if (hits.Contains(hit.Other)) left.Add(hit.Other);
                    }
                    if (left.Count >= hits.Count || left.Count > best) return;
                    double length = RoadsFinish.LengthOf(s);
                    if (length < Math.Max(s.MinimumLengthMetres, RoadsCleanup.ConnectedMinimumMeters(type)) || length > RoadCurveFit.MaximumLengthMetres
                        || RoadCurveFit.MinimumRadius(s.Start, s.Control1, s.Control2, s.End) < type.WidthMeters / 2
                        || RoadSpread.IsWet(s, type.WidthMeters, water)) return;
                    var curve = new RoadCurveFit.Cubic(s.Start, one, two, s.End);
                    if (!PreviewShapeRepair.WithinMappedCourse(curve, original)) return;
                    double error = 0;
                    int steps = (int)Math.Ceiling(length / 2);
                    var previous = s.Start;
                    double height = ground?.Invoke(previous.X, previous.Z) ?? 0;
                    for (int j = 1; j <= steps; j++)
                    {
                        double t = j / (double)steps;
                        var p = RoadsFinish.PointAt(s, t);
                        // Shortening a handle changes speed along the curve. Compare
                        // with the nearest point on the old road, not the same parameter.
                        double move = RoadCurveFit.DistanceToPolyline(p, original, out var old);
                        double distance = RoadCurveFit.DistanceToPolyline(p, route);
                        // A previously merged end may already be outside the mapped
                        // corridor. At such points only allow a move back towards it.
                        if (distance > PreviewShapeRepair.MaximumMoveMetres && distance > RoadCurveFit.DistanceToPolyline(old, route) + 1e-6) return;
                        error += distance * distance + move * move;
                        if (ground == null) continue;
                        double h = ground(p.X, p.Z);
                        double x = p.X - previous.X, z = p.Z - previous.Z;
                        if (Math.Abs(h - ground(old.X, old.Z)) > RoadSpread.BedMetres
                            || Math.Abs(h - height) > (type.MaxSlope ?? Bridges.GameSteepestGrade) * Math.Sqrt(x * x + z * z) + 0.03) return;
                        previous = p; height = h;
                    }
                    double score = error / steps;
                    if (left.Count == best && score >= cost || Contacts().Any(i => !touching.Contains(i))) return;
                    best = left.Count; cost = score;
                    first = s.Control1; second = s.Control2;
                }
            }
            if (report == null || changed.Count == 0) return;
            for (int i = 0; i < report.Count; i++)
            {
                var e = report[i];
                if (e.Outcome == Outcome.Skipped || !changed.Contains(e.Feature)) continue;
                const string note = "adjusted a curve between its fixed ends to avoid crossing another ground road without a junction";
                report[i] = new ReportEntry(e.Outcome == Outcome.Built ? Outcome.Approximated : e.Outcome, e.Feature,
                    e.Reason.Length == 0 ? note : e.Reason + "; " + note, e.Count);
            }
        }

        private static (double Left, double Right, double Bottom, double Top) Bounds(RoadSubmission s) => (
            Math.Min(Math.Min(s.Start.X, s.End.X), Math.Min(s.Control1.X, s.Control2.X)),
            Math.Max(Math.Max(s.Start.X, s.End.X), Math.Max(s.Control1.X, s.Control2.X)),
            Math.Min(Math.Min(s.Start.Z, s.End.Z), Math.Min(s.Control1.Z, s.Control2.Z)),
            Math.Max(Math.Max(s.Start.Z, s.End.Z), Math.Max(s.Control1.Z, s.Control2.Z)));
    }
}
