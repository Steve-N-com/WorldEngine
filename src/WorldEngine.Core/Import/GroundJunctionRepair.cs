using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Import
{
    internal static class GroundJunctionRepair
    {
        public const string Note = "to ease a ground junction fold";

        private static readonly double[] Turns = { 10, 20, 35 };
        private static readonly double[] RampAngles = { 15, 20, 25, 30, 35 };
        private const double CourseToleranceMetres = 2;

        public static IReadOnlyList<RoadSubmission> Run(IReadOnlyList<RoadSubmission> pieces, Func<RoadSubmission, GameShape.Net> nets,
            Func<RoadSubmission, bool> movable, Func<RoadSubmission, double> minimum, Func<RoadSubmission, IReadOnlyList<string>> narrower,
            Func<double, double, double>? ground, WaterPlan? water, Dictionary<string, string> notes,
            Func<RoadSubmission, int>? highwayRank = null, Func<RoadSubmission, RoadPoint[]>? rampCourse = null)
        {
            var folds = GameShape.Predict(pieces, nets, null, ground).Where(f => f.Piece.Level == 0).ToArray();
            if (folds.Length == 0) return pieces;
            var work = pieces.ToList();
            var indexes = work.Select((piece, index) => (piece, index)).ToDictionary(p => p.piece, p => p.index);
            var batches = SubmissionBatches.Plan(pieces.Where(p => p.Level == 0), SubmissionBatches.Size(cullPatchActive: true))
                .SelectMany((batch, i) => batch.Select(piece => (piece, i))).ToDictionary(p => p.piece, p => p.i);
            var atNode = new Dictionary<string, List<RoadSubmission>>(StringComparer.Ordinal);
            foreach (RoadSubmission piece in work)
                foreach (string end in Ends(piece))
                {
                    if (!atNode.TryGetValue(end, out var arms)) atNode.Add(end, arms = new List<RoadSubmission>());
                    arms.Add(piece);
                }
            RaisedShape.Grid? grid = null;
            var changed = new HashSet<RoadSubmission>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            foreach (GameShape.Fold fold in folds)
                foreach (string node in fold.Node is string end ? new[] { end } : Ends(fold.Piece))
                {
                    List<RoadSubmission> arms = atNode[node];
                    if (arms.Count < 2 || arms.Any(p => p.Level != 0) || !visited.Add(node)) continue;
                    var folding = new HashSet<RoadSubmission>(FoldRepair.FoldsOn(new[] { node }, atNode, nets, ground).Select(f => f.Piece));
                    if (folding.Count == 0) continue;
                    foreach (RoadSubmission arm in arms.OrderByDescending(folding.Contains).ThenBy(p => nets(p).Width).ToArray())
                    {
                        if (arm.StartEndpoint == arm.EndEndpoint || !movable(arm) || changed.Contains(arm)) continue;
                        RoadPoint at = arm.StartEndpoint == node ? arm.Start : arm.End;
                        var before = new HashSet<RoadSubmission>(FoldRepair.FoldsOn(Ends(arm), atNode, nets, ground).Select(f => f.Piece));
                        if (before.Count == 0) continue;
                        foreach (var (candidate, measure, reshaped, rampTurn) in Candidates(arm, node, arms, narrower(arm), nets, RampTurns))
                        {
                            if (RoadsFinish.LengthOf(candidate) < minimum(candidate) || Radius(candidate) < nets(candidate).Width / 2) continue;
                            int index = indexes[arm];
                            var after = FoldRepair.FoldsOn(Ends(arm), atNode, nets, ground,
                                new List<RoadSubmission> { arm }, new List<RoadSubmission> { candidate });
                            if (after.Count >= before.Count || after.Any(f => !before.Contains(f.Piece == candidate ? arm : f.Piece))) continue;
                            if (rampTurn && after.Any(f => f.Node == node || f.Piece == candidate)) continue;
                            if (AddsPreviewFold(arm, candidate)) continue;
                            if (reshaped)
                            {
                                if (water != null && EntersWater(arm, candidate, water)) continue;
                                grid ??= new RaisedShape.Grid(work);
                                var crossings = grid.Crossings(index, arm, work);
                                if (grid.Crossings(index, candidate, work).Any(i => !crossings.Contains(i))) continue;
                                grid.Add(index, candidate);
                            }
                            foreach (string id in Ends(arm)) atNode[id][atNode[id].IndexOf(arm)] = candidate;
                            indexes.Add(candidate, index);
                            batches.Add(candidate, batches[arm]);
                            work[index] = candidate;
                            changed.Add(candidate);
                            string note = FormattableString.Invariant($"a piece {measure} {Note} at ({at.X:0.0}, {at.Z:0.0})");
                            notes[candidate.Feature] = notes.TryGetValue(candidate.Feature, out string? earlier) ? earlier + "; " + note : note;
                            break;
                        }
                    }
                }
            return changed.Count == 0 ? pieces : work;

            // On a one-way freeway split or merge, ease only the ramp along its mapped side.
            // Try the smallest angle first and keep both junctions and the remote tangent fixed.
            IEnumerable<RoadAlternative> RampTurns(RoadSubmission arm, string node)
            {
                var arms = atNode[node];
                if (arms.Count != 3 || highwayRank == null || rampCourse == null || highwayRank(arm) != 1
                    || arms.Count(p => highwayRank(p) == 0) != 2
                    || arms.Count(p => highwayRank(p) == 0 && p.StartEndpoint == node) != 1)
                    return Array.Empty<RoadAlternative>();
                var nearby = Ends(arm).SelectMany(id => atNode[id]).Distinct().ToArray();
                return PreviewShapeRepair.ShallowTurns(arm, arm.StartEndpoint == node, nearby, p => nets(p).Width,
                    highwayRank, rampCourse(arm), RampAngles, p => Radius(p) >= 25);
            }

            bool AddsPreviewFold(RoadSubmission arm, RoadSubmission candidate)
            {
                var ends = Ends(arm).ToArray();
                var nearby = ends.SelectMany(id => atNode[id]).Distinct().ToArray();
                int first = batches[arm];
                foreach (int preview in nearby.Where(batches.ContainsKey).Select(p => batches[p]).Where(i => i >= first).Distinct())
                {
                    bool Present(RoadSubmission p) => batches.TryGetValue(p, out int i) && i <= preview;
                    var incoming = nearby.Where(p => batches.TryGetValue(p, out int i) && i == preview);
                    var old = FoldRepair.FoldsOn(ends, atNode, nets, ground, present: Present);
                    var next = FoldRepair.FoldsOn(ends, atNode, nets, ground, new List<RoadSubmission> { arm },
                        new List<RoadSubmission> { candidate }, Present);
                    foreach (RoadSubmission p in incoming)
                    {
                        bool Touches(GameShape.Fold f) => f.Piece.StartEndpoint == p.StartEndpoint || f.Piece.EndEndpoint == p.StartEndpoint
                            || f.Piece.StartEndpoint == p.EndEndpoint || f.Piece.EndEndpoint == p.EndEndpoint;
                        if (next.Any(Touches) && !old.Any(Touches)) return true;
                    }
                }
                return false;
            }
        }

        private static IEnumerable<(RoadSubmission Piece, string Measure, bool Reshaped, bool RampTurn)> Candidates(RoadSubmission piece, string node,
            List<RoadSubmission> arms, IReadOnlyList<string> narrower, Func<RoadSubmission, GameShape.Net> nets,
            Func<RoadSubmission, string, IEnumerable<RoadAlternative>> rampTurns)
        {
            double width = nets(piece).Width;
            foreach (var (road, measure, _) in EaseHandles(piece, node, arms, width))
                yield return (road, measure, true, false);
            foreach (var turn in rampTurns(piece, node))
                yield return (turn.Course, turn.Change, true, true);
            foreach (string prefab in narrower)
            {
                RoadSubmission road = ShapeRepair.Reshaped(piece, piece.Control1, piece.Control2);
                road.PrefabId = prefab;
                yield return (road, FormattableString.Invariant($"uses {prefab} ({nets(road).Width:0.#} m wide) instead of {piece.PrefabId} ({width:0.#} m wide)"), false, false);
            }
        }

        internal static IEnumerable<(RoadSubmission Piece, string Measure, double Move)> EaseHandles(RoadSubmission piece, string node,
            IEnumerable<RoadSubmission> arms, double width, double maxHandleMove = double.PositiveInfinity)
        {
            bool start = piece.StartEndpoint == node;
            RoadPoint at = start ? piece.Start : piece.End;
            RoadPoint handle = start ? piece.Control1 : piece.Control2;
            RoadPoint far = start ? piece.End : piece.Start;
            double length = Distance(at, handle), chord = Distance(at, far);
            double hx = handle.X - at.X, hz = handle.Z - at.Z;
            double cx = far.X - at.X, cz = far.Z - at.Z;
            if (length > 1e-3 && chord > 1e-3)
            {
                double angle = Math.Atan2(hz, hx);
                RoadPoint straight = new RoadPoint(at.X + cx * length / chord, at.Z + cz * length / chord);
                if (Distance(handle, straight) > 1e-3) yield return Eased(straight);
                var closest = arms.Where(p => p != piece).Select(p =>
                {
                    bool begins = p.StartEndpoint == node;
                    RoadPoint h = begins ? p.Control1 : p.Control2;
                    double x = h.X - at.X, z = h.Z - at.Z;
                    double d = Math.Sqrt(x * x + z * z);
                    return (Cross: hx * z - hz * x, Dot: (hx * x + hz * z) / Math.Max(d * length, 1e-6));
                }).OrderByDescending(a => a.Dot).First();
                if (closest.Dot >= 0.5)
                    foreach (double turn in Turns)
                    {
                        double r = angle + (closest.Cross > 0 ? -1 : 1) * turn * Math.PI / 180;
                        yield return Eased(new RoadPoint(at.X + length * Math.Cos(r), at.Z + length * Math.Sin(r)));
                    }
            }
            (RoadSubmission, string, double) Eased(RoadPoint target)
            {
                // One Bézier handle contributes at most 4/9 of its displacement to the curve.
                double move = Distance(handle, target);
                double limit = Math.Min(maxHandleMove, Math.Min(CourseToleranceMetres, width / 4) * 9 / 4);
                double fraction = Math.Min(1, limit / Math.Max(move, 1e-6));
                var h = new RoadPoint(handle.X + fraction * (target.X - handle.X), handle.Z + fraction * (target.Z - handle.Z));
                double turn = Math.Atan2((h.Z - at.Z) * hx - (h.X - at.X) * hz, (h.X - at.X) * hx + (h.Z - at.Z) * hz);
                return (ShapeRepair.Reshaped(piece, start ? h : piece.Control1, start ? piece.Control2 : h),
                    FormattableString.Invariant($"moves its tangent handle {move * fraction:0.00} m ({Math.Abs(turn) * 180 / Math.PI:0.0} degrees)"), move * fraction);
            }
        }

        internal static bool EntersWater(RoadSubmission before, RoadSubmission after, WaterPlan water)
        {
            int steps = Math.Max(8, (int)Math.Ceiling(RoadsFinish.LengthOf(after) / 2));
            for (int i = 1; i < steps; i++)
            {
                double t = i / (double)steps;
                RoadPoint a = RoadsFinish.PointAt(after, t);
                RoadPoint b = RoadsFinish.PointAt(before, t);
                if (water.IsWaterAt(a.X, a.Z) && !water.IsWaterAt(b.X, b.Z)) return true;
            }
            return false;
        }

        private static double Radius(RoadSubmission p) => RoadCurveFit.MinimumRadius(p.Start, p.Control1, p.Control2, p.End);
        private static string[] Ends(RoadSubmission p) => p.StartEndpoint == p.EndEndpoint ? new[] { p.StartEndpoint } : new[] { p.StartEndpoint, p.EndEndpoint };
        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
    }
}
